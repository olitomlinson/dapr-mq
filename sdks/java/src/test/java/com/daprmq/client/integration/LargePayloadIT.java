package com.daprmq.client.integration;

import com.daprmq.client.ConsumeOptions;
import com.daprmq.client.ConsumeSessionOptions;
import com.daprmq.client.DaprMQClient;
import com.daprmq.client.QueueConsumer;
import com.daprmq.client.QueueConsumerOptions;
import com.daprmq.client.QueueStream;
import com.daprmq.client.SessionStream;
import com.daprmq.client.errors.ValidationException;
import com.daprmq.client.types.DequeueLockedItem;
import com.daprmq.client.types.DequeueStreamResult;
import com.daprmq.client.types.EnqueueItem;
import com.daprmq.client.types.EnqueueResult;
import com.daprmq.client.types.EnqueueStreamOptions;
import com.daprmq.client.types.PayloadStream;
import com.daprmq.client.types.QueueDelivery;
import com.daprmq.client.types.SessionDelivery;
import com.daprmq.client.types.StreamedItem;
import com.fasterxml.jackson.databind.JsonNode;
import com.fasterxml.jackson.databind.ObjectMapper;
import org.junit.jupiter.api.AfterAll;
import org.junit.jupiter.api.BeforeAll;
import org.junit.jupiter.api.Test;
import org.testcontainers.DockerClientFactory;

import java.io.ByteArrayInputStream;
import java.io.IOException;
import java.io.UncheckedIOException;
import java.nio.charset.StandardCharsets;
import java.time.Duration;
import java.util.ArrayList;
import java.util.Iterator;
import java.util.List;
import java.util.Map;
import java.util.Random;
import java.util.UUID;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.TimeUnit;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertNotNull;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;
import static org.junit.jupiter.api.Assumptions.assumeTrue;

/**
 * Phase 5 of proposals/done/large-payload-offload.md for the Java SDK: streaming enqueue and dequeue
 * over the HTTP endpoints, and claim-token payloads on buffered dequeue and Consume. Mirrors the .NET
 * SDK's LargePayloadTests.
 */
class LargePayloadIT {
    private static final int FIVE_MIB = 5 * 1024 * 1024;
    private static final ObjectMapper MAPPER = new ObjectMapper();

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

    private static Map<String, String> bigJson() {
        return Map.of("data", "a".repeat(FIVE_MIB));
    }

    private static byte[] readAll(PayloadStream payload) {
        try (payload) {
            return payload.content().readAllBytes();
        } catch (IOException e) {
            throw new UncheckedIOException(e);
        }
    }

    private static int dataLength(PayloadStream payload) throws IOException {
        return MAPPER.readTree(readAll(payload)).path("data").asText().length();
    }

    @Test
    void enqueueStream_thenDequeueStream_roundTripsBinary() {
        String queueId = newQueueId();
        byte[] bytes = new byte[FIVE_MIB];
        new Random(42).nextBytes(bytes);

        EnqueueResult enqueued = client.enqueueStream(queueId, new ByteArrayInputStream(bytes), "image/png",
                EnqueueStreamOptions.defaults().withPriority(2));
        assertTrue(enqueued.success());

        DequeueStreamResult result = client.dequeueStream(queueId);
        assertNotNull(result);
        StreamedItem item = result.item();
        assertNotNull(item);
        assertEquals("image/png", item.contentType());
        assertEquals(FIVE_MIB, item.length());
        assertEquals(2, item.priority());
        assertEquals(1, item.deliveryCount());
        String lockId = item.lockId();
        assertArrayEquals(bytes, readAll(item));

        client.acknowledge(queueId, lockId);
    }

    @Test
    void enqueueStream_fromASupplier_roundTrips() {
        String queueId = newQueueId();
        byte[] bytes = "{\"n\":7}".getBytes(StandardCharsets.UTF_8);

        assertTrue(client.enqueueStream(queueId, () -> new ByteArrayInputStream(bytes), "application/json",
                EnqueueStreamOptions.defaults()).success());

        StreamedItem item = client.dequeueStream(queueId).item();
        assertEquals("application/json", item.contentType());
        assertArrayEquals(bytes, readAll(item));
    }

    @Test
    void dequeueStream_emptyQueue_returnsNull() {
        assertNull(client.dequeueStream(newQueueId()));
    }

    @Test
    void enqueueStream_smallJson_isDeliveredInlineByDequeueLocked() {
        String queueId = newQueueId();
        client.enqueueStream(queueId, new ByteArrayInputStream("{\"n\":1}".getBytes(StandardCharsets.UTF_8)), "application/json");

        DequeueLockedItem item = client.dequeueLocked(queueId).items().get(0);

        assertEquals(1, item.json().path("n").asInt());
        assertNull(item.objectClaimToken());
    }

    @Test
    void dequeueLocked_overTheDeliveryCap_returnsAClaimToken_andOpenObjectReadsIt() throws IOException {
        String queueId = newQueueId();
        client.enqueue(queueId, List.of(EnqueueItem.json(bigJson())));

        DequeueLockedItem item = client.dequeueLocked(queueId).items().get(0);

        assertNotNull(item.objectClaimToken());
        assertEquals("application/json", item.contentType());
        assertTrue(item.payloadSize() > FIVE_MIB);
        assertEquals(FIVE_MIB, dataLength(client.openObject(item.objectClaimToken())));
    }

    @Test
    void openObject_invalidToken_throwsValidationException() {
        assertThrows(ValidationException.class, () -> client.openObject("not-a-token"));
    }

    @Test
    void consume_largeItemCarriesAToken_andOpenPayloadReadsEither() throws IOException {
        String queueId = newQueueId();
        client.enqueue(queueId, List.of(EnqueueItem.json(bigJson()), EnqueueItem.json(Map.of("n", 2))));

        List<QueueDelivery> deliveries = new ArrayList<>();
        try (QueueStream stream = client.consume(queueId, new ConsumeOptions(2, Duration.ofSeconds(30), false, null))) {
            Iterator<QueueDelivery> it = stream.iterator();
            while (deliveries.size() < 2 && it.hasNext()) {
                deliveries.add(it.next());
            }

            assertNotNull(deliveries.get(0).objectClaimToken());
            assertEquals("application/json", deliveries.get(0).contentType());
            assertEquals(FIVE_MIB, dataLength(deliveries.get(0).openPayload().get()));

            assertNull(deliveries.get(1).objectClaimToken());
            JsonNode small = MAPPER.readTree(readAll(deliveries.get(1).openPayload().get()));
            assertEquals(2, small.path("n").asInt());
        }
    }

    @Test
    void consumeSession_largeItemCarriesAToken_andOpenPayloadReadsIt() throws IOException {
        String queueId = newQueueId();
        client.enqueue(queueId, List.of(EnqueueItem.json(bigJson(), 1, null, "s1")));

        try (SessionStream stream = client.consumeSession(queueId, new ConsumeSessionOptions("s1", 30, 1))) {
            SessionDelivery delivery = stream.iterator().next();
            assertNotNull(delivery.objectClaimToken());
            assertEquals(FIVE_MIB, dataLength(delivery.openPayload().get()));
            delivery.ack().run();
        }
    }

    @Test
    void queueConsumer_handlerOpensALargePayload() throws Exception {
        String queueId = newQueueId();
        client.enqueue(queueId, List.of(EnqueueItem.json(bigJson())));

        CompletableFuture<Integer> received = new CompletableFuture<>();
        try (QueueConsumer consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions(),
                ctx -> received.complete(dataLength(ctx.openPayload().get())))) {
            consumer.start();
            assertEquals(FIVE_MIB, received.get(30, TimeUnit.SECONDS));
        }
    }
}
