package com.daprmq.client;

import com.daprmq.client.types.MessageExpiry;
import com.daprmq.client.types.PayloadStream;
import com.fasterxml.jackson.databind.JsonNode;

import java.util.function.Supplier;

/**
 * No leaseId here (unlike the low-level unary session API) - the ConsumeSession wire protocol
 * never exposes one to the client, since the server tracks the lease internally. See
 * {@link com.daprmq.client.types.SessionDelivery}.
 *
 * <p>{@code objectClaimToken} is set, with {@code item} null, when the payload is too large to
 * deliver inline; {@code openPayload} opens the payload as a stream either way.
 */
public record SessionMessageContext(String queueId, String sessionId, String lockId, JsonNode item, int priority, MessageExpiry expiry,
                                    String objectClaimToken, Long payloadSize, String contentType,
                                    Supplier<PayloadStream> openPayload) {
    public SessionMessageContext(String queueId, String sessionId, String lockId, JsonNode item, int priority, MessageExpiry expiry) {
        this(queueId, sessionId, lockId, item, priority, expiry, null, null, null,
                () -> PayloadStream.fromJson(item == null ? null : item.toString()));
    }
}
