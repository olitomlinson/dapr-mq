package com.daprmq.client.integration;

import com.daprmq.client.ConsumeOptions;
import com.daprmq.client.DaprMQClient;
import com.daprmq.client.QueueStream;
import com.daprmq.client.errors.ValidationException;
import com.daprmq.client.types.DequeueLockedResult;
import com.daprmq.client.types.DequeueStreamResult;
import com.daprmq.client.types.EnqueueItem;
import com.daprmq.client.types.EnqueueStreamOptions;
import com.daprmq.client.types.QueueDelivery;
import org.junit.jupiter.api.AfterAll;
import org.junit.jupiter.api.BeforeAll;
import org.junit.jupiter.api.Test;
import org.testcontainers.DockerClientFactory;

import java.io.ByteArrayInputStream;
import java.nio.charset.StandardCharsets;
import java.time.Duration;
import java.util.List;
import java.util.Map;
import java.util.UUID;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assumptions.assumeTrue;

/** AP-01..AP-03 (application properties) from sdks/testing/INTEGRATION_TESTS.md. */
class ApplicationPropertiesIT {
    private static final Map<String, String> PROPS = Map.of("tenant", "acme", "greeting", "h\u00e9llo \u2713");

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

    @Test
    void ap01_propertiesReachDequeueLockedAndConsume() {
        String queueId = newQueueId();
        client.enqueue(queueId, List.of(
                EnqueueItem.json(Map.of("seq", 1)).withApplicationProperties(PROPS),
                EnqueueItem.json(Map.of("seq", 2))));

        DequeueLockedResult locked = client.dequeueLocked(queueId, 2, 30, null, true);
        assertEquals(PROPS, locked.items().get(0).applicationProperties());
        assertEquals(Map.of(), locked.items().get(1).applicationProperties());
        locked.items().forEach(i -> client.nack(queueId, i.lockId()));

        try (QueueStream stream = client.consume(queueId, new ConsumeOptions(1, Duration.ofSeconds(30), true, null))) {
            QueueDelivery delivery = stream.iterator().next();
            assertEquals(PROPS, delivery.applicationProperties());
            delivery.ack().run();
        }
    }

    @Test
    void ap02_propertiesRoundTripThroughTheStreamingCalls() throws Exception {
        String queueId = newQueueId();
        client.enqueueStream(queueId, new ByteArrayInputStream("payload".getBytes(StandardCharsets.UTF_8)), "text/plain",
                EnqueueStreamOptions.defaults().withApplicationProperties(PROPS));

        DequeueStreamResult result = client.dequeueStream(queueId, 30, null, true);
        result.item().close();
        assertEquals(PROPS, result.item().applicationProperties());
        client.acknowledge(queueId, result.item().lockId());
    }

    @Test
    void ap03_invalidPropertiesRaiseValidation() {
        assertThrows(ValidationException.class, () -> client.enqueue(newQueueId(),
                List.of(EnqueueItem.json(1).withApplicationProperties(Map.of("has space", "v")))));
    }
}
