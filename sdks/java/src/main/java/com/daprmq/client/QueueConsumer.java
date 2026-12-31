package com.daprmq.client;

import com.daprmq.client.types.HeldLock;
import com.daprmq.client.types.QueueDelivery;

import java.time.Duration;
import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Deque;
import java.util.HashSet;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.ThreadLocalRandom;
import java.util.concurrent.TimeUnit;
import java.util.function.Function;

/**
 * Runs a handler over a plain queue's {@link DaprMQClient#consume} stream: a handler that returns
 * acks the message, and one that throws nacks or dead-letters it. If the stream breaks, or its server
 * shuts down, handlers carry on: the consumer opens another, reclaims their locks, and settles their
 * messages there. A handler's {@link HandlerCancellation} is cancelled if its message's lock is lost.
 */
public final class QueueConsumer implements AutoCloseable {
    /** How long a dead connection can go unnoticed, with margin: two 10-second keepalive waits. Anything sent before that was received. */
    private static final long BREAK_NOTICED_WITHIN_NANOS = TimeUnit.SECONDS.toNanos(30);
    private static final long STREAM_WORKED_AFTER_NANOS = TimeUnit.SECONDS.toNanos(10);
    private static final long MAX_RECONNECT_JITTER_MILLIS = 500;
    /** Held locks are running out, with as little as 10 seconds left when the stream breaks. */
    private static final long MAX_BACKOFF_HOLDING_LOCKS_MILLIS = 5_000;
    private static final long MAX_LOCK_TTL_MILLIS = 300_000; // the server's limit

    private final QueueCapableClient client;
    private final String queueId;
    private final QueueConsumerOptions options;
    private final QueueHandler handler;
    private final ConsumeOptions streamOptions;
    private final int window;
    private final int handlerLimit; // 0 = unlimited

    /** Test seam for the reconnect backoff and nack pacing. */
    volatile Delay delay = Thread::sleep;

    private Thread runner;
    private ExecutorService handlers;

    /** Guards everything below, which outlives any one stream. Writing to a stream never blocks, so it is done holding this. */
    private final Object gate = new Object();
    private final Map<String, Message> held = new LinkedHashMap<>(); // delivered and not yet settled, by lock id: running, or in waiting
    private final Deque<Message> waiting = new ArrayDeque<>(); // for a handler, in order
    private final List<Message> settled = new ArrayList<>(); // oldest first, until the server must have received it
    private final Set<Message> handling = new HashSet<>(); // including those whose lock was lost
    private QueueStream current;
    private int breaks;
    private boolean reconnecting; // the runner is waiting to: it can be interrupted
    private boolean stopping; // no more messages are started, and the server returns those waiting
    private boolean drainExpired;
    private boolean done; // stopping is over: the stream is closed
    private long nextNackNanos = System.nanoTime();

    public QueueConsumer(QueueCapableClient client, String queueId, QueueConsumerOptions options, QueueHandler handler) {
        this.client = client;
        this.queueId = queueId;
        this.options = options;
        this.handler = handler;
        boolean strict = options.getStrictOrder();
        this.handlerLimit = strict ? 1 : Math.max(options.getMaxConcurrentHandlers(), 0);
        this.window = strict ? 1
                : options.getMaxActiveMessages() > 0 ? options.getMaxActiveMessages()
                : handlerLimit > 0 ? handlerLimit : 100;
        this.streamOptions = ConsumeOptions.defaults()
                .withPrefetchCount(window)
                .withLockTtl(options.getLockTtl())
                .withAllowCompetingConsumers(!strict && options.getAllowCompetingConsumers())
                .withRenewOnlyStarted(true) // as Service Bus's processor: only messages in a handler are renewed
                .withMaxAutoLockRenewal(options.getMaxAutoLockRenewal())
                .withKeepLocksOnBreak(true)
                .withOnLockLost(this::lose);
    }

    /**
     * One message, from its delivery until it is settled or its lock is lost. It outlives the stream that
     * delivered it. Everything mutable is guarded by the gate.
     */
    private static final class Message {
        final HandlerCancellation cancellation = new HandlerCancellation();
        QueueDelivery delivery; // settles on the latest stream, which is open only while connected
        boolean connected = true;
        int brokenBy; // which break disconnected it
        boolean started;
        long startedAt;
        boolean lost;
        Function<QueueDelivery, Runnable> settlement; // how it was settled
        boolean sent; // whether the settlement has been written to a stream
        long settledAt;

        Message(QueueDelivery delivery) {
            this.delivery = delivery;
        }
    }

    public synchronized void start() {
        if (runner != null) {
            throw new IllegalStateException("QueueConsumer already started.");
        }
        handlers = Executors.newCachedThreadPool(runnable -> {
            Thread t = new Thread(runnable, "daprmq-queue-handler-" + queueId);
            t.setDaemon(true);
            return t;
        });
        runner = new Thread(this::run, "daprmq-queue-consumer-" + queueId);
        runner.setDaemon(true);
        runner.start();
    }

    /**
     * Stops handing out messages, and has the server return those no handler has started straight away, without
     * counting it as a delivery. Lets running handlers finish and settle for up to drainTimeoutMillis (then cancels
     * and interrupts them), reconnecting if it has to, and closes the stream.
     */
    public synchronized void stop() {
        if (runner == null) {
            return;
        }
        synchronized (gate) {
            if (stopping) {
                return;
            }
            stopping = true;
            sendStopping();
            finishIfIdle();
        }

        boolean interrupted = false;
        try {
            TimeUnit.MILLISECONDS.timedJoin(runner, options.getDrainTimeoutMillis());
        } catch (InterruptedException e) {
            interrupted = true; // don't wait for the handlers any longer
        }
        if (runner.isAlive()) {
            synchronized (gate) {
                drainExpired = true;
                handling.forEach(m -> m.cancellation.cancel(null));
                handlers.shutdownNow(); // interrupts them
                finishIfIdle();
            }
            try {
                runner.join();
            } catch (InterruptedException e) {
                interrupted = true;
            }
        }
        handlers.shutdown();
        if (interrupted) {
            Thread.currentThread().interrupt();
        }
    }

    @Override
    public void close() {
        stop();
    }

    private void run() {
        long backoffMillis = options.getMinBackoffSeconds() * 1000L;

        while (true) {
            long openedAt = System.nanoTime();
            boolean worked = serveStream() || System.nanoTime() - openedAt >= STREAM_WORKED_AFTER_NANOS;
            boolean holding = streamEnded();

            // A stream that worked is reopened at once, but for a short random delay, so that a gateway's
            // consumers don't all reconnect together when it goes away.
            long waitMillis = backoffMillis;
            if (worked) {
                waitMillis = ThreadLocalRandom.current().nextLong(MAX_RECONNECT_JITTER_MILLIS);
                backoffMillis = options.getMinBackoffSeconds() * 1000L;
            } else {
                backoffMillis = Math.min(backoffMillis * 2, options.getMaxBackoffSeconds() * 1000L);
            }
            if (!waitToReconnect(holding ? Math.min(waitMillis, MAX_BACKOFF_HOLDING_LOCKS_MILLIS) : waitMillis)) {
                return;
            }
        }
    }

    /** Returns false, without waiting any longer, once the consumer is done. */
    private boolean waitToReconnect(long millis) {
        synchronized (gate) {
            if (done) {
                return false;
            }
            reconnecting = true;
        }
        try {
            delay.sleep(millis);
        } catch (InterruptedException e) {
            // done
        }
        synchronized (gate) {
            reconnecting = false;
            Thread.interrupted();
            return !done;
        }
    }

    /**
     * Runs one stream until it breaks, the server ends it, or the consumer is done. Returns whether it worked:
     * it delivered something, or the server ended it.
     */
    private boolean serveStream() {
        Map<String, Message> reclaiming = new LinkedHashMap<>();
        List<HeldLock> heldLocks = takeReclaimable(reclaiming);
        boolean worked = false;
        try {
            QueueStream stream = client.consume(queueId, streamOptions.withHeldLocks(heldLocks));
            synchronized (gate) {
                current = stream;
                if (stopping) {
                    sendStopping();
                }
                if (done) {
                    stream.close();
                }
            }
            // The stream is always read, even with every handler busy, so a lost lock is seen at once.
            for (QueueDelivery delivery : stream) {
                Message known = reclaiming.remove(delivery.lockId());
                synchronized (gate) {
                    if (known != null) {
                        reclaimed(known, delivery);
                    } else {
                        // Once stopping, it's never started: the server returns it.
                        worked = true;
                        Message message = new Message(delivery);
                        held.put(delivery.lockId(), message);
                        waiting.add(message);
                    }
                    startWaiting();
                }
            }
            return true;
        } catch (RuntimeException e) {
            return worked; // it broke, or couldn't be opened
        }
    }

    /**
     * What the next stream reclaims: every message still held, every settlement not sent yet, and the last ones
     * sent, which the server may not have received. It never delivers past the window, so each delivery shows that
     * earlier settlements arrived: at most a window of messages is in doubt.
     */
    private List<HeldLock> takeReclaimable(Map<String, Message> reclaiming) {
        synchronized (gate) {
            long sent = settled.stream().filter(m -> m.sent).count();
            long inDoubt = Math.max(window - held.size() - (settled.size() - sent), 0);
            long[] surplus = {sent - inDoubt};
            settled.removeIf(m -> m.sent && surplus[0]-- > 0);

            List<HeldLock> locks = new ArrayList<>();
            for (Collection<Message> messages : List.of(settled, held.values())) {
                for (Message m : messages) {
                    reclaiming.put(m.delivery.lockId(), m);
                    locks.add(new HeldLock(m.delivery, m.started ? Duration.ofNanos(System.nanoTime() - m.startedAt) : null));
                }
            }
            return locks;
        }
    }

    /** A message from an earlier stream is on this one, so carry on from wherever it had got to. Call it holding the gate. */
    private void reclaimed(Message message, QueueDelivery delivery) {
        message.delivery = delivery;
        message.connected = true;
        message.sent = false;
        if (message.settlement != null) {
            message.delivery = withoutPayload(delivery);
            sendSettlement(message);
            finishIfIdle();
        } else if (message.lost) {
            trySend(delivery.nack()); // given up on while reconnecting
        } else if (message.started) {
            trySend(delivery.started()); // its handler may have started after the locks to reclaim were listed
        }
    }

    /**
     * Leaves everything held for the next stream to reclaim, and gives up on it once its locks must have
     * expired. Returns whether there is anything to reclaim.
     */
    private boolean streamEnded() {
        synchronized (gate) {
            current = null;
            long now = System.nanoTime();
            settled.removeIf(m -> m.connected && m.sent && now - m.settledAt > BREAK_NOTICED_WITHIN_NANOS);
            settled.forEach(m -> m.connected = false);
            int thisBreak = ++breaks;
            List<String> disconnected = new ArrayList<>();
            for (Message message : held.values()) {
                if (message.connected) {
                    message.connected = false;
                    message.brokenBy = thisBreak;
                    disconnected.add(message.delivery.lockId());
                }
            }
            if (!disconnected.isEmpty() && !done) {
                long lockTtlMillis = Math.min(options.getLockTtl().toMillis(), MAX_LOCK_TTL_MILLIS);
                CompletableFuture.delayedExecutor(lockTtlMillis, TimeUnit.MILLISECONDS)
                        .execute(() -> loseUnlessReconnected(disconnected, thisBreak));
            }
            return !held.isEmpty() || !settled.isEmpty();
        }
    }

    private void loseUnlessReconnected(List<String> lockIds, int brokenBy) {
        synchronized (gate) {
            for (String lockId : lockIds) {
                Message message = held.get(lockId);
                if (message != null && !message.connected && message.brokenBy == brokenBy) {
                    lose(lockId, "STREAM_LOST");
                }
            }
        }
    }

    /** Drops a waiting message, or cancels a running one's token. One already settled is past caring. */
    private void lose(String lockId, String reason) {
        synchronized (gate) {
            Message message = held.remove(lockId);
            if (message != null) {
                message.lost = true;
                waiting.remove(message);
                message.cancellation.cancel(reason);
            }
        }
    }

    /**
     * Has the server return everything but the messages with a running handler, and the ones whose settlement it may
     * not have received. Call it holding the gate.
     */
    private void sendStopping() {
        if (current == null) {
            return; // the next stream sends it
        }
        List<String> stillToSettle = new ArrayList<>();
        held.values().stream().filter(m -> m.started).forEach(m -> stillToSettle.add(m.delivery.lockId()));
        settled.forEach(m -> stillToSettle.add(m.delivery.lockId()));
        QueueStream stream = current;
        trySend(() -> stream.stopping(stillToSettle));
    }

    /**
     * Starts waiting messages, in order, while there are handlers free. One whose stream broke waits to be
     * reclaimed first, as its lock may be gone. Call it holding the gate.
     */
    private void startWaiting() {
        while (!waiting.isEmpty() && waiting.peek().connected && !stopping
                && (handlerLimit == 0 || handling.size() < handlerLimit)) {
            Message message = waiting.remove();
            message.started = true;
            message.startedAt = System.nanoTime();
            QueueDelivery delivery = message.delivery;
            trySend(delivery.started()); // if the stream has broken, the next one says so
            handling.add(message);
            handlers.execute(() -> handle(message, delivery));
        }
    }

    /**
     * Once stopping, closes the stream when no handler is running and every settlement has been sent, or the drain
     * timeout has passed. Call it holding the gate.
     */
    private void finishIfIdle() {
        if (!stopping || done || !(drainExpired || handling.isEmpty() && settled.stream().allMatch(m -> m.sent))) {
            return;
        }
        done = true;
        if (current != null) {
            current.close();
        }
        if (reconnecting) {
            runner.interrupt();
        }
    }

    private void handle(Message message, QueueDelivery delivery) {
        try {
            runHandler(message, delivery);
        } finally {
            synchronized (gate) {
                handling.remove(message);
                startWaiting();
                finishIfIdle();
            }
        }
    }

    /**
     * Runs the handler and settles the message, unless its lock was lost: the message is then no longer this
     * consumer's to settle, and nacking it would only pace the others.
     */
    private void runHandler(Message message, QueueDelivery delivery) {
        if (message.cancellation.isCancelled()) {
            return;
        }
        try {
            handler.handle(new QueueMessageContext(queueId, delivery.lockId(), delivery.text(), delivery.bytes(), delivery.priority(), delivery.deliveryCount(), delivery.expiry(),
                    delivery.objectClaimToken(), delivery.payloadSize(), delivery.payloadIsText(), delivery.contentType(), delivery.openPayload(), delivery.applicationProperties(),
                    message.cancellation));
        } catch (Throwable e) { // an Error too: left unsettled, its lock would be renewed until the limit
            synchronized (gate) {
                if (stopping || message.lost) {
                    return; // left unsettled: returned when the stream closes, or already lost
                }
            }
            if (options.getOnHandlerError() == QueueHandlerFailureAction.DEAD_LETTER) {
                settle(message, QueueDelivery::deadLetter);
            } else if (paceNack()) {
                settle(message, QueueDelivery::nack);
            }
            return;
        }
        settle(message, QueueDelivery::ack);
    }

    /** Settles the message on its stream, or on the next one if that has broken. Does nothing if its lock was lost. */
    private void settle(Message message, Function<QueueDelivery, Runnable> settlement) {
        synchronized (gate) {
            if (message.lost) {
                return;
            }
            held.remove(message.delivery.lockId());
            message.delivery = withoutPayload(message.delivery);
            message.settlement = settlement;
            message.settledAt = System.nanoTime();
            settled.add(message);
            if (settled.size() > 2 * window) {
                // Halved now and then rather than trimmed each time, which would shift the list per message.
                int drop = 0;
                while (drop < settled.size() - window && settled.get(drop).sent) {
                    drop++;
                }
                settled.subList(0, drop).clear();
            }
            if (message.connected) {
                sendSettlement(message); // else the next stream sends it
            }
        }
    }

    private static void sendSettlement(Message message) {
        message.sent = trySend(message.settlement.apply(message.delivery));
    }

    /** Writes to the stream. False if it has closed: whatever still matters is sent on the next one. */
    private static boolean trySend(Runnable send) {
        try {
            send.run();
            return true;
        } catch (RuntimeException e) {
            return false;
        }
    }

    /** Waits for this nack's slot: at most maxRetriableErrorsPerSec nacks a second. False if the drain timeout passes first. */
    private boolean paceNack() {
        double rate = options.getMaxRetriableErrorsPerSec();
        if (rate <= 0) {
            return true;
        }
        long waitNanos;
        synchronized (gate) {
            Thread.interrupted(); // the handler's own, which would cut the wait short; the drain timeout's is checked here
            if (drainExpired) {
                return false;
            }
            long now = System.nanoTime();
            long slot = Math.max(nextNackNanos, now);
            nextNackNanos = slot + (long) (TimeUnit.SECONDS.toNanos(1) / rate);
            waitNanos = slot - now;
        }
        if (waitNanos > 0) {
            try {
                delay.sleep(TimeUnit.NANOSECONDS.toMillis(waitNanos));
            } catch (InterruptedException e) {
                return false; // the drain timeout
            }
        }
        return true;
    }

    /** A settled message may be kept to settle again, which doesn't need the payload. */
    private static QueueDelivery withoutPayload(QueueDelivery d) {
        return new QueueDelivery(d.lockId(), null, null, d.priority(), d.lockExpiresAt(), d.deliveryCount(), d.started(), d.ack(), d.nack(), d.deadLetter(),
                d.expiry(), null, null, null, d.contentType(), null, null);
    }

    @FunctionalInterface
    interface Delay {
        void sleep(long millis) throws InterruptedException;
    }
}
