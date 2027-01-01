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
/// <remarks>ApplicationProperties: string key/value pairs stored and delivered with the item (keys are case-insensitive HTTP header names).</remarks>
/// <remarks>
/// The payload is Text or Bytes, exactly one, with a ContentType (application/json when null). Text is
/// sent as is and Bytes as raw bytes; each comes back in the same form. <see cref="Json"/> builds a JSON item.
/// </remarks>
public record EnqueueItemDto
{
    public string? Text { get; init; }
    public byte[]? Bytes { get; init; }
    public string? ContentType { get; init; }
    public int Priority { get; init; } = 1;
    public string? IdempotencyKey { get; init; }
    public string? SessionId { get; init; }
    public int? ExpiryTtlSeconds { get; init; }
    public DateTimeOffset? DeliverAt { get; init; }
    public IReadOnlyDictionary<string, string>? ApplicationProperties { get; init; }

    /// <summary>An item whose payload is <paramref name="value"/> serialized as JSON (camelCase), as application/json.</summary>
    public static EnqueueItemDto Json(object? value, int Priority = 1, string? IdempotencyKey = null, string? SessionId = null, int? ExpiryTtlSeconds = null,
        DateTimeOffset? DeliverAt = null, IReadOnlyDictionary<string, string>? ApplicationProperties = null) => new()
    {
        Text = JsonSerializer.Serialize(value, DeliveredPayloadExtensions.JsonOptions),
        Priority = Priority,
        IdempotencyKey = IdempotencyKey,
        SessionId = SessionId,
        ExpiryTtlSeconds = ExpiryTtlSeconds,
        DeliverAt = DeliverAt,
        ApplicationProperties = ApplicationProperties
    };
}

/// <summary>
/// ScheduleIds is parallel to the items when the call was scheduled (null otherwise); pass one to
/// CancelScheduledAsync to cancel that item before it is delivered.
/// </summary>
public record EnqueueResult(bool Success, string Message, int ItemsEnqueued, int ItemsDeduplicated, int ItemsScheduled = 0, IReadOnlyList<string>? ScheduleIds = null);

/// <summary>
/// A locked item. ExpiryAt (Unix seconds) and ExpiryTtlSeconds are the message's expiry, not the lock's;
/// OriginalExpiryTtlSeconds is set only on items from a dead-letter queue.
/// The payload is in Text or Bytes, the form it was sent in. One over the server's inline delivery cap
/// has neither: ObjectClaimToken is set, with PayloadSize, and <see cref="IDaprMQClient.OpenObjectAsync"/> fetches it.
/// </summary>
public record DequeueLockedItemDto(
    string? Text, byte[]? Bytes, int Priority, string LockId, double LockExpiresAt,
    double? ExpiryAt = null, int? ExpiryTtlSeconds = null, int? OriginalExpiryTtlSeconds = null,
    string? ObjectClaimToken = null, long? PayloadSize = null, string? ContentType = null) : IDeliveredPayload
{
    /// <summary>With ObjectClaimToken: whether the payload was sent as text rather than bytes, so the fetched bytes can be handed on in their form.</summary>
    public bool? PayloadIsText { get; init; }

    /// <summary>The producer's application properties: string key/value pairs delivered with the item. Empty if none.</summary>
    public IReadOnlyDictionary<string, string> ApplicationProperties { get; init; } = ApplicationPropertyMaps.Empty;

    /// <summary>How many times the item has been delivered, counting this delivery (1 on the first).</summary>
    public int DeliveryCount { get; init; } = 1;
}

public record DequeueLockedResult(IReadOnlyList<DequeueLockedItemDto> Items, bool Locked, string? Message);

/// <summary>A payload read as a stream, from the server or the Binary Store. Dispose it to release the connection.</summary>
public class PayloadStream : IAsyncDisposable, IDisposable
{
    public required Stream Content { get; init; }
    public required string ContentType { get; init; }

    /// <summary>The payload's size in bytes, when known.</summary>
    public long? Length { get; init; }

    internal IDisposable? Owner { get; init; }

    public void Dispose()
    {
        Content.Dispose();
        Owner?.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync();
        Owner?.Dispose();
    }

}

/// <summary>The item's fields for <see cref="IDaprMQClient.EnqueueStreamAsync"/>.</summary>
public record EnqueueStreamOptions(int Priority = 1, string? IdempotencyKey = null, string? SessionId = null, int? ExpiryTtlSeconds = null, DateTimeOffset? DeliverAt = null,
    IReadOnlyDictionary<string, string>? ApplicationProperties = null);

/// <summary>
/// A locked item from <see cref="IDaprMQClient.DequeueStreamAsync"/>, its payload streamed as Content.
/// Settle it by LockId like any locked item.
/// </summary>
public sealed class StreamedItem : PayloadStream
{
    public required int Priority { get; init; }
    public required string LockId { get; init; }
    public required double LockExpiresAt { get; init; }

    /// <summary>1 on a first delivery, 2 on the first redelivery, and so on.</summary>
    public required int DeliveryCount { get; init; }

    /// <summary>When the message expires, in Unix seconds.</summary>
    public double? ExpiryAt { get; init; }

    /// <summary>The producer's application properties: string key/value pairs delivered with the item. Empty if none.</summary>
    public IReadOnlyDictionary<string, string> ApplicationProperties { get; init; } = ApplicationPropertyMaps.Empty;
}

/// <summary>Item is null when the queue is locked (Locked is true).</summary>
public record DequeueStreamResult(StreamedItem? Item, bool Locked, string? Message);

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
public sealed record SessionDelivery : IDeliveredPayload
{
    /// <summary>The producer's application properties: string key/value pairs delivered with the item. Empty if none.</summary>
    public IReadOnlyDictionary<string, string> ApplicationProperties { get; init; } = ApplicationPropertyMaps.Empty;

    /// <summary>Set, with PayloadSize, when the payload is over the inline delivery cap: Text and Bytes are then null.</summary>
    public string? ObjectClaimToken { get; init; }
    public long? PayloadSize { get; init; }
    /// <summary>With ObjectClaimToken: whether the payload was sent as text rather than bytes, so the fetched bytes can be handed on in their form.</summary>
    public bool? PayloadIsText { get; init; }
    public string? ContentType { get; init; }

    /// <summary>The payload as a stream with its content type: fetched by its claim token, or the inline payload.</summary>
    public Func<CancellationToken, Task<PayloadStream>> OpenPayloadAsync { get; init; } = _ => throw new NotSupportedException();

    public required string SessionId { get; init; }
    public required string LockId { get; init; }
    /// <summary>The payload as text, when it was sent as text.</summary>
    public string? Text { get; init; }

    /// <summary>The payload's bytes, when it was sent as bytes.</summary>
    public byte[]? Bytes { get; init; }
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

/// <summary>What <see cref="IDaprMQClient.ConsumeSessionAsync"/> needs to outlive its stream, and callbacks from its reader.</summary>
public sealed record ConsumeSessionOptions
{
    /// <summary>
    /// Resumes a session from a stream that broke, or ended because its server was shutting down, instead
    /// of claiming one. The session must be named too. Throws <see cref="Exceptions.SessionLostException"/>
    /// if its lease has run out.
    /// </summary>
    public SessionResume? Resume { get; init; }

    /// <summary>
    /// Called once the session is claimed or resumed, with its id and the token that resumes it. The server
    /// keeps the session for this client until its lease runs out, whatever happens to the connection.
    /// </summary>
    public Action<string, string>? OnAssigned { get; init; }

    /// <summary>
    /// Called when the server has released the session because it stayed empty. A stream that ends without
    /// this, and that the caller didn't stop, was ended by a server shutting down: resume the session.
    /// </summary>
    public Action? OnDrained { get; init; }

    /// <summary>
    /// Called with the lock id when the server rejects an Ack, Nack or DeadLetter. The stream carries on.
    /// Without it, a rejection ends the stream with that exception.
    /// </summary>
    public Action<string, Exceptions.DaprMQException>? OnSettleFailed { get; init; }

    /// <summary>Winds the stream down before it's closed, so that nothing waits on the last handler. See <see cref="ConsumeStop"/>.</summary>
    public ConsumeStop? Stopping { get; init; }
}

/// <summary>
/// The token from <see cref="ConsumeSessionOptions.OnAssigned"/>, and every delivery from the earlier stream
/// that isn't known to be settled (at most 1000). They are yielded again first, and are settled through those
/// new deliveries. The server returns the session's other delivered items to their positions.
/// </summary>
public sealed record SessionResume(string Token, IReadOnlyList<SessionDelivery> Held);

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

    /// <summary>
    /// Called from the stream's reader with the lock id and a reason when an unsettled item's lock is lost:
    /// RENEWAL_LIMIT, NOT_STARTED, LOCK_NOT_FOUND or LOCK_EXPIRED. The item may be delivered again, and
    /// settling this delivery will fail. The stream carries on.
    /// </summary>
    public Action<string, string>? OnLockLost { get; init; }

    /// <summary>
    /// Unsettled deliveries from a stream that broke, or ended because its server was shutting down, to
    /// reclaim (at most 1000). The server leaves their locks to run until they expire; closing a stream
    /// returns its items at once instead. They are yielded again first, and are settled through those new
    /// deliveries. One whose lock is already gone comes back through <see cref="OnLockLost"/>.
    /// </summary>
    public IReadOnlyList<HeldLock> HeldLocks { get; init; } = [];

    /// <summary>Winds the stream down before it's closed, so that nothing waits on the last handler. See <see cref="ConsumeStop"/>.</summary>
    public ConsumeStop? Stopping { get; init; }
}

/// <summary>
/// Once <paramref name="Token"/> is cancelled, the server delivers nothing more and at once returns every
/// unsettled item except <paramref name="RunningLockIds"/>, without counting it as a delivery. The stream stays
/// open to settle the rest, until the token passed to the consume call closes it.
/// </summary>
/// <param name="RunningLockIds">The lock ids still to be settled, read when the server is told.</param>
public sealed record ConsumeStop(CancellationToken Token, Func<IReadOnlyCollection<string>> RunningLockIds);

/// <summary>
/// A delivery held from a stream that broke, and how long ago its handler started (null if it hasn't),
/// which <see cref="ConsumeOptions.MaxAutoLockRenewalDuration"/> still counts from.
/// </summary>
public sealed record HeldLock(QueueDelivery Delivery, TimeSpan? StartedAgo = null);

/// <summary>
/// One delivered, locked item from a <see cref="IDaprMQClient.ConsumeAsync"/> stream. The server
/// renews its lock until it is settled. A rejected settlement arrives later through
/// <see cref="ConsumeOptions.OnSettleFailed"/>; the task here only covers sending the frame.
/// </summary>
public sealed record QueueDelivery : IDeliveredPayload
{
    /// <summary>The producer's application properties: string key/value pairs delivered with the item. Empty if none.</summary>
    public IReadOnlyDictionary<string, string> ApplicationProperties { get; init; } = ApplicationPropertyMaps.Empty;

    /// <summary>Set, with PayloadSize, when the payload is over the inline delivery cap: Text and Bytes are then null.</summary>
    public string? ObjectClaimToken { get; init; }
    public long? PayloadSize { get; init; }
    /// <summary>With ObjectClaimToken: whether the payload was sent as text rather than bytes, so the fetched bytes can be handed on in their form.</summary>
    public bool? PayloadIsText { get; init; }
    public string? ContentType { get; init; }

    /// <summary>The payload as a stream with its content type: fetched by its claim token, or the inline payload.</summary>
    public Func<CancellationToken, Task<PayloadStream>> OpenPayloadAsync { get; init; } = _ => throw new NotSupportedException();

    public required string LockId { get; init; }
    /// <summary>The payload as text, when it was sent as text.</summary>
    public string? Text { get; init; }

    /// <summary>The payload's bytes, when it was sent as bytes.</summary>
    public byte[]? Bytes { get; init; }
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

internal static class ApplicationPropertyMaps
{
    public static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    public static IReadOnlyDictionary<string, string> From(IReadOnlyDictionary<string, string>? properties) =>
        properties is { Count: > 0 } ? properties : Empty;

    public static IReadOnlyDictionary<string, string> From(Google.Protobuf.Collections.MapField<string, string> properties) =>
        properties.Count > 0 ? new Dictionary<string, string>(properties) : Empty;
}
