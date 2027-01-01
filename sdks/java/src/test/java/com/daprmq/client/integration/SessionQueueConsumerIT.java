package com.daprmq.client.integration;

import com.daprmq.client.DaprMQClient;
import com.daprmq.client.SessionQueueConsumer;
import com.daprmq.client.SessionQueueConsumerOptions;
import com.daprmq.client.errors.SessionLockedException;
import com.daprmq.client.types.EnqueueItem;
import org.junit.jupiter.api.AfterAll;
import org.junit.jupiter.api.BeforeAll;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;
import org.testcontainers.DockerClientFactory;

import java.util.ArrayList;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.Set;
import java.util.UUID;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.ConcurrentHashMap;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicLong;
import java.util.function.BooleanSupplier;
import java.util.stream.IntStream;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNotNull;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;
import static org.junit.jupiter.api.Assumptions.assumeTrue;

class SessionQueueConsumerIT {
    private static final int ITEMS_PER_SESSION = 5;
    private static final long SLOW_HANDLER_MILLIS = 300;

    private static DaprMQServer server;

    @BeforeAll
    static void startStack() {
        assumeTrue(DockerClientFactory.instance().isDockerAvailable(), "Docker daemon not available");
        server = DaprMQServer.start();
    }

    @AfterAll
    static void stopStack() {
        if (server != null) {
            server.close();
        }
    }

    @Test
    void K02_MultiSession_PreservesPerSessionOrder_AndIsolatesThroughput() throws Exception {
        try {
            k02();
        } catch (Throwable t) {
            server.dumpLogs(); // the client exception rarely says why; daprd's log does
            throw t;
        }
    }

    @Test
    void K09_Stop_DrainsInFlightHandlers_AndReleasesSessions() throws Exception {
        String queueId = "java-it-" + UUID.randomUUID().toString().replace("-", "");
        String sessionId = "drain-on-stop";

        try (DaprMQClient client = DaprMQClient.create(server.httpUrl(), server.grpcAddress())) {
            client.enqueue(queueId, List.of(EnqueueItem.json(Map.of("seq", 1), 1, null, sessionId)));
            CountDownLatch entered = new CountDownLatch(1);
            AtomicBoolean completed = new AtomicBoolean();
            AtomicBoolean interrupted = new AtomicBoolean();

            SessionQueueConsumer consumer = new SessionQueueConsumer(client, queueId,
                    new SessionQueueConsumerOptions().maxConcurrentSessions(1), ctx -> {
                        entered.countDown();
                        try {
                            Thread.sleep(2_000); // stop() lands while this runs; it must not be interrupted
                        } catch (InterruptedException e) {
                            interrupted.set(true);
                            throw e;
                        }
                        completed.set(true);
                    });
            consumer.start();
            assertTrue(entered.await(30, TimeUnit.SECONDS));

            long started = System.nanoTime();
            consumer.stop();

            assertTrue(completed.get(), "stop() returned before the in-flight handler finished");
            assertFalse(interrupted.get());
            assertTrue(System.nanoTime() - started < TimeUnit.SECONDS.toNanos(30), "stop() ran past the drain timeout");
            // The session is released by the time stop() returns, and the handler's ack was applied first.
            var lease = client.acceptSession(queueId, sessionId, 60);
            assertNotNull(lease);
            assertNull(client.dequeueLocked(queueId + "-session-" + sessionId, 1, 30, lease.leaseId()));
        }
    }

    private static void enqueueSession(DaprMQClient client, String queueId, String sessionId, int from, int to) {
        client.enqueue(queueId, IntStream.rangeClosed(from, to)
                .mapToObj(seq -> EnqueueItem.json(Map.of("seq", seq), 1, null, sessionId)).toList());
    }

    private static SessionQueueConsumerOptions oneSession() {
        return new SessionQueueConsumerOptions().maxConcurrentSessions(1).prefetchCount(5).sessionIdleTimeoutSeconds(30);
    }

    /** Claims the session, which must be free, and returns the seq of its first item; null if it has none. */
    private static Integer nextOnSession(DaprMQClient client, String queueId, String sessionId) {
        var lease = client.acceptSession(queueId, sessionId, 60);
        assertNotNull(lease);
        var left = client.dequeueLocked(queueId + "-session-" + sessionId, 1, 30, lease.leaseId());
        return left == null ? null : left.items().get(0).json().path("seq").asInt();
    }

    private static void waitFor(BooleanSupplier condition, String because) throws InterruptedException {
        long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(40);
        while (!condition.getAsBoolean()) {
            assertTrue(System.nanoTime() < deadline, "timed out waiting for " + because);
            TimeUnit.MILLISECONDS.sleep(50);
        }
    }

    private static List<Integer> seqs(int to) {
        return IntStream.rangeClosed(1, to).boxed().toList();
    }

    @Test
    void K12_BrokenConnections_ResumeTheSession_AndEveryMessageIsHandledOnceInOrder() throws Exception {
        String queueId = "java-it-" + UUID.randomUUID().toString().replace("-", "");
        List<Integer> handled = new CopyOnWriteArrayList<>();

        try (TcpProxy proxy = new TcpProxy(server.grpcAddress());
             DaprMQClient client = DaprMQClient.create(server.httpUrl(), proxy.address())) {
            enqueueSession(client, queueId, "broken", 1, 40);
            try (SessionQueueConsumer consumer = new SessionQueueConsumer(client, queueId, oneSession(), ctx -> {
                Thread.sleep(50);
                handled.add(ctx.json().path("seq").asInt());
            })) {
                consumer.start();
                for (int soFar : List.of(5, 20)) {
                    waitFor(() -> handled.size() >= soFar, "some messages to be handled before the break");
                    proxy.breakConnections();
                }
                waitFor(() -> handled.size() >= 40, "every message to be handled after reconnecting");
            }

            assertEquals(seqs(40), handled);
            assertNull(nextOnSession(client, queueId, "broken"));
        }
    }

    @ParameterizedTest
    @ValueSource(booleans = {false, true}) // silent: nothing is told, so only the client's keepalive pings notice
    void K13_ConnectionLostUnderAHandler_ItCarriesOn_AndTheSessionStaysItsOwn(boolean silent) throws Exception {
        String queueId = "java-it-" + UUID.randomUUID().toString().replace("-", "");
        CountDownLatch started = new CountDownLatch(1);
        CountDownLatch finish = new CountDownLatch(1);
        List<Integer> handled = new CopyOnWriteArrayList<>();

        try (TcpProxy proxy = new TcpProxy(server.grpcAddress());
             DaprMQClient client = DaprMQClient.create(server.httpUrl(), proxy.address())) {
            enqueueSession(client, queueId, "held", 1, 2);
            try (SessionQueueConsumer consumer = new SessionQueueConsumer(client, queueId, oneSession(), ctx -> {
                started.countDown();
                finish.await();
                handled.add(ctx.json().path("seq").asInt());
            })) {
                consumer.start();
                assertTrue(started.await(30, TimeUnit.SECONDS));
                if (silent) {
                    proxy.goSilent();
                } else {
                    proxy.breakConnections();
                }
                waitFor(() -> proxy.accepted.get() == 2, "the consumer to reconnect under the running handler");

                assertThrows(SessionLockedException.class, () -> client.acceptSession(queueId, "held", 30));
                finish.countDown();
                waitFor(() -> handled.size() == 2, "the next message over the new stream");
            }

            assertEquals(List.of(1, 2), handled);
            assertNull(nextOnSession(client, queueId, "held"));
        }
    }

    @ParameterizedTest
    @ValueSource(booleans = {false, true})
    void K14_GatewayRollout_TheSessionMovesToTheOtherGatewayUnderItsRunningHandler(boolean consumerStopsToo) throws Exception {
        String queueId = "java-it-" + UUID.randomUUID().toString().replace("-", "");
        CountDownLatch started = new CountDownLatch(1);
        CountDownLatch finish = new CountDownLatch(1);
        List<Integer> handled = new CopyOnWriteArrayList<>();
        List<String> reasons = new CopyOnWriteArrayList<>();
        int expected = consumerStopsToo ? 1 : 20;

        try (GatewayToRoll rollout = new GatewayToRoll(server)) {
            enqueueSession(rollout.client, queueId, "s1", 1, 20);
            SessionQueueConsumer consumer = new SessionQueueConsumer(rollout.client, queueId, oneSession(), ctx -> {
                started.countDown();
                finish.await();
                reasons.add(String.valueOf(ctx.lockLostReason()));
                handled.add(ctx.json().path("seq").asInt());
            });
            consumer.start();
            assertTrue(started.await(30, TimeUnit.SECONDS));
            CompletableFuture<Void> stopping = consumerStopsToo ? CompletableFuture.runAsync(consumer::stop) : null;
            rollout.roll(); // the running handler doesn't hold the old gateway open
            assertFalse(stopping != null && stopping.isDone());
            finish.countDown();
            waitFor(() -> handled.size() == expected, "the session to be handled through the other gateway");
            if (stopping != null) {
                stopping.get(10, TimeUnit.SECONDS);
            } else {
                consumer.stop();
            }

            assertEquals(Set.of("null"), Set.copyOf(reasons));
            assertEquals(seqs(expected), handled);
            assertEquals(consumerStopsToo ? 2 : null, nextOnSession(rollout.client, queueId, "s1")); // the rest, still in order
        }
    }

    private void k02() throws Exception {
        String queueId = "java-it-" + UUID.randomUUID().toString().replace("-", "");

        try (DaprMQClient client = DaprMQClient.create(server.httpUrl(), server.grpcAddress())) {
            for (int seq = 1; seq <= ITEMS_PER_SESSION; seq++) {
                for (String sessionId : List.of("fast", "slow")) {
                    Map<String, Object> item = new LinkedHashMap<>();
                    item.put("sessionId", sessionId);
                    item.put("seq", seq);
                    client.enqueue(queueId, List.of(EnqueueItem.json(item, 1, null, sessionId)));
                }
            }

            Map<String, List<Integer>> observed = new ConcurrentHashMap<>(Map.of(
                    "fast", java.util.Collections.synchronizedList(new ArrayList<>()),
                    "slow", java.util.Collections.synchronizedList(new ArrayList<>())));
            CountDownLatch allDone = new CountDownLatch(2);
            long started = System.nanoTime();
            AtomicLong fastCompletedMillis = new AtomicLong(-1);

            SessionQueueConsumerOptions options = new SessionQueueConsumerOptions()
                    .maxConcurrentSessions(2)
                    .leaseSeconds(30)
                    .prefetchCount(10)
                    .minBackoffSeconds(1)
                    .maxBackoffSeconds(2);

            SessionQueueConsumer consumer = new SessionQueueConsumer(client, queueId, options, ctx -> {
                if ("slow".equals(ctx.sessionId())) {
                    Thread.sleep(SLOW_HANDLER_MILLIS);
                }
                List<Integer> seen = observed.get(ctx.sessionId());
                seen.add(ctx.json().path("seq").asInt());
                if (seen.size() == ITEMS_PER_SESSION) {
                    if ("fast".equals(ctx.sessionId())) {
                        fastCompletedMillis.set((System.nanoTime() - started) / 1_000_000);
                    }
                    allDone.countDown();
                }
            });

            consumer.start();
            try {
                assertTrue(allDone.await(30, TimeUnit.SECONDS), "timed out waiting for both sessions to drain");
            } finally {
                consumer.stop();
            }

            List<Integer> expected = java.util.stream.IntStream.rangeClosed(1, ITEMS_PER_SESSION).boxed().toList();
            assertEquals(expected, List.copyOf(observed.get("fast")));
            assertEquals(expected, List.copyOf(observed.get("slow")));

            // "slow" needs >= ITEMS_PER_SESSION * 300ms (sequential within its own stream); "fast" must
            // finish well inside that, proving the sessions run on independent streams/slots.
            long slowFloorMillis = ITEMS_PER_SESSION * SLOW_HANDLER_MILLIS;
            assertTrue(fastCompletedMillis.get() >= 0, "fast session never completed");
            assertTrue(fastCompletedMillis.get() < slowFloorMillis,
                    "fast session took " + fastCompletedMillis.get() + "ms, expected well under slow's " + slowFloorMillis + "ms floor");
        }
    }
}
