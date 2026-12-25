package com.daprmq.client.integration;

import com.daprmq.client.DaprMQClient;
import com.daprmq.client.QueueConsumer;
import com.daprmq.client.QueueConsumerOptions;
import com.daprmq.client.types.EnqueueItem;
import org.junit.jupiter.api.AfterAll;
import org.junit.jupiter.api.BeforeAll;
import org.junit.jupiter.api.Test;
import org.testcontainers.DockerClientFactory;

import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.TimeUnit;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;
import static org.junit.jupiter.api.Assumptions.assumeTrue;

/**
 * The SDK must receive a Consume delivery larger than gRPC's default 4 MB message limit. The largest
 * payload delivered inline is 4 MiB (DAPRMQ_INLINE_DELIVERY_MAX_BYTES); with its frame around it, the
 * message passes 4 MB. Mirrors the .NET SDK's TransportLimitTests.
 */
class TransportLimitIT {
    private static final int FOUR_MIB = 4 * 1024 * 1024;
    // {"data":"..."} adds 11 bytes, so the payload is exactly the delivery cap.
    private static final int DATA_LENGTH = FOUR_MIB - 11;

    private static DaprMQServer server;
    private static DaprMQClient client;

    @BeforeAll
    static void startStack() {
        assumeTrue(DockerClientFactory.instance().isDockerAvailable(), "Docker daemon not available");
        server = DaprMQServer.start();
        // The SDK's own factory, so the test covers the channel the SDK builds.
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

    @Test
    void consume_deliversAnItemAtTheDeliveryCap() throws Exception {
        String queueId = "java-it-" + UUID.randomUUID().toString().replace("-", "");
        assertTrue(client.enqueue(queueId, List.of(EnqueueItem.json(Map.of("data", "a".repeat(DATA_LENGTH))))).success());

        CompletableFuture<Integer> received = new CompletableFuture<>();
        try (QueueConsumer consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions(),
                ctx -> received.complete(ctx.json().path("data").asText().length()))) {
            consumer.start();
            assertEquals(DATA_LENGTH, received.get(30, TimeUnit.SECONDS));
        }
    }
}
