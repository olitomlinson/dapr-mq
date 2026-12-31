package com.daprmq.client;

import com.daprmq.client.types.DeliveredPayload;
import com.daprmq.client.types.MessageExpiry;
import com.daprmq.client.types.PayloadStream;

import java.util.Map;
import java.util.function.Supplier;

/**
 * No leaseId here (unlike the low-level unary session API) - the ConsumeSession wire protocol
 * never exposes one to the client, since the server tracks the lease internally. See
 * {@link com.daprmq.client.types.SessionDelivery}.
 *
 * <p>{@code objectClaimToken} is set, with {@code text} and {@code bytes} null, when the payload is too large to
 * deliver inline; {@code openPayload} opens the payload as a stream either way.
 *
 * <p>{@code cancellation} is cancelled when the session is lost, after which this message won't be settled, or when stop()
 * gives up waiting for the handler.
 */
public record SessionMessageContext(String queueId, String sessionId, String lockId, String text, byte[] bytes, int priority, MessageExpiry expiry,
                                    String objectClaimToken, Long payloadSize, Boolean payloadIsText, String contentType,
                                    Supplier<PayloadStream> openPayload, Map<String, String> applicationProperties,
                                    HandlerCancellation cancellation) implements DeliveredPayload {
    public SessionMessageContext {
        applicationProperties = applicationProperties == null ? Map.of() : Map.copyOf(applicationProperties);
        contentType = contentType == null || contentType.isEmpty() ? "application/json" : contentType;
        cancellation = cancellation == null ? new HandlerCancellation() : cancellation;
    }

    /** Why the session was lost, or {@code null} while it is held: {@link HandlerCancellation#lockLostReason()}. */
    public String lockLostReason() {
        return cancellation.lockLostReason();
    }
}
