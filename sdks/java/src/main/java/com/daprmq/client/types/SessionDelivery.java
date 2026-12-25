package com.daprmq.client.types;


import java.util.function.Supplier;
import java.util.Map;

/**
 * One delivered, locked item from {@code DaprMQClient.consumeSession}.
 *
 * <p>There is no leaseId here - the ConsumeSession wire protocol never exposes one to the client
 * (the server tracks the lease internally and applies it when it calls Acknowledge/DeadLetter/Nack
 * on the caller's behalf), so {@link #ack()}/{@link #deadLetter()}/{@link #nack()} are the only way
 * to resolve this item.
 *
 * @param ack        Acknowledges and permanently removes this item.
 * @param deadLetter Moves this item to the dead letter queue.
 * @param nack       Returns this item to the front of the session for redelivery.
 * @param expiry     The message's expiry.
 * @param objectClaimToken Set, with {@code text} and {@code bytes} null, when the payload is too large to deliver inline.
 * @param openPayload Opens the payload as a stream: fetched by its claim token, or the inline payload.
 */
public record SessionDelivery(
        String sessionId,
        String lockId,
        String text, byte[] bytes,
        int priority,
        double lockExpiresAt,
        Runnable ack,
        Runnable deadLetter,
        Runnable nack,
        MessageExpiry expiry,
        String objectClaimToken,
        Long payloadSize,
        Boolean payloadIsText,
        String contentType,
        Supplier<PayloadStream> openPayload,
        Map<String, String> applicationProperties) implements DeliveredPayload {
    public SessionDelivery {
        applicationProperties = applicationProperties == null ? Map.of() : Map.copyOf(applicationProperties);
        contentType = contentType == null || contentType.isEmpty() ? "application/json" : contentType;
    }
}
