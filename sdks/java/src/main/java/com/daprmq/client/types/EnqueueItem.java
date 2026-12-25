package com.daprmq.client.types;

import com.daprmq.client.internal.Json;

import java.time.Instant;
import java.util.Map;

/**
 * One item to enqueue. Its payload is {@code text} or {@code bytes}, exactly one, with a {@code contentType}
 * (application/json when null); each comes back in the form it was sent. Build one with {@link #json},
 * {@link #text} or {@link #bytes}.
 *
 * @param text             The payload as text, sent as is.
 * @param bytes            The payload as raw bytes (base64 on the HTTP wire).
 * @param contentType      A media type, at most 255 characters; null means application/json.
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
public record EnqueueItem(String text, byte[] bytes, String contentType, int priority, String idempotencyKey, String sessionId,
                          Integer expiryTtlSeconds, Instant deliverAt, Map<String, String> applicationProperties) {

    /** An item whose payload is {@code value} serialized as JSON (Jackson), as application/json. */
    public static EnqueueItem json(Object value) {
        return json(value, 1, null, null, null, null);
    }

    public static EnqueueItem json(Object value, int priority) {
        return json(value, priority, null, null, null, null);
    }

    public static EnqueueItem json(Object value, int priority, String idempotencyKey, String sessionId) {
        return json(value, priority, idempotencyKey, sessionId, null, null);
    }

    public static EnqueueItem json(Object value, int priority, String idempotencyKey, String sessionId, Integer expiryTtlSeconds) {
        return json(value, priority, idempotencyKey, sessionId, expiryTtlSeconds, null);
    }

    public static EnqueueItem json(Object value, int priority, String idempotencyKey, String sessionId, Integer expiryTtlSeconds,
                                   Instant deliverAt) {
        return new EnqueueItem(Json.write(value), null, null, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, null);
    }

    /** An item whose payload is {@code text}, sent as is, with the given media type (null for application/json). */
    public static EnqueueItem text(String text, String contentType) {
        return new EnqueueItem(text, null, contentType, 1, null, null, null, null, null);
    }

    /** An item whose payload is raw {@code bytes}, with the given media type (null for application/json). */
    public static EnqueueItem bytes(byte[] bytes, String contentType) {
        return new EnqueueItem(null, bytes, contentType, 1, null, null, null, null, null);
    }

    /** A copy of this item with the given priority. */
    public EnqueueItem withPriority(int priority) {
        return new EnqueueItem(text, bytes, contentType, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    /** A copy of this item with the given idempotency key. */
    public EnqueueItem withIdempotencyKey(String idempotencyKey) {
        return new EnqueueItem(text, bytes, contentType, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    /** A copy of this item routed to the given session. */
    public EnqueueItem withSessionId(String sessionId) {
        return new EnqueueItem(text, bytes, contentType, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    /** A copy of this item with the given time to live. */
    public EnqueueItem withExpiryTtlSeconds(int expiryTtlSeconds) {
        return new EnqueueItem(text, bytes, contentType, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    /** A copy of this item to deliver no sooner than the given time. */
    public EnqueueItem withDeliverAt(Instant deliverAt) {
        return new EnqueueItem(text, bytes, contentType, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }

    /** Returns a copy carrying string key/value metadata kept beside the item and returned with every delivery. */
    public EnqueueItem withApplicationProperties(Map<String, String> applicationProperties) {
        return new EnqueueItem(text, bytes, contentType, priority, idempotencyKey, sessionId, expiryTtlSeconds, deliverAt, applicationProperties);
    }
}
