package com.daprmq.client.types;

import java.time.Instant;
import java.util.Map;

/** Options for {@code DaprMQClient.enqueueStream}; start from {@link #defaults()}. */
public record EnqueueStreamOptions(int priority, String idempotencyKey, String sessionId, Integer expiryTtlSeconds,
                                   Instant deliverAt, Map<String, String> applicationProperties) {
    public EnqueueStreamOptions(int priority, String idempotencyKey, String sessionId, Integer expiryTtlSeconds,
                                Instant deliverAt) {
        this(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, null);
    }

    public static EnqueueStreamOptions defaults() {
        return new EnqueueStreamOptions(1, null, null, null, null, null);
    }

    public EnqueueStreamOptions withPriority(int priority) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    public EnqueueStreamOptions withIdempotencyKey(String idempotencyKey) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    public EnqueueStreamOptions withSessionId(String sessionId) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    public EnqueueStreamOptions withExpiryTtlSeconds(int expiryTtlSeconds) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    public EnqueueStreamOptions withDeliverAt(Instant deliverAt) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    /** Returns a copy whose properties are sent as percent-encoded {@code app-property-<key>} headers. */
    public EnqueueStreamOptions withApplicationProperties(Map<String, String> applicationProperties) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }
}
