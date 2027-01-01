using System.Text.Json.Serialization;
namespace DaprMQ.Interfaces;

/// <summary>
/// Request model for Enqueue operation.
/// </summary>
public record EnqueueRequest
{
    /// <summary>
    /// Array of items to enqueue.
    /// </summary>
    public List<EnqueueItem> Items { get; init; } = new();
}

/// <summary>
/// Individual item in an Enqueue request.
/// </summary>
public record EnqueueItem : ITypedPayload
{
    /// <summary>The payload as text, as sent. Null when it was sent as bytes, or is offloaded to Blob.</summary>
    [JsonConverter(typeof(PayloadConverter))]
    [JsonPropertyName("p")]
    public string? Payload { get; init; }

    /// <summary>The payload's bytes, base64-encoded. Null when it was sent as text, or is offloaded to Blob.</summary>
    [JsonPropertyName("b")]
    public string? PayloadBase64 { get; init; }

    /// <summary>The payload's media type, parameters included. Null means application/json.</summary>
    [JsonPropertyName("c")]
    public string? ContentType { get; init; }

    /// <summary>
    /// Priority level (0 = highest priority, default: 1).
    /// </summary>
    [JsonPropertyName("pr")]
    public int Priority { get; init; } = 1;

    /// <summary>
    /// Optional client-supplied idempotency/deduplication key. If the destination queue has
    /// dedup enabled (the default) and this key was already used within the configured TTL
    /// window, the item is silently skipped instead of being enqueued again.
    /// </summary>
    [JsonPropertyName("ik")]
    public string? IdempotencyKey { get; init; } = null;

    /// <summary>
    /// The item's topic sequence, set only by TopicActor's relay. The subscriber queue skips an item
    /// at or below the highest one it has accepted, so a relay call resent after a timeout is harmless.
    /// Never mapped from a client request and never stored with the item.
    /// </summary>
    [JsonPropertyName("rs")]
    public long? RelaySequence { get; init; }

    /// <summary>
    /// When the item expires, in Unix seconds. Stamped by the API server; null means it never expires
    /// (only items queued before message expiry existed, or planted by tests).
    /// </summary>
    [JsonPropertyName("x")]
    public double? ExpiryAt { get; init; }

    /// <summary>The time to live ExpiryAt was computed from, in seconds.</summary>
    [JsonPropertyName("xt")]
    public int? ExpiryTtlSeconds { get; init; }

    /// <summary>
    /// The producer's time to live, kept when the item was dead-lettered and its expiry replaced by the
    /// dead-letter period. Null on an item that was never dead-lettered.
    /// </summary>
    [JsonPropertyName("ox")]
    public int? OriginalExpiryTtlSeconds { get; init; }

    /// <summary>
    /// Where the payload is stored when it was too big to keep inline; Payload and PayloadBase64 are then null. Set only
    /// by the API server, never from a request, so a producer can't point an item at someone else's blob.
    /// </summary>
    [JsonPropertyName("bl")]
    public BlobRef? Blob { get; init; }

    /// <summary>
    /// String key/value pairs the producer set, stored and delivered with the item. Like Payload they belong to the
    /// producer: DaprMQ never reads or sets a key. Null when there are none. Keys are case-insensitive.
    /// </summary>
    [JsonPropertyName("ap")]
    public IReadOnlyDictionary<string, string>? ApplicationProperties { get; init; }
}

/// <summary>
/// Sent by SessionCoordinatorActor to a session's own QueueActor instance to sync its
/// enforcement cache (ActiveSessionLeaseId/ActiveSessionLeaseExpiresAt) whenever a lease is
/// claimed or renewed. Internal, actor-to-actor only - never exposed via QueueController/gRPC.
/// </summary>
public record SetSessionLeaseRequest
{
    public required string LeaseId { get; init; }
    public required double ExpiresAt { get; init; }

    /// <summary>
    /// Set when a consumer resumes the session on a new stream: the locks it still holds. The session's
    /// other locks are on items that never reached it, so they return without counting as a delivery.
    /// </summary>
    public List<string>? HeldLockIds { get; init; }
}

public record SetSessionLeaseResponse
{
    public bool Success { get; init; }
}

/// <summary>
/// Sent by SessionCoordinatorActor to a session's own QueueActor instance, best-effort, when a
/// lease is explicitly released. Internal, actor-to-actor only - never exposed via
/// QueueController/gRPC.
/// </summary>
public record ClearSessionLeaseResponse
{
    public bool Success { get; init; }

    /// <summary>
    /// Queued plus locked items left in the session once the lease is cleared. The coordinator uses
    /// it to decide whether the session goes back on its ReadyQueue or becomes Idle.
    /// </summary>
    public long Remaining { get; init; }
}

/// <summary>
/// One session's lasting state change, as a worker's SessionActivityReporter saw it.
/// </summary>
public record SessionChange
{
    public required string SessionId { get; init; }
    public bool HasWork { get; init; }
}

/// <summary>
/// Sent by a worker's SessionActivityReporter to a SessionCoordinatorActor: the sessions hosted on
/// that worker whose has-work state changed since the reporter last told the coordinator.
/// Internal, worker-to-actor only.
/// </summary>
public record ReportSessionChangesRequest
{
    public List<SessionChange> Changes { get; init; } = new();
}

public record ReportSessionChangesResponse
{
    public bool Success { get; init; }

    /// <summary>
    /// Sessions whose Empty change arrived too soon after they were last marked Active to trust its
    /// ordering. The reporter treats them as unsent and sends their current state on its next tick.
    /// </summary>
    public List<string> Deferred { get; init; } = new();
}

/// <summary>
/// Claim exclusive ownership of one session. SessionId omitted = "any available" (server picks
/// any unclaimed, known session); SessionId provided = "targeted" (sticky routing).
/// </summary>
public record AcceptSessionRequest
{
    public string? SessionId { get; init; }
    public int LeaseSeconds { get; init; } = 30;
}

public record AcceptSessionResponse
{
    public bool Success { get; init; }
    public string? SessionId { get; init; }
    public string? LeaseId { get; init; }
    public double? LeaseExpiresAt { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Heartbeat to keep an already-claimed session lease alive.
/// </summary>
public record RenewSessionLeaseRequest
{
    public required string SessionId { get; init; }
    public required string LeaseId { get; init; }
    public int AdditionalSeconds { get; init; } = 30;
}

public record RenewSessionLeaseResponse
{
    public bool Success { get; init; }
    public double NewExpiresAt { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Explicitly give up a claimed session lease, freeing it for another consumer immediately
/// rather than waiting out the lease TTL.
/// </summary>
public record ReleaseSessionRequest
{
    public required string SessionId { get; init; }
    public required string LeaseId { get; init; }
}

public record ReleaseSessionResponse
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Moves a claimed session to its consumer's next stream, under a new lease id, so that the stream it
/// left can no longer use the session. ResumeToken is the lease id the session was claimed with.
/// </summary>
public record ResumeSessionRequest
{
    public required string SessionId { get; init; }
    public required string ResumeToken { get; init; }
    public int LeaseSeconds { get; init; } = 30;
    public List<string> HeldLockIds { get; init; } = [];
}

/// <summary>
/// Ends one lease and claims any available session, in one coordinator turn.
/// </summary>
public record ReleaseAndAcceptSessionRequest
{
    public required string SessionId { get; init; }
    public required string LeaseId { get; init; }
    public int LeaseSeconds { get; init; } = 30;
}

public record ReleaseAndAcceptSessionResponse
{
    public required ReleaseSessionResponse Release { get; init; }
    public required AcceptSessionResponse Accept { get; init; }
}

/// <summary>
/// Response model for Enqueue operation.
/// </summary>
public record EnqueueResponse
{
    /// <summary>
    /// Whether the enqueue was successful.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// Null on success. UNAVAILABLE: nothing was enqueued and a retry is safe (a session's
    /// registration backstop couldn't be armed).
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Number of items enqueued.
    /// </summary>
    public int ItemsEnqueued { get; init; }

    /// <summary>
    /// Error message if not successful.
    /// </summary>
    public string? ErrorMessage { get; init; }

    /// <summary>
    /// Number of items skipped because their IdempotencyKey was already used within the TTL
    /// window. Not an error - Success stays true, and ItemsEnqueued + ItemsDeduplicated equals
    /// the request's item count.
    /// </summary>
    public int ItemsDeduplicated { get; init; } = 0;

    /// <summary>
    /// Request indexes of the items counted in ItemsDeduplicated, so the API server can delete
    /// the blobs it uploaded for them.
    /// </summary>
    public List<int> DeduplicatedIndexes { get; init; } = new();
}

/// <summary>
/// Request model for Dequeue operation.
/// </summary>
public record DequeueRequest
{
    /// <summary>
    /// Number of items to dequeue (1-100, default: 1).
    /// </summary>
    public int Count { get; init; } = 1;

    /// <summary>
    /// Required when calling a session-scoped queue actor with an active lease synced onto it
    /// (null otherwise, e.g. an ordinary queue). Must match the current lease holder's LeaseId.
    /// </summary>
    public string? LeaseId { get; init; }
}

/// <summary>
/// Request model for DequeueLocked operation.
/// </summary>
public record DequeueLockedRequest
{
    /// <summary>
    /// Lock TTL in seconds (1-300).
    /// </summary>
    public int TtlSeconds { get; init; } = 30;

    /// <summary>
    /// Number of items to dequeue with acknowledgement (1-100, default: 1).
    /// </summary>
    public int Count { get; init; } = 1;

    /// <summary>
    /// Whether to allow competing consumers (multiple parallel locks). Default: false (legacy single-lock behavior).
    /// </summary>
    public bool AllowCompetingConsumers { get; init; } = false;

    /// <summary>
    /// Optional limit on total concurrent locks in the queue. If specified, DequeueLocked will return at most (MaxConcurrency - current LockCount) items.
    /// </summary>
    public int? MaxConcurrency { get; init; }

    /// <summary>
    /// Required when calling a session-scoped queue actor with an active lease synced onto it
    /// (null otherwise, e.g. an ordinary queue). Must match the current lease holder's LeaseId.
    /// </summary>
    public string? LeaseId { get; init; }
}

/// <summary>
/// Individual item in a Dequeue response.
/// </summary>
public record DequeueItem : ITypedPayload
{
    /// <summary>The payload as text, as sent. Null when it was sent as bytes, or is offloaded to Blob.</summary>
    [JsonConverter(typeof(PayloadConverter))]
    public string? Payload { get; init; }

    /// <summary>The payload's bytes, base64-encoded. Null when it was sent as text, or is offloaded to Blob.</summary>
    public string? PayloadBase64 { get; init; }

    /// <summary>The payload's media type, parameters included. Null means application/json.</summary>
    public string? ContentType { get; init; }

    /// <summary>
    /// Priority of the item.
    /// </summary>
    public required int Priority { get; init; }

    /// <summary>
    /// Where the payload is stored when it was too big to keep inline; Payload and PayloadBase64 are then null. Set only
    /// by the API server, never from a request, so a producer can't point an item at someone else's blob.
    /// </summary>
    public BlobRef? Blob { get; init; }

    /// <summary>See EnqueueItem.ApplicationProperties.</summary>
    public IReadOnlyDictionary<string, string>? ApplicationProperties { get; init; }

    /// <summary>
    /// When the item expires, in Unix seconds. Stamped by the API server; null means it never expires
    /// (only items queued before message expiry existed, or planted by tests).
    /// </summary>
    public double? ExpiryAt { get; init; }

    /// <summary>The time to live ExpiryAt was computed from, in seconds.</summary>
    public int? ExpiryTtlSeconds { get; init; }

    /// <summary>
    /// The producer's time to live, kept when the item was dead-lettered and its expiry replaced by the
    /// dead-letter period. Null on an item that was never dead-lettered.
    /// </summary>
    public int? OriginalExpiryTtlSeconds { get; init; }
}

/// <summary>
/// Response model for Dequeue operation.
/// </summary>
public record DequeueResponse
{
    /// <summary>
    /// Array of dequeued items (empty if queue is empty or locked).
    /// </summary>
    public List<DequeueItem> Items { get; init; } = new();

    /// <summary>
    /// Whether the queue is locked.
    /// </summary>
    public bool Locked { get; init; }

    /// <summary>
    /// Whether the queue is empty.
    /// </summary>
    public bool IsEmpty { get; init; }

    /// <summary>
    /// The turn removed ExpirySweepBatchSize expired items without reaching a live one, committed that,
    /// and returned nothing. The caller calls again straight away. Never set with Locked or IsEmpty.
    /// </summary>
    public bool ExpiredMore { get; init; }

    /// <summary>
    /// Status message.
    /// </summary>
    public string? Message { get; init; }

    /// <summary>
    /// Unix timestamp when lock expires (for locked queues).
    /// </summary>
    public double? LockExpiresAt { get; init; }

    /// <summary>
    /// Set when the request was rejected by the session-lease guard (e.g. "SESSION_LEASE_EXPIRED",
    /// "INVALID_LEASE_ID") - a session-scoped queue actor rejecting a Dequeue that didn't present a
    /// valid, currently-active LeaseId. Null for every other case, including the ordinary
    /// Locked/IsEmpty outcomes this response already had.
    /// </summary>
    public string? ErrorCode { get; init; }
}

/// <summary>
/// Individual item in a DequeueLocked response.
/// </summary>
public record DequeueLockedItem : ITypedPayload
{
    /// <summary>The payload as text, as sent. Null when it was sent as bytes, or is offloaded to Blob.</summary>
    [JsonConverter(typeof(PayloadConverter))]
    public string? Payload { get; init; }

    /// <summary>The payload's bytes, base64-encoded. Null when it was sent as text, or is offloaded to Blob.</summary>
    public string? PayloadBase64 { get; init; }

    /// <summary>The payload's media type, parameters included. Null means application/json.</summary>
    public string? ContentType { get; init; }

    /// <summary>
    /// Priority of the item.
    /// </summary>
    public required int Priority { get; init; }

    /// <summary>
    /// Lock ID for acknowledgement.
    /// </summary>
    public required string LockId { get; init; }

    /// <summary>
    /// Unix timestamp when lock expires.
    /// </summary>
    public required double LockExpiresAt { get; init; }

    /// <summary>
    /// Where the payload is stored when it was too big to keep inline; Payload and PayloadBase64 are then null. Set only
    /// by the API server, never from a request, so a producer can't point an item at someone else's blob.
    /// </summary>
    public BlobRef? Blob { get; init; }

    /// <summary>See EnqueueItem.ApplicationProperties.</summary>
    public IReadOnlyDictionary<string, string>? ApplicationProperties { get; init; }

    /// <summary>
    /// How many earlier deliveries of this item were nacked or lapsed (0 on a first delivery).
    /// </summary>
    public int DeliveryCount { get; init; }

    /// <summary>
    /// When the item expires, in Unix seconds. Stamped by the API server; null means it never expires
    /// (only items queued before message expiry existed, or planted by tests).
    /// </summary>
    public double? ExpiryAt { get; init; }

    /// <summary>The time to live ExpiryAt was computed from, in seconds.</summary>
    public int? ExpiryTtlSeconds { get; init; }

    /// <summary>
    /// The producer's time to live, kept when the item was dead-lettered and its expiry replaced by the
    /// dead-letter period. Null on an item that was never dead-lettered.
    /// </summary>
    public int? OriginalExpiryTtlSeconds { get; init; }
}

/// <summary>
/// Response model for DequeueLocked operation.
/// </summary>
public record DequeueLockedResponse
{
    /// <summary>
    /// Array of locked items (empty if queue is empty or locked).
    /// </summary>
    public List<DequeueLockedItem> Items { get; init; } = new();

    /// <summary>
    /// Whether the queue is locked.
    /// </summary>
    public bool Locked { get; init; }

    /// <summary>
    /// Whether the queue is empty.
    /// </summary>
    public bool IsEmpty { get; init; }

    /// <summary>
    /// The turn removed ExpirySweepBatchSize expired items without reaching a live one, committed that,
    /// and returned nothing. The caller calls again straight away. Never set with Locked or IsEmpty.
    /// </summary>
    public bool ExpiredMore { get; init; }

    /// <summary>
    /// Whether the MaxConcurrency limit has been reached. This is set to true when the queue has reached the maximum number of concurrent locks specified in the DequeueLocked request.
    /// </summary>
    public bool MaxConcurrencyReached { get; init; }

    /// <summary>
    /// Status message.
    /// </summary>
    public string? Message { get; init; }

    /// <summary>
    /// Set when the request was rejected by the session-lease guard (e.g. "SESSION_LEASE_EXPIRED",
    /// "INVALID_LEASE_ID") - a session-scoped queue actor rejecting a DequeueLocked that didn't
    /// present a valid, currently-active LeaseId. Null for every other case, including the
    /// ordinary Locked/IsEmpty/MaxConcurrencyReached outcomes this response already had.
    /// </summary>
    public string? ErrorCode { get; init; }

    // Legacy properties for backward compatibility (deprecated). Not serialized: they would send the first item twice.
    /// <summary>
    /// [DEPRECATED] Use Items[0].Payload. The dequeued item (as JSON string), or null if queue is empty or locked.
    /// </summary>
    [JsonIgnore]
    public string? Payload => Items.Count > 0 ? Items[0].Payload : null;

    /// <summary>
    /// [DEPRECATED] Use Items[0].Priority. Priority of the dequeued item (null if no item was dequeued).
    /// </summary>
    [JsonIgnore]
    public int? Priority => Items.Count > 0 ? Items[0].Priority : null;

    /// <summary>
    /// [DEPRECATED] Use Items[0].LockId. Lock ID for acknowledgement (if locked).
    /// </summary>
    [JsonIgnore]
    public string? LockId => Items.Count > 0 ? Items[0].LockId : null;

    /// <summary>
    /// [DEPRECATED] Use Items[0].LockExpiresAt. Unix timestamp when lock expires.
    /// </summary>
    [JsonIgnore]
    public double? LockExpiresAt => Items.Count > 0 ? Items[0].LockExpiresAt : null;
}

/// <summary>
/// Request model for Acknowledge operation.
/// </summary>
public record AcknowledgeRequest
{
    /// <summary>
    /// Lock ID to acknowledge.
    /// </summary>
    public string LockId { get; init; } = string.Empty;

    /// <summary>
    /// Required when calling a session-scoped queue actor with an active lease synced onto it
    /// (null otherwise, e.g. an ordinary queue). Must match the current lease holder's LeaseId.
    /// </summary>
    public string? LeaseId { get; init; }
}

/// <summary>
/// Response model for Acknowledge operation.
/// </summary>
public record AcknowledgeResponse
{
    /// <summary>
    /// Whether the acknowledgement was successful.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// Status message.
    /// </summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>
    /// Number of items acknowledged.
    /// </summary>
    public int ItemsAcknowledged { get; init; }

    /// <summary>
    /// Error code (if not successful).
    /// </summary>
    public string? ErrorCode { get; init; }
}

/// <summary>
/// Request model for AcknowledgeBatch operation.
/// </summary>
public record AcknowledgeBatchRequest
{
    /// <summary>
    /// Lock IDs to acknowledge (1-1000, no duplicates).
    /// </summary>
    public List<string> LockIds { get; init; } = new();

    /// <summary>
    /// Required when calling a session-scoped queue actor with an active lease synced onto it
    /// (null otherwise, e.g. an ordinary queue). Checked once for the whole batch.
    /// </summary>
    public string? LeaseId { get; init; }
}

/// <summary>
/// Outcome of one lock in an AcknowledgeBatch call.
/// </summary>
public record AcknowledgeResult
{
    public string LockId { get; init; } = string.Empty;

    /// <summary>
    /// ACKNOWLEDGED, LOCK_NOT_FOUND, LOCK_EXPIRED or INVALID_LOCK_ID.
    /// </summary>
    public string Outcome { get; init; } = string.Empty;
}

/// <summary>
/// Response model for AcknowledgeBatch operation. Success is true whenever the request was valid,
/// whatever the per-lock outcomes; ErrorCode is set only for whole-call failures.
/// </summary>
public record AcknowledgeBatchResponse
{
    public bool Success { get; init; }

    public string Message { get; init; } = string.Empty;

    /// <summary>
    /// Number of locks settled by this call.
    /// </summary>
    public int ItemsAcknowledged { get; init; }

    /// <summary>
    /// One entry per requested lock, in request order.
    /// </summary>
    public List<AcknowledgeResult> Results { get; init; } = new();

    public string? ErrorCode { get; init; }
}

/// <summary>
/// Request model for ExtendLockBatch operation.
/// </summary>
public record ExtendLockBatchRequest
{
    /// <summary>
    /// Lock IDs to extend (1-1000, no duplicates).
    /// </summary>
    public List<string> LockIds { get; init; } = new();

    /// <summary>
    /// Renews each lock to expire this many seconds from now. Unlike ExtendLock, nothing is added
    /// to the current expiry, so renewing late or twice can't drift, and a lock that already
    /// expires later is left as it is.
    /// </summary>
    public int TtlSeconds { get; init; } = 30;

    /// <summary>
    /// Required when calling a session-scoped queue actor with an active lease synced onto it
    /// (null otherwise, e.g. an ordinary queue). Checked once for the whole batch.
    /// </summary>
    public string? LeaseId { get; init; }
}

/// <summary>
/// Outcome of one lock in an ExtendLockBatch call.
/// </summary>
public record ExtendLockResult
{
    public string LockId { get; init; } = string.Empty;

    /// <summary>
    /// EXTENDED, LOCK_NOT_FOUND, LOCK_EXPIRED or INVALID_LOCK_ID.
    /// </summary>
    public string Outcome { get; init; } = string.Empty;

    /// <summary>
    /// The lock's new expiry (Unix seconds) when EXTENDED, else 0.
    /// </summary>
    public double NewExpiresAt { get; init; }
}

/// <summary>
/// Response model for ExtendLockBatch operation. Success is true whenever the request was valid,
/// whatever the per-lock outcomes; ErrorCode is set only for whole-call failures.
/// </summary>
public record ExtendLockBatchResponse
{
    public bool Success { get; init; }

    public string Message { get; init; } = string.Empty;

    /// <summary>
    /// One entry per requested lock, in request order.
    /// </summary>
    public List<ExtendLockResult> Results { get; init; } = new();

    public string? ErrorCode { get; init; }
}

/// <summary>
/// Request model for Nack operation.
/// </summary>
public record NackRequest
{
    /// <summary>
    /// Lock ID of the item to return to the queue.
    /// </summary>
    public string LockId { get; init; } = string.Empty;

    /// <summary>The item never reached a handler, so its return doesn't count as a delivery.</summary>
    public bool Undelivered { get; init; }

    /// <summary>
    /// Required when calling a session-scoped queue actor with an active lease synced onto it
    /// (null otherwise, e.g. an ordinary queue). Must match the current lease holder's LeaseId.
    /// </summary>
    public string? LeaseId { get; init; }
}

/// <summary>
/// Response model for Nack operation.
/// </summary>
public record NackResponse
{
    /// <summary>
    /// Whether the nack was successful.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// Status message.
    /// </summary>
    public string Message { get; init; } = string.Empty;

    /// <summary>
    /// Error code (if not successful).
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// True if the nack took the item past LockConfig.MaxDeliveryCount, so it was routed to the
    /// dead-letter queue instead of being returned to this one.
    /// </summary>
    public bool DeadLettered { get; init; }

    /// <summary>
    /// The item's delivery count after this nack.
    /// </summary>
    public int DeliveryCount { get; init; }

    /// <summary>
    /// Dead letter queue ID, when DeadLettered.
    /// </summary>
    public string? DlqId { get; init; }
}

/// <summary>
/// Request model for ExtendLock operation.
/// </summary>
public record ExtendLockRequest
{
    /// <summary>
    /// Lock ID to extend.
    /// </summary>
    public string LockId { get; init; } = string.Empty;

    /// <summary>
    /// Additional TTL in seconds to add to the lock.
    /// </summary>
    public int AdditionalTtlSeconds { get; init; } = 30;

    /// <summary>
    /// Required when calling a session-scoped queue actor with an active lease synced onto it
    /// (null otherwise, e.g. an ordinary queue). Must match the current lease holder's LeaseId.
    /// </summary>
    public string? LeaseId { get; init; }
}

public record UnsafeUnloadRequest
{
    /// <summary>
    /// Lock ID to extend.
    /// </summary>
    public string Lol { get; init; } = string.Empty;
}

/// <summary>
/// Request model for configuring whether a queue honors IdempotencyKey dedup on Enqueue.
/// </summary>
public record ConfigureDedupRequest
{
    public required bool Enabled { get; init; }
}

/// <summary>
/// Response model for a ConfigureDedup operation.
/// </summary>
public record ConfigureDedupResponse
{
    public bool Success { get; init; }
}

/// <summary>
/// Response model for ExtendLock operation.
/// </summary>
public record ExtendLockResponse
{
    /// <summary>
    /// Whether the lock extension was successful.
    /// </summary>
    public bool Success { get; init; }

    /// <summary>
    /// New expiration timestamp (Unix seconds) after extension.
    /// </summary>
    public double NewExpiresAt { get; init; }

    /// <summary>
    /// Error code (if not successful).
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Error message (if not successful).
    /// </summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Request model for DeadLetter operation.
/// </summary>
public record DeadLetterRequest
{
    /// <summary>
    /// Lock ID of the item to move to dead letter queue.
    /// </summary>
    public string LockId { get; init; } = string.Empty;

    /// <summary>
    /// Required when calling a session-scoped queue actor with an active lease synced onto it
    /// (null otherwise, e.g. an ordinary queue). Must match the current lease holder's LeaseId.
    /// </summary>
    public string? LeaseId { get; init; }
}

/// <summary>
/// Response model for DeadLetter operation.
/// </summary>
public record DeadLetterResponse
{
    /// <summary>
    /// Status of the operation ("SUCCESS" or "ERROR").
    /// </summary>
    public required string Status { get; init; }

    /// <summary>
    /// Error code (if Status is "ERROR").
    /// </summary>
    public string? ErrorCode { get; init; }

    /// <summary>
    /// Status message.
    /// </summary>
    public string? Message { get; init; }

    /// <summary>
    /// Dead letter queue ID where the item was moved.
    /// </summary>
    public string? DlqId { get; init; }
}

/// <summary>
/// Request model for initializing an HTTP sink actor.
/// </summary>
public record InitializeHttpSinkRequest
{
    /// <summary>
    /// HTTP endpoint URL where messages will be delivered.
    /// </summary>
    public required string Url { get; init; }

    /// <summary>
    /// Queue actor ID to poll from.
    /// </summary>
    public required string QueueActorId { get; init; }

    /// <summary>
    /// Maximum number of concurrent locks in the queue (1-100).
    /// </summary>
    public required int MaxConcurrency { get; init; }

    /// <summary>
    /// Lock TTL in seconds for DequeueLocked operations (1-300).
    /// </summary>
    public required int LockTtlSeconds { get; init; }
}

/// <summary>
/// Request model for scheduling deletion of an offloaded blob on the BlobReaperActor.
/// </summary>
public record ScheduleDeletionRequest
{
    /// <summary>
    /// The blob reference (object store key/URI) to delete.
    /// </summary>
    public required string BlobReference { get; init; }

    /// <summary>
    /// Delay in seconds before attempting deletion.
    /// </summary>
    public required int DelaySeconds { get; init; }
}

/// <summary>
/// Request model for postponing a scheduled deletion on the BlobReaperActor.
/// </summary>
public record PostponeDeletionRequest
{
    /// <summary>
    /// The blob reference (object store key/URI) whose deletion should be postponed.
    /// </summary>
    public required string BlobReference { get; init; }

    /// <summary>
    /// Delay in seconds from now to reschedule deletion to. Only applied if later than the
    /// currently scheduled deletion time.
    /// </summary>
    public required int NewDelaySeconds { get; init; }
}

/// <summary>
/// Request model for publishing items to a topic.
/// </summary>
public record PublishRequest
{
    public List<EnqueueItem> Items { get; init; } = new();
}

/// <summary>
/// Response model for a Publish operation. Async accept, not a delivery receipt.
/// </summary>
public record PublishResponse
{
    public bool Accepted { get; init; }
    public required string PublishId { get; init; }
    public required long Sequence { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Request model for subscribing to a topic. Optionally registers a push (HTTP sink) delivery
/// on the subscriber's provisioned queue in the same call - equivalent to calling Subscribe then
/// separately registering a sink via the existing queue sink endpoints.
/// </summary>
public record SubscribeRequest
{
    public required string SubscriberId { get; init; }
    public TopicHttpSinkConfig? HttpSink { get; init; }

    /// <summary>
    /// Whether this subscriber's provisioned queue should honor IdempotencyKey dedup on items
    /// relayed from the topic. Null leaves the queue's default (dedup enabled) untouched.
    /// </summary>
    public bool? DedupEnabled { get; init; }
}

/// <summary>
/// HTTP sink configuration for a topic subscription. Mirrors InitializeHttpSinkRequest, minus
/// QueueActorId - TopicActor supplies that itself from the subscription it just provisioned.
/// </summary>
public record TopicHttpSinkConfig
{
    public required string Url { get; init; }
    public int MaxConcurrency { get; init; } = 5;
    public int LockTtlSeconds { get; init; } = 30;
}

/// <summary>
/// Response model for a Subscribe operation.
/// </summary>
public record SubscribeResponse
{
    public bool Success { get; init; }
    public required string QueueActorId { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Request model for unsubscribing from a topic.
/// </summary>
public record UnsubscribeRequest
{
    public required string SubscriberId { get; init; }
}

/// <summary>
/// Response model for an Unsubscribe operation.
/// </summary>
public record UnsubscribeResponse
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Response model listing a topic's current subscribers.
/// </summary>
public record ListSubscribersResponse
{
    public List<string> SubscriberIds { get; init; } = new();
}

/// <summary>
/// Request model for reading a publish's relay status.
/// </summary>
public record GetPublishStatusRequest
{
    public required string PublishId { get; init; }
}

/// <summary>
/// Response model describing a publish's relay status across its target subscribers.
/// </summary>
public record PublishStatusResponse
{
    public bool Found { get; init; }
    public bool Complete { get; init; }
    public List<string> TargetSubscriberIds { get; init; } = new();
    public List<string> DeliveredSubscriberIds { get; init; } = new();
}

/// <summary>
/// Request model for resetting a subscriber's circuit breaker.
/// </summary>
public record ResetCircuitBreakerRequest
{
    public required string SubscriberId { get; init; }
}

/// <summary>
/// Response model for a ResetCircuitBreaker operation.
/// </summary>
public record ResetCircuitBreakerResponse
{
    public bool Success { get; init; }
    public string? ErrorCode { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Request model for reading a subscriber's circuit breaker status.
/// </summary>
public record GetCircuitBreakerStatusRequest
{
    public required string SubscriberId { get; init; }
}

/// <summary>
/// Response model describing a subscriber's circuit breaker status.
/// </summary>
public record CircuitBreakerStatusResponse
{
    public bool Found { get; init; }
    public int ConsecutiveFailures { get; init; }
    public double? FirstFailureAt { get; init; }
    public double? NextRetryAt { get; init; }
    public bool Blacklisted { get; init; }
}

/// <summary>One item handed to a ScheduleActor: the enqueue item, forwarded unchanged when due, and its due time.</summary>
public record ScheduleItem
{
    public EnqueueItem Item { get; init; } = new();

    /// <summary>Deliver no sooner than this (Unix seconds, fractional). Null or past: due at once.</summary>
    public double? DeliverAt { get; init; }
}

/// <summary>Request to a ScheduleActor: hold these items and forward them to its target when due.</summary>
public record ScheduleRequest
{
    public List<ScheduleItem> Items { get; init; } = new();

    /// <summary>The session the target belongs to, if any; it becomes the fourth part of each scheduleId.</summary>
    public string? SessionId { get; init; }
}

public record ScheduleResponse
{
    public bool Success { get; init; }

    /// <summary>Null on success. VALIDATION_ERROR for a request the actor rejects.</summary>
    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }

    /// <summary>Parallel to the request's items.</summary>
    public List<string> ScheduleIds { get; init; } = new();
}

public record CancelScheduledRequest
{
    public required string ScheduleId { get; init; }
}

public record CancelScheduledResponse
{
    public bool Success { get; init; }

    /// <summary>Null on success. SCHEDULE_NOT_FOUND: delivered, already cancelled, or never existed.</summary>
    public string? ErrorCode { get; init; }

    public string? ErrorMessage { get; init; }
}

/// <summary>
/// An entry in a ScheduleActor's per-second list. A cancelled entry stays in place as a tombstone with
/// Item cleared, so segments never shrink except from the head.
/// </summary>
public record ScheduledItem
{
    [JsonPropertyName("id")]
    public required string ScheduleId { get; init; }

    /// <summary>The requested time (Unix seconds, fractional); the second only picks the list.</summary>
    [JsonPropertyName("du")]
    public double DueAt { get; init; }

    [JsonPropertyName("i")]
    public EnqueueItem? Item { get; init; }

    [JsonPropertyName("cx")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Cancelled { get; init; }
}
