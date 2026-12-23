package com.daprmq.client.types;

import java.time.Instant;
import java.util.Map;

/**
 * @param item             Item payload - any Jackson-serializable value.
 * @param priority         0 = fast lane, 1 (default) = normal. Lower is processed first.
 * @param idempotencyKey   Optional client-supplied dedup key.
 * @param sessionId        Optional session id to route this item to a per-session queue actor. Every item in one
 *                         enqueue call must have the same session id (or none); the server rejects a mixed call.
 * @param expiryTtlSeconds The message's time to live. Null uses the server's default (one year unless configured);
 *                         the server rejects values below its minimum (10 minutes by default) or over 10 years.
 *                         An item still queued past its expiry is never delivered.
 * @param deliverAt        Deliver no sooner than this time. If any item in a call has a future deliverAt, the whole
 *                         call is scheduled and its other items are delivered about a second later. The item's
 *                         expiry then counts from deliverAt.
 */
public record EnqueueItem(Object item, int priority, String idempotencyKey, String sessionId, Integer expiryTtlSeconds,
                          Instant deliverAt, Map<String, String> applicationProperties) {
    public EnqueueItem(Object item, int priority, String idempotencyKey, String sessionId, Integer expiryTtlSeconds,
                       Instant deliverAt) {
        this(item, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, null);
    }

    public EnqueueItem(Object item) {
        this(item, 1, null, null, null, null);
    }

    public EnqueueItem(Object item, int priority) {
        this(item, priority, null, null, null, null);
    }

    public EnqueueItem(Object item, int priority, String idempotencyKey, String sessionId) {
        this(item, priority, idempotencyKey, sessionId, null, null);
    }

    public EnqueueItem(Object item, int priority, String idempotencyKey, String sessionId, Integer expiryTtlSeconds) {
        this(item, priority, idempotencyKey, sessionId, expiryTtlSeconds, null);
    }

    /** A copy of this item with the given time to live. */
    public EnqueueItem withExpiryTtlSeconds(int expiryTtlSeconds) {
        return new EnqueueItem(item, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    /** A copy of this item to deliver no sooner than the given time. */
    public EnqueueItem withDeliverAt(Instant deliverAt) {
        return new EnqueueItem(item, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    /** Returns a copy carrying string key/value metadata kept beside the item and returned with every delivery. */
    public EnqueueItem withApplicationProperties(Map<String, String> applicationProperties) {
        return new EnqueueItem(item, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }
}
