package com.daprmq.client.types;

/** {@code locked} is true (and {@code item} null) when the queue's locks block another dequeue. */
public record DequeueStreamResult(StreamedItem item, boolean locked, String message) {
}
