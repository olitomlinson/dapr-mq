package com.daprmq.client;

import com.daprmq.grpc.ConsumeDelivered;
import com.daprmq.grpc.ConsumeLockLost;
import com.daprmq.grpc.ConsumeRequest;
import com.daprmq.grpc.ConsumeResponse;
import io.grpc.Status;
import io.grpc.stub.StreamObserver;
import org.junit.jupiter.api.Test;

import java.time.Duration;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.BooleanSupplier;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertTrue;

class QueueConsumerTest {

    /** One fake Consume stream: the test pushes deliveries; the server ends it when the client half-closes. */
    private static final class FakeServerStream {
        final FakeRequestObserver<ConsumeRequest> requests = new FakeRequestObserver<>();
        volatile StreamObserver<ConsumeResponse> responses;
        private final List<Runnable> pending = new ArrayList<>();

        FakeServerStream() {
            requests.onHalfClose = () -> responses.onCompleted();
        }

        synchronized QueueStream open(ConsumeOptions options) {
            QueueStream stream = new QueueStream(observer -> {
                responses = observer;
                return requests;
            }, "q", options);
            pending.forEach(Runnable::run);
            pending.clear();
            return stream;
        }

        synchronized void whenOpen(Runnable action) {
            if (responses != null) {
                action.run();
            } else {
                pending.add(action);
            }
        }

        void deliver(String lockId) {
            deliver(lockId, 1);
        }

        void deliver(String lockId, int deliveryCount) {
            whenOpen(() -> responses.onNext(ConsumeResponse.newBuilder().setDelivered(ConsumeDelivered.newBuilder()
                    .setLockId(lockId).setPayload("{\"n\":1}").setPriority(1).setLockExpiresAt(0).setDeliveryCount(deliveryCount)).build()));
        }

        void deliverWithExpiry(String lockId) {
            whenOpen(() -> responses.onNext(ConsumeResponse.newBuilder().setDelivered(ConsumeDelivered.newBuilder()
                    .setLockId(lockId).setPayload("{\"n\":1}").setPriority(1).setLockExpiresAt(0).setDeliveryCount(1)
                    .setExpiryAt(1800003600.0).setExpiryTtlSeconds(3600).setOriginalExpiryTtlSeconds(600)).build()));
        }

        void breakStream() {
            whenOpen(() -> responses.onError(Status.UNAVAILABLE.withDescription("stream broke").asRuntimeException()));
        }

        /** The server ends the stream, as when it shuts down. */
        void end() {
            whenOpen(() -> responses.onCompleted());
        }

        void loseLock(String lockId, String reason) {
            whenOpen(() -> responses.onNext(ConsumeResponse.newBuilder()
                    .setLockLost(ConsumeLockLost.newBuilder().setLockId(lockId).setReason(reason)).build()));
        }

        /** What this stream was asked to reclaim: each lock id, with a * if its handler had started. */
        List<String> reclaimed() {
            return requests.sent.get(0).getStart().getHeldLocksList().stream()
                    .map(h -> h.getLockId() + (h.hasStartedSecondsAgo() ? "*" : "")).toList();
        }

        /** Locks reported as started, in order. */
        List<String> started() {
            return requests.sent.stream().flatMap(r -> r.getStarted().getLockIdsList().stream()).toList();
        }

        /** Each time the consumer wound the stream down: the locks it still had to settle. */
        List<List<String>> stopping() {
            return requests.sent.stream().filter(ConsumeRequest::hasStopping)
                    .map(r -> List.copyOf(r.getStopping().getRunningLockIdsList())).toList();
        }

        /** Settlement frames sent after Start, as "action:lockId". */
        List<String> settled() {
            List<String> out = new ArrayList<>();
            for (ConsumeRequest r : requests.sent) {
                switch (r.getPayloadCase()) {
                    case ACK -> out.add("ack:" + r.getAck().getLockId());
                    case NACK -> out.add("nack:" + r.getNack().getLockId());
                    case DEAD_LETTER -> out.add("deadLetter:" + r.getDeadLetter().getLockId());
                    default -> { }
                }
            }
            return out;
        }
    }

    private static final class FakeClient implements QueueCapableClient {
        final List<FakeServerStream> streams;
        final List<ConsumeOptions> opened = new CopyOnWriteArrayList<>();

        FakeClient(FakeServerStream... streams) {
            this.streams = List.of(streams);
        }

        @Override
        public QueueStream consume(String queueId, ConsumeOptions options) {
            assertEquals("q", queueId);
            opened.add(options);
            return streams.get(Math.min(opened.size(), streams.size()) - 1).open(options);
        }
    }

    private static void waitUntil(BooleanSupplier condition) throws InterruptedException {
        long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(5);
        while (!condition.getAsBoolean()) {
            if (System.nanoTime() > deadline) {
                throw new AssertionError("condition not met");
            }
            TimeUnit.MILLISECONDS.sleep(5);
        }
    }

    private static QueueConsumer consumer(FakeClient client, QueueConsumerOptions options, QueueHandler handler, List<Long> delays) {
        QueueConsumer consumer = new QueueConsumer(client, "q", options, handler);
        consumer.delay = millis -> delays.add(millis);
        return consumer;
    }

    @Test
    void opensTheStreamWithTheDefaults() throws Exception {
        FakeClient client = new FakeClient(new FakeServerStream());
        QueueConsumer consumer = consumer(client, new QueueConsumerOptions(), ctx -> { }, new CopyOnWriteArrayList<>());

        consumer.start();
        waitUntil(() -> client.opened.size() == 1);
        consumer.stop();

        ConsumeOptions opened = client.opened.get(0);
        assertEquals(100, opened.prefetchCount());
        assertEquals(Duration.ofSeconds(30), opened.lockTtl());
        assertTrue(opened.allowCompetingConsumers());
        assertTrue(opened.renewOnlyStarted());
        assertEquals(Duration.ofMinutes(5), opened.maxAutoLockRenewal());
        assertTrue(opened.keepLocksOnBreak());
    }

    @Test
    void theWindowDefaultsToTheHandlerCount() throws Exception {
        FakeClient client = new FakeClient(new FakeServerStream());
        QueueConsumer consumer = consumer(client, new QueueConsumerOptions().maxConcurrentHandlers(7), ctx -> { }, new CopyOnWriteArrayList<>());

        consumer.start();
        waitUntil(() -> client.opened.size() == 1);
        consumer.stop();

        assertEquals(7, client.opened.get(0).prefetchCount()); // nothing waits locked, unrenewed
    }

    @Test
    void acksOnSuccessAndPassesTheDeliveryToTheHandler() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        List<QueueMessageContext> contexts = new CopyOnWriteArrayList<>();
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions(), contexts::add, new CopyOnWriteArrayList<>());

        consumer.start();
        stream.deliver("L1", 3);
        waitUntil(() -> stream.settled().size() == 1);
        consumer.stop();

        assertEquals(List.of("ack:L1"), stream.settled());
        QueueMessageContext ctx = contexts.get(0);
        assertEquals("q", ctx.queueId());
        assertEquals("L1", ctx.lockId());
        assertEquals(1, ctx.json().get("n").asInt());
        assertEquals(1, ctx.priority());
        assertEquals(3, ctx.deliveryCount());
    }

    @Test
    void passesTheMessagesExpiryToTheHandler() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        List<QueueMessageContext> contexts = new CopyOnWriteArrayList<>();
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions(), contexts::add, new CopyOnWriteArrayList<>());

        consumer.start();
        stream.deliverWithExpiry("L1");
        waitUntil(() -> stream.settled().size() == 1);
        consumer.stop();

        assertEquals(new com.daprmq.client.types.MessageExpiry(1800003600.0, 3600, 600), contexts.get(0).expiry());
    }

    @Test
    void nacksAFailedMessageByDefault() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions(), ctx -> {
            throw new IllegalStateException("boom");
        }, new CopyOnWriteArrayList<>());

        consumer.start();
        stream.deliver("L1");
        waitUntil(() -> stream.settled().size() == 1);
        consumer.stop();

        assertEquals(List.of("nack:L1"), stream.settled());
    }

    @Test
    void deadLettersAFailedMessageWhenConfigured() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        QueueConsumer consumer = consumer(new FakeClient(stream),
                new QueueConsumerOptions().onHandlerError(QueueHandlerFailureAction.DEAD_LETTER),
                ctx -> {
                    throw new IllegalStateException("boom");
                }, new CopyOnWriteArrayList<>());

        consumer.start();
        stream.deliver("L1");
        waitUntil(() -> stream.settled().size() == 1);
        consumer.stop();

        assertEquals(List.of("deadLetter:L1"), stream.settled());
    }

    @Test
    void pacesNacksAtMaxRetriableErrorsPerSec() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        List<Long> delays = new CopyOnWriteArrayList<>();
        QueueConsumer consumer = consumer(new FakeClient(stream),
                new QueueConsumerOptions().maxRetriableErrorsPerSec(10).strictOrder(true),
                ctx -> {
                    throw new IllegalStateException("boom");
                }, delays);

        consumer.start();
        stream.deliver("L1");
        stream.deliver("L2");
        stream.deliver("L3");
        waitUntil(() -> stream.settled().size() == 3);
        consumer.stop();

        // The first nack goes straight away; each later one waits for its own slot, 100 ms after the
        // previous one (the fake delay doesn't pass that time).
        assertEquals(2, delays.size());
        assertTrue(delays.get(0) >= 50 && delays.get(0) <= 100, "first wait " + delays.get(0));
        assertTrue(delays.get(1) >= 150 && delays.get(1) <= 200, "second wait " + delays.get(1));
    }

    @Test
    void neverExceedsMaxConcurrentHandlers() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        AtomicInteger running = new AtomicInteger();
        AtomicInteger peak = new AtomicInteger();
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions().maxConcurrentHandlers(2), ctx -> {
            peak.accumulateAndGet(running.incrementAndGet(), Math::max);
            Thread.sleep(30);
            running.decrementAndGet();
        }, new CopyOnWriteArrayList<>());

        consumer.start();
        for (int i = 0; i < 8; i++) {
            stream.deliver("L" + i);
        }
        waitUntil(() -> stream.settled().size() == 8);
        consumer.stop();

        assertEquals(2, peak.get());
    }

    @Test
    void strictOrderOpensAWindowOfOneWithoutCompetingConsumersAndHandlesOneAtATime() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        FakeClient client = new FakeClient(stream);
        AtomicInteger running = new AtomicInteger();
        AtomicInteger peak = new AtomicInteger();
        QueueConsumer consumer = consumer(client, new QueueConsumerOptions().strictOrder(true), ctx -> {
            peak.accumulateAndGet(running.incrementAndGet(), Math::max);
            Thread.sleep(10);
            running.decrementAndGet();
        }, new CopyOnWriteArrayList<>());

        consumer.start();
        for (int i = 0; i < 4; i++) {
            stream.deliver("L" + i);
        }
        waitUntil(() -> stream.settled().size() == 4);
        consumer.stop();

        assertEquals(1, client.opened.get(0).prefetchCount());
        assertFalse(client.opened.get(0).allowCompetingConsumers());
        assertEquals(1, peak.get());
        assertEquals(List.of("ack:L0", "ack:L1", "ack:L2", "ack:L3"), stream.settled());
    }

    @Test
    void stopLetsTheRunningHandlerAckBeforeClosingTheStreamAndStartsNoMore() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        List<String> started = new CopyOnWriteArrayList<>();
        CountDownLatch release = new CountDownLatch(1);
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions().maxConcurrentHandlers(1), ctx -> {
            started.add(ctx.lockId());
            release.await();
        }, new CopyOnWriteArrayList<>());

        consumer.start();
        stream.deliver("L1");
        stream.deliver("L2"); // prefetched; waits for the one handler slot
        waitUntil(() -> started.size() == 1);

        Thread stopping = new Thread(consumer::stop);
        stopping.start();
        TimeUnit.MILLISECONDS.sleep(50);
        assertFalse(stream.requests.completed, "the stream must stay open while a handler runs");
        release.countDown();
        stopping.join(2000);

        assertFalse(stopping.isAlive());
        assertEquals(List.of("L1"), started);
        assertEquals(List.of("ack:L1"), stream.settled());
        assertTrue(stream.requests.completed);
    }

    @Test
    void stopInterruptsHandlersOnceTheDrainTimeoutRunsOut() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        CountDownLatch started = new CountDownLatch(1);
        CountDownLatch interrupted = new CountDownLatch(1);
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions().drainTimeoutMillis(100), ctx -> {
            started.countDown();
            try {
                Thread.sleep(60_000);
            } catch (InterruptedException e) {
                interrupted.countDown();
                throw e;
            }
        }, new CopyOnWriteArrayList<>());

        consumer.start();
        stream.deliver("L1");
        assertTrue(started.await(5, TimeUnit.SECONDS), "handler never started");
        long began = System.nanoTime();
        consumer.stop();

        assertTrue(TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - began) < 2000);
        // stop() interrupts the handler but doesn't wait for it to exit, so wait for the interrupt to land.
        assertTrue(interrupted.await(2, TimeUnit.SECONDS), "handler was not interrupted");
        assertEquals(List.of(), stream.settled()); // left unsettled: the server returns it when the stream closes
    }

    @Test
    void reopensABrokenStreamBackingOffUntilADeliveryResetsIt() throws Exception {
        FakeServerStream broken1 = new FakeServerStream();
        FakeServerStream broken2 = new FakeServerStream();
        FakeServerStream delivering = new FakeServerStream();
        FakeServerStream broken3 = new FakeServerStream();
        FakeServerStream last = new FakeServerStream();
        broken1.breakStream();
        broken2.breakStream();
        delivering.deliver("L1");
        FakeClient client = new FakeClient(broken1, broken2, delivering, broken3, last);
        List<Long> delays = new CopyOnWriteArrayList<>();
        QueueConsumer consumer = consumer(client, new QueueConsumerOptions().minBackoffSeconds(1).maxBackoffSeconds(60), ctx -> { }, delays);

        consumer.start();
        waitUntil(() -> delivering.settled().size() == 1);
        delivering.breakStream();
        waitUntil(() -> client.opened.size() == 4);
        broken3.breakStream();
        waitUntil(() -> client.opened.size() == 5);
        consumer.stop();

        // A stream that delivered is reopened at once, but for a short random delay.
        assertEquals(List.of(1000L, 2000L, 1000L), List.of(delays.get(0), delays.get(1), delays.get(3)));
        assertTrue(delays.get(2) <= 500, "reconnect wait " + delays.get(2));
    }

    /** Makes the consumer's wait before reconnecting last until the test releases it. */
    private static final class HeldReconnect {
        final CountDownLatch waiting = new CountDownLatch(1);
        final CountDownLatch release = new CountDownLatch(1);

        HeldReconnect(QueueConsumer consumer) {
            consumer.delay = millis -> {
                waiting.countDown();
                release.await();
            };
        }
    }

    private static Thread stopInBackground(QueueConsumer consumer) {
        Thread stopping = new Thread(consumer::stop);
        stopping.start();
        return stopping;
    }

    private static void joined(Thread stopping) throws InterruptedException {
        stopping.join(2000);
        assertFalse(stopping.isAlive(), "stop() did not return");
    }

    @Test
    void aLostLockCancelsOnlyThatHandlersTokenAndDropsAWaitingMessage() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        CountDownLatch started = new CountDownLatch(1);
        CountDownLatch cancelled = new CountDownLatch(1);
        CountDownLatch finish = new CountDownLatch(1);
        AtomicBoolean interrupted = new AtomicBoolean();
        List<QueueMessageContext> contexts = new CopyOnWriteArrayList<>();
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions().maxConcurrentHandlers(1).maxActiveMessages(3), ctx -> {
            contexts.add(ctx);
            if (!ctx.lockId().equals("L1")) {
                return;
            }
            assertNull(ctx.lockLostReason());
            ctx.cancellation().onCancel(cancelled::countDown);
            started.countDown();
            try {
                finish.await();
            } catch (InterruptedException e) {
                interrupted.set(true);
            }
        }, new CopyOnWriteArrayList<>());

        consumer.start();
        stream.deliver("L1");
        stream.deliver("L2");
        stream.deliver("L3");
        assertTrue(started.await(2, TimeUnit.SECONDS));
        stream.loseLock("L2", "NOT_STARTED"); // seen even though the only handler is busy
        stream.loseLock("L1", "RENEWAL_LIMIT");
        assertTrue(cancelled.await(2, TimeUnit.SECONDS));
        finish.countDown();
        waitUntil(() -> stream.settled().size() == 1);
        consumer.stop();

        assertEquals(List.of("L1", "L3"), contexts.stream().map(QueueMessageContext::lockId).toList());
        assertTrue(contexts.get(0).cancellation().isCancelled());
        assertEquals("RENEWAL_LIMIT", contexts.get(0).lockLostReason());
        assertFalse(contexts.get(1).cancellation().isCancelled());
        assertFalse(interrupted.get(), "losing a lock must not interrupt the handler");
        assertEquals(List.of("L1", "L3"), stream.started());
        assertEquals(List.of("ack:L3"), stream.settled()); // neither L1 nor L2
    }

    @Test
    void aFailureAfterTheLockWasLostSettlesNothing() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions().maxConcurrentHandlers(1).maxActiveMessages(2), ctx -> {
            if (ctx.lockId().equals("L1")) {
                while (!ctx.cancellation().isCancelled()) {
                    Thread.sleep(1);
                }
                throw new IllegalStateException("gave up");
            }
        }, new CopyOnWriteArrayList<>());

        consumer.start();
        stream.deliver("L1");
        stream.deliver("L2");
        stream.loseLock("L1", "LOCK_NOT_FOUND");
        waitUntil(() -> !stream.settled().isEmpty());
        consumer.stop();

        assertEquals(List.of("ack:L2"), stream.settled());
    }

    @Test
    void reclaimsItsLocksUnderARunningHandlerWhenTheStreamBreaks() throws Exception {
        FakeServerStream first = new FakeServerStream();
        FakeServerStream second = new FakeServerStream();
        List<String> handled = new CopyOnWriteArrayList<>();
        CountDownLatch finish = new CountDownLatch(1);
        QueueConsumer consumer = consumer(new FakeClient(first, second), new QueueConsumerOptions().maxConcurrentHandlers(1).maxActiveMessages(2), ctx -> {
            handled.add(ctx.lockId());
            finish.await();
        }, new CopyOnWriteArrayList<>());

        consumer.start();
        first.deliver("L1");
        first.deliver("L2");
        waitUntil(() -> handled.size() == 1);
        first.breakStream();
        waitUntil(() -> second.started().equals(List.of("L1"))); // its handler is running: said again on the new stream
        finish.countDown();
        waitUntil(() -> second.settled().size() == 2);
        consumer.stop();

        assertEquals(List.of("L1*", "L2"), second.reclaimed());
        assertEquals(List.of(), first.settled());
        assertEquals(List.of("ack:L1", "ack:L2"), second.settled());
        assertEquals(List.of("L1", "L2"), handled); // neither ran twice
    }

    @Test
    void anAckMadeWhileDisconnectedGoesOnTheNextStreamEvenWhenStopping() throws Exception {
        FakeServerStream first = new FakeServerStream();
        FakeServerStream second = new FakeServerStream();
        CountDownLatch finish = new CountDownLatch(1);
        QueueConsumer consumer = consumer(new FakeClient(first, second), new QueueConsumerOptions(), ctx -> finish.await(), new CopyOnWriteArrayList<>());
        HeldReconnect reconnect = new HeldReconnect(consumer);

        consumer.start();
        first.deliver("L1");
        waitUntil(() -> first.started().size() == 1);
        first.breakStream();
        assertTrue(reconnect.waiting.await(2, TimeUnit.SECONDS));
        Thread stopping = stopInBackground(consumer);
        finish.countDown();
        TimeUnit.MILLISECONDS.sleep(50);
        reconnect.release.countDown();
        joined(stopping);

        assertEquals(List.of("L1*"), second.reclaimed());
        assertEquals(List.of(List.of("L1")), second.stopping()); // the server mustn't return it before its ack arrives
        assertEquals(List.of("ack:L1"), second.settled());
    }

    @Test
    void resendsOnlyTheAcksTheServerMayHaveMissed() throws Exception {
        FakeServerStream first = new FakeServerStream();
        FakeServerStream second = new FakeServerStream();
        FakeClient client = new FakeClient(first, second);
        QueueConsumer consumer = consumer(client, new QueueConsumerOptions().maxConcurrentHandlers(1).maxActiveMessages(2), ctx -> { },
                new CopyOnWriteArrayList<>());

        consumer.start();
        first.deliver("L1");
        first.deliver("L2");
        first.deliver("L3");
        waitUntil(() -> first.settled().size() == 3);
        first.breakStream();
        waitUntil(() -> client.opened.size() == 2 && second.settled().size() == 2);
        consumer.stop();

        // L3 was delivered to a window of 2, so L1 had been settled by then.
        assertEquals(List.of("L2*", "L3*"), second.reclaimed());
        assertEquals(List.of("ack:L2", "ack:L3"), second.settled());
        assertTrue(client.opened.get(1).heldLocks().stream().allMatch(h -> h.delivery().text() == null)); // payloads aren't kept for it
    }

    @Test
    void givesUpOnItsLocksWhenItCantReconnectWithinTheLockTtl() throws Exception {
        FakeServerStream first = new FakeServerStream();
        FakeServerStream second = new FakeServerStream();
        FakeClient client = new FakeClient(first, second);
        List<String> reasons = new CopyOnWriteArrayList<>();
        QueueConsumer consumer = consumer(client, new QueueConsumerOptions().lockTtl(Duration.ofMillis(100)), ctx -> {
            while (!ctx.cancellation().isCancelled()) {
                Thread.sleep(1);
            }
            reasons.add(ctx.lockLostReason());
        }, new CopyOnWriteArrayList<>());
        HeldReconnect reconnect = new HeldReconnect(consumer);

        consumer.start();
        first.deliver("L1");
        waitUntil(() -> first.started().size() == 1);
        first.breakStream();
        waitUntil(() -> reasons.size() == 1);
        reconnect.release.countDown();
        waitUntil(() -> client.opened.size() == 2);
        consumer.stop();

        assertEquals(List.of("STREAM_LOST"), reasons);
        assertEquals(List.of(), second.reclaimed());
    }

    @Test
    void keepsItsLocksWhenALaterBreakIsStillWithinTheLockTtl() throws Exception {
        FakeServerStream first = new FakeServerStream();
        FakeServerStream second = new FakeServerStream();
        FakeServerStream third = new FakeServerStream();
        FakeClient client = new FakeClient(first, second, third);
        CountDownLatch finish = new CountDownLatch(1);
        List<QueueMessageContext> contexts = new CopyOnWriteArrayList<>();
        QueueConsumer consumer = consumer(client, new QueueConsumerOptions().lockTtl(Duration.ofMillis(400)), ctx -> {
            contexts.add(ctx);
            finish.await();
        }, new CopyOnWriteArrayList<>());

        consumer.start();
        first.deliver("L1");
        waitUntil(() -> first.started().size() == 1);
        first.breakStream();
        waitUntil(() -> second.started().size() == 1);
        TimeUnit.MILLISECONDS.sleep(250);
        HeldReconnect reconnect = new HeldReconnect(consumer);
        second.breakStream();
        assertTrue(reconnect.waiting.await(2, TimeUnit.SECONDS));
        TimeUnit.MILLISECONDS.sleep(250); // past the first break's deadline, not the second's

        assertNull(contexts.get(0).lockLostReason());
        reconnect.release.countDown();
        finish.countDown();
        waitUntil(() -> client.opened.size() == 3 && third.settled().size() == 1);
        consumer.stop();
    }

    @Test
    void movesToAnotherServerWithItsLocksWhenItsOwnEndsTheStream() throws Exception {
        FakeServerStream first = new FakeServerStream();
        FakeServerStream second = new FakeServerStream();
        CountDownLatch finish = new CountDownLatch(1);
        List<Long> delays = new CopyOnWriteArrayList<>();
        QueueConsumer consumer = consumer(new FakeClient(first, second), new QueueConsumerOptions(), ctx -> finish.await(), delays);

        consumer.start();
        first.deliver("L1");
        waitUntil(() -> first.started().size() == 1);
        first.end();
        waitUntil(() -> second.started().size() == 1);
        finish.countDown();
        waitUntil(() -> second.settled().size() == 1);
        consumer.stop();

        assertEquals(List.of("L1*"), second.reclaimed());
        assertEquals(List.of("ack:L1"), second.settled());
        assertTrue(delays.get(0) <= 500);
    }

    @Test
    void stopTellsTheServerWhatIsStillRunning() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        CountDownLatch finish = new CountDownLatch(1);
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions().maxConcurrentHandlers(1).maxActiveMessages(2),
                ctx -> finish.await(), new CopyOnWriteArrayList<>());

        consumer.start();
        stream.deliver("L1");
        stream.deliver("L2");
        waitUntil(() -> stream.started().size() == 1);
        Thread stopping = stopInBackground(consumer);
        waitUntil(() -> stream.stopping().size() == 1);

        assertEquals(List.of(List.of("L1")), stream.stopping());
        assertFalse(stream.requests.completed);
        finish.countDown();
        joined(stopping);
        assertEquals(List.of("ack:L1"), stream.settled());
    }

    @Test
    void stopWithNothingRunningWindsTheStreamDownBeforeClosingIt() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        FakeClient client = new FakeClient(stream);
        QueueConsumer consumer = consumer(client, new QueueConsumerOptions(), ctx -> { }, new CopyOnWriteArrayList<>());

        consumer.start();
        waitUntil(() -> client.opened.size() == 1);
        consumer.stop();

        assertEquals(List.of(List.of()), stream.stopping()); // else messages on their way would count as delivered
        assertTrue(stream.requests.completed);
    }

    @Test
    void stopGivesUpReconnectingAtTheDrainTimeout() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        CountDownLatch finish = new CountDownLatch(1);
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions().drainTimeoutMillis(100), ctx -> finish.await(),
                new CopyOnWriteArrayList<>());
        HeldReconnect reconnect = new HeldReconnect(consumer);

        consumer.start();
        stream.deliver("L1");
        waitUntil(() -> stream.started().size() == 1);
        stream.breakStream();
        assertTrue(reconnect.waiting.await(2, TimeUnit.SECONDS));
        finish.countDown();
        long began = System.nanoTime();
        joined(stopInBackground(consumer)); // its ack has no stream to go on

        assertTrue(TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - began) >= 90);
    }

    @Test
    void theDrainTimeoutCancelsTheTokenBeforeInterruptingAndTheLockIsNotLost() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        CountDownLatch started = new CountDownLatch(1);
        List<Boolean> cancelledWhenInterrupted = new CopyOnWriteArrayList<>();
        List<QueueMessageContext> contexts = new CopyOnWriteArrayList<>();
        QueueConsumer consumer = consumer(new FakeClient(stream), new QueueConsumerOptions().drainTimeoutMillis(50), ctx -> {
            contexts.add(ctx);
            started.countDown();
            try {
                Thread.sleep(60_000);
            } catch (InterruptedException e) {
                cancelledWhenInterrupted.add(ctx.cancellation().isCancelled());
            }
        }, new CopyOnWriteArrayList<>());

        consumer.start();
        stream.deliver("L1");
        assertTrue(started.await(2, TimeUnit.SECONDS));
        consumer.stop();
        waitUntil(() -> cancelledWhenInterrupted.size() == 1);

        assertEquals(List.of(true), cancelledWhenInterrupted);
        assertNull(contexts.get(0).lockLostReason());
    }

    @Test
    void anErrorOrALeftoverInterruptInAHandlerStillNacks() throws Exception {
        FakeServerStream stream = new FakeServerStream();
        QueueConsumer consumer = new QueueConsumer(new FakeClient(stream), "q", new QueueConsumerOptions().strictOrder(true).maxRetriableErrorsPerSec(100), ctx -> {
            Thread.currentThread().interrupt();
            throw new AssertionError("boom");
        });

        consumer.start();
        stream.deliver("L1");
        stream.deliver("L2");
        waitUntil(() -> stream.settled().size() == 2);
        consumer.stop();

        assertEquals(List.of("nack:L1", "nack:L2"), stream.settled());
    }
}
