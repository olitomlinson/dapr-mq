using System.Text.Json;

namespace DaprMQ.Client;

/// <summary>
/// An item to enqueue. Every item in one EnqueueAsync call must have the same SessionId (or none); the
/// server rejects a call that mixes them. ExpiryTtlSeconds is the message's time to live: omitted means
/// the server's default (one year unless configured); the server rejects values below its minimum (10
/// minutes by default) or over 10 years.
/// </summary>
/// <summary>
/// An item to enqueue. DeliverAt: deliver no sooner than this time. If any item in a call has a future
/// DeliverAt, the whole call is scheduled, and its other items are delivered about a second later.
/// </summary>
public record EnqueueItemDto(object Item, int Priority = 1, string? IdempotencyKey = null, string? SessionId = null, int? ExpiryTtlSeconds = null, DateTimeOffset? DeliverAt = null);

/// <summary>
/// ScheduleIds is parallel to the items when the call was scheduled (null otherwise); pass one to
/// CancelScheduledAsync to cancel that item before it is delivered.
/// </summary>
public record EnqueueResult(bool Success, string Message, int ItemsEnqueued, int ItemsDeduplicated, int ItemsScheduled = 0, IReadOnlyList<string>? ScheduleIds = null);

/// <summary>
/// A locked item. ExpiryAt (Unix seconds) and ExpiryTtlSeconds are the message's expiry, not the lock's;
/// OriginalExpiryTtlSeconds is set only on items from a dead-letter queue.
/// </summary>
public record DequeueLockedItemDto(
    JsonElement Item, int Priority, string LockId, double LockExpiresAt,
    double? ExpiryAt = null, int? ExpiryTtlSeconds = null, int? OriginalExpiryTtlSeconds = null);

public record DequeueLockedResult(IReadOnlyList<DequeueLockedItemDto> Items, bool Locked, string? Message);

public record NackResult(bool DeadLettered, int DeliveryCount, string? DlqId);

/// <summary>
/// Result of <see cref="IDaprMQClient.AcknowledgeBatchAsync"/>: one entry per requested lock, in
/// request order.
/// </summary>
public record AcknowledgeBatchResult(int ItemsAcknowledged, IReadOnlyList<LockAcknowledgeResult> Results);

/// <summary>Outcome of one lock in a batch acknowledge; see <see cref="AcknowledgeOutcomes"/>.</summary>
public record LockAcknowledgeResult(string LockId, string Outcome);

/// <summary>Per-lock outcomes of a batch acknowledge.</summary>
public static class AcknowledgeOutcomes
{
    /// <summary>Settled by this call.</summary>
    public const string Acknowledged = "ACKNOWLEDGED";

    /// <summary>
    /// No such lock: never existed, or already settled. After the client retried a batch whose
    /// outcome was unknown, this can mean the earlier attempt acknowledged it.
    /// </summary>
    public const string LockNotFound = "LOCK_NOT_FOUND";

    /// <summary>Plain queue only: the lock's TTL passed, so the item is returning to the queue.</summary>
    public const string LockExpired = "LOCK_EXPIRED";

    /// <summary>Empty lock id.</summary>
    public const string InvalidLockId = "INVALID_LOCK_ID";
}

public record SessionLease(string SessionId, string LeaseId, double LeaseExpiresAt);

/// <summary>
/// One delivered, locked item from a <see cref="IDaprMQClient.ConsumeSessionAsync"/> stream.
/// There is no LeaseId here - the ConsumeSession wire protocol never exposes one to the client
/// (the server tracks the lease internally and applies it when it calls Acknowledge/DeadLetter
/// on the caller's behalf), so AckAsync/DeadLetterAsync/NackAsync are the only way to resolve this item.
/// </summary>
public sealed class SessionDelivery
{
    public required string SessionId { get; init; }
    public required string LockId { get; init; }
    public required JsonElement Item { get; init; }
    public required int Priority { get; init; }
    public required double LockExpiresAt { get; init; }

    /// <summary>When the message expires, in Unix seconds; null if it never does. An item still in the queue past this is never delivered.</summary>
    public double? ExpiryAt { get; init; }

    /// <summary>The time to live <see cref="ExpiryAt"/> was computed from, in seconds.</summary>
    public int? ExpiryTtlSeconds { get; init; }

    /// <summary>On an item from a dead-letter queue, the producer's original time to live in seconds; null otherwise.</summary>
    public int? OriginalExpiryTtlSeconds { get; init; }

    public required Func<CancellationToken, Task> AckAsync { get; init; }
    public required Func<CancellationToken, Task> DeadLetterAsync { get; init; }

    /// <summary>Returns the item to the front of the session for redelivery.</summary>
    public required Func<CancellationToken, Task> NackAsync { get; init; }
}

/// <summary>Options for <see cref="IDaprMQClient.ConsumeAsync"/>.</summary>
public record ConsumeOptions
{
    /// <summary>
    /// How many delivered but unsettled items to keep in flight (1-1000). Above 1, a Nack can
    /// reorder the queue: items already in flight are delivered before it comes back.
    /// </summary>
    public int PrefetchCount { get; init; } = 1;

    /// <summary>
    /// Lock TTL, sent in whole seconds rounded up (1-300). The server renews each delivered item's
    /// lock until it is settled, so this only bounds how long an item stays locked after this
    /// client disappears without closing the stream.
    /// </summary>
    public TimeSpan LockTtl { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Lets this stream hold locks while other consumers hold theirs. By default the queue serves
    /// one lock holder at a time.
    /// </summary>
    public bool AllowCompetingConsumers { get; init; }

    /// <summary>
    /// Renew only the locks of items reported started with <see cref="QueueDelivery.StartedAsync"/>,
    /// as Azure Service Bus renews only messages a handler is processing. A delivered item never
    /// reported started runs out its lock and returns to the queue, counting as a delivery. Off by
    /// default: the server renews every delivered item's lock until it is settled.
    /// </summary>
    public bool RenewOnlyStarted { get; init; }

    /// <summary>
    /// With <see cref="RenewOnlyStarted"/>: how long after an item is reported started the server stops
    /// renewing its lock, so a stuck handler can't hold it forever. Zero (the default) is no limit.
    /// Sent in whole seconds, rounded up.
    /// </summary>
    public TimeSpan MaxAutoLockRenewalDuration { get; init; }

    /// <summary>
    /// Called from the stream's reader when the server rejects an Ack, Nack or DeadLetter (for
    /// example <see cref="Exceptions.LockNotFoundException"/> once the lock was lost). The stream carries on.
    /// </summary>
    public Action<string, Exceptions.DaprMQException>? OnSettleFailed { get; init; }
}

/// <summary>
/// One delivered, locked item from a <see cref="IDaprMQClient.ConsumeAsync"/> stream. The server
/// renews its lock until it is settled. A rejected settlement arrives later through
/// <see cref="ConsumeOptions.OnSettleFailed"/>; the task here only covers sending the frame.
/// </summary>
public sealed class QueueDelivery
{
    public required string LockId { get; init; }
    public required JsonElement Item { get; init; }
    public required int Priority { get; init; }
    public required double LockExpiresAt { get; init; }

    /// <summary>1 on a first delivery, 2 on the first redelivery after a Nack or a lapsed lock, and so on.</summary>
    public required int DeliveryCount { get; init; }

    /// <summary>When the message expires, in Unix seconds; null if it never does. An item still in the queue past this is never delivered.</summary>
    public double? ExpiryAt { get; init; }

    /// <summary>The time to live <see cref="ExpiryAt"/> was computed from, in seconds.</summary>
    public int? ExpiryTtlSeconds { get; init; }

    /// <summary>On an item from a dead-letter queue, the producer's original time to live in seconds; null otherwise.</summary>
    public int? OriginalExpiryTtlSeconds { get; init; }

    /// <summary>
    /// Reports that a handler has started the item, so the server renews its lock - needed only with
    /// <see cref="ConsumeOptions.RenewOnlyStarted"/>. A lock that lapsed first comes back through
    /// <see cref="ConsumeOptions.OnSettleFailed"/> as a lock expiry.
    /// </summary>
    public Func<CancellationToken, Task> StartedAsync { get; init; } = _ => Task.CompletedTask;

    /// <summary>Permanently removes the item.</summary>
    public required Func<CancellationToken, Task> AckAsync { get; init; }

    /// <summary>
    /// Returns the item to its original position for redelivery. Counts toward the server's max
    /// delivery count, past which the item is dead-lettered.
    /// </summary>
    public required Func<CancellationToken, Task> NackAsync { get; init; }

    /// <summary>Moves the item to "{queueId}-deadletter".</summary>
    public required Func<CancellationToken, Task> DeadLetterAsync { get; init; }
}

public record DaprMQClientOptions
{
    public required Uri HttpBaseAddress { get; init; }
    public required string GrpcAddress { get; init; }
    public DaprMQRetryOptions Retry { get; init; } = new();
}

/// <summary>How calls ride out a DaprMQ that can't serve them yet (sdks/testing/RETRIES_AND_READINESS.md).</summary>
public record DaprMQRetryOptions
{
    /// <summary>
    /// How long one call may keep retrying a DaprMQ that can't serve it (also sent to the server as
    /// its retry window). Never cuts a call that was delivered short. Zero turns client retries off.
    /// </summary>
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Give each enqueued item without an IdempotencyKey a fresh one, so an enqueue whose outcome is
    /// unknown is retried safely. Costs the server one extra state write per item.
    /// </summary>
    public bool AutoIdempotencyKeys { get; init; }

    /// <summary>No attempt starts with less left: the server takes ~5 s to report it can't serve.</summary>
    internal TimeSpan MinAttemptWindow { get; init; } = TimeSpan.FromSeconds(6);

    internal TimeSpan InitialBackoff { get; init; } = TimeSpan.FromMilliseconds(100);

    internal TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(2);
}
