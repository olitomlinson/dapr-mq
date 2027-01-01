package com.daprmq.client;

import com.daprmq.client.errors.DaprMQException;
import com.daprmq.client.types.SessionDelivery;

import java.util.List;
import java.util.function.BiConsumer;

/**
 * @param sessionId                 Target a specific session id (sticky routing). {@code null} = any available.
 * @param leaseSeconds              Lease time-to-live in seconds (1-300, default: 30). The server renews this
 *                                  lease on its own schedule for as long as the stream stays open.
 * @param prefetchCount             How many delivered-but-not-yet-acked/dead-lettered items to keep in flight
 *                                  at once (default: 1). Above 1, a nack can reorder the session.
 * @param sessionIdleTimeoutSeconds Ends the stream (and releases the session) once no message has arrived
 *                                  for this long. 0 = the server default (the lease).
 * @param resumeToken               Resumes {@code sessionId}, claimed by a stream that broke or whose server shut
 *                                  down: the token from that stream's {@code onAssigned}. It stays the same however
 *                                  often the session is resumed. {@code null} = a new claim.
 * @param held                      With {@code resumeToken}: deliveries still held, or settled without knowing that
 *                                  the settlement arrived (at most 1000). The stream hands them out again first, to
 *                                  settle on it. The server returns the session's other items to their positions,
 *                                  without counting a delivery.
 * @param onAssigned                Called with the session id and resume token when the session is claimed or
 *                                  resumed. May be {@code null}.
 * @param onSettleFailed            Called with the lock id and error when the server rejects an ack, nack or
 *                                  dead-letter. The stream carries on. A
 *                                  {@link com.daprmq.client.errors.LockNotFoundException} after resuming means it was
 *                                  already settled. May be {@code null}. Both callbacks run as the stream is
 *                                  iterated, on that thread.
 */
public record ConsumeSessionOptions(
        String sessionId,
        int leaseSeconds,
        int prefetchCount,
        int sessionIdleTimeoutSeconds,
        String resumeToken,
        List<SessionDelivery> held,
        BiConsumer<String, String> onAssigned,
        BiConsumer<String, DaprMQException> onSettleFailed) {
    public ConsumeSessionOptions {
        held = held == null ? List.of() : List.copyOf(held);
    }

    public ConsumeSessionOptions(String sessionId, int leaseSeconds, int prefetchCount, int sessionIdleTimeoutSeconds) {
        this(sessionId, leaseSeconds, prefetchCount, sessionIdleTimeoutSeconds, null, List.of(), null, null);
    }

    public ConsumeSessionOptions(String sessionId, int leaseSeconds, int prefetchCount) {
        this(sessionId, leaseSeconds, prefetchCount, 0);
    }

    public static ConsumeSessionOptions defaults() {
        return new ConsumeSessionOptions(null, 30, 1);
    }

    public ConsumeSessionOptions withResume(String resumeToken, List<SessionDelivery> held) {
        return new ConsumeSessionOptions(sessionId, leaseSeconds, prefetchCount, sessionIdleTimeoutSeconds, resumeToken, held, onAssigned, onSettleFailed);
    }

    public ConsumeSessionOptions withOnAssigned(BiConsumer<String, String> onAssigned) {
        return new ConsumeSessionOptions(sessionId, leaseSeconds, prefetchCount, sessionIdleTimeoutSeconds, resumeToken, held, onAssigned, onSettleFailed);
    }

    public ConsumeSessionOptions withOnSettleFailed(BiConsumer<String, DaprMQException> onSettleFailed) {
        return new ConsumeSessionOptions(sessionId, leaseSeconds, prefetchCount, sessionIdleTimeoutSeconds, resumeToken, held, onAssigned, onSettleFailed);
    }
}
