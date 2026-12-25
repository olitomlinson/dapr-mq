package com.daprmq.client;

import com.daprmq.client.types.DeliveredPayload;
import com.daprmq.client.types.MessageExpiry;
import com.daprmq.client.types.PayloadStream;

import java.util.Map;
import java.util.function.Supplier;

/**
 * @param deliveryCount 1 on a first delivery, 2 on the first redelivery, and so on.
 * @param expiry        The message's expiry.
 * @param objectClaimToken Set, with {@code text} and {@code bytes} null, when the payload is too large to deliver inline.
 * @param openPayload   Opens the payload as a stream: fetched by its claim token, or the inline payload.
 */
public record QueueMessageContext(String queueId, String lockId, String text, byte[] bytes, int priority, int deliveryCount, MessageExpiry expiry,
                                  String objectClaimToken, Long payloadSize, Boolean payloadIsText, String contentType,
                                  Supplier<PayloadStream> openPayload, Map<String, String> applicationProperties) implements DeliveredPayload {
    public QueueMessageContext {
        applicationProperties = applicationProperties == null ? Map.of() : Map.copyOf(applicationProperties);
        contentType = contentType == null || contentType.isEmpty() ? "application/json" : contentType;
    }
}
