package com.daprmq.client;

import com.daprmq.client.types.MessageExpiry;
import com.daprmq.client.types.PayloadStream;
import com.fasterxml.jackson.databind.JsonNode;

import java.util.Map;
import java.util.function.Supplier;

/**
 * @param deliveryCount 1 on a first delivery, 2 on the first redelivery, and so on.
 * @param expiry        The message's expiry.
 * @param objectClaimToken Set, with {@code item} null, when the payload is too large to deliver inline.
 * @param openPayload   Opens the payload as a stream: fetched by its claim token, or the inline item's JSON.
 */
public record QueueMessageContext(String queueId, String lockId, JsonNode item, int priority, int deliveryCount, MessageExpiry expiry,
                                  String objectClaimToken, Long payloadSize, String contentType,
                                  Supplier<PayloadStream> openPayload, Map<String, String> applicationProperties) {
    public QueueMessageContext {
        applicationProperties = applicationProperties == null ? Map.of() : Map.copyOf(applicationProperties);
    }

    public QueueMessageContext(String queueId, String lockId, JsonNode item, int priority, int deliveryCount, MessageExpiry expiry,
                               String objectClaimToken, Long payloadSize, String contentType, Supplier<PayloadStream> openPayload) {
        this(queueId, lockId, item, priority, deliveryCount, expiry, objectClaimToken, payloadSize, contentType, openPayload, null);
    }

    public QueueMessageContext(String queueId, String lockId, JsonNode item, int priority, int deliveryCount, MessageExpiry expiry) {
        this(queueId, lockId, item, priority, deliveryCount, expiry, null, null, null,
                () -> PayloadStream.fromJson(item == null ? null : item.toString()));
    }
}
