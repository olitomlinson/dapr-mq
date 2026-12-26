package com.daprmq.client.integration;

import com.daprmq.client.DaprMQClient;
import com.daprmq.client.QueueStream;
import com.daprmq.client.types.DequeueLockedItem;
import com.daprmq.client.types.EnqueueItem;
import com.daprmq.client.types.PayloadStream;
import com.daprmq.client.types.QueueDelivery;
import org.junit.jupiter.api.AfterAll;
import org.junit.jupiter.api.BeforeAll;
import org.junit.jupiter.api.Test;
import org.testcontainers.DockerClientFactory;

import java.io.ByteArrayInputStream;
import java.util.List;
import java.util.Map;
import java.util.UUID;

import static org.junit.jupiter.api.Assertions.assertArrayEquals;
import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assumptions.assumeTrue;

/**
 * Typed items (proposals/done/typed-items.md): text and bytes payloads with a content type, each
 * delivered back in the form it was sent. Mirrors the .NET SDK's TypedPayloadTests.
 */
class TypedPayloadIT {
    private static final byte[] PNG = {(byte) 0x89, 'P', 'N', 'G', 0x0D, 0x0A, 0x1A, 0x0A, 0x00, (byte) 0xFF};

    private static DaprMQServer server;
    private static DaprMQClient client;

    record Order(int id, String status) {
    }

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

    @Test
    void jsonTextAndBytes_roundTripThroughDequeueLocked() {
        String queueId = newQueueId();
        client.enqueue(queueId, List.of(
                EnqueueItem.json(Map.of("id", 42, "status", "shipped")),
                EnqueueItem.text("Order 42 shipped", "text/plain"),
                EnqueueItem.bytes(PNG, "image/png")));

        List<DequeueLockedItem> items = client.dequeueLocked(queueId, 3, 30, null).items();

        assertEquals(new Order(42, "shipped"), items.get(0).decodeJson(Order.class));
        assertEquals("application/json", items.get(0).contentType());
        assertEquals("Order 42 shipped", items.get(1).text());
        assertNull(items.get(1).bytes());
        assertEquals("text/plain", items.get(1).contentType());
        assertNull(items.get(2).text());
        assertArrayEquals(PNG, items.get(2).bytes());
        assertEquals("image/png", items.get(2).contentType());
    }

    @Test
    void bytes_arriveAsBytesOverConsume() throws Exception {
        String queueId = newQueueId();
        client.enqueue(queueId, List.of(EnqueueItem.bytes(PNG, "image/png")));

        try (QueueStream stream = client.consume(queueId)) {
            QueueDelivery d = stream.iterator().next();
            assertNull(d.text());
            assertArrayEquals(PNG, d.bytes());
            assertEquals("image/png", d.contentType());
            try (PayloadStream opened = d.openPayload().get()) {
                assertArrayEquals(PNG, opened.content().readAllBytes());
                assertEquals("image/png", opened.contentType());
            }
            d.ack().run();
        }
    }

    @Test
    void aSmallEnqueueStreamBody_isDeliveredInlineAsBytes() {
        String queueId = newQueueId();
        client.enqueueStream(queueId, new ByteArrayInputStream(PNG), "image/png");

        DequeueLockedItem item = client.dequeueLocked(queueId).items().get(0);

        assertNull(item.objectClaimToken());
        assertArrayEquals(PNG, item.bytes());
        assertEquals("image/png", item.contentType());
    }
}
