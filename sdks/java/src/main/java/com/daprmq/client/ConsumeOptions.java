package com.daprmq.client;

import com.daprmq.client.errors.DaprMQException;
import com.daprmq.client.types.HeldLock;

import java.time.Duration;
import java.util.List;
import java.util.function.BiConsumer;

/**
 * Start from {@link #defaults()} and change what you need with the {@code with} methods.
 *
 * @param prefetchCount           How many delivered but unsettled items to keep in flight (1-1000,
 *                                default: 1). Above 1, a nack can reorder the queue.
 * @param lockTtl                 Lock time-to-live, sent in whole seconds rounded up (default: 30 s).
 *                                The server renews the locks, so this only bounds how long an item stays
 *                                locked once they are no longer renewed.
 * @param allowCompetingConsumers Let this stream hold locks while other consumers hold theirs
 *                                (default: false - one lock holder at a time).
 * @param renewOnlyStarted        Renew only the locks of items reported as {@code started()}, rather than every
 *                                delivered item's. One not started within lockTtl goes back to the queue,
 *                                counting as a delivery.
 * @param maxAutoLockRenewal      How long each lock is renewed for, from when its item was started (or
 *                                delivered). Zero (the default) is no limit.
 * @param heldLocks               Locks kept from a stream that broke, or whose server shut down, to reclaim (at most
 *                                1000). They are left to run until they expire; closing a stream returns its items
 *                                at once instead. The stream hands them out again first, and they are settled
 *                                on it. One the queue no longer holds goes to onLockLost.
 * @param onSettleFailed          Called with the lock id and error when the server rejects an ack,
 *                                nack or dead-letter. The stream carries on. May be {@code null}.
 * @param onLockLost              Called with the lock id and reason when an unsettled item's lock is lost: it may be
 *                                delivered again, and settling this delivery will fail. May be {@code null}. Both
 *                                callbacks run as the stream is iterated, on that thread.
 */
public record ConsumeOptions(
        int prefetchCount,
        Duration lockTtl,
        boolean allowCompetingConsumers,
        boolean renewOnlyStarted,
        Duration maxAutoLockRenewal,
        List<HeldLock> heldLocks,
        BiConsumer<String, DaprMQException> onSettleFailed,
        BiConsumer<String, String> onLockLost) {
    public ConsumeOptions {
        heldLocks = heldLocks == null ? List.of() : List.copyOf(heldLocks);
    }

    public static ConsumeOptions defaults() {
        return new ConsumeOptions(1, Duration.ofSeconds(30), false, false, Duration.ZERO, List.of(), null, null);
    }

    public ConsumeOptions withPrefetchCount(int prefetchCount) {
        return new ConsumeOptions(prefetchCount, lockTtl, allowCompetingConsumers, renewOnlyStarted, maxAutoLockRenewal, heldLocks, onSettleFailed, onLockLost);
    }

    public ConsumeOptions withLockTtl(Duration lockTtl) {
        return new ConsumeOptions(prefetchCount, lockTtl, allowCompetingConsumers, renewOnlyStarted, maxAutoLockRenewal, heldLocks, onSettleFailed, onLockLost);
    }

    public ConsumeOptions withAllowCompetingConsumers(boolean allowCompetingConsumers) {
        return new ConsumeOptions(prefetchCount, lockTtl, allowCompetingConsumers, renewOnlyStarted, maxAutoLockRenewal, heldLocks, onSettleFailed, onLockLost);
    }

    public ConsumeOptions withRenewOnlyStarted(boolean renewOnlyStarted) {
        return new ConsumeOptions(prefetchCount, lockTtl, allowCompetingConsumers, renewOnlyStarted, maxAutoLockRenewal, heldLocks, onSettleFailed, onLockLost);
    }

    public ConsumeOptions withMaxAutoLockRenewal(Duration maxAutoLockRenewal) {
        return new ConsumeOptions(prefetchCount, lockTtl, allowCompetingConsumers, renewOnlyStarted, maxAutoLockRenewal, heldLocks, onSettleFailed, onLockLost);
    }

    public ConsumeOptions withHeldLocks(List<HeldLock> heldLocks) {
        return new ConsumeOptions(prefetchCount, lockTtl, allowCompetingConsumers, renewOnlyStarted, maxAutoLockRenewal, heldLocks, onSettleFailed, onLockLost);
    }

    public ConsumeOptions withOnSettleFailed(BiConsumer<String, DaprMQException> onSettleFailed) {
        return new ConsumeOptions(prefetchCount, lockTtl, allowCompetingConsumers, renewOnlyStarted, maxAutoLockRenewal, heldLocks, onSettleFailed, onLockLost);
    }

    public ConsumeOptions withOnLockLost(BiConsumer<String, String> onLockLost) {
        return new ConsumeOptions(prefetchCount, lockTtl, allowCompetingConsumers, renewOnlyStarted, maxAutoLockRenewal, heldLocks, onSettleFailed, onLockLost);
    }
}
