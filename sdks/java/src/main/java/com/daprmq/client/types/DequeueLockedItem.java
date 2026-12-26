package com.daprmq.client.types;


import java.util.Map;

/**
 * A locked item. {@code expiry} is the message's expiry, not the lock's.
 *
 * <p>A payload too large to deliver inline arrives with {@code text} and {@code bytes} null and an
 * {@code objectClaimToken}: read it with {@code DaprMQClient.openObject}. {@code payloadSize} and
 * {@code contentType} describe it. {@code deliveryCount} is how many times the item has been delivered, counting this
 * delivery (1 on the first).
 */
public record DequeueLockedItem(String text, byte[] bytes, int priority, String lockId, double lockExpiresAt, MessageExpiry expiry,
                                String objectClaimToken, Long payloadSize, Boolean payloadIsText, String contentType,
                                Map<String, String> applicationProperties, int deliveryCount) implements DeliveredPayload {
    public DequeueLockedItem {
        applicationProperties = applicationProperties == null ? Map.of() : Map.copyOf(applicationProperties);
        contentType = contentType == null || contentType.isEmpty() ? "application/json" : contentType;
    }
}
