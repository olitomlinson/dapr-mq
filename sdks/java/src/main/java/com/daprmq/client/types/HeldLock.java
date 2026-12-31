package com.daprmq.client.types;

import java.time.Duration;

/**
 * A lock kept from a stream that broke, for the next stream to reclaim.
 *
 * @param startedAgo How long ago its handler started; {@code null} if none has.
 */
public record HeldLock(QueueDelivery delivery, Duration startedAgo) {
}
