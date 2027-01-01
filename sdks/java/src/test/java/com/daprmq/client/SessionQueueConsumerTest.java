package com.daprmq.client;

import com.daprmq.client.errors.NoSessionsAvailableException;
import com.daprmq.client.types.SessionDelivery;
import com.daprmq.grpc.ConsumeSessionDraining;
import com.daprmq.grpc.ConsumeSessionRequest;
import com.daprmq.grpc.ConsumeSessionResponse;
import com.daprmq.grpc.SessionAssigned;
import com.daprmq.grpc.SessionDelivered;
import com.daprmq.grpc.SessionError;
import com.daprmq.grpc.SessionLost;
import io.grpc.Status;
import io.grpc.stub.StreamObserver;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;

import java.util.List;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicReference;
import java.util.function.BooleanSupplier;
import java.util.function.Predicate;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertTrue;

class SessionQueueConsumerTest {

    private void awaitFrames(FakeRequestObserver<ConsumeSessionRequest> requestObserver, int count) throws InterruptedException {
        long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(2);
        while (requestObserver.sent.size() < count && System.nanoTime() < deadline) {
            Thread.sleep(10);
        }
        assertEquals(count, requestObserver.sent.size());
    }

    private SessionStream streamDeliveringOneItem(FakeRequestObserver<ConsumeSessionRequest> requestObserver, String lockId) {
        return streamDeliveringOneItem(requestObserver, SessionDelivered.newBuilder().setLockId(lockId).setPayload("{}").setPriority(0).setLockExpiresAt(1).build());
    }

    private SessionStream streamDeliveringOneItem(FakeRequestObserver<ConsumeSessionRequest> requestObserver, SessionDelivered delivered) {
        AtomicReference<StreamObserver<ConsumeSessionResponse>> captured = new AtomicReference<>();
        SessionStream.StreamFactory factory = observer -> {
            captured.set(observer);
            return requestObserver;
        };
        requestObserver.onHalfClose = () -> captured.get().onCompleted();
        requestObserver.onSettle = () -> captured.get().onCompleted(); // drained
        SessionStream stream = new SessionStream(factory, "q", ConsumeSessionOptions.defaults());

        captured.get().onNext(ConsumeSessionResponse.newBuilder().setDelivered(delivered).build());

        return stream;
    }

    @Test
    void processesADeliveryAndAcksItThenDrainsCleanly() throws InterruptedException {
        FakeRequestObserver<ConsumeSessionRequest> requestObserver = new FakeRequestObserver<>();
        SessionStream stream = streamDeliveringOneItem(requestObserver, "L1");

        CountDownLatch handled = new CountDownLatch(1);
        List<String> handledLockIds = new CopyOnWriteArrayList<>();
        SessionCapableClient fakeClient = (queueId, options) -> stream;

        SessionQueueConsumerOptions options = new SessionQueueConsumerOptions().maxConcurrentSessions(1).drainTimeoutMillis(2000);
        SessionQueueConsumer consumer = new SessionQueueConsumer(fakeClient, "q", options, ctx -> {
            handledLockIds.add(ctx.lockId());
            handled.countDown();
        });

        consumer.start();
        try {
            assertTrue(handled.await(2, TimeUnit.SECONDS));
        } finally {
            consumer.stop();
        }

        assertEquals(List.of("L1"), handledLockIds);
        // sent[0] is the Start frame; sent[1] is the Ack the consumer issues after the handler returns.
        assertEquals("L1", requestObserver.sent.get(1).getAck().getLockId());
    }

    @Test
    void passesTheMessagesExpiryToTheHandler() throws InterruptedException {
        FakeRequestObserver<ConsumeSessionRequest> requestObserver = new FakeRequestObserver<>();
        SessionStream stream = streamDeliveringOneItem(requestObserver, SessionDelivered.newBuilder()
                .setLockId("L1").setPayload("{}").setPriority(0).setLockExpiresAt(1)
                .setExpiryAt(1800003600.0).setExpiryTtlSeconds(3600).setOriginalExpiryTtlSeconds(600).build());
        List<SessionMessageContext> contexts = new CopyOnWriteArrayList<>();
        CountDownLatch handled = new CountDownLatch(1);

        SessionQueueConsumerOptions options = new SessionQueueConsumerOptions().maxConcurrentSessions(1).drainTimeoutMillis(2000);
        SessionQueueConsumer consumer = new SessionQueueConsumer((queueId, o) -> stream, "q", options, ctx -> {
            contexts.add(ctx);
            handled.countDown();
        });

        consumer.start();
        try {
            assertTrue(handled.await(2, TimeUnit.SECONDS));
        } finally {
            consumer.stop();
        }

        assertEquals(new com.daprmq.client.types.MessageExpiry(1800003600.0, 3600, 600), contexts.get(0).expiry());
    }

    @Test
    void passesTheSessionIdleTimeoutToEachStream() throws InterruptedException {
        FakeRequestObserver<ConsumeSessionRequest> requestObserver = new FakeRequestObserver<>();
        SessionStream stream = streamDeliveringOneItem(requestObserver, "L1");
        List<ConsumeSessionOptions> requested = new CopyOnWriteArrayList<>();
        CountDownLatch handled = new CountDownLatch(1);
        SessionCapableClient fakeClient = (queueId, options) -> {
            requested.add(options);
            return stream;
        };

        SessionQueueConsumerOptions options = new SessionQueueConsumerOptions()
                .maxConcurrentSessions(1).sessionIdleTimeoutSeconds(2).drainTimeoutMillis(2000);
        SessionQueueConsumer consumer = new SessionQueueConsumer(fakeClient, "q", options, ctx -> handled.countDown());

        consumer.start();
        try {
            assertTrue(handled.await(2, TimeUnit.SECONDS));
        } finally {
            consumer.stop();
        }

        assertEquals(2, requested.get(0).sessionIdleTimeoutSeconds());
    }

    @Test
    void deadLettersOnHandlerExceptionByDefault() throws InterruptedException {
        FakeRequestObserver<ConsumeSessionRequest> requestObserver = new FakeRequestObserver<>();
        SessionStream stream = streamDeliveringOneItem(requestObserver, "L2");

        CountDownLatch handled = new CountDownLatch(1);
        SessionCapableClient fakeClient = (queueId, options) -> stream;
        SessionQueueConsumerOptions options = new SessionQueueConsumerOptions().maxConcurrentSessions(1).drainTimeoutMillis(2000);

        SessionQueueConsumer consumer = new SessionQueueConsumer(fakeClient, "q", options, ctx -> {
            handled.countDown();
            throw new RuntimeException("boom");
        });

        consumer.start();
        try {
            assertTrue(handled.await(2, TimeUnit.SECONDS));
            // Wait for the dead-letter frame itself: stop() sets `stopping`, and handleDelivery
            // rethrows instead of dead-lettering once that is set.
            awaitFrames(requestObserver, 2);
        } finally {
            consumer.stop();
        }

        assertEquals("L2", requestObserver.sent.get(1).getDeadLetter().getLockId());
    }

    @Test
    void nacksOnHandlerExceptionWhenConfigured() throws InterruptedException {
        FakeRequestObserver<ConsumeSessionRequest> requestObserver = new FakeRequestObserver<>();
        SessionStream stream = streamDeliveringOneItem(requestObserver, "L3");

        CountDownLatch handled = new CountDownLatch(1);
        SessionCapableClient fakeClient = (queueId, options) -> stream;
        SessionQueueConsumerOptions options = new SessionQueueConsumerOptions()
                .maxConcurrentSessions(1)
                .drainTimeoutMillis(2000)
                .onHandlerException(SessionHandlerFailureAction.NACK_MESSAGE);

        SessionQueueConsumer consumer = new SessionQueueConsumer(fakeClient, "q", options, ctx -> {
            handled.countDown();
            throw new RuntimeException("boom");
        });

        consumer.start();
        try {
            assertTrue(handled.await(2, TimeUnit.SECONDS));
            awaitFrames(requestObserver, 2);
        } finally {
            consumer.stop();
        }

        assertEquals("L3", requestObserver.sent.get(1).getNack().getLockId());
    }

    @Test
    void backsOffWithDoublingDelaysOnRepeatedClaimFailures() throws InterruptedException {
        SessionCapableClient fakeClient = (queueId, options) -> {
            throw new NoSessionsAvailableException("none available");
        };

        List<Long> delays = new CopyOnWriteArrayList<>();
        CountDownLatch threeDelays = new CountDownLatch(3);
        SessionQueueConsumerOptions options = new SessionQueueConsumerOptions()
                .maxConcurrentSessions(1)
                .minBackoffSeconds(1)
                .maxBackoffSeconds(60)
                .drainTimeoutMillis(2000);

        SessionQueueConsumer consumer = new SessionQueueConsumer(fakeClient, "q", options, ctx -> {
        });
        consumer.delay = millis -> {
            delays.add(millis);
            threeDelays.countDown();
        };

        consumer.start();
        try {
            assertTrue(threeDelays.await(2, TimeUnit.SECONDS));
        } finally {
            consumer.stop();
        }

        assertEquals(1000L, delays.get(0));
        assertEquals(2000L, delays.get(1));
        assertEquals(4000L, delays.get(2));
    }

    /** A stream that delivers the given items, then - like the real server - ends only once the client half-closes. */
    private SessionStream streamEndingOnHalfClose(FakeRequestObserver<ConsumeSessionRequest> requestObserver, String... lockIds) {
        AtomicReference<StreamObserver<ConsumeSessionResponse>> captured = new AtomicReference<>();
        SessionStream.StreamFactory factory = observer -> {
            captured.set(observer);
            return requestObserver;
        };
        requestObserver.onHalfClose = () -> captured.get().onCompleted();
        SessionStream stream = new SessionStream(factory, "q", ConsumeSessionOptions.defaults());
        for (String lockId : lockIds) {
            captured.get().onNext(ConsumeSessionResponse.newBuilder()
                    .setDelivered(SessionDelivered.newBuilder().setLockId(lockId).setPayload("{}").setPriority(0).setLockExpiresAt(1).build())
                    .build());
        }
        return stream;
    }

    private static List<String> acked(FakeRequestObserver<ConsumeSessionRequest> requestObserver) {
        return requestObserver.sent.stream().filter(ConsumeSessionRequest::hasAck).map(r -> r.getAck().getLockId()).toList();
    }

    @Test
    void stopDuringAHandlerLetsItFinishAndAckBeforeClosingTheStream() throws InterruptedException {
        FakeRequestObserver<ConsumeSessionRequest> requestObserver = new FakeRequestObserver<>();
        SessionStream stream = streamEndingOnHalfClose(requestObserver, "L1");
        CountDownLatch entered = new CountDownLatch(1);
        AtomicBoolean interrupted = new AtomicBoolean();
        AtomicBoolean closedUnderHandler = new AtomicBoolean();
        SessionQueueConsumer consumer = new SessionQueueConsumer((queueId, options) -> stream, "q",
                new SessionQueueConsumerOptions().maxConcurrentSessions(1), ctx -> {
                    entered.countDown();
                    try {
                        Thread.sleep(200);
                    } catch (InterruptedException e) {
                        interrupted.set(true);
                    }
                    closedUnderHandler.set(requestObserver.completed || requestObserver.cancelled);
                });

        consumer.start();
        assertTrue(entered.await(2, TimeUnit.SECONDS));
        consumer.stop();

        assertFalse(interrupted.get());
        assertFalse(closedUnderHandler.get());
        assertEquals(List.of("L1"), acked(requestObserver), "stop() returned before the in-flight message was acked");
        assertTrue(requestObserver.completed);
        assertFalse(requestObserver.cancelled);
    }

    @Test
    void stopPastTheDrainTimeoutInterruptsTheHandler() throws InterruptedException {
        FakeRequestObserver<ConsumeSessionRequest> requestObserver = new FakeRequestObserver<>();
        SessionStream stream = streamEndingOnHalfClose(requestObserver, "L1");
        CountDownLatch entered = new CountDownLatch(1);
        AtomicBoolean interrupted = new AtomicBoolean();
        SessionQueueConsumer consumer = new SessionQueueConsumer((queueId, options) -> stream, "q",
                new SessionQueueConsumerOptions().maxConcurrentSessions(1).drainTimeoutMillis(100), ctx -> {
                    entered.countDown();
                    try {
                        Thread.sleep(3_600_000);
                    } catch (InterruptedException e) {
                        interrupted.set(true);
                        throw e;
                    }
                });

        consumer.start();
        assertTrue(entered.await(2, TimeUnit.SECONDS));
        long started = System.nanoTime();
        consumer.stop();

        assertTrue(System.nanoTime() - started < TimeUnit.SECONDS.toNanos(2));
        assertTrue(interrupted.get());
        assertTrue(requestObserver.sent.stream().noneMatch(r -> r.hasAck() || r.hasDeadLetter() || r.hasNack())); // it returns with the session
        assertTrue(requestObserver.completed);
    }

    @Test
    void idleStopHalfClosesTheStreamPromptly() throws InterruptedException {
        FakeRequestObserver<ConsumeSessionRequest> requestObserver = new FakeRequestObserver<>();
        CountDownLatch opened = new CountDownLatch(1);
        SessionQueueConsumer consumer = new SessionQueueConsumer((queueId, options) -> {
            opened.countDown();
            return streamEndingOnHalfClose(requestObserver);
        }, "q", new SessionQueueConsumerOptions().maxConcurrentSessions(1), ctx -> {
        });

        consumer.start();
        assertTrue(opened.await(2, TimeUnit.SECONDS));
        Thread.sleep(50); // let the slot block waiting for a delivery
        long started = System.nanoTime();
        consumer.stop();

        assertTrue(System.nanoTime() - started < TimeUnit.SECONDS.toNanos(1));
        assertTrue(requestObserver.completed);
        assertFalse(requestObserver.cancelled);
    }

    @Test
    void stopDuringAHandlerDoesNotStartAPrefetchedMessage() throws InterruptedException {
        FakeRequestObserver<ConsumeSessionRequest> requestObserver = new FakeRequestObserver<>();
        SessionStream stream = streamEndingOnHalfClose(requestObserver, "L1", "L2");
        CountDownLatch entered = new CountDownLatch(1);
        List<String> handled = new CopyOnWriteArrayList<>();
        SessionQueueConsumer consumer = new SessionQueueConsumer((queueId, options) -> stream, "q",
                new SessionQueueConsumerOptions().maxConcurrentSessions(1).prefetchCount(2), ctx -> {
                    handled.add(ctx.lockId());
                    entered.countDown();
                    Thread.sleep(100);
                });

        consumer.start();
        assertTrue(entered.await(2, TimeUnit.SECONDS));
        consumer.stop();

        assertEquals(List.of("L1"), handled);
        assertEquals(List.of("L1"), acked(requestObserver));
    }

    @Test
    void aLostSessionCancelsItsHandlersTokenAndSettlesNothingMore() throws InterruptedException {
        FakeRequestObserver<ConsumeSessionRequest> requestObserver = new FakeRequestObserver<>();
        AtomicReference<StreamObserver<ConsumeSessionResponse>> responses = new AtomicReference<>();
        SessionStream stream = new SessionStream(observer -> {
            responses.set(observer);
            return requestObserver;
        }, "q", ConsumeSessionOptions.defaults());
        for (String lockId : List.of("L1", "L2")) {
            responses.get().onNext(ConsumeSessionResponse.newBuilder()
                    .setDelivered(SessionDelivered.newBuilder().setLockId(lockId).setPayload("{}")).build());
        }
        AtomicBoolean interrupted = new AtomicBoolean();
        List<String> handled = new CopyOnWriteArrayList<>();
        List<String> reasons = new CopyOnWriteArrayList<>();
        CountDownLatch claimedAgain = new CountDownLatch(1);
        AtomicBoolean claimed = new AtomicBoolean();
        SessionQueueConsumer consumer = new SessionQueueConsumer((queueId, options) -> {
            if (claimed.compareAndSet(false, true)) {
                return stream;
            }
            claimedAgain.countDown();
            throw new NoSessionsAvailableException("none");
        }, "q", new SessionQueueConsumerOptions().maxConcurrentSessions(1).prefetchCount(2), ctx -> {
            handled.add(ctx.lockId());
            assertNull(ctx.lockLostReason());
            CountDownLatch cancelled = new CountDownLatch(1);
            ctx.cancellation().onCancel(cancelled::countDown);
            responses.get().onNext(ConsumeSessionResponse.newBuilder().setSessionLost(SessionLost.newBuilder().setMessage("lease lost")).build());
            responses.get().onCompleted();
            try {
                cancelled.await(2, TimeUnit.SECONDS);
            } catch (InterruptedException e) {
                interrupted.set(true);
            }
            reasons.add(ctx.lockLostReason());
            throw new IllegalStateException("gave up"); // onHandlerException doesn't apply
        });
        consumer.delay = millis -> Thread.sleep(1);

        consumer.start();
        assertTrue(claimedAgain.await(3, TimeUnit.SECONDS));
        consumer.stop();

        assertEquals(List.of("SESSION_LOST"), reasons);
        assertEquals(List.of("L1"), handled); // L2 went with the session
        assertFalse(interrupted.get());
        assertEquals(1, requestObserver.sent.size()); // only Start
    }

    // --- Resuming a session on another stream ---

    /** The server's end of each stream opened, in order. The nth is assigned session s1 with token T, and delivers deliveries[n]. */
    private static final class FakeServer implements SessionCapableClient {
        final List<ConsumeSessionOptions> opened = new CopyOnWriteArrayList<>();
        final List<StreamObserver<ConsumeSessionResponse>> responses = new CopyOnWriteArrayList<>();
        final List<FakeRequestObserver<ConsumeSessionRequest>> requests = new CopyOnWriteArrayList<>();
        final List<String> settles = new CopyOnWriteArrayList<>();
        /** Refuses a stream, by throwing, or serves it its own way, by returning true. */
        volatile Predicate<ConsumeSessionOptions> intercept = options -> false;
        private final List<List<String>> deliveries;

        @SafeVarargs
        FakeServer(List<String>... deliveries) {
            this.deliveries = List.of(deliveries);
        }

        @Override
        public SessionStream consumeSession(String queueId, ConsumeSessionOptions options) {
            opened.add(options);
            if (!intercept.test(options) && responses.size() >= deliveries.size()) {
                throw new NoSessionsAvailableException("none");
            }
            int n = responses.size() + 1;
            FakeRequestObserver<ConsumeSessionRequest> request = new FakeRequestObserver<>() {
                @Override
                public void onNext(ConsumeSessionRequest value) {
                    super.onNext(value);
                    if (value.hasAck()) {
                        settles.add("ack " + value.getAck().getLockId() + " on " + n);
                    }
                }
            };
            AtomicReference<StreamObserver<ConsumeSessionResponse>> response = new AtomicReference<>();
            SessionStream stream = new SessionStream(observer -> {
                response.set(observer);
                return request;
            }, queueId, options);
            request.onHalfClose = () -> response.get().onCompleted();
            requests.add(request);
            if (n <= deliveries.size()) {
                response.get().onNext(ConsumeSessionResponse.newBuilder()
                        .setSessionAssigned(SessionAssigned.newBuilder().setSessionId("s1").setResumeToken("T")).build());
                for (String lockId : deliveries.get(n - 1)) {
                    response.get().onNext(ConsumeSessionResponse.newBuilder()
                            .setDelivered(SessionDelivered.newBuilder().setLockId(lockId).setPayload("{}")).build());
                }
            } else {
                response.get().onNext(ConsumeSessionResponse.newBuilder().setSessionLost(SessionLost.newBuilder().setMessage("lease ran out")).build());
                response.get().onCompleted();
            }
            responses.add(response.get());
            return stream;
        }

        void breakStream(int n) {
            responses.get(n - 1).onError(Status.UNAVAILABLE.asRuntimeException());
        }

        void settleFailed(int n, String lockId, String errorCode) {
            responses.get(n - 1).onNext(ConsumeSessionResponse.newBuilder()
                    .setError(SessionError.newBuilder().setErrorCode(errorCode).setMessage(errorCode).setLockId(lockId)).build());
        }
    }

    private static void until(BooleanSupplier condition, String what) throws InterruptedException {
        long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(5);
        while (!condition.getAsBoolean()) {
            assertTrue(System.nanoTime() < deadline, "timed out waiting for " + what);
            Thread.sleep(5);
        }
    }

    private static SessionQueueConsumer resuming(FakeServer server, int leaseSeconds, SessionHandler handler) {
        SessionQueueConsumer consumer = new SessionQueueConsumer(server, "q", new SessionQueueConsumerOptions()
                .maxConcurrentSessions(1).prefetchCount(2).leaseSeconds(leaseSeconds).drainTimeoutMillis(2000), handler);
        consumer.delay = millis -> Thread.sleep(10);
        return consumer;
    }

    private static List<String> heldBy(ConsumeSessionOptions options) {
        return options.held().stream().map(SessionDelivery::lockId).toList();
    }

    @ParameterizedTest
    @ValueSource(booleans = {false, true})
    void streamEndsUnderAHandler_ItCarriesOn_AndSettlesOnTheStreamThatResumedTheSession(boolean serverShuttingDown) throws InterruptedException {
        FakeServer server = new FakeServer(List.of("L1", "L2"), List.of("L3"));
        CountDownLatch finish = new CountDownLatch(1);
        List<SessionMessageContext> contexts = new CopyOnWriteArrayList<>();

        try (SessionQueueConsumer consumer = resuming(server, 30, ctx -> {
            contexts.add(ctx);
            finish.await();
        })) {
            consumer.start();
            until(() -> contexts.size() == 1, "L1 to start");
            if (serverShuttingDown) {
                server.responses.get(0).onNext(ConsumeSessionResponse.newBuilder().setDraining(ConsumeSessionDraining.getDefaultInstance()).build());
            } else {
                server.breakStream(1);
            }
            until(() -> server.responses.size() == 2, "the session to be resumed");
            finish.countDown();
            until(() -> server.settles.size() == 3, "every message to be settled");
        }

        assertEquals(List.of("ack L1 on 2", "ack L2 on 2", "ack L3 on 2"), server.settles);
        assertNull(server.opened.get(0).resumeToken());
        assertEquals("s1", server.opened.get(1).sessionId());
        assertEquals("T", server.opened.get(1).resumeToken());
        assertEquals(List.of("L1", "L2"), heldBy(server.opened.get(1)));
        assertEquals(List.of("L1", "L2", "L3"), contexts.stream().map(SessionMessageContext::lockId).toList()); // in order, once each
        assertTrue(contexts.stream().noneMatch(ctx -> ctx.cancellation().isCancelled()));
    }

    @Test
    void anAckMadeWhileDisconnectedIsSentOnTheNextStream_AndNothingElseStartsUntilThen() throws InterruptedException {
        FakeServer server = new FakeServer(List.of("L1", "L2"), List.of());
        CountDownLatch finish = new CountDownLatch(1);
        CountDownLatch reconnect = new CountDownLatch(1);
        List<String> handled = new CopyOnWriteArrayList<>();

        try (SessionQueueConsumer consumer = resuming(server, 30, ctx -> {
            handled.add(ctx.lockId());
            finish.await();
        })) {
            consumer.delay = millis -> reconnect.await();
            consumer.start();
            until(() -> handled.size() == 1, "L1 to start");
            server.breakStream(1);
            Thread.sleep(50);
            finish.countDown();
            Thread.sleep(50);
            assertEquals(List.of("L1"), handled);
            assertEquals(List.of(), server.settles);

            reconnect.countDown();
            until(() -> server.settles.size() == 2, "both to be settled");
        }

        assertEquals(List.of("ack L1 on 2", "ack L2 on 2"), server.settles);
    }

    @Test
    void anAckSentJustBeforeTheBreakIsSentAgain_AsItMayNotHaveArrived() throws InterruptedException {
        FakeServer server = new FakeServer(List.of("L1"), List.of());

        try (SessionQueueConsumer consumer = resuming(server, 30, ctx -> { })) {
            consumer.start();
            until(() -> server.settles.size() == 1, "the first ack");
            server.breakStream(1);
            until(() -> server.settles.size() == 2, "the second ack");
            // The server says it was settled already; that's no reason to let go of the session.
            server.settleFailed(2, "L1", "LOCK_NOT_FOUND");
            Thread.sleep(50);
            assertEquals(2, server.opened.size());
            assertFalse(server.requests.get(1).completed);
        }

        assertEquals(List.of("ack L1 on 1", "ack L1 on 2"), server.settles);
    }

    @Test
    void notReconnectedWithinTheLease_CancelsTheHandler_AndClaimsAnew() throws InterruptedException {
        FakeServer server = new FakeServer(List.of("L1"));
        server.intercept = options -> {
            if (options.resumeToken() != null) {
                throw Status.UNAVAILABLE.asRuntimeException();
            }
            return false;
        };
        List<String> reasons = new CopyOnWriteArrayList<>();

        try (SessionQueueConsumer consumer = resuming(server, 1, ctx -> {
            CountDownLatch cancelled = new CountDownLatch(1);
            ctx.cancellation().onCancel(cancelled::countDown);
            cancelled.await();
            reasons.add(ctx.lockLostReason());
        })) {
            consumer.start();
            until(() -> server.responses.size() == 1, "the claim");
            server.breakStream(1);
            until(() -> reasons.size() == 1, "the handler to be cancelled");
            until(() -> server.opened.get(server.opened.size() - 1).resumeToken() == null, "a new claim");
        }

        assertEquals(List.of("STREAM_LOST"), reasons);
        assertTrue(server.opened.stream().filter(o -> o.resumeToken() != null).count() > 1); // it kept trying until then
        assertNull(server.opened.get(server.opened.size() - 1).sessionId()); // any session
        assertEquals(List.of(), server.settles);
    }

    @Test
    void sessionLostWhileResuming_TellsTheHandler_AndClaimsAnew() throws InterruptedException {
        FakeServer server = new FakeServer(List.of("L1"));
        server.intercept = options -> options.resumeToken() != null; // the session is lost
        List<String> reasons = new CopyOnWriteArrayList<>();

        try (SessionQueueConsumer consumer = resuming(server, 30, ctx -> {
            CountDownLatch cancelled = new CountDownLatch(1);
            ctx.cancellation().onCancel(cancelled::countDown);
            cancelled.await();
            reasons.add(ctx.lockLostReason());
        })) {
            consumer.start();
            until(() -> server.responses.size() == 1, "the claim");
            server.breakStream(1);
            until(() -> server.opened.size() > 2, "a new claim");
        }

        assertEquals(List.of("SESSION_LOST"), reasons);
        assertNull(server.opened.get(2).sessionId());
        assertNull(server.opened.get(2).resumeToken());
        assertEquals(List.of(), server.settles);
    }

    @Test
    void stopWhileDisconnectedStillAcksThroughTheNextStream() throws Exception {
        FakeServer server = new FakeServer(List.of("L1", "L2"), List.of());
        CountDownLatch finish = new CountDownLatch(1);
        CountDownLatch reconnect = new CountDownLatch(1);
        List<String> handled = new CopyOnWriteArrayList<>();
        SessionQueueConsumer consumer = resuming(server, 30, ctx -> {
            handled.add(ctx.lockId());
            finish.await();
        });
        consumer.delay = millis -> reconnect.await();

        consumer.start();
        until(() -> handled.size() == 1, "L1 to start");
        server.breakStream(1);
        CompletableFuture<Void> stopping = CompletableFuture.runAsync(consumer::stop);
        Thread.sleep(50);
        reconnect.countDown();
        until(() -> server.requests.size() == 2 && server.requests.get(1).sent.size() == 2, "the session to be resumed");
        assertEquals(List.of("L1"), List.copyOf(server.requests.get(1).sent.get(1).getStopping().getRunningLockIdsList())); // L2 is the server's to return
        finish.countDown();
        stopping.get(2, TimeUnit.SECONDS);

        assertEquals(List.of("ack L1 on 2"), server.settles);
        assertEquals(List.of("L1"), handled);
        assertTrue(server.requests.get(1).completed);
    }

    @Test
    void aRejectedSettlementLetsTheSessionGo_SoTheItemIsDeliveredAgainInOrder() throws InterruptedException {
        FakeServer server = new FakeServer(List.of("L1"));

        try (SessionQueueConsumer consumer = resuming(server, 30, ctx -> { })) {
            consumer.start();
            until(() -> server.settles.size() == 1, "the ack");
            server.settleFailed(1, "L1", "DLQ_ENQUEUE_FAILED");
            until(() -> server.opened.size() > 1, "a new claim");
        }

        assertTrue(server.requests.get(0).completed);
        assertNull(server.opened.get(1).resumeToken());
    }

    @Test
    void stopDoesNotWaitOutTheClaimBackoff() throws InterruptedException {
        FakeServer server = new FakeServer();
        CountDownLatch backingOff = new CountDownLatch(1);
        SessionQueueConsumer consumer = resuming(server, 30, ctx -> { });
        consumer.delay = millis -> {
            backingOff.countDown();
            Thread.sleep(60_000);
        };

        consumer.start();
        assertTrue(backingOff.await(2, TimeUnit.SECONDS));
        long started = System.nanoTime();
        consumer.stop();

        assertTrue(System.nanoTime() - started < TimeUnit.SECONDS.toNanos(1));
    }
}
