package com.daprmq.client;

import com.daprmq.client.errors.DaprMQException;
import com.daprmq.client.errors.NoSessionsAvailableException;
import com.daprmq.client.errors.SessionActorUnavailableException;
import com.daprmq.client.errors.SessionLockedException;
import com.daprmq.client.errors.SessionLostException;
import com.daprmq.client.errors.SessionNotFoundException;
import com.daprmq.client.errors.StreamClosedException;
import com.daprmq.client.internal.Json;
import com.daprmq.client.types.MessageExpiry;
import com.daprmq.client.types.PayloadStream;
import com.daprmq.client.types.SessionDelivery;
import com.daprmq.grpc.ConsumeSessionAck;
import com.daprmq.grpc.ConsumeSessionDeadLetter;
import com.daprmq.grpc.ConsumeSessionNack;
import com.daprmq.grpc.ConsumeSessionRequest;
import com.daprmq.grpc.ConsumeSessionResponse;
import com.daprmq.grpc.ConsumeSessionStopping;
import com.daprmq.grpc.SessionDelivered;
import com.daprmq.grpc.SessionError;
import com.fasterxml.jackson.databind.JsonNode;
import io.grpc.Status;
import io.grpc.stub.ClientCallStreamObserver;
import io.grpc.stub.StreamObserver;

import java.util.Collections;
import java.util.Iterator;
import java.util.List;
import java.util.NoSuchElementException;
import java.util.concurrent.BlockingQueue;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.TimeUnit;
import java.util.function.Function;

/**
 * Bridges the async, callback-based {@code ConsumeSession} bidi-streaming RPC into a blocking
 * {@link Iterable} of {@link SessionDelivery} - the managed consume loop for exactly one session:
 * claims a session (any-available or targeted), streams delivered items back, and lets the caller
 * ack/deadLetter each one via the delivery itself. No leaseId is exposed here (unlike the unary
 * session API) - the server tracks the lease internally and the gRPC call itself renews it for as
 * long as the stream stays open.
 *
 * <p>Single-use: call {@link #iterator()} at most once. Always {@link #close()} (or
 * {@link #cancel()}) when done. Closing half-closes: the server applies every settlement already
 * sent, then ends the stream and releases the session. After it, the iterator hands out nothing
 * more but keeps reading until the server ends the stream (iterate on to wait for that), settling
 * throws {@link StreamClosedException}, and the call is cancelled if the server hasn't ended it within 5 s.
 *
 * <p>If the connection breaks, or the server shuts down, the lease is left to run, for another stream to resume
 * the session ({@link ConsumeSessionOptions#withResume}; {@link SessionQueueConsumer} does that for you). A
 * resuming stream throws {@link SessionLostException} if the lease has run out, and a gRPC {@code UNAVAILABLE}
 * {@link io.grpc.StatusRuntimeException} if the session can't be reached: try again.
 */
public final class SessionStream implements Iterable<SessionDelivery>, AutoCloseable {
    private static final Object DONE = new Object();

    /** How long a closed stream waits for the server to end it before cancelling the call. Overridable for tests. */
    static volatile long drainTimeoutMillis = 5_000;

    private final BlockingQueue<Object> queue = new LinkedBlockingQueue<>();
    private final Object lock = new Object(); // serialises writes: a close can race an ack
    private final StreamObserver<ConsumeSessionRequest> requestObserver;
    private final ConsumeSessionOptions options;
    private final Function<String, PayloadStream> openObject;
    private volatile String assignedSessionId;
    private volatile boolean closed;
    private volatile boolean ended;
    private volatile boolean drainExpired;
    private volatile boolean serverDraining;
    private volatile boolean drained;
    private boolean iteratorCreated;

    /** Decouples this class from the generated stub type - lets tests substitute a fake stream. */
    @FunctionalInterface
    interface StreamFactory {
        StreamObserver<ConsumeSessionRequest> start(StreamObserver<ConsumeSessionResponse> responseObserver);
    }

    /** Opens a claim token's payload (DaprMQClient.openObject); the default refuses. */
    private static final Function<String, PayloadStream> NO_OPENER = token -> {
        throw new IllegalStateException("No client to open object claim tokens with");
    };

    SessionStream(StreamFactory factory, String queueId, ConsumeSessionOptions options) {
        this(factory, queueId, options, NO_OPENER);
    }

    SessionStream(StreamFactory factory, String queueId, ConsumeSessionOptions options, Function<String, PayloadStream> openObject) {
        this.options = options;
        this.openObject = openObject;
        this.assignedSessionId = options.sessionId() == null ? "" : options.sessionId();

        StreamObserver<ConsumeSessionResponse> responseObserver = new StreamObserver<>() {
            @Override
            public void onNext(ConsumeSessionResponse value) {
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

        com.daprmq.grpc.ConsumeSessionStart.Builder start = com.daprmq.grpc.ConsumeSessionStart.newBuilder()
                .setQueueId(queueId)
                .setLeaseSeconds(options.leaseSeconds())
                .setPrefetchCount(options.prefetchCount())
                .setSessionIdleTimeoutSeconds(options.sessionIdleTimeoutSeconds());
        if (options.sessionId() != null) {
            start.setSessionId(options.sessionId());
        }
        if (options.resumeToken() != null) {
            start.setResumeToken(options.resumeToken());
            options.held().forEach(held -> start.addHeldLockIds(held.lockId()));
        }
        send(ConsumeSessionRequest.newBuilder().setStart(start).build());
    }

    @Override
    public Iterator<SessionDelivery> iterator() {
        if (iteratorCreated) {
            throw new IllegalStateException("SessionStream.iterator() may only be called once.");
        }
        iteratorCreated = true;
        return new StreamIterator();
    }

    /**
     * Whether the session ran out of messages and was released. If the iterator ended without it, and you didn't
     * {@link #close()} the stream, the server is shutting down: resume the session.
     */
    public boolean drained() {
        return drained;
    }

    /**
     * Winds the stream down before you {@link #close()} it: the server delivers nothing more, and at once returns
     * every unsettled item except {@code stillToSettle} (lock ids) to the session, without counting it as a
     * delivery. The stream stays open to settle those.
     */
    public void stopping(List<String> stillToSettle) {
        send(ConsumeSessionRequest.newBuilder().setStopping(ConsumeSessionStopping.newBuilder().addAllRunningLockIds(stillToSettle)).build());
    }

    /** Ends the stream gracefully - this is itself what releases the session server-side. */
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
     * Ends the stream immediately, dropping settlements the server hasn't read yet. The session stays claimed until
     * its lease runs out: {@link #close()} releases it at once.
     */
    public void cancel() {
        synchronized (lock) {
            closed = true;
            try {
                if (requestObserver instanceof ClientCallStreamObserver<ConsumeSessionRequest> cco) {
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

    private void send(ConsumeSessionRequest request) {
        synchronized (lock) {
            if (closed || ended) {
                throw new StreamClosedException("The session stream is closed; this message can no longer be settled on it.");
            }
            requestObserver.onNext(request);
        }
    }

    private void sendAck(String lockId) {
        send(ConsumeSessionRequest.newBuilder().setAck(ConsumeSessionAck.newBuilder().setLockId(lockId)).build());
    }

    private void sendDeadLetter(String lockId) {
        send(ConsumeSessionRequest.newBuilder().setDeadLetter(ConsumeSessionDeadLetter.newBuilder().setLockId(lockId)).build());
    }

    private void sendNack(String lockId) {
        send(ConsumeSessionRequest.newBuilder().setNack(ConsumeSessionNack.newBuilder().setLockId(lockId)).build());
    }

    /** A delivery from an earlier stream, to be settled on this one. */
    private SessionDelivery reclaimed(SessionDelivery d) {
        String lockId = d.lockId();
        return new SessionDelivery(d.sessionId(), lockId, d.text(), d.bytes(), d.priority(), d.lockExpiresAt(),
                () -> sendAck(lockId), () -> sendDeadLetter(lockId), () -> sendNack(lockId),
                d.expiry(), d.objectClaimToken(), d.payloadSize(), d.payloadIsText(), d.contentType(), d.openPayload(), d.applicationProperties());
    }

    private static DaprMQException mapSessionError(String errorCode, String message) {
        return switch (errorCode) {
            case "SESSION_NOT_FOUND" -> new SessionNotFoundException(message);
            case "SESSION_LOCKED" -> new SessionLockedException(message);
            case "NO_SESSIONS_AVAILABLE" -> new NoSessionsAvailableException(message);
            case "SESSION_ACTOR_UNAVAILABLE" -> new SessionActorUnavailableException(message);
            default -> new DaprMQException(message, errorCode);
        };
    }

    private final class StreamIterator implements Iterator<SessionDelivery> {
        private Iterator<SessionDelivery> held = Collections.emptyIterator();
        private SessionDelivery nextItem;
        private boolean fetched;
        private boolean done;

        private void fetchIfNeeded() {
            if (fetched || done) {
                return;
            }
            while (true) {
                if (!closed && held.hasNext()) {
                    nextItem = reclaimed(held.next());
                    fetched = true;
                    return;
                }
                Object message;
                try {
                    message = queue.take();
                } catch (InterruptedException e) {
                    Thread.currentThread().interrupt();
                    done = true;
                    fetched = true;
                    throw new DaprMQException("Interrupted while waiting for ConsumeSession stream");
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

                ConsumeSessionResponse response = (ConsumeSessionResponse) message;
                if (closed) {
                    continue; // closing: let the server finish, but hand out nothing more
                }
                switch (response.getPayloadCase()) {
                    case SESSION_ASSIGNED -> {
                        assignedSessionId = response.getSessionAssigned().getSessionId();
                        if (options.onAssigned() != null) {
                            options.onAssigned().accept(assignedSessionId, response.getSessionAssigned().getResumeToken());
                        }
                        held = options.held().iterator();
                    }
                    case DELIVERED -> {
                        SessionDelivered delivered = response.getDelivered();
                        String lockId = delivered.getLockId();
                        String token = delivered.getObjectClaimToken().isEmpty() ? null : delivered.getObjectClaimToken();
                        String text = delivered.getBodyCase() == SessionDelivered.BodyCase.PAYLOAD ? delivered.getPayload() : null;
                        byte[] bytes = delivered.getBodyCase() == SessionDelivered.BodyCase.PAYLOAD_RAW ? delivered.getPayloadRaw().toByteArray() : null;
                        String contentType = delivered.getContentType();
                        byte[] inline = text != null ? text.getBytes(java.nio.charset.StandardCharsets.UTF_8) : bytes != null ? bytes : new byte[0];
                        nextItem = new SessionDelivery(
                                assignedSessionId,
                                lockId,
                                text,
                                bytes,
                                delivered.getPriority(),
                                delivered.getLockExpiresAt(),
                                () -> sendAck(lockId),
                                () -> sendDeadLetter(lockId),
                                () -> sendNack(lockId),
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
                    case ERROR -> {
                        SessionError error = response.getError();
                        if (!error.getLockId().isEmpty()) {
                            if (options.onSettleFailed() != null) {
                                options.onSettleFailed().accept(error.getLockId(), DaprMQClient.mapLockError(error.getErrorCode(), error.getMessage()));
                            }
                            continue;
                        }
                        done = true;
                        fetched = true;
                        throw mapSessionError(error.getErrorCode(), error.getMessage());
                    }
                    case SESSION_LOST -> {
                        done = true;
                        fetched = true;
                        throw new SessionLostException(response.getSessionLost().getMessage());
                    }
                    case SESSION_DRAINED -> drained = true;
                    case DRAINING -> {
                        // The server applies the settlements already sent, then ends the stream.
                        serverDraining = true;
                        close();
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
        public SessionDelivery next() {
            fetchIfNeeded();
            if (done) {
                throw new NoSuchElementException();
            }
            fetched = false;
            SessionDelivery item = nextItem;
            nextItem = null;
            return item;
        }
    }
}
