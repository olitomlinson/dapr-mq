package com.daprmq.client.integration;

import com.daprmq.client.ConsumeOptions;
import com.daprmq.client.DaprMQClient;
import com.daprmq.client.QueueConsumer;
import com.daprmq.client.QueueConsumerOptions;
import com.daprmq.client.QueueHandlerFailureAction;
import com.daprmq.client.QueueStream;
import com.daprmq.client.types.DequeueLockedResult;
import com.daprmq.client.types.EnqueueItem;
import com.daprmq.client.types.QueueDelivery;
import com.fasterxml.jackson.databind.JsonNode;
import org.junit.jupiter.api.AfterAll;
import org.junit.jupiter.api.BeforeAll;
import org.junit.jupiter.api.Test;
import org.junit.jupiter.params.ParameterizedTest;
import org.junit.jupiter.params.provider.ValueSource;
import org.testcontainers.DockerClientFactory;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.InetAddress;
import java.net.ServerSocket;
import java.net.Socket;
import java.time.Duration;
import java.util.ArrayList;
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
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.BooleanSupplier;
import java.util.stream.IntStream;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNotNull;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertTrue;
import static org.junit.jupiter.api.Assumptions.assumeTrue;

/** QS-01..QS-04 (the Consume stream) and QC-01..QC-10 (QueueConsumer) from sdks/testing/INTEGRATION_TESTS.md. */
class QueueStreamIT {
    private static DaprMQServer server;
    private static DaprMQClient client;

    @BeforeAll
    static void startStack() {
        assumeTrue(DockerClientFactory.instance().isDockerAvailable(), "Docker daemon not available");
        server = DaprMQServer.start();
        client = DaprMQClient.create(server.httpUrl(), server.grpcAddress());
    }

    @AfterAll
    static void stopStack() {
        if (client != null) {
            client.close();
        }
        if (server != null) {
            server.close();
        }
    }

    private static String newQueueId() {
        return "java-it-" + UUID.randomUUID().toString().replace("-", "");
    }

    private static void enqueueSeqs(DaprMQClient c, String queueId, int from, int to) {
        List<EnqueueItem> items = new ArrayList<>();
        for (int seq = from; seq <= to; seq++) {
            items.add(EnqueueItem.json(Map.of("seq", seq)));
        }
        c.enqueue(queueId, items);
    }

    private static int seq(JsonNode item) {
        return item.get("seq").asInt();
    }

    private static void waitFor(BooleanSupplier condition, String because) throws InterruptedException {
        long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(30);
        while (!condition.getAsBoolean()) {
            if (System.nanoTime() > deadline) {
                throw new AssertionError("timed out waiting for " + because);
            }
            TimeUnit.MILLISECONDS.sleep(50);
        }
    }

    /** Leaves the stream: half-close, then wait for the server to apply what was sent and end it. */
    private static void drain(QueueStream stream, java.util.Iterator<QueueDelivery> it) {
        stream.close();
        while (it.hasNext()) {
            it.next();
        }
    }

    @Test
    void QS01_Consume_DeliversInOrder_AndAckRemovesItems() {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 1, 3);

        QueueStream stream = client.consume(queueId, ConsumeOptions.defaults().withPrefetchCount(2).withAllowCompetingConsumers(true));
        var it = stream.iterator();
        List<QueueDelivery> delivered = new ArrayList<>();
        while (delivered.size() < 3) {
            QueueDelivery d = it.next();
            delivered.add(d);
            d.ack().run();
        }
        drain(stream, it);

        assertEquals(List.of(1, 2, 3), delivered.stream().map(d -> seq(d.json())).toList());
        assertEquals(List.of(1, 1, 1), delivered.stream().map(QueueDelivery::deliveryCount).toList());
        assertNull(client.dequeueLocked(queueId));
    }

    @Test
    void QS02_Consume_NackRedeliversWithTheNextDeliveryCount() {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 1, 1);

        QueueStream stream = client.consume(queueId);
        var it = stream.iterator();
        QueueDelivery first = it.next();
        first.nack().run();
        QueueDelivery second = it.next();
        second.ack().run();
        drain(stream, it);

        assertEquals(1, seq(second.json()));
        assertEquals(1, first.deliveryCount());
        assertEquals(2, second.deliveryCount());
    }

    @Test
    void QS03_Consume_KeepsADeliveredItemLockedPastItsTtl() throws InterruptedException {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 1, 1);
        List<String> settleFailures = new CopyOnWriteArrayList<>();

        QueueStream stream = client.consume(queueId, ConsumeOptions.defaults().withLockTtl(Duration.ofSeconds(2)).withAllowCompetingConsumers(true)
                .withOnSettleFailed((lockId, err) -> settleFailures.add(lockId)));
        var it = stream.iterator();
        QueueDelivery d = it.next();
        TimeUnit.SECONDS.sleep(6);
        assertNull(client.dequeueLocked(queueId, 1, 30, null, true));
        d.ack().run();
        drain(stream, it);

        assertEquals(List.of(), settleFailures);
    }

    @Test
    void QS04_ClosingTheStream_ReturnsUnsettledItemsStraightAway() {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 1, 1);

        QueueStream stream = client.consume(queueId, ConsumeOptions.defaults().withLockTtl(Duration.ofSeconds(300)));
        var it = stream.iterator();
        it.next();
        drain(stream, it);

        DequeueLockedResult back = client.dequeueLocked(queueId);
        assertNotNull(back);
        assertEquals(List.of(1), back.items().stream().map(i -> seq(i.json())).toList());
    }

    @Test
    void QC01_HandlerSuccess_Acks_AndTheQueueEndsEmpty() throws InterruptedException {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 1, 20);
        List<Integer> handled = new CopyOnWriteArrayList<>();

        try (QueueConsumer consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions(), ctx -> handled.add(seq(ctx.json())))) {
            consumer.start();
            waitFor(() -> handled.size() == 20, "every message to be handled");
        }

        assertEquals(IntStream.rangeClosed(1, 20).boxed().toList(), handled.stream().sorted().toList());
        assertNull(client.dequeueLocked(queueId, 1, 30, null, true));
    }

    @Test
    void QC02_HandlerError_NackRedeliversWithDeliveryCount2() throws InterruptedException {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 1, 1);
        List<Integer> counts = new CopyOnWriteArrayList<>();

        try (QueueConsumer consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions(), ctx -> {
            counts.add(ctx.deliveryCount());
            if (ctx.deliveryCount() == 1) {
                throw new IllegalStateException("first attempt fails");
            }
        })) {
            consumer.start();
            waitFor(() -> counts.size() == 2, "the nacked message to be redelivered");
        }

        assertEquals(List.of(1, 2), counts);
        assertNull(client.dequeueLocked(queueId, 1, 30, null, true));
    }

    @Test
    void QC02_HandlerError_DeadLetterMovesItToTheDeadLetterQueue() throws InterruptedException {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 7, 7);
        DequeueLockedResult[] dead = new DequeueLockedResult[1];

        try (QueueConsumer consumer = new QueueConsumer(client, queueId,
                new QueueConsumerOptions().onHandlerError(QueueHandlerFailureAction.DEAD_LETTER), ctx -> {
                    throw new IllegalStateException("poison");
                })) {
            consumer.start();
            waitFor(() -> (dead[0] = client.dequeueLocked(queueId + "-deadletter")) != null, "the message to reach the dead-letter queue");
        }

        assertEquals(List.of(7), dead[0].items().stream().map(i -> seq(i.json())).toList());
    }

    @Test
    void QC03_MaxConcurrentHandlers_IsNeverExceeded() throws InterruptedException {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 1, 10);
        AtomicInteger running = new AtomicInteger();
        AtomicInteger peak = new AtomicInteger();
        AtomicInteger handled = new AtomicInteger();

        try (QueueConsumer consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions().maxConcurrentHandlers(2), ctx -> {
            peak.accumulateAndGet(running.incrementAndGet(), Math::max);
            Thread.sleep(100);
            running.decrementAndGet();
            handled.incrementAndGet();
        })) {
            consumer.start();
            waitFor(() -> handled.get() == 10, "every message to be handled");
        }

        assertEquals(2, peak.get());
    }

    @Test
    void QC04_StrictOrder_HandlesInQueueOrder_IncludingAfterANack() throws InterruptedException {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 1, 5);
        List<Integer> succeeded = new CopyOnWriteArrayList<>();
        AtomicBoolean failedOnce = new AtomicBoolean();

        try (QueueConsumer consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions().strictOrder(true), ctx -> {
            int seq = seq(ctx.json());
            if (seq == 2 && failedOnce.compareAndSet(false, true)) {
                throw new IllegalStateException("nack 2 once");
            }
            succeeded.add(seq);
        })) {
            consumer.start();
            waitFor(() -> succeeded.size() == 5, "every message to be handled");
        }

        assertEquals(List.of(1, 2, 3, 4, 5), succeeded);
    }

    /** Neither queued nor locked. */
    private static void assertSettled(String queueId) {
        assertNull(client.dequeueLocked(queueId));
    }

    @Test
    void QC05_Stop_DrainsRunningHandlers_AndReturnsUnstartedMessagesStraightAway() throws Exception {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 1, 3);
        CountDownLatch finish = new CountDownLatch(1);
        List<Integer> started = new CopyOnWriteArrayList<>();

        QueueConsumer consumer = new QueueConsumer(client, queueId,
                new QueueConsumerOptions().maxConcurrentHandlers(1).maxActiveMessages(10).lockTtl(Duration.ofSeconds(300)), ctx -> {
                    started.add(seq(ctx.json()));
                    finish.await();
                });
        consumer.start();
        waitFor(() -> started.size() == 1, "the first handler to start");
        TimeUnit.MILLISECONDS.sleep(500); // for the other two to be delivered, and wait for the handler
        CompletableFuture<Void> stopping = CompletableFuture.runAsync(consumer::stop);

        // Another consumer gets them while the handler is still running, and they don't count as delivered.
        QueueStream stream = client.consume(queueId, ConsumeOptions.defaults().withAllowCompetingConsumers(true));
        List<String> returned = CompletableFuture.supplyAsync(() -> {
            List<String> got = new ArrayList<>();
            var it = stream.iterator();
            while (got.size() < 2) {
                QueueDelivery d = it.next();
                got.add(seq(d.json()) + ":" + d.deliveryCount());
                d.ack().run();
            }
            drain(stream, it);
            return got;
        }).get(10, TimeUnit.SECONDS);

        assertEquals(List.of("2:1", "3:1"), returned);
        assertFalse(stopping.isDone());
        finish.countDown();
        stopping.get(10, TimeUnit.SECONDS);
        assertEquals(List.of(1), started);
        assertSettled(queueId);
    }

    @Test
    void QC06_BrokenStream_Reconnects_AndEveryMessageIsHandledExactlyOnce() throws Exception {
        String queueId = newQueueId();
        List<Integer> handled = new CopyOnWriteArrayList<>();

        try (TcpProxy proxy = new TcpProxy(server.grpcAddress());
             DaprMQClient proxied = DaprMQClient.create(server.httpUrl(), proxy.address())) {
            enqueueSeqs(proxied, queueId, 1, 40);
            try (QueueConsumer consumer = new QueueConsumer(proxied, queueId,
                    new QueueConsumerOptions().maxActiveMessages(5).maxConcurrentHandlers(2).lockTtl(Duration.ofSeconds(20)), ctx -> {
                        Thread.sleep(50);
                        handled.add(seq(ctx.json()));
                    })) {
                consumer.start();
                for (int soFar : List.of(5, 20)) {
                    waitFor(() -> handled.size() >= soFar, "some messages to be handled before the break");
                    proxy.breakConnections();
                }
                // A message lost on its way here when the connection broke comes back only when its lock expires.
                waitFor(() -> handled.size() >= 40, "every message to be handled after reconnecting");
            }
        }

        assertEquals(IntStream.rangeClosed(1, 40).boxed().toList(), handled.stream().sorted().toList());
        assertSettled(queueId);
    }

    @Test
    void QC07_HandlerPastTheRenewalLimit_IsCancelled_AndTheMessageIsRedelivered() throws Exception {
        String queueId = newQueueId();
        enqueueSeqs(client, queueId, 1, 1);
        List<Integer> counts = new CopyOnWriteArrayList<>();
        List<String> reasons = new CopyOnWriteArrayList<>();

        try (QueueConsumer consumer = new QueueConsumer(client, queueId,
                new QueueConsumerOptions().lockTtl(Duration.ofSeconds(2)).maxAutoLockRenewal(Duration.ofSeconds(1)), ctx -> {
                    counts.add(ctx.deliveryCount());
                    if (ctx.deliveryCount() == 1) {
                        CountDownLatch cancelled = new CountDownLatch(1);
                        ctx.cancellation().onCancel(cancelled::countDown);
                        cancelled.await(60, TimeUnit.SECONDS);
                        reasons.add(ctx.lockLostReason());
                    }
                })) {
            consumer.start();
            waitFor(() -> counts.size() == 2 && reasons.size() == 1, "the message to be redelivered once its handler was cancelled");
        }

        assertEquals(List.of("RENEWAL_LIMIT"), reasons);
        assertEquals(List.of(1, 2), counts);
        assertSettled(queueId);
    }

    @ParameterizedTest
    @ValueSource(booleans = {false, true}) // silent: nothing is told, so only the client's keepalive pings notice
    void QC08_ConnectionLostUnderAHandler_ItCarriesOn_AndItsMessageIsAckedOnce(boolean silent) throws Exception {
        String queueId = newQueueId();
        CountDownLatch started = new CountDownLatch(1);
        CountDownLatch finish = new CountDownLatch(1);
        List<Integer> handled = new CopyOnWriteArrayList<>();

        try (TcpProxy proxy = new TcpProxy(server.grpcAddress());
             DaprMQClient proxied = DaprMQClient.create(server.httpUrl(), proxy.address())) {
            enqueueSeqs(proxied, queueId, 1, 1);
            try (QueueConsumer consumer = new QueueConsumer(proxied, queueId, new QueueConsumerOptions().lockTtl(Duration.ofSeconds(60)), ctx -> {
                if (seq(ctx.json()) == 1) {
                    started.countDown();
                    finish.await();
                }
                handled.add(seq(ctx.json()));
            })) {
                consumer.start();
                assertTrue(started.await(30, TimeUnit.SECONDS));
                if (silent) {
                    proxy.goSilent();
                } else {
                    proxy.breakConnections();
                }
                waitFor(() -> proxy.accepted.get() == 2, "the consumer to reconnect under the running handler");

                // Another message arrives over the new stream while the first is still being handled.
                enqueueSeqs(proxied, queueId, 2, 2);
                waitFor(() -> handled.equals(List.of(2)), "the new stream to deliver");
                finish.countDown();
            }
        }

        assertEquals(List.of(2, 1), handled);
        assertSettled(queueId);
    }

    /**
     * A client whose connections go to a gateway of its own, which {@link #roll} terminates as a Kubernetes rollout
     * does, with new connections going to the stack's own API server.
     */
    private static final class GatewayToRoll implements AutoCloseable {
        private final DaprMQServer.Gateway gateway = server.startGateway();
        private final TcpProxy proxy = new TcpProxy(gateway.grpcAddress());
        final DaprMQClient client = DaprMQClient.create(server.httpUrl(), proxy.address());

        GatewayToRoll() throws IOException {
        }

        /** Checks that it exits without waiting out its 30 s shutdown timeout: at the client's next keepalive ping, up to 10 s later. */
        void roll() {
            proxy.target = server.grpcAddress();
            long began = System.nanoTime();
            gateway.terminate();
            long exitMillis = TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - began);
            assertTrue(exitMillis < 20_000, "the gateway took " + exitMillis + " ms to exit");
        }

        @Override
        public void close() throws IOException {
            client.close();
            proxy.close();
        }
    }

    @Test
    void QC09_GatewayRollout_NoHandlerNotices_AndEveryMessageIsHandledOnce() throws Exception {
        String queueId = newQueueId();
        CountDownLatch finishFirst = new CountDownLatch(1);
        List<String> handled = new CopyOnWriteArrayList<>();

        try (GatewayToRoll rollout = new GatewayToRoll()) {
            enqueueSeqs(client, queueId, 1, 60);
            try (QueueConsumer consumer = new QueueConsumer(rollout.client, queueId,
                    new QueueConsumerOptions().maxConcurrentHandlers(3).maxActiveMessages(6), ctx -> {
                        if (seq(ctx.json()) == 1) {
                            finishFirst.await();
                        } else {
                            Thread.sleep(100);
                        }
                        handled.add(seq(ctx.json()) + ":" + ctx.deliveryCount());
                    })) {
                consumer.start();
                waitFor(() -> handled.size() >= 10, "handling to be under way");
                rollout.roll();
                waitFor(() -> handled.size() == 59, "the rest to be handled through the other gateway");
                finishFirst.countDown(); // its handler ran right through the rollout
                waitFor(() -> handled.size() == 60, "the message whose handler spanned the rollout");
            }
        }

        assertEquals(IntStream.rangeClosed(1, 60).mapToObj(seq -> seq + ":1").sorted().toList(), handled.stream().sorted().toList());
        assertSettled(queueId);
    }

    @Test
    void QC10_ConsumerStopsDuringAGatewayRollout_ItsHandlerStillAcks() throws Exception {
        String queueId = newQueueId();
        CountDownLatch started = new CountDownLatch(1);
        CountDownLatch finish = new CountDownLatch(1);

        try (GatewayToRoll rollout = new GatewayToRoll()) {
            enqueueSeqs(client, queueId, 1, 1);
            QueueConsumer consumer = new QueueConsumer(rollout.client, queueId, new QueueConsumerOptions(), ctx -> {
                started.countDown();
                finish.await();
            });
            consumer.start();
            assertTrue(started.await(30, TimeUnit.SECONDS));
            CompletableFuture<Void> stopping = CompletableFuture.runAsync(consumer::stop);
            rollout.roll(); // the running handler doesn't hold the old gateway open
            assertFalse(stopping.isDone());
            finish.countDown();
            stopping.get(10, TimeUnit.SECONDS);
        }

        assertSettled(queueId); // acked through the other gateway
    }

    /**
     * Forwards a local port to the server so a test can break or silence every open connection, or move new ones to
     * another server, without restarting a container, which would re-map its host ports.
     */
    private static final class TcpProxy implements AutoCloseable {
        private final ServerSocket listener = new ServerSocket(0, 50, InetAddress.getLoopbackAddress());
        private final Set<Socket> open = ConcurrentHashMap.newKeySet();
        final AtomicInteger accepted = new AtomicInteger();
        /** Where new connections go. */
        volatile String target;
        private volatile int silentTo; // connections up to this one are silent

        TcpProxy(String target) throws IOException {
            this.target = target;
            Thread accept = new Thread(() -> {
                while (!listener.isClosed()) {
                    try {
                        Socket in = listener.accept();
                        String to = this.target;
                        Socket out = new Socket(to.substring(0, to.lastIndexOf(':')), Integer.parseInt(to.substring(to.lastIndexOf(':') + 1)));
                        int number = accepted.incrementAndGet();
                        open.add(in);
                        open.add(out);
                        pipe(in, out, number);
                        pipe(out, in, number);
                    } catch (IOException e) {
                        return;
                    }
                }
            });
            accept.setDaemon(true);
            accept.start();
        }

        String address() {
            return "127.0.0.1:" + listener.getLocalPort();
        }

        /** Drops every connection open now; new ones are still accepted. */
        void breakConnections() {
            for (Socket s : open) {
                try {
                    s.setSoLinger(true, 0); // reset, not a clean close
                    s.close();
                } catch (IOException e) {
                    // already closed
                }
            }
            open.clear();
        }

        /**
         * Discards everything sent either way on the connections open now and closes nothing, as when a node or its
         * network disappears: neither end is told. New connections work.
         */
        void goSilent() {
            silentTo = accepted.get();
        }

        private void pipe(Socket from, Socket to, int number) {
            Thread t = new Thread(() -> {
                try {
                    InputStream in = from.getInputStream();
                    OutputStream out = to.getOutputStream();
                    byte[] buffer = new byte[64 * 1024];
                    for (int read; (read = in.read(buffer)) >= 0; ) {
                        if (number > silentTo) {
                            out.write(buffer, 0, read);
                        }
                    }
                } catch (IOException e) {
                    // connection dropped
                }
                if (number <= silentTo) {
                    return; // the other end isn't told
                }
                try {
                    from.close();
                    to.close();
                } catch (IOException e) {
                    // already closed
                }
            });
            t.setDaemon(true);
            t.start();
        }

        @Override
        public void close() throws IOException {
            listener.close();
            breakConnections();
        }
    }
}
