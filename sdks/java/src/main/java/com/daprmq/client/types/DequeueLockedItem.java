package com.daprmq.client.types;

import com.fasterxml.jackson.databind.JsonNode;

import java.util.Map;

/**
 * A locked item. {@code expiry} is the message's expiry, not the lock's.
 *
 * <p>A payload too large to deliver inline arrives with {@code item} null and an
 * {@code objectClaimToken}: read it with {@code DaprMQClient.openObject}. {@code payloadSize} and
 * {@code contentType} describe it. {@code deliveryCount} is how many times the item has been delivered, counting this
 * delivery (1 on the first).
 */
public record DequeueLockedItem(JsonNode item, int priority, String lockId, double lockExpiresAt, MessageExpiry expiry,
                                String objectClaimToken, Long payloadSize, String contentType,
                                Map<String, String> applicationProperties, int deliveryCount) {
    public DequeueLockedItem {
        applicationProperties = applicationProperties == null ? Map.of() : Map.copyOf(applicationProperties);
    }

    public DequeueLockedItem(JsonNode item, int priority, String lockId, double lockExpiresAt, MessageExpiry expiry,
                             String objectClaimToken, Long payloadSize, String contentType) {
        this(item, priority, lockId, lockExpiresAt, expiry, objectClaimToken, payloadSize, contentType, null, 1);
    }

    public DequeueLockedItem(JsonNode item, int priority, String lockId, double lockExpiresAt, MessageExpiry expiry) {
        this(item, priority, lockId, lockExpiresAt, expiry, null, null, null);
    }
}
