package com.daprmq.client.errors;

/** The object claim token has expired (HTTP 410). */
public class ObjectClaimExpiredException extends DaprMQException {
    public ObjectClaimExpiredException(String message) {
        super(message, "OBJECT_CLAIM_EXPIRED");
    }
}
