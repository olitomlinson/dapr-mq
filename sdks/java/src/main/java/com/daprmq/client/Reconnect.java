package com.daprmq.client;

import java.util.concurrent.TimeUnit;

/** How the consumers reconnect, shared by {@link QueueConsumer} and {@link SessionQueueConsumer}. */
final class Reconnect {
    /** How long a dead connection can go unnoticed, with margin: two 10-second keepalive waits. Anything sent before that was received. */
    static final long BREAK_NOTICED_WITHIN_NANOS = TimeUnit.SECONDS.toNanos(30);
    static final long STREAM_WORKED_AFTER_NANOS = TimeUnit.SECONDS.toNanos(10);
    static final long MAX_JITTER_MILLIS = 500;
    /** Held locks, or the session's lease, are running out, with as little as 10 seconds left when the stream breaks. */
    static final long MAX_BACKOFF_HOLDING_LOCKS_MILLIS = 5_000;
    static final long MAX_LOCK_TTL_MILLIS = 300_000; // the server's limit, for a lease too

    private Reconnect() {
    }
}
