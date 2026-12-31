package com.daprmq.client.types;


import java.util.function.Supplier;
import java.util.Map;

/**
 * One delivered, locked item from {@code DaprMQClient.consume}. The server renews its lock. A rejected settlement arrives later through {@code ConsumeOptions.onSettleFailed};
 * the runnables here only send the frame.
 *
 * @param deliveryCount 1 on a first delivery, 2 on the first redelivery after a nack or a lapsed
 *                      lock, and so on.
 * @param started       Reports that a handler has started the item, so the server renews its lock: needed only
 *                      with {@code renewOnlyStarted}.
 * @param ack           Acknowledges and permanently removes this item.
 * @param nack          Returns this item to its original position for redelivery (+1 delivery count).
 * @param deadLetter    Moves this item to the dead letter queue.
 * @param expiry        The message's expiry.
 * @param objectClaimToken Set, with {@code text} and {@code bytes} null, when the payload is too large to deliver inline.
 * @param openPayload   Opens the payload as a stream: fetched by its claim token, or the inline payload.
 */
public record QueueDelivery(
        String lockId,
        String text, byte[] bytes,
        int priority,
        double lockExpiresAt,
        int deliveryCount,
        Runnable started,
        Runnable ack,
        Runnable nack,
        Runnable deadLetter,
        MessageExpiry expiry,
        String objectClaimToken,
        Long payloadSize,
        Boolean payloadIsText,
        String contentType,
        Supplier<PayloadStream> openPayload,
        Map<String, String> applicationProperties) implements DeliveredPayload {
    public QueueDelivery {
        applicationProperties = applicationProperties == null ? Map.of() : Map.copyOf(applicationProperties);
        contentType = contentType == null || contentType.isEmpty() ? "application/json" : contentType;
    }
}
