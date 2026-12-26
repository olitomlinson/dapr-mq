package com.daprmq.client;

import com.daprmq.client.errors.InvalidLeaseIdException;
import com.daprmq.client.errors.LockExpiredException;
import com.daprmq.client.errors.LockNotFoundException;
import com.daprmq.client.errors.SessionActorUnavailableException;
import com.daprmq.client.errors.SessionLeaseExpiredException;
import com.daprmq.client.errors.SessionLockedException;
import com.daprmq.client.errors.SessionNotFoundException;
import com.daprmq.client.errors.ValidationException;
import com.daprmq.client.types.DequeueLockedResult;
import com.daprmq.client.types.AcknowledgeBatchResult;
import com.daprmq.client.types.AcknowledgeOutcome;
import com.daprmq.client.types.EnqueueItem;
import com.daprmq.client.types.MessageExpiry;
import com.daprmq.client.types.EnqueueResult;
import com.daprmq.client.types.LockAcknowledgeResult;
import com.daprmq.client.types.NackResult;
import com.daprmq.client.types.SessionLease;
import org.junit.jupiter.api.AfterEach;
import org.junit.jupiter.api.BeforeEach;
import org.junit.jupiter.api.Test;

import java.net.http.HttpClient;
import java.util.List;
import java.util.Map;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

class DaprMQClientTest {
    private FakeHttpServer server;
    private DaprMQClient client;

    @BeforeEach
    void setUp() {
        server = new FakeHttpServer();
        client = new DaprMQClient(server.baseUrl(), HttpClient.newHttpClient(), null);
    }

    @AfterEach
    void tearDown() {
        server.close();
    }

    @Test
    void enqueueMapsASuccessfulResponse() {
        server.respondWith(200, "{\"success\":true,\"message\":\"Enqueued 1 items\",\"itemsEnqueued\":1,\"itemsDeduplicated\":0}");

        EnqueueResult result = client.enqueue("my-queue", List.of(EnqueueItem.json(Map.of("task", "send_email"), 0, null, "order-42")));

        assertTrue(result.success());
        assertEquals(1, result.itemsEnqueued());
        assertEquals("POST", server.lastRequest().method());
        assertEquals("/queue/my-queue/enqueue", server.lastRequest().path());
        assertTrue(server.lastRequest().body().contains("\"sessionId\":\"order-42\""));
        assertTrue(server.lastRequest().body().contains("\"priority\":0"));
    }

    @Test
    void enqueueSendsExpiryTtlSecondsOnlyWhenSet() {
        server.respondWith(200, "{\"success\":true,\"message\":\"ok\",\"itemsEnqueued\":2,\"itemsDeduplicated\":0}");

        client.enqueue("q", List.of(EnqueueItem.json(1).withExpiryTtlSeconds(3600), EnqueueItem.json(2)));

        String body = server.lastRequest().body();
        assertTrue(body.contains("\"expiryTtlSeconds\":3600"), body);
        assertEquals(1, body.split("expiryTtlSeconds", -1).length - 1, body);
    }

    @Test
    void dequeueLockedMapsEachItemsExpiry() {
        server.respondWith(200, "{\"items\":["
                + "{\"payload\":\"1\",\"priority\":1,\"lockId\":\"L1\",\"lockExpiresAt\":1.0,\"expiryAt\":1800003600.0,\"expiryTtlSeconds\":3600,\"originalExpiryTtlSeconds\":600},"
                + "{\"payload\":\"2\",\"priority\":1,\"lockId\":\"L2\",\"lockExpiresAt\":1.0}],\"locked\":false}");

        DequeueLockedResult result = client.dequeueLocked("q", 2, 30, null);

        assertEquals(new MessageExpiry(1800003600.0, 3600, 600), result.items().get(0).expiry());
        assertEquals(MessageExpiry.NONE, result.items().get(1).expiry());
    }

    @Test
    void enqueueSendsDeliverAtAsUtcIso8601OnlyWhenSet() {
        server.respondWith(200, "{\"success\":true,\"message\":\"ok\",\"itemsEnqueued\":0,\"itemsScheduled\":2,\"scheduleIds\":[\"a\",\"b\"]}");

        client.enqueue("q", List.of(EnqueueItem.json(1).withDeliverAt(java.time.Instant.parse("2026-11-09T10:05:00Z")), EnqueueItem.json(2)));

        String body = server.lastRequest().body();
        assertTrue(body.contains("\"deliverAt\":\"2026-11-09T10:05:00Z\""), body);
        assertEquals(1, body.split("deliverAt", -1).length - 1, body);
    }

    @Test
    void withDeliverAtAndWithExpiryTtlSecondsKeepEachOther() {
        java.time.Instant due = java.time.Instant.parse("2026-11-09T10:05:00Z");

        EnqueueItem item = EnqueueItem.json(1).withDeliverAt(due).withExpiryTtlSeconds(3600);

        assertEquals(due, item.deliverAt());
        assertEquals(3600, item.expiryTtlSeconds());
        assertEquals(due, EnqueueItem.json(1).withExpiryTtlSeconds(60).withDeliverAt(due).deliverAt());
    }

    @Test
    void enqueueMapsScheduleIds() {
        server.respondWith(200, "{\"success\":true,\"message\":\"ok\",\"itemsEnqueued\":0,\"itemsScheduled\":2,\"scheduleIds\":[\"a\",\"b\"]}");

        EnqueueResult result = client.enqueue("q", List.of(EnqueueItem.json(1).withDeliverAt(java.time.Instant.now()), EnqueueItem.json(2)));

        assertEquals(2, result.itemsScheduled());
        assertEquals(List.of("a", "b"), result.scheduleIds());
    }

    @Test
    void anImmediateEnqueueHasNoScheduleIds() {
        server.respondWith(200, "{\"success\":true,\"message\":\"ok\",\"itemsEnqueued\":1,\"itemsDeduplicated\":0}");

        EnqueueResult result = client.enqueue("q", List.of(EnqueueItem.json(1)));

        assertEquals(0, result.itemsScheduled());
        assertNull(result.scheduleIds());
    }

    @Test
    void cancelScheduledSendsDeleteToTheScheduledPath() {
        server.respondWith(200, "{\"success\":true}");

        client.cancelScheduled("my queue", "1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI");

        assertEquals("DELETE", server.lastRequest().method());
        assertEquals("/queue/my queue/scheduled/1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI", server.lastRequest().path());
    }

    @Test
    void enqueueThrowsPayloadTooLargeWithTheServersAdviceOn413() {
        server.respondWith(413, "{\"message\":\"raise dapr.maxBodySize\",\"success\":false,\"errorCode\":\"PAYLOAD_TOO_LARGE\"}");

        var ex = assertThrows(com.daprmq.client.errors.PayloadTooLargeException.class, () -> client.enqueue("q", List.of(EnqueueItem.json(1))));
        assertEquals("raise dapr.maxBodySize", ex.getMessage());
    }

    @Test
    void cancelScheduledThrowsScheduleNotFoundOn404() {
        server.respondWith(404, "{\"message\":\"Scheduled item not found\",\"success\":false,\"errorCode\":\"SCHEDULE_NOT_FOUND\"}");

        assertThrows(com.daprmq.client.errors.ScheduleNotFoundException.class, () -> client.cancelScheduled("q", "1.0.x"));
    }

    @Test
    void cancelScheduledThrowsValidationExceptionOn400() {
        server.respondWith(400, "{\"message\":\"Malformed scheduleId\",\"success\":false}");

        assertThrows(ValidationException.class, () -> client.cancelScheduled("q", "garbage"));
    }

    @Test
    void enqueueThrowsValidationExceptionOn400() {
        server.respondWith(400, "{\"message\":\"bad item\",\"success\":false}");

        assertThrows(ValidationException.class, () -> client.enqueue("q", List.of(EnqueueItem.json(Map.of()))));
    }

    @Test
    void dequeueLockedSendsHeadersAndMapsItems() {
        server.respondWith(200, "{\"items\":[{\"payload\":\"{\\\"task\\\":\\\"x\\\"}\",\"priority\":0,\"lockId\":\"L1\",\"lockExpiresAt\":123.0}],\"locked\":false}");

        DequeueLockedResult result = client.dequeueLocked("q", 5, 60, "lease-1");

        assertEquals(1, result.items().size());
        assertEquals("L1", result.items().get(0).lockId());
        assertEquals("true", server.lastRequest().headers().get("daprmq-require-ack"));
        assertEquals("5", server.lastRequest().headers().get("daprmq-count"));
        assertEquals("60", server.lastRequest().headers().get("daprmq-ttl-seconds"));
        assertEquals("lease-1", server.lastRequest().headers().get("daprmq-lease-id"));
    }

    @Test
    void dequeueLockedSendsCompetingConsumersHeaderOnlyWhenEnabled() {
        server.respondWith(204, null);

        client.dequeueLocked("q", 1, 30, null);
        assertNull(server.lastRequest().headers().get("daprmq-allow-competing-consumers"));

        client.dequeueLocked("q", 1, 30, null, true);
        assertEquals("true", server.lastRequest().headers().get("daprmq-allow-competing-consumers"));
    }

    @Test
    void dequeueLockedReturnsNullOn204() {
        server.respondWith(204, null);

        assertNull(client.dequeueLocked("q"));
    }

    @Test
    void dequeueLockedReturnsLockedResultOn423() {
        server.respondWith(423, "{\"message\":\"locked\",\"lockExpiresAt\":999.0}");

        DequeueLockedResult result = client.dequeueLocked("q");

        assertTrue(result.locked());
        assertTrue(result.items().isEmpty());
    }

    @Test
    void dequeueLockedThrowsSessionLeaseExpiredOn410() {
        server.respondWith(410, "{\"message\":\"lease expired\"}");

        assertThrows(SessionLeaseExpiredException.class, () -> client.dequeueLocked("q"));
    }

    @Test
    void dequeueLockedThrowsValidationOn400() {
        server.respondWith(400, "{\"message\":\"bad count\"}");

        assertThrows(ValidationException.class, () -> client.dequeueLocked("q"));
    }

    @Test
    void acknowledgeMapsLockNotFound() {
        server.respondWith(409, "{\"success\":false,\"message\":\"no such lock\",\"errorCode\":\"LOCK_NOT_FOUND\"}");

        assertThrows(LockNotFoundException.class, () -> client.acknowledge("q", "L1"));
    }

    @Test
    void extendLockMapsLockExpiredOn410() {
        server.respondWith(410, "{\"success\":false,\"errorMessage\":\"expired\"}");

        assertThrows(LockExpiredException.class, () -> client.extendLock("q", "L1", 30));
    }

    @Test
    void extendLockMapsLockNotFoundOn404() {
        server.respondWith(404, "{\"message\":\"not found\"}");

        assertThrows(LockNotFoundException.class, () -> client.extendLock("q", "L1", 30));
    }

    @Test
    void deadLetterMapsSessionLeaseExpired() {
        server.respondWith(410, "{\"success\":false,\"message\":\"expired\",\"errorCode\":\"SESSION_LEASE_EXPIRED\"}");

        assertThrows(SessionLeaseExpiredException.class, () -> client.deadLetter("q", "L1"));
    }

    @Test
    void acknowledgeBatchReturnsAnOutcomePerLockAndSendsTheLeaseHeader() {
        server.respondWith(200, "{\"success\":true,\"message\":\"ok\",\"itemsAcknowledged\":1,\"results\":["
                + "{\"lockId\":\"L1\",\"outcome\":\"ACKNOWLEDGED\"},{\"lockId\":\"L2\",\"outcome\":\"LOCK_EXPIRED\"}]}");

        AcknowledgeBatchResult result = client.acknowledgeBatch("q", List.of("L1", "L2"), "lease-1");

        assertEquals(new AcknowledgeBatchResult(1, List.of(
                new LockAcknowledgeResult("L1", AcknowledgeOutcome.ACKNOWLEDGED),
                new LockAcknowledgeResult("L2", AcknowledgeOutcome.LOCK_EXPIRED))), result);
        assertEquals("/queue/q/acknowledge-batch", server.lastRequest().path());
        assertEquals("lease-1", server.lastRequest().headers().get("daprmq-lease-id"));
        assertEquals("{\"lockIds\":[\"L1\",\"L2\"]}", server.lastRequest().body());
    }

    @Test
    void acknowledgeBatchMapsWholeCallErrors() {
        server.respondWith(410, "{\"success\":false,\"message\":\"gone\",\"errorCode\":\"SESSION_LEASE_EXPIRED\"}");
        assertThrows(SessionLeaseExpiredException.class, () -> client.acknowledgeBatch("q", List.of("L1")));

        server.respondWith(400, "{\"success\":false,\"message\":\"bad\",\"errorCode\":\"INVALID_LEASE_ID\"}");
        assertThrows(InvalidLeaseIdException.class, () -> client.acknowledgeBatch("q", List.of("L1")));

        server.respondWith(400, "{\"success\":false,\"message\":\"bad\",\"errorCode\":\"VALIDATION_ERROR\"}");
        assertThrows(ValidationException.class, () -> client.acknowledgeBatch("q", List.of("L1")));
    }

    @Test
    void nackReturnsTheResultAndSendsTheLeaseHeader() {
        server.respondWith(200, "{\"success\":true,\"message\":\"requeued\",\"deadLettered\":false,\"deliveryCount\":2}");

        NackResult result = client.nack("q", "L1", "lease-1");

        assertEquals(new NackResult(false, 2, null), result);
        assertEquals("/queue/q/nack", server.lastRequest().path());
        assertEquals("lease-1", server.lastRequest().headers().get("daprmq-lease-id"));
    }

    @Test
    void nackReportsDeadLetteringPastTheMaxDeliveryCount() {
        server.respondWith(200, "{\"success\":true,\"message\":\"dlq\",\"deadLettered\":true,\"deliveryCount\":11,\"dlqId\":\"q-deadletter\"}");

        NackResult result = client.nack("q", "L1");

        assertTrue(result.deadLettered());
        assertEquals("q-deadletter", result.dlqId());
    }

    @Test
    void nackMapsLockExpired() {
        server.respondWith(410, "{\"success\":false,\"message\":\"expired\",\"errorCode\":\"LOCK_EXPIRED\"}");

        assertThrows(LockExpiredException.class, () -> client.nack("q", "L1"));
    }

    @Test
    void acceptSessionReturnsNullOn204() {
        server.respondWith(204, null);

        assertNull(client.acceptSession("q"));
    }

    @Test
    void acceptSessionParsesLeaseOnSuccess() {
        server.respondWith(200, "{\"sessionId\":\"s1\",\"leaseId\":\"lease-1\",\"leaseExpiresAt\":100.5}");

        SessionLease lease = client.acceptSession("q");

        assertEquals("s1", lease.sessionId());
        assertEquals("lease-1", lease.leaseId());
    }

    @Test
    void acceptSessionMapsSessionLockedOn423() {
        server.respondWith(423, "{\"message\":\"locked\"}");

        assertThrows(SessionLockedException.class, () -> client.acceptSession("q"));
    }

    @Test
    void acceptSessionMapsSessionNotFoundOn404() {
        server.respondWith(404, "{\"message\":\"not found\"}");

        assertThrows(SessionNotFoundException.class, () -> client.acceptSession("q"));
    }

    @Test
    void acceptSessionMapsActorUnavailableOn502() {
        server.respondWith(502, "{\"message\":\"unreachable\"}");

        assertThrows(SessionActorUnavailableException.class, () -> client.acceptSession("q"));
    }

    @Test
    void renewSessionLeaseMapsInvalidLeaseId() {
        server.respondWith(400, "{\"message\":\"bad lease\"}");

        assertThrows(InvalidLeaseIdException.class, () -> client.renewSessionLease("q", "s1", "bad-lease"));
    }

    @Test
    void releaseSessionThrowsOnFailure() {
        server.respondWith(400, "{\"message\":\"bad lease\"}");

        assertThrows(InvalidLeaseIdException.class, () -> client.releaseSession("q", "s1", "bad-lease"));
    }

    @Test
    void releaseSessionSucceedsSilently() {
        server.respondWith(200, "{\"success\":true}");

        client.releaseSession("q", "s1", "lease-1");

        assertFalse(server.lastRequest().body().isEmpty());
    }

    @Test
    void enqueueSendsApplicationPropertiesOnlyWhenSet() {
        server.respondWith(200, "{\"success\":true,\"message\":\"ok\",\"itemsEnqueued\":2,\"itemsDeduplicated\":0}");

        client.enqueue("q", List.of(EnqueueItem.json(1).withApplicationProperties(Map.of("tenant", "acme")), EnqueueItem.json(2)));

        String body = server.lastRequest().body();
        assertTrue(body.contains("\"applicationProperties\":{\"tenant\":\"acme\"}"), body);
        assertEquals(1, body.split("applicationProperties", -1).length - 1, body);
    }

    @Test
    void dequeueLockedMapsEachItemsApplicationProperties() {
        server.respondWith(200, "{\"items\":["
                + "{\"payload\":\"1\",\"priority\":1,\"lockId\":\"L1\",\"lockExpiresAt\":1.0,\"applicationProperties\":{\"tenant\":\"acme\"}},"
                + "{\"payload\":\"2\",\"priority\":1,\"lockId\":\"L2\",\"lockExpiresAt\":1.0}],\"locked\":false}");

        DequeueLockedResult result = client.dequeueLocked("q", 2, 30, null);

        assertEquals(Map.of("tenant", "acme"), result.items().get(0).applicationProperties());
        assertEquals(Map.of(), result.items().get(1).applicationProperties());
    }

    @Test
    void dequeueLockedMapsEachItemsDeliveryCount() {
        server.respondWith(200, "{\"items\":[{\"payload\":\"1\",\"priority\":1,\"lockId\":\"L1\",\"lockExpiresAt\":1.0,\"deliveryCount\":3}],\"locked\":false}");

        assertEquals(3, client.dequeueLocked("q", 1, 30, null).items().get(0).deliveryCount());
    }
}
