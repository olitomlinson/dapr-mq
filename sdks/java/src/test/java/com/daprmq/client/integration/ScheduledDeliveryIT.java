package com.daprmq.client.integration;

import com.daprmq.client.DaprMQClient;
import com.daprmq.client.errors.ScheduleNotFoundException;
import com.daprmq.client.types.DequeueLockedResult;
import com.daprmq.client.types.EnqueueItem;
import com.daprmq.client.types.EnqueueResult;
import org.junit.jupiter.api.AfterAll;
import org.junit.jupiter.api.BeforeAll;
import org.junit.jupiter.api.Test;
import org.testcontainers.DockerClientFactory;

import java.time.Instant;
import java.util.List;
import java.util.Map;
import java.util.UUID;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertNotNull;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assumptions.assumeTrue;

/** SD-01..SD-02 from sdks/testing/INTEGRATION_TESTS.md: scheduled delivery. */
class ScheduledDeliveryIT {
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
    void sd01_scheduledItemIsDeliveredOnlyAfterItIsDue() throws InterruptedException {
        String queueId = newQueueId();

        EnqueueResult result = client.enqueue(queueId, List.of(EnqueueItem.json(Map.of("seq", 1)).withDeliverAt(Instant.now().plusSeconds(3))));

        assertEquals(1, result.scheduleIds().size());
        assertNull(client.dequeueLocked(queueId));

        long deadline = System.nanoTime() + 20_000_000_000L;
        DequeueLockedResult delivered = null;
        while (delivered == null && System.nanoTime() < deadline) {
            Thread.sleep(500);
            delivered = client.dequeueLocked(queueId);
        }
        assertNotNull(delivered);
        assertEquals(1, delivered.items().size());
    }

    @Test
    void sd02_cancelledItemIsNeverDeliveredAndASecondCancelIsNotFound() throws InterruptedException {
        String queueId = newQueueId();
        EnqueueResult result = client.enqueue(queueId, List.of(EnqueueItem.json(Map.of("seq", 1)).withDeliverAt(Instant.now().plusSeconds(2))));
        String scheduleId = result.scheduleIds().get(0);

        client.cancelScheduled(queueId, scheduleId);
        assertThrows(ScheduleNotFoundException.class, () -> client.cancelScheduled(queueId, scheduleId));

        Thread.sleep(5000);
        assertNull(client.dequeueLocked(queueId));
    }
}
