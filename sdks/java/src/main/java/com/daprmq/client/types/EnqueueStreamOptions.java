package com.daprmq.client.types;

import java.time.Instant;

/** Options for {@code DaprMQClient.enqueueStream}; start from {@link #defaults()}. */
public record EnqueueStreamOptions(int priority, String idempotencyKey, String sessionId, Integer expiryTtlSeconds,
                                   Instant deliverAt) {
    public static EnqueueStreamOptions defaults() {
        return new EnqueueStreamOptions(1, null, null, null, null);
    }

    public EnqueueStreamOptions withPriority(int priority) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt);
    }

    public EnqueueStreamOptions withIdempotencyKey(String idempotencyKey) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt);
    }

    public EnqueueStreamOptions withSessionId(String sessionId) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt);
    }

    public EnqueueStreamOptions withExpiryTtlSeconds(int expiryTtlSeconds) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt);
    }

    public EnqueueStreamOptions withDeliverAt(Instant deliverAt) {
        return new EnqueueStreamOptions(priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt);
    }
}
