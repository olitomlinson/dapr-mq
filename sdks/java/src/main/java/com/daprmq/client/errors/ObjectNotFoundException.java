package com.daprmq.client.errors;

/** The object behind a claim token no longer exists (HTTP 404). */
public class ObjectNotFoundException extends DaprMQException {
    public ObjectNotFoundException(String message) {
        super(message, "OBJECT_NOT_FOUND");
    }
}
