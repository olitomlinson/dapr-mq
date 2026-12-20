package com.daprmq.client.types;

import com.fasterxml.jackson.databind.JsonNode;

/**
 * A locked item. {@code expiry} is the message's expiry, not the lock's.
 *
 * <p>A payload too large to deliver inline arrives with {@code item} null and an
 * {@code objectClaimToken}: read it with {@code DaprMQClient.openObject}. {@code payloadSize} and
 * {@code contentType} describe it.
 */
public record DequeueLockedItem(JsonNode item, int priority, String lockId, double lockExpiresAt, MessageExpiry expiry,
                                String objectClaimToken, Long payloadSize, String contentType) {
    public DequeueLockedItem(JsonNode item, int priority, String lockId, double lockExpiresAt, MessageExpiry expiry) {
        this(item, priority, lockId, lockExpiresAt, expiry, null, null, null);
    }
}
