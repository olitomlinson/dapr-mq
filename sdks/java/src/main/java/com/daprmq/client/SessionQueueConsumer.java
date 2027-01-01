package com.daprmq.client;

import com.daprmq.client.errors.DaprMQException;
import com.daprmq.client.errors.LockNotFoundException;
import com.daprmq.client.errors.SessionLostException;
import com.daprmq.client.types.SessionDelivery;

import java.util.ArrayDeque;
import java.util.ArrayList;
import java.util.Collection;
import java.util.Deque;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.ThreadFactory;
import java.util.concurrent.ThreadLocalRandom;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.Function;

/**
 * Manages a pool of {@code maxConcurrentSessions} independent slots, each looping over a
 * {@link DaprMQClient#consumeSession} stream: claim a session, hand each delivered item to the
 * caller's handler, ack/deadLetter it, and repeat until the session drains - then claim another.
 * Backoff on a failed claim doubles on a miss, resets on a successful claim, and is capped.
 *
 * <p>If a stream breaks, or its server shuts down, the handler carries on: the slot resumes the session on another
 * stream, and settles the message there. A handler's {@link HandlerCancellation} is cancelled if the session is lost.
 */
public final class SessionQueueConsumer implements AutoCloseable {
    private final SessionCapableClient client;
    private final String queueId;
    private final SessionQueueConsumerOptions options;
    private final SessionHandler handler;

    /** Test seam - substituted by tests to assert on requested backoff durations without waiting real time. */
    volatile Delay delay = Thread::sleep;

    private ExecutorService slots;
    private ExecutorService handlers;
    private final Set<Pause> claimBackoffs = ConcurrentHashMap.newKeySet();
    private final Set<ClaimedSession> sessions = ConcurrentHashMap.newKeySet();
    private volatile boolean stopping; // no more sessions or messages are started
    private volatile boolean drainExpired;

    public SessionQueueConsumer(SessionCapableClient client, String queueId, SessionQueueConsumerOptions options, SessionHandler handler) {
        if (options.getTargetSessionId() != null && options.getMaxConcurrentSessions() != 1) {
            throw new IllegalArgumentException("targetSessionId requires maxConcurrentSessions == 1.");
        }
        this.client = client;
        this.queueId = queueId;
        this.options = options;
        this.handler = handler;
    }

    public synchronized void start() {
        if (slots != null) {
            throw new IllegalStateException("SessionQueueConsumer already started.");
        }
        stopping = false;
        drainExpired = false;
        handlers = Executors.newCachedThreadPool(daemonThreads("daprmq-session-handler-"));
        slots = Executors.newFixedThreadPool(options.getMaxConcurrentSessions(), daemonThreads("daprmq-session-consumer-"));
        for (int i = 0; i < options.getMaxConcurrentSessions(); i++) {
            slots.execute(this::runSlot);
        }
        slots.shutdown(); // once the slots end
    }

    private ThreadFactory daemonThreads(String prefix) {
        AtomicInteger number = new AtomicInteger();
        return runnable -> {
            Thread t = new Thread(runnable, prefix + queueId + "-" + number.getAndIncrement());
            t.setDaemon(true);
            return t;
        };
    }

    /**
     * Stops claiming new sessions and closes idle streams at once. Lets running handlers finish and settle for up to
     * drainTimeoutMillis (then cancels and interrupts them), reconnecting if it has to. Returns once every handler has
     * finished and every stream has closed - closing the stream is itself what releases the session. Prefetched,
     * unhandled messages return to the session at once, without counting as deliveries.
     */
    public synchronized void stop() {
        if (slots == null) {
            return;
        }
        stopping = true;
        claimBackoffs.forEach(Pause::end);
        sessions.forEach(ClaimedSession::windDown);

        boolean interrupted = false;
        try {
            slots.awaitTermination(options.getDrainTimeoutMillis(), TimeUnit.MILLISECONDS);
        } catch (InterruptedException e) {
            interrupted = true; // don't wait for the handlers any longer
        }
        if (!slots.isTerminated()) {
            drainExpired = true;
            sessions.forEach(ClaimedSession::cancelHandler);
            handlers.shutdownNow(); // interrupts them
            sessions.forEach(ClaimedSession::closeIfDone);
            try {
                slots.awaitTermination(Long.MAX_VALUE, TimeUnit.MILLISECONDS);
            } catch (InterruptedException e) {
                interrupted = true;
            }
        }
        handlers.shutdown();
        slots = null;
        if (interrupted) {
            Thread.currentThread().interrupt();
        }
    }

    @Override
    public void close() {
        stop();
    }

    private void runSlot() {
        Pause claimBackoff = new Pause();
        claimBackoffs.add(claimBackoff);
        int backoffSeconds = options.getMinBackoffSeconds();

        while (!stopping) {
            ClaimedSession session = new ClaimedSession();
            sessions.add(session);
            boolean claimed;
            try {
                claimed = session.run();
            } finally {
                sessions.remove(session);
            }

            if (claimed) {
                backoffSeconds = options.getMinBackoffSeconds();
            } else if (!stopping) {
                claimBackoff.sleep(backoffSeconds * 1000L);
                backoffSeconds = Math.min(backoffSeconds * 2, options.getMaxBackoffSeconds());
            }
        }
        claimBackoffs.remove(claimBackoff);
    }

    /** Where the thread that made it can sleep until another calls {@link #end}, which also ends any later sleep. */
    private final class Pause {
        private final Thread thread = Thread.currentThread();
        private boolean sleeping;
        private boolean ended;

        void sleep(long millis) {
            synchronized (this) {
                if (ended) {
                    return;
                }
                sleeping = true;
            }
            try {
                delay.sleep(millis);
            } catch (InterruptedException e) {
                // ended
            }
            synchronized (this) {
                sleeping = false;
                Thread.interrupted();
            }
        }

        synchronized void end() {
            ended = true;
            if (sleeping) {
                thread.interrupt();
            }
        }
    }

    /** One message, from its delivery until it is settled. It outlives the stream that delivered it. */
    private static final class Message {
        final HandlerCancellation cancellation = new HandlerCancellation();
        SessionDelivery delivery; // settles on the latest stream, which is open only while connected
        boolean connected = true;
        Function<SessionDelivery, Runnable> settlement; // how it was settled
        boolean sent; // whether the settlement has been written to a stream
        long settledAt;

        Message(SessionDelivery delivery) {
            this.delivery = delivery;
        }
    }

    /**
     * One session, from its claim until it is drained, lost or given up. It outlives its streams: if one breaks, or
     * its server shuts down, a running handler carries on while another stream resumes the session. Its lock guards
     * everything in it. Writing to a stream never blocks, so it is done holding that.
     */
    private final class ClaimedSession {
        private final int window = Math.max(options.getPrefetchCount(), 1);
        private final Pause reconnectBackoff = new Pause();
        private String sessionId = options.getTargetSessionId();
        private String resumeToken; // null until claimed
        private boolean drained;
        private boolean abandoned; // no more messages are started, and the session is let go
        private boolean closed;
        private String lostReason;

        private final Deque<Message> waiting = new ArrayDeque<>(); // for the handler, in order
        private Message running; // until its settlement is recorded
        private final Deque<Message> settled = new ArrayDeque<>(); // oldest first, until the server must have received it
        private SessionStream current;
        private Object outage; // set while there's no stream

        /** Returns once the session is over and its handler has finished: whether one was claimed at all. */
        boolean run() {
            boolean claimed = false;
            long backoffMillis = 1_000;
            while (true) {
                long openedAt = System.nanoTime();
                boolean worked = serveStream();
                synchronized (this) {
                    claimed |= worked || resumeToken != null;
                    if (resumeToken == null || drained || lostReason != null || closed) {
                        break;
                    }
                    streamEnded();
                }

                // A stream that worked is reopened at once, but for a short random delay, so that a gateway's
                // consumers don't all reconnect together when it goes away.
                long waitMillis = backoffMillis;
                if (worked || System.nanoTime() - openedAt >= Reconnect.STREAM_WORKED_AFTER_NANOS) {
                    waitMillis = ThreadLocalRandom.current().nextLong(Reconnect.MAX_JITTER_MILLIS);
                    backoffMillis = 1_000;
                } else {
                    backoffMillis = Math.min(backoffMillis * 2, Reconnect.MAX_BACKOFF_HOLDING_LOCKS_MILLIS);
                }
                reconnectBackoff.sleep(waitMillis);
                synchronized (this) {
                    if (closed) {
                        break;
                    }
                }
            }
            awaitHandler();
            return claimed;
        }

        private synchronized void awaitHandler() {
            abandoned = true; // start nothing more
            outage = null;
            while (running != null) {
                try {
                    wait();
                } catch (InterruptedException e) {
                    // a slot's thread is interrupted only to end a pause
                }
            }
        }

        /**
         * Runs one stream until it breaks, the server ends it, or the session is closed. Returns whether it worked: it
         * delivered something, or the server ended it.
         */
        private boolean serveStream() {
            Map<String, Message> reclaiming = new LinkedHashMap<>();
            ConsumeSessionOptions streamOptions = streamOptions(reclaiming);
            boolean worked = false;
            SessionStream stream = null;
            try {
                stream = client.consumeSession(queueId, streamOptions);
                attach(stream);
                // The stream is always read, even while a handler runs, so a lost session is seen at once.
                for (SessionDelivery delivery : stream) {
                    Message known = reclaiming.remove(delivery.lockId());
                    worked |= known == null;
                    received(known, delivery);
                }
                synchronized (this) {
                    drained = stream.drained();
                }
                return true;
            } catch (SessionLostException e) {
                lose("SESSION_LOST");
                return true;
            } catch (RuntimeException e) {
                return worked; // nothing to claim, or the stream broke
            } finally {
                synchronized (this) {
                    current = null;
                }
                if (stream != null) {
                    stream.close();
                }
            }
        }

        private synchronized ConsumeSessionOptions streamOptions(Map<String, Message> reclaiming) {
            ConsumeSessionOptions streamOptions = new ConsumeSessionOptions(sessionId, options.getLeaseSeconds(), options.getPrefetchCount(),
                    options.getSessionIdleTimeoutSeconds()).withOnAssigned(this::assigned).withOnSettleFailed(this::settleFailed);
            if (resumeToken == null) {
                return streamOptions;
            }
            List<SessionDelivery> held = new ArrayList<>();
            for (Message m : takeReclaimable()) {
                reclaiming.put(m.delivery.lockId(), m);
                held.add(m.delivery);
            }
            return streamOptions.withResume(resumeToken, held);
        }

        private synchronized void attach(SessionStream stream) {
            current = stream;
            if (closed) {
                stream.close();
            } else if (stopping) {
                windDown();
            }
        }

        private synchronized void assigned(String sessionId, String resumeToken) {
            this.sessionId = sessionId;
            this.resumeToken = resumeToken;
            outage = null;
        }

        /** A new message, or ({@code known}) one from an earlier stream, which carries on from wherever it had got to. */
        private synchronized void received(Message known, SessionDelivery delivery) {
            if (known == null) {
                waiting.add(new Message(delivery)); // once stopping, it's never started: the server returns it
            } else {
                known.delivery = known.settlement == null ? delivery : withoutPayload(delivery);
                known.connected = true;
                known.sent = false;
                if (known.settlement != null) {
                    sendSettlement(known);
                    closeIfDone();
                }
            }
            startNext();
        }

        /** Leaves the session for the next stream to resume, and gives it up once its lease must have run out. */
        private void streamEnded() {
            long now = System.nanoTime();
            settled.removeIf(m -> m.connected && m.sent && now - m.settledAt > Reconnect.BREAK_NOTICED_WITHIN_NANOS);
            for (Collection<Message> messages : List.of(settled, held())) {
                messages.forEach(m -> m.connected = false);
            }
            if (outage == null) {
                Object started = new Object();
                outage = started;
                long leaseMillis = Math.min(Math.max(options.getLeaseSeconds(), 1) * 1000L, Reconnect.MAX_LOCK_TTL_MILLIS);
                CompletableFuture.delayedExecutor(leaseMillis, TimeUnit.MILLISECONDS).execute(() -> giveUp(started));
            }
        }

        private synchronized void giveUp(Object after) {
            if (outage == after) { // else it has reconnected since
                lose("STREAM_LOST");
                close();
            }
        }

        /** Messages not yet settled, in order. */
        private List<Message> held() {
            List<Message> held = new ArrayList<>(waiting);
            if (running != null) {
                held.add(0, running);
            }
            return held;
        }

        /**
         * What the next stream reclaims: every message still held, every settlement not sent yet, and the last ones
         * sent, which the server may not have received. It never delivers past the window, so each delivery shows that
         * earlier settlements arrived: at most a window of messages is in doubt.
         */
        private List<Message> takeReclaimable() {
            List<Message> held = held();
            long sent = settled.stream().filter(m -> m.sent).count();
            long inDoubt = Math.max(window - held.size() - (settled.size() - sent), 0);
            long[] surplus = {sent - inDoubt};
            settled.removeIf(m -> m.sent && surplus[0]-- > 0);

            List<Message> reclaimable = new ArrayList<>(settled);
            reclaimable.addAll(held);
            return reclaimable;
        }

        private synchronized void settleFailed(String lockId, DaprMQException error) {
            if (error instanceof LockNotFoundException) {
                return; // settled already: a settlement is sent again when the first may not have arrived
            }
            // The item stays locked for as long as the session is held, so let the session go: it is then
            // delivered again, in order.
            abandoned = true;
            closeIfDone();
        }

        /** Records why the session was lost, and cancels its handler. Only the first reason counts. */
        private synchronized void lose(String reason) {
            if (lostReason == null) {
                lostReason = reason;
                if (running != null) {
                    running.cancellation.cancel(reason);
                }
            }
        }

        synchronized void cancelHandler() {
            if (running != null) {
                running.cancellation.cancel(null);
            }
        }

        /**
         * Starts the next message if no handler is running. One whose stream broke waits to be reclaimed first, as the
         * session may be gone.
         */
        private void startNext() {
            if (running != null || abandoned || stopping || lostReason != null || waiting.isEmpty() || !waiting.peek().connected) {
                return;
            }
            Message message = waiting.remove();
            SessionDelivery delivery = message.delivery;
            running = message;
            handlers.execute(() -> handle(message, delivery));
        }

        private void handle(Message message, SessionDelivery delivery) {
            boolean failed = message.cancellation.isCancelled();
            if (!failed) {
                try {
                    handler.handle(new SessionMessageContext(queueId, delivery.sessionId(), delivery.lockId(), delivery.text(), delivery.bytes(), delivery.priority(), delivery.expiry(),
                            delivery.objectClaimToken(), delivery.payloadSize(), delivery.payloadIsText(), delivery.contentType(), delivery.openPayload(), delivery.applicationProperties(),
                            message.cancellation));
                } catch (Throwable e) { // an Error too: the session would stay claimed with nothing handling it
                    failed = true;
                }
            }
            synchronized (this) {
                running = null;
                settle(message, failed);
                startNext();
                closeIfDone();
                notifyAll(); // awaitHandler
            }
        }

        /** Settles a handled message, or leaves it to return with the session. */
        private void settle(Message message, boolean failed) {
            if (lostReason != null || failed && stopping) {
                abandoned = true;
            } else if (!failed) {
                settle(message, SessionDelivery::ack);
            } else {
                switch (options.getOnHandlerException()) {
                    case DEAD_LETTER_MESSAGE -> settle(message, SessionDelivery::deadLetter);
                    case NACK_MESSAGE -> settle(message, SessionDelivery::nack);
                    case ABANDON_SESSION -> abandoned = true;
                    case BOTH -> {
                        settle(message, SessionDelivery::deadLetter);
                        abandoned = true;
                    }
                }
            }
        }

        private void settle(Message message, Function<SessionDelivery, Runnable> settlement) {
            message.delivery = withoutPayload(message.delivery);
            message.settlement = settlement;
            message.settledAt = System.nanoTime();
            settled.add(message);
            while (settled.size() > window && settled.peek().sent) {
                settled.remove();
            }
            if (message.connected) {
                sendSettlement(message); // else the next stream sends it
            }
        }

        private void sendSettlement(Message message) {
            try {
                message.settlement.apply(message.delivery).run();
                message.sent = true;
            } catch (RuntimeException e) {
                // the stream has closed: the next one sends it
            }
        }

        /**
         * Once stopping: closes the stream, or if there is still something to settle, has the server return everything
         * else. The messages it mustn't return are the one with a running handler, and those whose settlement it may
         * not have received.
         */
        synchronized void windDown() {
            closeIfDone();
            if (closed || current == null) {
                return; // the next stream sends it
            }
            List<String> stillToSettle = new ArrayList<>();
            settled.forEach(m -> stillToSettle.add(m.delivery.lockId()));
            if (running != null) {
                stillToSettle.add(running.delivery.lockId());
            }
            try {
                current.stopping(stillToSettle);
            } catch (RuntimeException e) {
                // the stream has closed: the next one sends it
            }
        }

        /**
         * Once stopping, or giving the session up, closes the stream when no handler is running and every settlement
         * has been sent. Past the drain timeout it no longer waits for a stream to send them on.
         */
        synchronized void closeIfDone() {
            if ((abandoned || stopping) && running == null && (drainExpired || settled.stream().allMatch(m -> m.sent))) {
                close();
            }
        }

        private void close() {
            closed = true;
            if (current != null) {
                current.close();
            }
            reconnectBackoff.end();
        }
    }

    /** A settled message may be kept to settle again, which doesn't need the payload. */
    private static SessionDelivery withoutPayload(SessionDelivery d) {
        return new SessionDelivery(d.sessionId(), d.lockId(), null, null, d.priority(), d.lockExpiresAt(), d.ack(), d.deadLetter(), d.nack(),
                d.expiry(), null, null, null, d.contentType(), null, null);
    }

    @FunctionalInterface
    interface Delay {
        void sleep(long millis) throws InterruptedException;
    }
}
