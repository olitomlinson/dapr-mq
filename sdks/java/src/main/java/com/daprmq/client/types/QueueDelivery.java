package com.daprmq.client.types;

import com.fasterxml.jackson.databind.JsonNode;

import java.util.function.Supplier;
import java.util.Map;

/**
 * One delivered, locked item from {@code DaprMQClient.consume}. The server renews its lock until
 * it is settled. A rejected settlement arrives later through {@code ConsumeOptions.onSettleFailed};
 * the runnables here only send the frame.
 *
 * @param deliveryCount 1 on a first delivery, 2 on the first redelivery after a nack or a lapsed
 *                      lock, and so on.
 * @param ack           Acknowledges and permanently removes this item.
 * @param nack          Returns this item to its original position for redelivery (+1 delivery count).
 * @param deadLetter    Moves this item to the dead letter queue.
 * @param expiry        The message's expiry.
 * @param objectClaimToken Set, with {@code item} null, when the payload is too large to deliver inline.
 * @param openPayload   Opens the payload as a stream: fetched by its claim token, or the inline item's JSON.
 */
public record QueueDelivery(
        String lockId,
        JsonNode item,
        int priority,
        double lockExpiresAt,
        int deliveryCount,
        Runnable ack,
        Runnable nack,
        Runnable deadLetter,
        MessageExpiry expiry,
        String objectClaimToken,
        Long payloadSize,
        String contentType,
        Supplier<PayloadStream> openPayload,
        Map<String, String> applicationProperties) {
    public QueueDelivery {
        applicationProperties = applicationProperties == null ? Map.of() : Map.copyOf(applicationProperties);
    }

    public QueueDelivery(String lockId, JsonNode item, int priority, double lockExpiresAt, int deliveryCount,
                         Runnable ack, Runnable nack, Runnable deadLetter, MessageExpiry expiry, String objectClaimToken,
                         Long payloadSize, String contentType, Supplier<PayloadStream> openPayload) {
        this(lockId, item, priority, lockExpiresAt, deliveryCount, ack, nack, deadLetter, expiry, objectClaimToken, payloadSize,
                contentType, openPayload, null);
    }

    public QueueDelivery(String lockId, JsonNode item, int priority, double lockExpiresAt, int deliveryCount,
                         Runnable ack, Runnable nack, Runnable deadLetter, MessageExpiry expiry) {
        this(lockId, item, priority, lockExpiresAt, deliveryCount, ack, nack, deadLetter, expiry, null, null, null,
                () -> PayloadStream.fromJson(item == null ? null : item.toString()));
    }
}
