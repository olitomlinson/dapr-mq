package com.daprmq.client.types;

import java.util.List;

/**
 * @param itemsScheduled Items scheduled for later delivery (0 when the call took the immediate path).
 * @param scheduleIds    One per item when the call was scheduled, null otherwise; pass one to
 *                       {@code cancelScheduled} to cancel that item before it is delivered.
 */
public record EnqueueResult(boolean success, String message, int itemsEnqueued, int itemsDeduplicated,
                            int itemsScheduled, List<String> scheduleIds) {
    public EnqueueResult(boolean success, String message, int itemsEnqueued, int itemsDeduplicated) {
        this(success, message, itemsEnqueued, itemsDeduplicated, 0, null);
    }
}
