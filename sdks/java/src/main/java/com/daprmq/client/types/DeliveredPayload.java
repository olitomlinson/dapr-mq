package com.daprmq.client.types;

import com.daprmq.client.errors.DaprMQException;
import com.daprmq.client.internal.Json;
import com.fasterxml.jackson.databind.JsonNode;

import java.nio.charset.StandardCharsets;

/**
 * A delivered payload, in the form it was sent: {@link #text()} for text, {@link #bytes()} for bytes,
 * with its {@link #contentType()} (application/json by default). One too large to deliver inline
 * (over 4 MiB by default) has neither: its objectClaimToken is set, and openPayload fetches it.
 */
public interface DeliveredPayload {
    /** The payload as text, when it was sent as text; null otherwise. */
    String text();

    /** The payload's raw bytes, when it was sent as bytes; null otherwise. */
    byte[] bytes();

    /** The payload's media type. */
    String contentType();

    /**
     * With a claim token: whether the payload was sent as text rather than bytes, so the fetched bytes
     * can be handed on in their form; null for an inline payload.
     */
    Boolean payloadIsText();

    /** The payload's bytes, whichever form it was sent in; empty for a claim token. */
    default byte[] payload() {
        if (bytes() != null) {
            return bytes();
        }
        return text() != null ? text().getBytes(StandardCharsets.UTF_8) : new byte[0];
    }

    /** The payload parsed as JSON, from either form. */
    default JsonNode json() {
        return decodeJson(JsonNode.class);
    }

    /** The payload read as JSON into {@code type}, from either form. */
    default <T> T decodeJson(Class<T> type) {
        try {
            return text() != null ? Json.MAPPER.readValue(text(), type) : Json.MAPPER.readValue(payload(), type);
        } catch (Exception e) {
            throw new DaprMQException("Failed to decode the payload as JSON: " + e.getMessage());
        }
    }

    /** An inline payload as a stream, with its content type. */
    static PayloadStream inline(DeliveredPayload delivered) {
        return PayloadStream.inline(delivered.payload(), delivered.contentType());
    }
}
