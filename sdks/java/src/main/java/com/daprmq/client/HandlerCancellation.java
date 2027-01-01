package com.daprmq.client;

import java.util.ArrayList;
import java.util.List;

/**
 * Tells one message's handler to stop: the message's lock was lost, so another consumer may already have it, or
 * the consumer's drain timeout ran out. A lost lock never interrupts the handler's thread, so a handler that
 * should stop early has to check this, or register a callback that cancels what it's waiting for.
 */
public final class HandlerCancellation {
    private final List<Runnable> callbacks = new ArrayList<>();
    private boolean cancelled;
    private String lockLostReason;

    HandlerCancellation() {
    }

    public synchronized boolean isCancelled() {
        return cancelled;
    }

    /**
     * Why the message's lock was lost, or {@code null} while it is held, and when the handler was cancelled by
     * the drain timeout instead. RENEWAL_LIMIT means the handler ran past the consumer's maxAutoLockRenewal,
     * STREAM_LOST that the consumer couldn't reconnect within lockTtl (for a session, leaseSeconds), and SESSION_LOST that the
     * session's lease ran out or was taken.
     */
    public synchronized String lockLostReason() {
        return lockLostReason;
    }

    /** Runs {@code callback} once cancelled, on a thread of the SDK's; straight away, on this one, if that has already happened. */
    public void onCancel(Runnable callback) {
        synchronized (this) {
            if (!cancelled) {
                callbacks.add(callback);
                return;
            }
        }
        callback.run();
    }

    /** Cancels, once. The callbacks get a thread of their own, so a slow one can't hold up the consumer. */
    synchronized void cancel(String lockLostReason) {
        if (cancelled) {
            return;
        }
        this.cancelled = true;
        this.lockLostReason = lockLostReason;
        if (callbacks.isEmpty()) {
            return;
        }
        Thread runner = new Thread(() -> callbacks.forEach(HandlerCancellation::run), "daprmq-handler-cancellation");
        runner.setDaemon(true);
        runner.start();
    }

    private static void run(Runnable callback) {
        try {
            callback.run();
        } catch (RuntimeException e) {
            Thread thread = Thread.currentThread();
            thread.getUncaughtExceptionHandler().uncaughtException(thread, e); // reported, without skipping the rest
        }
    }
}
