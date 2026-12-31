package com.daprmq.client;

import org.junit.jupiter.api.Test;

import java.util.List;
import java.util.concurrent.CopyOnWriteArrayList;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertNull;
import static org.junit.jupiter.api.Assertions.assertTrue;

class HandlerCancellationTest {

    @Test
    void cancellingRunsEveryCallbackOnceWithoutBlockingTheCanceller() throws InterruptedException {
        HandlerCancellation cancellation = new HandlerCancellation();
        List<String> ran = new CopyOnWriteArrayList<>();
        CountDownLatch release = new CountDownLatch(1);
        CountDownLatch done = new CountDownLatch(1);
        cancellation.onCancel(() -> {
            try {
                release.await();
            } catch (InterruptedException e) {
                return;
            }
            ran.add("slow");
        });
        cancellation.onCancel(() -> {
            Thread.currentThread().setUncaughtExceptionHandler((t, e) -> ran.add(e.getMessage()));
            throw new IllegalStateException("bad callback");
        });
        cancellation.onCancel(() -> {
            ran.add("last");
            done.countDown();
        });
        assertFalse(cancellation.isCancelled());
        assertNull(cancellation.lockLostReason());

        cancellation.cancel("RENEWAL_LIMIT"); // returns while the first callback is still blocked
        cancellation.cancel("STREAM_LOST"); // the first reason stands, and nothing runs again
        assertTrue(cancellation.isCancelled());
        assertEquals("RENEWAL_LIMIT", cancellation.lockLostReason());
        release.countDown();

        assertTrue(done.await(2, TimeUnit.SECONDS));
        assertEquals(List.of("slow", "bad callback", "last"), ran);
    }

    @Test
    void aCallbackAddedAfterCancellingRunsAtOnceAndAShutdownHasNoLostReason() {
        HandlerCancellation cancellation = new HandlerCancellation();
        cancellation.cancel(null);
        List<Thread> ranOn = new CopyOnWriteArrayList<>();

        cancellation.onCancel(() -> ranOn.add(Thread.currentThread()));

        assertEquals(List.of(Thread.currentThread()), ranOn);
        assertTrue(cancellation.isCancelled());
        assertNull(cancellation.lockLostReason());
    }
}
