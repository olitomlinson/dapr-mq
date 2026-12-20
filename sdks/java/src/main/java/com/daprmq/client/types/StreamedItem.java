package com.daprmq.client.types;

import java.io.InputStream;

/**
 * One locked item from {@code DaprMQClient.dequeueStream}, with its payload as a stream. The lock
 * starts when the call returns, before the body is read. Read the payload, close the item, then
 * settle it by {@link #lockId()}.
 *
 * @param expiryAt The message's expiry (epoch seconds), when it has one.
 */
public final class StreamedItem extends PayloadStream {
    private final int priority;
    private final String lockId;
    private final double lockExpiresAt;
    private final int deliveryCount;
    private final Double expiryAt;

    public StreamedItem(InputStream content, String contentType, Long length, int priority, String lockId,
                        double lockExpiresAt, int deliveryCount, Double expiryAt) {
        super(content, contentType, length);
        this.priority = priority;
        this.lockId = lockId;
        this.lockExpiresAt = lockExpiresAt;
        this.deliveryCount = deliveryCount;
        this.expiryAt = expiryAt;
    }

    public int priority() {
        return priority;
    }

    public String lockId() {
        return lockId;
    }

    public double lockExpiresAt() {
        return lockExpiresAt;
    }

    /** 1 on a first delivery, 2 on the first redelivery, and so on. */
    public int deliveryCount() {
        return deliveryCount;
    }

    public Double expiryAt() {
        return expiryAt;
    }
}
