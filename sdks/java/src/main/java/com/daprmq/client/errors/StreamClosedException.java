package com.daprmq.client.errors;

/**
 * A {@code QueueDelivery} or {@code SessionDelivery} was settled after its stream closed or broke. Unless another
 * stream reclaims it, the server has returned the item (or will once its lock, or the session's lease, lapses), so it
 * will be redelivered.
 */
public class StreamClosedException extends DaprMQException {
    public StreamClosedException(String message) {
        super(message, "STREAM_CLOSED");
    }
}
