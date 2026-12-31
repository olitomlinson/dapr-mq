package com.daprmq.client;

import com.daprmq.client.errors.DaprMQException;
import com.daprmq.client.errors.StreamClosedException;
import com.daprmq.client.types.HeldLock;
import com.daprmq.client.types.MessageExpiry;
import com.daprmq.client.types.PayloadStream;
import com.daprmq.client.types.QueueDelivery;
import com.daprmq.grpc.ConsumeAck;
import com.daprmq.grpc.ConsumeDeadLetter;
import com.daprmq.grpc.ConsumeDelivered;
import com.daprmq.grpc.ConsumeHeldLock;
import com.daprmq.grpc.ConsumeNack;
import com.daprmq.grpc.ConsumeRequest;
import com.daprmq.grpc.ConsumeResponse;
import com.daprmq.grpc.ConsumeSettleFailed;
import com.daprmq.grpc.ConsumeStart;
import com.daprmq.grpc.ConsumeStarted;
import com.daprmq.grpc.ConsumeStopping;
import com.daprmq.grpc.ConsumeLockRenewal;
import io.grpc.Status;
import io.grpc.stub.ClientCallStreamObserver;
import io.grpc.stub.StreamObserver;

import java.time.Duration;
import java.util.Iterator;
import java.util.List;
import java.util.NoSuchElementException;
import java.util.concurrent.BlockingQueue;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;
import java.util.function.Function;

/**
 * Bridges the async {@code Consume} bidi-streaming RPC into a blocking {@link Iterable} of
 * {@link QueueDelivery}: the server keeps up to {@code prefetchCount} locked items delivered,
 * refills as they are settled, and renews their locks, so the client never extends them.
 *
 * <p>Single-use: call {@link #iterator()} at most once. Always {@link #close()} (or
 * {@link #cancel()}) when done. Closing half-closes: the server applies every settlement already
 * sent, then returns the unsettled items to the queue and ends the stream. After it, the iterator
 * hands out nothing more but keeps reading until the server ends the stream (iterate on to wait
 * for that), settling throws {@link StreamClosedException}, and the call is cancelled if the server
 * hasn't ended it within 5 s. The iterator also ends when the server is shutting down.
 */
public final class QueueStream implements Iterable<QueueDelivery>, AutoCloseable {
    private static final Object DONE = new Object();

    /** How long a closed stream waits for the server to end it before cancelling the call. Overridable for tests. */
    static volatile long drainTimeoutMillis = 5_000;

    private final BlockingQueue<Object> queue = new LinkedBlockingQueue<>();
    private final Object lock = new Object(); // serialises writes: a close can race an ack
    private final StreamObserver<ConsumeRequest> requestObserver;
    private final ConsumeOptions options;
    private final Function<String, PayloadStream> openObject;
    private volatile boolean closed;
    private volatile boolean ended;
    private volatile boolean drainExpired;
    private volatile boolean serverDraining;
    private boolean iteratorCreated;

    /** Decouples this class from the generated stub type - lets tests substitute a fake stream. */
    @FunctionalInterface
    interface StreamFactory {
        StreamObserver<ConsumeRequest> start(StreamObserver<ConsumeResponse> responseObserver);
    }

    /** Opens a claim token's payload (DaprMQClient.openObject); the default refuses. */
    private static final Function<String, PayloadStream> NO_OPENER = token -> {
        throw new IllegalStateException("No client to open object claim tokens with");
    };

    QueueStream(StreamFactory factory, String queueId, ConsumeOptions options) {
        this(factory, queueId, options, NO_OPENER);
    }

    QueueStream(StreamFactory factory, String queueId, ConsumeOptions options, Function<String, PayloadStream> openObject) {
        this.options = options;
        this.openObject = openObject;
        StreamObserver<ConsumeResponse> responseObserver = new StreamObserver<>() {
            @Override
            public void onNext(ConsumeResponse value) {
                queue.add(value);
            }

            @Override
            public void onError(Throwable t) {
                ended = true;
                queue.add(t);
            }

            @Override
            public void onCompleted() {
                ended = true;
                queue.add(DONE);
            }
        };

        this.requestObserver = factory.start(responseObserver);

        long lockTtlMillis = options.lockTtl() == null ? 0 : options.lockTtl().toMillis();
        ConsumeStart.Builder start = ConsumeStart.newBuilder()
                .setQueueId(queueId)
                .setPrefetchCount(Math.max(options.prefetchCount(), 1))
                .setLockTtlSeconds(lockTtlMillis > 0 ? (int) Math.ceil(lockTtlMillis / 1000.0) : 30)
                .setAllowCompetingConsumers(options.allowCompetingConsumers())
                .setLockRenewal(options.renewOnlyStarted() ? ConsumeLockRenewal.RENEW_STARTED : ConsumeLockRenewal.RENEW_DELIVERED)
                .setMaxRenewalSeconds(maxRenewalSeconds(options.maxAutoLockRenewal()));
        for (HeldLock held : options.heldLocks()) {
            ConsumeHeldLock.Builder lock = ConsumeHeldLock.newBuilder().setLockId(held.delivery().lockId());
            if (held.startedAgo() != null) {
                lock.setStartedSecondsAgo((int) held.startedAgo().toSeconds());
            }
            start.addHeldLocks(lock);
        }
        send(ConsumeRequest.newBuilder().setStart(start).build());
    }

    /** Rounded up; 0 is no limit. */
    private static int maxRenewalSeconds(Duration value) {
        return value == null || value.isNegative() ? 0 : (int) Math.min(Math.ceil(value.toMillis() / 1000.0), Integer.MAX_VALUE);
    }

    @Override
    public Iterator<QueueDelivery> iterator() {
        if (iteratorCreated) {
            throw new IllegalStateException("QueueStream.iterator() may only be called once.");
        }
        iteratorCreated = true;
        return new StreamIterator();
    }

    /**
     * Winds the stream down before you {@link #close()} it: the server delivers nothing more, and at once returns
     * every unsettled item except {@code stillToSettle} (lock ids), without counting it as a delivery. The stream
     * stays open to settle those.
     */
    public void stopping(List<String> stillToSettle) {
        send(ConsumeRequest.newBuilder().setStopping(ConsumeStopping.newBuilder().addAllRunningLockIds(stillToSettle)).build());
    }

    /** Ends the stream gracefully: the server returns the unsettled items straight away. */
    @Override
    public void close() {
        synchronized (lock) {
            if (closed) {
                return;
            }
            closed = true;
            try {
                requestObserver.onCompleted();
            } catch (Exception e) {
                // best-effort - the stream may already be broken/completed
            }
        }
        CompletableFuture.delayedExecutor(drainTimeoutMillis, TimeUnit.MILLISECONDS).execute(() -> {
            if (!ended) {
                drainExpired = true;
                cancel();
            }
        });
    }

    /**
     * Ends the stream immediately, dropping settlements the server hasn't read yet. Unsettled items stay locked until
     * their locks expire: {@link #close()} returns them at once.
     */
    public void cancel() {
        synchronized (lock) {
            closed = true;
            try {
                if (requestObserver instanceof ClientCallStreamObserver<ConsumeRequest> cco) {
                    cco.cancel("Consumer stopped", null);
                } else {
                    requestObserver.onCompleted();
                }
            } catch (Exception e) {
                // best-effort - the stream may already be broken/completed
            }
        }
        // Ends the iterator whether or not the transport reports the cancellation.
        queue.add(Status.CANCELLED.withDescription("Consumer stopped").asRuntimeException());
    }

    private void send(ConsumeRequest request) {
        synchronized (lock) {
            if (closed || ended) {
                throw new StreamClosedException("The Consume stream is closed; this item can no longer be settled on it.");
            }
            requestObserver.onNext(request);
        }
    }

    private void sendStarted(String lockId) {
        send(ConsumeRequest.newBuilder().setStarted(ConsumeStarted.newBuilder().addLockIds(lockId)).build());
    }

    private void sendAck(String lockId) {
        send(ConsumeRequest.newBuilder().setAck(ConsumeAck.newBuilder().setLockId(lockId)).build());
    }

    private void sendNack(String lockId) {
        send(ConsumeRequest.newBuilder().setNack(ConsumeNack.newBuilder().setLockId(lockId)).build());
    }

    private void sendDeadLetter(String lockId) {
        send(ConsumeRequest.newBuilder().setDeadLetter(ConsumeDeadLetter.newBuilder().setLockId(lockId)).build());
    }

    /** A delivery from an earlier stream, to be settled on this one. */
    private QueueDelivery reclaimed(QueueDelivery d) {
        String lockId = d.lockId();
        return new QueueDelivery(lockId, d.text(), d.bytes(), d.priority(), d.lockExpiresAt(), d.deliveryCount(),
                () -> sendStarted(lockId), () -> sendAck(lockId), () -> sendNack(lockId), () -> sendDeadLetter(lockId),
                d.expiry(), d.objectClaimToken(), d.payloadSize(), d.payloadIsText(), d.contentType(), d.openPayload(), d.applicationProperties());
    }

    private final class StreamIterator implements Iterator<QueueDelivery> {
        private final Iterator<HeldLock> heldLocks = options.heldLocks().iterator();
        private QueueDelivery nextItem;
        private boolean fetched;
        private boolean done;

        private void fetchIfNeeded() {
            if (fetched || done) {
                return;
            }
            if (!closed && heldLocks.hasNext()) {
                nextItem = reclaimed(heldLocks.next().delivery());
                fetched = true;
                return;
            }
            while (true) {
                Object message;
                try {
                    message = queue.take();
                } catch (InterruptedException e) {
                    Thread.currentThread().interrupt();
                    done = true;
                    fetched = true;
                    throw new DaprMQException("Interrupted while waiting for Consume stream");
                }

                if (message == DONE) {
                    done = true;
                    fetched = true;
                    return;
                }

                if (message instanceof Throwable && (drainExpired || serverDraining)) {
                    // The call was cancelled because the server didn't end it in time, or the server has gone.
                    done = true;
                    fetched = true;
                    return;
                }
                if (message instanceof RuntimeException re) {
                    done = true;
                    fetched = true;
                    throw re;
                }
                if (message instanceof Throwable t) {
                    done = true;
                    fetched = true;
                    DaprMQException wrapped = new DaprMQException(t.getMessage());
                    wrapped.initCause(t);
                    throw wrapped;
                }

                ConsumeResponse response = (ConsumeResponse) message;
                if (closed) {
                    continue; // closing: let the server finish, but hand out nothing more
                }
                switch (response.getPayloadCase()) {
                    case DELIVERED -> {
                        ConsumeDelivered delivered = response.getDelivered();
                        String lockId = delivered.getLockId();
                        String token = delivered.getObjectClaimToken().isEmpty() ? null : delivered.getObjectClaimToken();
                        String text = delivered.getBodyCase() == ConsumeDelivered.BodyCase.PAYLOAD ? delivered.getPayload() : null;
                        byte[] bytes = delivered.getBodyCase() == ConsumeDelivered.BodyCase.PAYLOAD_RAW ? delivered.getPayloadRaw().toByteArray() : null;
                        String contentType = delivered.getContentType();
                        byte[] inline = text != null ? text.getBytes(java.nio.charset.StandardCharsets.UTF_8) : bytes != null ? bytes : new byte[0];
                        nextItem = new QueueDelivery(
                                lockId,
                                text,
                                bytes,
                                delivered.getPriority(),
                                delivered.getLockExpiresAt(),
                                delivered.getDeliveryCount(),
                                () -> sendStarted(lockId),
                                () -> sendAck(lockId),
                                () -> sendNack(lockId),
                                () -> sendDeadLetter(lockId),
                                new MessageExpiry(
                                        delivered.hasExpiryAt() ? delivered.getExpiryAt() : null,
                                        delivered.hasExpiryTtlSeconds() ? delivered.getExpiryTtlSeconds() : null,
                                        delivered.hasOriginalExpiryTtlSeconds() ? delivered.getOriginalExpiryTtlSeconds() : null),
                                token,
                                token == null ? null : delivered.getPayloadSize(),
                                token == null ? null : delivered.getPayloadIsText(),
                                contentType,
                                token == null ? () -> PayloadStream.inline(inline, contentType) : () -> openObject.apply(token),
                                delivered.getApplicationPropertiesMap());
                        fetched = true;
                        return;
                    }
                    case SETTLE_FAILED -> {
                        if (options.onSettleFailed() != null) {
                            ConsumeSettleFailed failed = response.getSettleFailed();
                            options.onSettleFailed().accept(failed.getLockId(), DaprMQClient.mapLockError(failed.getErrorCode(), failed.getMessage()));
                        }
                    }
                    case LOCK_LOST -> {
                        if (options.onLockLost() != null) {
                            options.onLockLost().accept(response.getLockLost().getLockId(), response.getLockLost().getReason());
                        }
                    }
                    case DRAINING -> {
                        // The server applies the settlements already sent, then ends the stream.
                        serverDraining = true;
                        close();
                    }
                    case ERROR -> {
                        done = true;
                        fetched = true;
                        throw DaprMQClient.mapLockError(response.getError().getErrorCode(), response.getError().getMessage());
                    }
                    default -> {
                        // PAYLOAD_NOT_SET - ignore and keep reading
                    }
                }
            }
        }

        @Override
        public boolean hasNext() {
            fetchIfNeeded();
            return !done;
        }

        @Override
        public QueueDelivery next() {
            fetchIfNeeded();
            if (done) {
                throw new NoSuchElementException();
            }
            fetched = false;
            QueueDelivery item = nextItem;
            nextItem = null;
            return item;
        }
    }
}
