package com.daprmq.client.errors;

/** The object store is full (HTTP 507). */
public class ObjectStoreFullException extends DaprMQException {
    public ObjectStoreFullException(String message) {
        super(message, "OBJECT_STORE_FULL");
    }
}
