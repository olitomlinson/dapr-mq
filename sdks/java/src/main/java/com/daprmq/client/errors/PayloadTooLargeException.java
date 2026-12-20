package com.daprmq.client.errors;

/** The payload is larger than the server accepts (HTTP 413). */
public class PayloadTooLargeException extends DaprMQException {
    public PayloadTooLargeException(String message) {
        super(message, "PAYLOAD_TOO_LARGE");
    }
}
