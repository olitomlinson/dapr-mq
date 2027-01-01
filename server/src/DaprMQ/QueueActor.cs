using System.Text.Json.Serialization;
using System.Security.Cryptography;
using System.Text;
using Dapr.Actors;
using Dapr.Actors.Runtime;
using Microsoft.Extensions.Logging;
using DaprMQ.Interfaces;
using System.Runtime.CompilerServices;

namespace DaprMQ;

/// <summary>
/// Actor metadata containing configuration and queue state.
/// </summary>
public record ActorMetadata
{
    public MetadataConfig Config { get; init; } = new();
    public Dictionary<int, QueueMetadata> Queues { get; init; } = new();
    public string? ErrorMessage { get; init; }
    public int LockCount { get; init; } = 0;

    /// <summary>
    /// Enforcement cache for the currently-active session lease, synced here by
    /// SessionCoordinatorActor via SetSessionLease/ClearSessionLease. Null on a plain (non-session)
    /// queue actor, and null on a session actor whenever no lease is currently held. Checked by the
    /// guard on Dequeue/DequeueLocked/Acknowledge/ExtendLock/DeadLetter.
    /// </summary>
    public string? ActiveSessionLeaseId { get; init; }
    public double? ActiveSessionLeaseExpiresAt { get; init; }

    /// <summary>
    /// Expiry buckets that currently hold at least one outstanding lock id, each the key suffix of a
    /// "locks_exp_{bucket}" state entry. Dapr actor state has no key enumeration, so without this the
    /// sweep could not find a lock it wasn't handed the id for. Only bucket numbers are kept here -
    /// the ids themselves live in the bucket entries, so this stays small (bounded by
    /// MaxLockTtlSeconds / LockBucketWidthSeconds) even with thousands of locks outstanding, which
    /// matters because every operation reads this blob.
    ///
    /// Always empty on a session actor: its locks are scoped to the session lease rather than to a
    /// per-item expiry, so they are indexed in the single "locks_session" entry instead.
    /// </summary>
    public List<long> LockExpiryBuckets { get; init; } = new();

    /// <summary>
    /// Next value to stamp on an enqueued item, incremented once per item. Actor-wide rather than
    /// per-priority: the count-desync repair in DequeueWithPriorityAsync drops a priority's
    /// QueueMetadata outright, which would reset a counter living there and reissue numbers already
    /// in use. Sparse within any one priority as a result, which is fine - the restore only ever
    /// compares these, never indexes by them.
    /// </summary>
    public long NextSequence { get; init; } = 0;

    /// <summary>
    /// The highest EnqueueItem.RelaySequence this queue has accepted, or null if no relayed item has
    /// arrived. Relayed items at or below it are skipped. Correct only while the feeding topic's
    /// sequences never go back: deleting a topic must delete its subscriber queues.
    /// </summary>
    public long? RelayedThroughSequence { get; init; }
}

/// <summary>
/// Configuration settings for the actor.
/// </summary>
public record MetadataConfig
{
    public int SegmentSize { get; init; } = 100;
    public int BufferSegments { get; init; } = 1;
    public bool DedupEnabled { get; init; } = true;
}

/// <summary>
/// Metadata for a single priority queue.
/// </summary>
public record QueueMetadata
{
    public int HeadSegment { get; init; }
    public int TailSegment { get; init; }
    public int Count { get; init; }
    public int? HeadOffloadedSegment { get; init; }
    public int? TailOffloadedSegment { get; init; }

    /// <summary>Inline item bytes in the tail segment, as stored. Null when unknown: the next append measures it.</summary>
    public long? TailBytes { get; init; }
}

/// <summary>
/// Queue segment item containing item data.
/// </summary>
public record QueueSegmentItem : ITypedPayload
{
    [JsonConverter(typeof(PayloadConverter))]
    [JsonPropertyName("p")]
    public string? Payload { get; init; }

    /// <summary>See EnqueueItem.PayloadBase64.</summary>
    [JsonPropertyName("b")]
    public string? PayloadBase64 { get; init; }

    /// <summary>See EnqueueItem.ContentType: null for application/json.</summary>
    [JsonPropertyName("c")]
    public string? ContentType { get; init; }

    /// <summary>
    /// Monotonic position stamp, taken from ActorMetadata.NextSequence at enqueue and never
    /// reassigned - a restored item keeps the number it was given. Within a priority, queue order is
    /// Sequence order, which is what lets an expired lock's item be merged back into the exact
    /// position it left from regardless of how the expiries were batched. Required rather than
    /// defaulted: an unstamped item would silently sort equal to every other unstamped item.
    /// </summary>
    [JsonPropertyName("s")]
    public required long Sequence { get; init; }

    /// <summary>
    /// How many times this item has been handed out and then reclaimed by a lock or session-lease
    /// expiry. Never required, so a first delivery is simply the default 0. Once it exceeds
    /// LockConfig.MaxDeliveryCount the item is dead-lettered instead of requeued, which is what stops
    /// a poison message cycling forever. Note this counts *detected* lapses: expiry is swept lazily,
    /// so escalation tracks consumer activity rather than wall-clock time.
    /// </summary>
    [JsonPropertyName("d")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int DeliveryCount { get; init; }

    /// <summary>
    /// When the item expires (Unix seconds), as the API server stamped it. Null means it never expires:
    /// only items queued before message expiry existed, or planted by tests. Checked while the item
    /// waits in the queue, and again whenever it would go back into it.
    /// </summary>
    [JsonPropertyName("x")]
    public double? ExpiryAt { get; init; }

    /// <summary>The time to live ExpiryAt was computed from.</summary>
    [JsonPropertyName("xt")]
    public int? ExpiryTtlSeconds { get; init; }

    /// <summary>The producer's time to live, kept once the item is dead-lettered. Null otherwise.</summary>
    [JsonPropertyName("ox")]
    public int? OriginalExpiryTtlSeconds { get; init; }

    /// <summary>
    /// Where the payload is stored when it was offloaded; Payload and PayloadBase64 are then null. Set only by the API
    /// server. Carried through every move so the blob is deleted once the item is finished with.
    /// </summary>
    [JsonPropertyName("bl")]
    public BlobRef? Blob { get; init; }

    /// <summary>See EnqueueItem.ApplicationProperties. Carried through every move.</summary>
    [JsonPropertyName("ap")]
    public IReadOnlyDictionary<string, string>? ApplicationProperties { get; init; }
}

/// <summary>
/// Lock state for DequeueLocked operations.
/// Stores the dequeued item data along with lock metadata.
/// </summary>
public record LockState : ITypedPayload
{
    [JsonPropertyName("l")]
    public required string LockId { get; init; }
    [JsonPropertyName("ca")]
    public required double CreatedAt { get; init; }
    [JsonPropertyName("le")]
    public required double ExpiresAt { get; init; }
    [JsonPropertyName("pr")]
    public required int Priority { get; init; }
    [JsonConverter(typeof(PayloadConverter))]
    [JsonPropertyName("p")]
    public string? Payload { get; init; }

    /// <summary>See EnqueueItem.PayloadBase64.</summary>
    [JsonPropertyName("b")]
    public string? PayloadBase64 { get; init; }

    /// <summary>See EnqueueItem.ContentType: null for application/json.</summary>
    [JsonPropertyName("c")]
    public string? ContentType { get; init; }
    [JsonPropertyName("cc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CompetingConsumerMode { get; init; }  // Whether competing consumers are enabled for this lock. Not required: it is omitted from state when false.

    /// <summary>
    /// The item's QueueSegmentItem.Sequence, carried across the dequeue -> lock -> restore round trip
    /// so expiry can put it back where it came from. Not required: a lock planted directly in state
    /// (tests, repair tooling) restores ahead of everything, which is the safe direction.
    /// </summary>
    [JsonPropertyName("s")]
    public long Sequence { get; init; }

    /// <summary>
    /// Carried through from the queued item so the count survives the dequeue -> lock -> requeue round
    /// trip rather than resetting each time the item is locked. See QueueSegmentItem.DeliveryCount.
    /// </summary>
    [JsonPropertyName("d")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int DeliveryCount { get; init; }

    /// <summary>
    /// The queued item's message expiry, carried through the lock - not to be confused with ExpiresAt,
    /// the lock's own expiry. The consumer holding the lock may settle the item after it passes; it is
    /// checked again only if the item would go back into the queue. See QueueSegmentItem.ExpiryAt.
    /// </summary>
    [JsonPropertyName("x")]
    public double? ExpiryAt { get; init; }

    /// <summary>See QueueSegmentItem.ExpiryTtlSeconds.</summary>
    [JsonPropertyName("xt")]
    public int? ExpiryTtlSeconds { get; init; }

    /// <summary>See QueueSegmentItem.OriginalExpiryTtlSeconds.</summary>
    [JsonPropertyName("ox")]
    public int? OriginalExpiryTtlSeconds { get; init; }

    /// <summary>See QueueSegmentItem.Blob.</summary>
    [JsonPropertyName("bl")]
    public BlobRef? Blob { get; init; }

    /// <summary>See EnqueueItem.ApplicationProperties. Carried through every move.</summary>
    [JsonPropertyName("ap")]
    public IReadOnlyDictionary<string, string>? ApplicationProperties { get; init; }
}

/// <summary>
/// Marker written at state key "idem_{key}" (one entry per idempotency key, with a native
/// per-entry TTL) to record that an IdempotencyKey has already been used. TTL enforcement is
/// native to the state store; CreatedAt is for debugging only.
/// </summary>
public record IdempotencyMarker
{
    [JsonPropertyName("ca")]
    public required double CreatedAt { get; init; }
}

/// <summary>
/// QueueActor - A FIFO queue-based Dapr actor with priority support.
/// Implements segmented storage (100 items per segment) for scalable queue operations.
/// </summary>
public class QueueActor : DaprMQActor, IQueueActor, IRemindable
{
    private readonly IQueueActorInvoker _actorInvoker;
    private readonly IdempotencyConfig _idempotencyConfig;
    private readonly LockConfig _lockConfig;
    private readonly ICatalogRegistrar _catalogRegistrar;
    private readonly ISessionActivityReporter _sessionActivityReporter;
    private readonly SessionDirectoryConfig _sessionDirectoryConfig;
    private readonly ExpiryConfig _expiryConfig;

    internal const string RegistrationBackstopReminder = "session-registration";

    // Session actors only: a registration backstop reminder is armed and hasn't fired yet. Memory
    // only; after a crash the reminder itself survives, so at most one extra is armed.
    private bool _registrationBackstopPending;

    // The lapsed lease this activation has already told the reporter about (see AfterActorMethodAsync).
    private string? _expiredLeaseReported;

    private readonly IBlobReaperActorInvoker _blobReaperActorInvoker;
    private readonly BlobReapConfig _blobReapConfig;

    // The delivery cap and batch budget a buffered dequeue stops at (large-payload-offload.md, open question 4).
    private readonly PayloadStoreConfig _payloadConfig;

    // Blobs of items this turn finished with; their deletion is scheduled once the turn commits.
    private readonly List<BlobRef> _blobsToReap = new();

    /// <summary>
    /// Plain queue only: locks settled by this activation whose bucket index entry the sweep hasn't
    /// dropped yet. Lets the sweep drop them without a read; see RememberSettled.
    /// </summary>
    private readonly HashSet<string> _settledLocks = new();

    private const int MaxSegmentSize = PayloadStoreConfig.SegmentItems;
    private const int MinLockTtlSeconds = 1;
    private const int MaxLockTtlSeconds = 300;

    /// <summary>
    /// Granularity of the lock expiry index. Sets how many buckets a full 300s of outstanding locks
    /// can span (300/5 = 60 metadata entries at most), not how promptly a lock expires - see
    /// ExpiryBucketFor for why the floor/re-check scheme keeps expiry exact.
    /// </summary>
    private const int LockBucketWidthSeconds = 5;

    /// <summary>Index of a session actor's lease-scoped locks; see ActorMetadata.LockExpiryBuckets.</summary>
    internal const string SessionLockIndexKey = "locks_session";
    /// <summary>Matches the bulk DequeueLocked cap, so one batch settles what one bulk dequeue produced.</summary>
    private const int MaxAcknowledgeBatchSize = 1000;
    private const int LockIdLength = 11;
    private const int MaxIdempotencyKeyLength = 128;

    // Naming convention for a per-session queue actor's id: "{queueId}-session-{sessionId}".
    // A session actor recognizes its own role purely from its own Id - no wire-level field is
    // needed on Enqueue/EnqueueItem for this. Same risk class as the existing "-deadletter"/"-sink"
    // conventions: a queueId that happens to contain this marker would be misread as a session
    // actor. Accepted, not solved, consistent with those existing conventions.
    internal const string SessionActorIdMarker = "-session-";

    // Suffix of a dead-letter queue actor's id. A session queue's DLQ is
    // "{queueId}-session-{sessionId}-deadletter", so it carries the session marker too and must
    // be excluded from session self-registration - a DLQ is not a claimable session.
    internal const string DeadLetterActorIdSuffix = "-deadletter";

    private static bool IsQueueCorrupted(ActorMetadata metadata) =>
        !string.IsNullOrEmpty(metadata.ErrorMessage);

    /// <summary>True if this actor's own id marks it as a per-session queue actor.</summary>
    private bool IsSessionActor() => Id.GetId().IndexOf(SessionActorIdMarker, StringComparison.Ordinal) > 0;

    /// <summary>
    /// True if this actor is a dead-letter queue, a session queue's included. A dead-letter queue never
    /// dead-letters: explicit DeadLetter is refused, MaxDeliveryCount isn't applied, and expired items
    /// are dropped whatever DAPRMQ_DEADLETTER_ON_EXPIRY says.
    /// </summary>
    private bool IsDeadLetterQueue() => Id.GetId().EndsWith(DeadLetterActorIdSuffix, StringComparison.Ordinal);

    /// <summary>Whether an expired item is dead-lettered here rather than dropped.</summary>
    private bool DeadLettersOnExpiry => _expiryConfig.DeadLetterOnExpiry && !IsDeadLetterQueue();

    /// <summary>Whether an item past MaxDeliveryCount is dead-lettered here, rather than restored as usual.</summary>
    private bool ExceedsMaxDeliveryCount(int deliveryCount) =>
        deliveryCount > _lockConfig.MaxDeliveryCount && !IsDeadLetterQueue();

    /// <summary>
    /// The index entry a lock expiring at <paramref name="expiresAt"/> belongs to. Floor, not ceiling:
    /// the sweep treats a bucket as due from its *earliest* possible expiry and then re-checks each
    /// lock's own ExpiresAt, so a lock is never resolved late. Ceiling would hold a bucket back until
    /// every lock in it had certainly expired, delaying a short-TTL lock by up to the bucket width.
    /// </summary>
    private static long ExpiryBucketFor(double expiresAt) =>
        (long)Math.Floor(expiresAt / LockBucketWidthSeconds) * LockBucketWidthSeconds;

    internal static string ExpiryBucketKey(long bucket) => $"locks_exp_{bucket}";

    // Key formats the admin reads walk; the actor itself builds these inline.
    internal static string SegmentKey(int priority, int segment) => $"queue_{priority}_seg_{segment}";
    internal static string LockKey(string lockId) => $"{lockId}-lock";

    /// <summary>
    /// Adds lock ids to the index, staged (no save). On a session actor everything goes in the single
    /// "locks_session" entry; otherwise ids are grouped into their expiry bucket. Ids are appended in
    /// dequeue order, which is the original FIFO order, so a bulk requeue can replay them faithfully.
    /// </summary>
    private async Task<ActorMetadata> IndexLocksAsync(ActorMetadata metadata, IEnumerable<string> lockIds, double expiresAt) =>
        await IndexLocksAsync(metadata, lockIds, expiresAt, await ReadLockIndexAsync(expiresAt));

    /// <summary>
    /// The index entry that locks expiring at expiresAt are filed under: the session's list on a session
    /// actor, the expiry bucket's otherwise. Read on its own so DequeueLocked can read it before staging
    /// anything - a failed read after the dequeue would otherwise commit locks nobody can find.
    /// </summary>
    private async Task<List<string>> ReadLockIndexAsync(double expiresAt)
    {
        var existing = await StateManager.TryGetStateAsync<List<string>>(LockIndexKeyFor(expiresAt));
        return existing.HasValue ? new List<string>(existing.Value) : new List<string>();
    }

    private string LockIndexKeyFor(double expiresAt) =>
        IsSessionActor() ? SessionLockIndexKey : ExpiryBucketKey(ExpiryBucketFor(expiresAt));

    /// <summary>Stages lockIds into an index entry already read with ReadLockIndexAsync.</summary>
    private async Task<ActorMetadata> IndexLocksAsync(ActorMetadata metadata, IEnumerable<string> lockIds, double expiresAt, List<string> index)
    {
        index.AddRange(lockIds);
        await StateManager.SetStateAsync(LockIndexKeyFor(expiresAt), index);

        if (IsSessionActor())
        {
            return metadata;
        }

        long bucket = ExpiryBucketFor(expiresAt);
        if (metadata.LockExpiryBuckets.Contains(bucket))
        {
            return metadata;
        }

        var buckets = new List<long>(metadata.LockExpiryBuckets) { bucket };
        buckets.Sort();
        return metadata with { LockExpiryBuckets = buckets };
    }

    /// <summary>
    /// Records that a lock's removal has been committed, so the sweep can drop its bucket index entry
    /// without looking the lock up. That lookup is always a store read (the SDK evicts a removed key on
    /// save) and leaves a "not found" entry in the actor's cache for the rest of the activation.
    ///
    /// Call it only after the save succeeds: the sweep drops these ids unchecked, so remembering a lock
    /// that still exists would strand its item. Losing the set on deactivation is harmless - the sweep
    /// reads any id it doesn't find here. A no-op on a session actor, which prunes its own index.
    /// </summary>
    private void RememberSettled(string lockId)
    {
        if (!IsSessionActor())
        {
            _settledLocks.Add(lockId);
        }
    }

    /// <summary>
    /// Removes a lock id from a *session* actor's index, staged (no save).
    ///
    /// Deliberately not done for the bucketed (plain-queue) index. There, settling is the hot path and
    /// a bucket can hold every lock created in one TTL window - with a bulk dequeue that is thousands
    /// of ids, so rewriting the list on each settle is O(n) per ack and O(n^2) over a batch, which is
    /// enough to stall the actor. Instead the bucketed index is an over-approximation maintained
    /// solely by the sweep, which already skips ids whose lock has gone (see RememberSettled). Settling stays O(1).
    ///
    /// A session's index can't use that trick: it has no expiry bucket to age out, so under a
    /// long-lived lease it would accumulate an entry per message ever delivered. Its length is bounded
    /// by the consumer's outstanding prefetch instead, which is small, so pruning here is cheap.
    /// </summary>
    private Task DeindexSessionLockAsync(string lockId) => DeindexSessionLocksAsync([lockId]);

    /// <summary>
    /// Reads a session actor's lock index into the state manager's cache (a miss included, dotnet-sdk
    /// #1913), so a later DeindexSessionLocksAsync in the same turn doesn't go to the store. Settling
    /// paths call it before staging anything: Dapr saves what a turn staged even when the method turns
    /// a failure into an error response, so a read failing after the lock row's removal was staged
    /// would commit it without the LockCount decrement. A no-op on a plain queue, which doesn't prune.
    /// </summary>
    private async Task ReadSessionLockIndexAsync()
    {
        if (IsSessionActor())
        {
            await StateManager.TryGetStateAsync<List<string>>(SessionLockIndexKey);
        }
    }

    /// <summary>
    /// Batch form of DeindexSessionLockAsync: one rewrite of the index however many locks settle.
    /// </summary>
    private async Task DeindexSessionLocksAsync(IReadOnlyCollection<string> lockIds)
    {
        if (!IsSessionActor())
        {
            return;
        }

        var existing = await StateManager.TryGetStateAsync<List<string>>(SessionLockIndexKey);
        if (!existing.HasValue)
        {
            return;
        }

        var removing = lockIds.ToHashSet();
        var ids = new List<string>(existing.Value);
        if (ids.RemoveAll(removing.Contains) == 0)
        {
            return;
        }

        if (ids.Count == 0)
        {
            await StateManager.RemoveStateAsync(SessionLockIndexKey);
        }
        else
        {
            await StateManager.SetStateAsync(SessionLockIndexKey, ids);
        }
    }

    /// <summary>
    /// Guard for Dequeue/DequeueLocked/Acknowledge/ExtendLock/DeadLetter: if this actor is a session
    /// actor with a currently-synced lease (ActiveSessionLeaseId set), the caller must present the
    /// matching, still-valid LeaseId. A no-op (returns true) when ActiveSessionLeaseId is null -
    /// the ordinary case for a plain, non-session queue actor, and for a session actor with no
    /// lease currently synced onto it.
    /// </summary>
    private static bool TryAuthorizeSessionLease(ActorMetadata metadata, string? leaseId, out string? errorCode, out string? errorMessage)
    {
        if (metadata.ActiveSessionLeaseId == null)
        {
            errorCode = null;
            errorMessage = null;
            return true;
        }

        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (metadata.ActiveSessionLeaseExpiresAt == null || now >= metadata.ActiveSessionLeaseExpiresAt.Value)
        {
            errorCode = "SESSION_LEASE_EXPIRED";
            errorMessage = "Session lease has expired";
            return false;
        }

        if (leaseId != metadata.ActiveSessionLeaseId)
        {
            errorCode = "INVALID_LEASE_ID";
            errorMessage = "leaseId does not match the current session lease holder";
            return false;
        }

        errorCode = null;
        errorMessage = null;
        return true;
    }

    public QueueActor(
        ActorHost host,
        IQueueActorInvoker queueActorInvoker,
        IBlobReaperActorInvoker blobReaperActorInvoker,
        BlobReapConfig blobReapConfig,
        IdempotencyConfig idempotencyConfig,
        LockConfig lockConfig,
        ICatalogRegistrar catalogRegistrar,
        ISessionActivityReporter sessionActivityReporter,
        SessionDirectoryConfig sessionDirectoryConfig,
        ExpiryConfig expiryConfig,
        PayloadStoreConfig? payloadConfig = null,
        SidecarRestarts? restarts = null) : base(host, restarts)
    {
        _payloadConfig = payloadConfig ?? new PayloadStoreConfig();
        _actorInvoker = queueActorInvoker ?? throw new ArgumentNullException(nameof(queueActorInvoker));
        _blobReaperActorInvoker = blobReaperActorInvoker ?? throw new ArgumentNullException(nameof(blobReaperActorInvoker));
        _blobReapConfig = blobReapConfig ?? throw new ArgumentNullException(nameof(blobReapConfig));
        _idempotencyConfig = idempotencyConfig ?? throw new ArgumentNullException(nameof(idempotencyConfig));
        _lockConfig = lockConfig ?? throw new ArgumentNullException(nameof(lockConfig));
        _catalogRegistrar = catalogRegistrar ?? throw new ArgumentNullException(nameof(catalogRegistrar));
        _sessionActivityReporter = sessionActivityReporter ?? throw new ArgumentNullException(nameof(sessionActivityReporter));
        _sessionDirectoryConfig = sessionDirectoryConfig ?? throw new ArgumentNullException(nameof(sessionDirectoryConfig));
        _expiryConfig = expiryConfig ?? throw new ArgumentNullException(nameof(expiryConfig));
    }

    /// <summary>
    /// Validates a client-supplied IdempotencyKey before it's used as (a suffix of) an actor
    /// state key. Used raw, not hashed - bounds length to stay well under Postgres's B-tree
    /// index row-size ceiling, and rejects control characters (including NUL, which Postgres
    /// `text` columns cannot store at all).
    /// </summary>
    private static bool IsValidIdempotencyKey(string idempotencyKey)
    {
        return idempotencyKey.Length <= MaxIdempotencyKeyLength
            && !idempotencyKey.Any(char.IsControl);
    }

    /// <summary>
    /// Called when the actor is activated. Initializes metadata structure if it doesn't exist. A
    /// session actor registers with its SessionCoordinatorActor later, on its first non-empty save
    /// (see AfterActorMethodAsync), not here: activation runs before the triggering method, so
    /// there is no work yet, and not every activation is caused by an enqueue.
    /// </summary>
    protected override async Task OnActivateAsync()
    {
        // Initialize metadata structure if it doesn't exist
        var metadataExists = await StateManager.TryGetStateAsync<ActorMetadata>("metadata");
        ActorMetadata metadata;
        if (!metadataExists.HasValue)
        {
            metadata = new ActorMetadata
            {
                Config = new MetadataConfig
                {
                    SegmentSize = MaxSegmentSize,
                    BufferSegments = 1,
                    DedupEnabled = true
                },
                Queues = new Dictionary<int, QueueMetadata>(),
                LockCount = 0
            };
            await StateManager.SetStateAsync("metadata", metadata);
            await SaveStateAndReapAsync();
            Logger.LogDebug("Actor activated and metadata initialized");
        }
        else
        {
            metadata = metadataExists.Value;
            Logger.LogDebug("Actor activated with existing metadata");
        }

        // Non-blocking hand-off to the worker's CatalogRegistrar; per-session actors are skipped.
        var catalogEntry = CatalogEntry.ForQueueActorId(Id.GetId(), DateTimeOffset.UtcNow);
        if (catalogEntry != null)
        {
            _catalogRegistrar.Register(catalogEntry);
        }
    }

    protected override void ForgetMemory()
    {
        _registrationBackstopPending = false;
        _expiredLeaseReported = null;
        _settledLocks.Clear();
        _blobsToReap.Clear();
        if (TryGetSessionIdentity(out var queueId, out var sessionId))
        {
            // Another worker may have told the coordinator something else since.
            _sessionActivityReporter.ResetReported(queueId, sessionId);
        }
    }

    /// <summary>
    /// Session actors only. Registration is the worker reporter's job and isn't durable: a worker that
    /// stops before its report lands takes the report with it. So unless the coordinator has already
    /// accepted this session as Active (it then holds an entry, and its eviction pass finds any work),
    /// an enqueue first arms a one-shot reminder in the scheduler, which is durable. Returns false if
    /// it couldn't be armed, in which case the enqueue must not succeed. At most one is pending.
    /// </summary>
    private async Task<bool> TryArmRegistrationBackstopAsync(ActorMetadata metadata)
    {
        if (!TryGetSessionIdentity(out var queueId, out var sessionId) || _registrationBackstopPending)
        {
            return true;
        }

        // A lapsed lease may have been ended by the coordinator without telling this worker.
        bool leaseLapsed = metadata.ActiveSessionLeaseId != null
            && metadata.ActiveSessionLeaseExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (_sessionActivityReporter.IsReportedActive(queueId, sessionId) && !leaseLapsed)
        {
            return true;
        }

        try
        {
            await ArmRegistrationBackstopAsync();
            return true;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Could not arm the registration backstop for session {SessionId} of queue {QueueId}", sessionId, queueId);
            return false;
        }
    }

    private async Task ArmRegistrationBackstopAsync()
    {
        await RegisterReminderAsync(RegistrationBackstopReminder, null, _sessionDirectoryConfig.RegistrationBackstop, TimeSpan.FromMilliseconds(-1));
        _registrationBackstopPending = true;
    }

    /// <summary>
    /// The registration backstop. Possibly on a new worker after the old one stopped: observing the
    /// session makes this worker's reporter send it. Until the coordinator has accepted it, the
    /// backstop stays armed.
    /// </summary>
    public async Task ReceiveReminderAsync(string reminderName, byte[] state, TimeSpan dueTime, TimeSpan period)
    {
        if (reminderName != RegistrationBackstopReminder)
        {
            return;
        }

        _registrationBackstopPending = false;
        if (!TryGetSessionIdentity(out var queueId, out var sessionId) || RemainingItems(await GetMetadataAsync()) == 0)
        {
            return;
        }

        _sessionActivityReporter.Observe(queueId, sessionId, hasWork: true);
        if (!_sessionActivityReporter.IsReportedActive(queueId, sessionId))
        {
            await ArmRegistrationBackstopAsync();
        }
    }

    protected override Task OnPostActorMethodAsync(ActorMethodContext actorMethodContext) =>
        AfterActorMethodAsync(actorMethodContext.MethodName);

    /// <summary>
    /// Session actors only, after every successful method: tells the worker's reporter whether the
    /// session has work (in-process). The reporter registers a session that gets work with the
    /// SessionCoordinatorActor straight away, outside this turn, so an enqueue never waits on the
    /// coordinator (see proposals/done/async-session-registration.md).
    ///
    /// A lease end changes what the coordinator believes without a report from this worker, so the
    /// reporter's record has to follow it. On release, the coordinator marks the session Idle exactly
    /// when ClearSessionLease finds nothing left, so that is what it now believes. A lease expiry is
    /// decided without calling the session at all, so the first call that sees the lapsed lease
    /// makes the reporter resend the session's current state.
    /// </summary>
    internal async Task AfterActorMethodAsync(string methodName)
    {
        if (!TryGetSessionIdentity(out var queueId, out var sessionId))
        {
            return;
        }

        var metadata = await GetMetadataAsync();
        bool hasWork = RemainingItems(metadata) > 0;
        bool leaseEnded = methodName == nameof(ClearSessionLease);
        _sessionActivityReporter.Observe(queueId, sessionId, hasWork, reported: leaseEnded);

        if (!leaseEnded
            && metadata.ActiveSessionLeaseId is { } leaseId
            && metadata.ActiveSessionLeaseExpiresAt <= DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            && leaseId != _expiredLeaseReported)
        {
            _expiredLeaseReported = leaseId;
            _sessionActivityReporter.ResetReported(queueId, sessionId);
        }
    }

    /// <summary>
    /// Tells the reporter the session's last observed state is final before this worker stops
    /// hosting it. Every successful method has already observed the current state, so this reads
    /// nothing: during a placement rebalance daprd halts actors before acking the update, and an
    /// actor state call made from here waits on that same round until the HTTP timeout. Not
    /// guaranteed to run (a crash skips it), so nothing depends on it for correctness.
    /// </summary>
    protected override Task OnDeactivateAsync()
    {
        if (TryGetSessionIdentity(out var queueId, out var sessionId))
        {
            _sessionActivityReporter.MarkDeactivating(queueId, sessionId);
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// Splits a per-session actor id ("{queueId}-session-{sessionId}") into its parts. False for a
    /// plain queue, and for a session's dead-letter queue: a DLQ is not a claimable session, and
    /// registering it would let an any-available claim redeliver deliberately dead-lettered items.
    /// </summary>
    private bool TryGetSessionIdentity(out string queueId, out string sessionId)
    {
        queueId = sessionId = string.Empty;
        string ownId = Id.GetId();
        int markerIndex = ownId.IndexOf(SessionActorIdMarker, StringComparison.Ordinal);
        if (markerIndex <= 0 || ownId.EndsWith(DeadLetterActorIdSuffix, StringComparison.Ordinal))
        {
            return false;
        }

        queueId = ownId[..markerIndex];
        sessionId = ownId[(markerIndex + SessionActorIdMarker.Length)..];
        return sessionId.Length > 0;
    }

    /// <summary>Queued or locked items: a session abandoned mid-consumption still has work.</summary>
    private static long RemainingItems(ActorMetadata metadata) =>
        metadata.Queues.Values.Sum(q => (long)q.Count) + metadata.LockCount;

    /// <summary>
    /// Called by this actor's SessionCoordinatorActor to sync the enforcement cache used to gate
    /// Dequeue/DequeueLocked/Acknowledge/ExtendLock/DeadLetter to the current lease holder.
    /// </summary>
    public async Task<SetSessionLeaseResponse> SetSessionLease(SetSessionLeaseRequest request)
    {
        // A new consumer claiming this session is the trigger that returns a dead consumer's locked
        // items, so this must run before the incoming lease overwrites the lapsed one.
        await SweepExpiredLocksAsync();
        if (request.HeldLockIds != null)
        {
            await ReturnSessionLocksAsync(request.HeldLockIds.ToHashSet());
        }

        var metadata = await GetMetadataAsync();
        metadata = metadata with
        {
            ActiveSessionLeaseId = request.LeaseId,
            ActiveSessionLeaseExpiresAt = request.ExpiresAt
        };
        await SetMetadataAsync(metadata);
        await SaveStateAndReapAsync();
        return new SetSessionLeaseResponse { Success = true };
    }

    /// <summary>
    /// Called by this actor's SessionCoordinatorActor, best-effort, when a lease on this session
    /// is explicitly released. Reports what is left, so the coordinator can tell whether the
    /// session goes back on its ReadyQueue or becomes Idle.
    /// </summary>
    public async Task<ClearSessionLeaseResponse> ClearSessionLease()
    {
        var metadata = await GetMetadataAsync();
        metadata = metadata with
        {
            ActiveSessionLeaseId = null,
            ActiveSessionLeaseExpiresAt = null
        };
        await SetMetadataAsync(metadata);
        await SaveStateAndReapAsync();
        return new ClearSessionLeaseResponse { Success = true, Remaining = RemainingItems(metadata) };
    }

    /// <summary>
    /// Resolves locks whose TTL has lapsed, requeueing their items so they can be delivered again.
    /// Replaces the per-lock "lock-{lockId}" reminders: there is no scheduled trigger at all, so this
    /// runs at the top of the operations that could otherwise observe a stale lock (and on activation).
    ///
    /// Called before the LockCount gate in Dequeue and before the concurrency checks in DequeueLocked -
    /// that ordering is load-bearing, since a queue whose locks have all expired would otherwise keep
    /// reporting itself locked and never recover.
    ///
    /// Self-contained: it commits its own work, so callers just invoke it and then re-read metadata.
    /// Bounded by LockConfig.SweepBatchSize lock reads so one operation can't stall behind a huge
    /// backlog; the next operation resumes with the ids this one didn't reach.
    /// </summary>
    private async Task SweepExpiredLocksAsync()
    {
        // Session actors don't expire locks per item - their locks are scoped to the session lease
        // and are resolved in bulk when that lapses.
        if (IsSessionActor())
        {
            await ReclaimLapsedSessionLocksAsync();
            return;
        }

        var metadata = await GetMetadataAsync();
        if (metadata.LockExpiryBuckets.Count == 0)
        {
            return; // fast path: nothing outstanding, and no extra state read to discover that
        }

        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Oldest first, so a backlog capped by SweepBatchSize still drains in expiry order.
        var dueBuckets = metadata.LockExpiryBuckets.Where(b => now >= b).OrderBy(b => b).ToList();
        if (dueBuckets.Count == 0)
        {
            return;
        }

        int budget = Math.Max(1, _lockConfig.SweepBatchSize);

        // Collected across every due bucket and restored in one merge at the end, rather than put
        // back one at a time: RestoreInOrderInternal rewrites the head segment, so doing it per item
        // would rewrite it once per lock for no gain.
        // Nothing is staged until every due lock has been read: the restore may commit more than once.
        var restored = new List<LapsedLock>();
        var dropped = new List<(string LockId, BlobRef? Blob)>();
        var bucketUpdates = new List<(string Key, List<string> Ids)>();
        var expiredToDeadLetter = new List<(string LockId, LockState Lock)>();
        var deadLettered = new List<string>();
        var emptiedBuckets = new List<long>();

        foreach (var bucket in dueBuckets)
        {
            if (budget <= 0)
            {
                break;
            }

            string bucketKey = ExpiryBucketKey(bucket);
            var bucketState = await StateManager.TryGetStateAsync<List<string>>(bucketKey);
            if (!bucketState.HasValue)
            {
                emptiedBuckets.Add(bucket); // index entry with no backing list - drop it
                continue;
            }

            var survivors = new List<string>();
            var unread = new List<string>();
            var ids = bucketState.Value;

            foreach (var lockId in ids)
            {
                // Known to be gone, so there is nothing to read and nothing to charge to the budget.
                if (_settledLocks.Remove(lockId))
                {
                    continue;
                }

                if (budget <= 0)
                {
                    // Out of budget: every id that needs a read stays for the next operation, ahead
                    // of the survivors so that operation starts where this one stopped.
                    unread.Add(lockId);
                    continue;
                }

                // Every read counts, not just a restore: a lock settled by an earlier activation still
                // has to be looked up, and without this one sweep could read a whole bucket of them.
                budget--;

                var lockState = await StateManager.TryGetStateAsync<LockState>($"{lockId}-lock");
                if (!lockState.HasValue)
                {
                    continue; // already acknowledged/dead-lettered; drop the stale index entry
                }

                // A bucket is due from its earliest possible expiry, so it can hold locks that have
                // not lapsed yet (and locks extended into a later expiry). Check each one.
                if (now < lockState.Value.ExpiresAt)
                {
                    // An extended lock: ExtendLock filed it under its new bucket and left this entry
                    // behind, so once that bucket is indexed the entry here is only a duplicate.
                    long ownBucket = ExpiryBucketFor(lockState.Value.ExpiresAt);
                    if (ownBucket != bucket && metadata.LockExpiryBuckets.Contains(ownBucket))
                    {
                        continue;
                    }

                    survivors.Add(lockId);
                    continue;
                }

                // Going back into the queue is where message expiry is checked again. An expired item
                // is removed rather than restored, and the lapse isn't counted as a delivery.
                if (IsExpired(lockState.Value.ExpiryAt, now))
                {
                    if (DeadLettersOnExpiry)
                    {
                        // Left indexed and counted until the dead-letter call below succeeds.
                        survivors.Add(lockId);
                        expiredToDeadLetter.Add((lockId, lockState.Value));
                        continue;
                    }

                    dropped.Add((lockId, lockState.Value.Blob));
                    continue;
                }

                int deliveryCount = lockState.Value.DeliveryCount + 1;
                if (ExceedsMaxDeliveryCount(deliveryCount))
                {
                    // Left in state, indexed and counted - dead-lettering reaches another actor, so it
                    // runs after this sweep's local commit, and only its success releases the lock. If
                    // it fails, the index entry is what lets a later sweep find the lock again.
                    survivors.Add(lockId);
                    deadLettered.Add(lockId);
                    continue;
                }

                restored.Add(new LapsedLock(lockId, ReclaimedItem(lockState.Value, deliveryCount), lockState.Value.Priority));
            }

            survivors.InsertRange(0, unread);
            if (survivors.Count == 0)
            {
                bucketUpdates.Add((bucketKey, survivors));
                emptiedBuckets.Add(bucket);
            }
            else if (!survivors.SequenceEqual(ids))
            {
                bucketUpdates.Add((bucketKey, survivors));
            }
        }

        await RestoreLapsedLocksAsync(restored);

        foreach (var (key, ids) in bucketUpdates)
        {
            if (ids.Count == 0)
            {
                await StateManager.RemoveStateAsync(key);
            }
            else
            {
                await StateManager.SetStateAsync(key, ids);
            }
        }

        int expired = await DeadLetterExpiredLocksAsync(expiredToDeadLetter) + await DropExpiredLocksAsync(dropped);

        // Skipped when nothing local changed - but dead-lettering below still runs.
        if (restored.Count > 0 || expired > 0 || bucketUpdates.Count > 0 || emptiedBuckets.Count > 0)
        {
            // Re-read: the restore staged queue/metadata updates of its own.
            metadata = await GetMetadataAsync();
            await SetMetadataAsync(metadata with
            {
                LockCount = Math.Max(0, metadata.LockCount - expired),
                LockExpiryBuckets = metadata.LockExpiryBuckets.Where(b => !emptiedBuckets.Contains(b)).ToList()
            });
            await SaveStateAndReapAsync();
        }

        // Cross-actor, so kept out of the batch above and committed per item - see
        // DeadLetterExpiredLockAsync.
        foreach (var lockId in deadLettered)
        {
            var lockState = await StateManager.TryGetStateAsync<LockState>($"{lockId}-lock");
            if (lockState.HasValue)
            {
                await DeadLetterExpiredLockAsync(lockId, lockState.Value);
            }
        }
    }

    /// <summary>
    /// Returns every outstanding lock held by this session to the queue, in one batch, once the
    /// session lease has lapsed. This is the session equivalent of per-item expiry: the lease is the
    /// only authority, mirroring Azure Service Bus where the session lock is "an umbrella for the
    /// message locks" and individual messages are never renewed.
    ///
    /// Self-healing by design. The coordinator's lease-expiry reminder only deletes its own record and
    /// never notifies this actor, and ClearSessionLease is best-effort, so the session actor decides
    /// for itself by comparing the synced expiry against now. A cold session actor resolves on its next
    /// activation - which is whenever someone actually wants the items.
    /// </summary>
    private async Task ReclaimLapsedSessionLocksAsync()
    {
        var metadata = await GetMetadataAsync();
        if (metadata.LockCount == 0)
        {
            return;
        }

        // A lease that is still live keeps its locks, however old their nominal ExpiresAt is.
        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        bool leaseLive = metadata.ActiveSessionLeaseId != null
            && metadata.ActiveSessionLeaseExpiresAt.HasValue
            && now < metadata.ActiveSessionLeaseExpiresAt.Value;
        if (leaseLive)
        {
            return;
        }

        await ReturnSessionLocksAsync(held: null);
    }

    /// <summary>
    /// Returns this session's locked items to the front. Null <paramref name="held"/> is a lapsed lease: every
    /// lock, each counted as a delivery. Otherwise a consumer is resuming the session: every lock it doesn't
    /// hold, uncounted, as the item was lost on its way to the consumer.
    /// </summary>
    private async Task ReturnSessionLocksAsync(HashSet<string>? held)
    {
        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var indexState = await StateManager.TryGetStateAsync<List<string>>(SessionLockIndexKey);
        if (!indexState.HasValue || indexState.Value.Count == 0)
        {
            return;
        }

        // Nothing is staged until every lock has been read: the restore may commit more than once.
        var restored = new List<LapsedLock>();
        var dropped = new List<(string LockId, BlobRef? Blob)>();
        var expiredToDeadLetter = new List<(string LockId, LockState Lock)>();
        var deadLettered = new List<string>();
        var kept = new List<string>();

        foreach (var lockId in indexState.Value)
        {
            if (held?.Contains(lockId) == true)
            {
                kept.Add(lockId);
                continue;
            }

            var lockState = await StateManager.TryGetStateAsync<LockState>($"{lockId}-lock");
            if (!lockState.HasValue)
            {
                continue;
            }

            // Expired items are removed rather than restored; see SweepExpiredLocksAsync.
            if (IsExpired(lockState.Value.ExpiryAt, now))
            {
                if (DeadLettersOnExpiry)
                {
                    expiredToDeadLetter.Add((lockId, lockState.Value));
                }
                else
                {
                    dropped.Add((lockId, lockState.Value.Blob));
                }
                continue;
            }

            int deliveryCount = lockState.Value.DeliveryCount + (held == null ? 1 : 0);
            if (ExceedsMaxDeliveryCount(deliveryCount))
            {
                deadLettered.Add(lockId);
                continue;
            }

            restored.Add(new LapsedLock(lockId, ReclaimedItem(lockState.Value, deliveryCount), lockState.Value.Priority));
        }

        await RestoreLapsedLocksAsync(restored);

        int expiredDeadLettered = await DeadLetterExpiredLocksAsync(expiredToDeadLetter);
        int removed = expiredDeadLettered + await DropExpiredLocksAsync(dropped);

        // Locks still awaiting dead-lettering stay indexed and counted, so a failed DLQ enqueue
        // leaves them for the next reclaim rather than orphaning them.
        var indexed = new List<string>(kept);
        indexed.AddRange(deadLettered);
        indexed.AddRange(expiredToDeadLetter.Skip(expiredDeadLettered).Select(e => e.LockId));
        if (indexed.Count == 0)
        {
            await StateManager.RemoveStateAsync(SessionLockIndexKey);
        }
        else
        {
            await StateManager.SetStateAsync(SessionLockIndexKey, indexed);
        }

        // The lapsed lease is deliberately left in place: it is what makes the guard refuse callers
        // with SESSION_LEASE_EXPIRED until SetSessionLease installs the next holder.
        var metadata = await GetMetadataAsync();
        await SetMetadataAsync(metadata with { LockCount = Math.Max(0, metadata.LockCount - removed) });
        await SaveStateAndReapAsync();

        Logger.LogInformation("Session {Event} on {ActorId}, keeping {Kept} lock(s)", held == null ? "lease lapsed" : "resumed", Id.GetId(), kept.Count);

        // Cross-actor, so kept out of the batch above and committed per item - see DeadLetterExpiredLockAsync.
        foreach (var lockId in deadLettered)
        {
            var lockState = await StateManager.TryGetStateAsync<LockState>($"{lockId}-lock");
            if (lockState.HasValue)
            {
                await DeadLetterExpiredLockAsync(lockId, lockState.Value);
            }
        }
    }

    /// <summary>A lapsed lock whose item goes back into the queue.</summary>
    private sealed record LapsedLock(string LockId, QueueSegmentItem Item, int Priority);

    /// <summary>
    /// Restores lapsed locks' items and uncounts the locks. Stages the last batch for the caller to commit
    /// with its index changes; call it before staging anything else.
    ///
    /// Earlier batches are committed here, so this can save more than once: one save holding every item
    /// could pass the sidecar's body limit, and then no later turn could get past it either. Each commit
    /// is complete in itself (items back, locks gone, count lowered), and an index entry whose lock is
    /// gone is discarded by the next sweep. Newest items go first, because a restore merges into the head
    /// segment only: every batch must belong in front of the one before.
    /// </summary>
    private async Task RestoreLapsedLocksAsync(List<LapsedLock> locks)
    {
        // One priority per batch: moving a very large head item (MergeAtHeadAsync) saves partway through a
        // restore, which must not commit another priority's half-staged one.
        var batches = locks.GroupBy(l => l.Priority).OrderBy(g => g.Key)
            .SelectMany(g => InlineBatches(g.OrderByDescending(l => l.Item.Sequence), l => PayloadStoreConfig.InlineSize(l.Item.Stored(), l.Item.ApplicationProperties))).ToList();
        for (int b = 0; b < batches.Count; b++)
        {
            if (b > 0)
            {
                await SaveStateAndReapAsync();
            }

            await RestoreInOrderInternal(batches[b].Select(l => l.Item).ToList(), batches[b][0].Priority);
            foreach (var lapsed in batches[b])
            {
                await StateManager.RemoveStateAsync($"{lapsed.LockId}-lock");
            }
            var metadata = await GetMetadataAsync();
            await SetMetadataAsync(metadata with { LockCount = Math.Max(0, metadata.LockCount - batches[b].Count) });
        }

        if (locks.Count > 0)
        {
            Logger.LogInformation("Restored {Restored} lapsed lock(s) on {ActorId} to their original positions", locks.Count, Id.GetId());
        }
    }

    /// <summary>
    /// Sends expired locked items to the dead-letter queue, before the commit, and stages the removal of
    /// the locks whose call succeeded, stopping at the first failure; the rest stay for a later sweep.
    /// Returns how many were removed, always from the front of the list.
    /// </summary>
    private async Task<int> DeadLetterExpiredLocksAsync(List<(string LockId, LockState Lock)> locks)
    {
        int removed = 0;
        foreach (var batch in InlineBatches(locks, l => PayloadStoreConfig.InlineSize(l.Lock.Stored(), l.Lock.ApplicationProperties)))
        {
            if (!await TryDeadLetterAsync(batch.Select(l => DeadLetterItem(l.Lock)).ToList()))
            {
                break;
            }
            foreach (var (lockId, _) in batch)
            {
                await StateManager.RemoveStateAsync($"{lockId}-lock");
            }
            removed += batch.Count;
        }

        if (removed > 0)
        {
            Logger.LogInformation("Dead-lettered {Count} expired locked item(s) from {ActorId}", removed, Id.GetId());
        }
        return removed;
    }

    /// <summary>Stages the removal of expired locked items that aren't dead-lettered. Returns how many.</summary>
    private async Task<int> DropExpiredLocksAsync(List<(string LockId, BlobRef? Blob)> locks)
    {
        foreach (var (lockId, _) in locks)
        {
            await StateManager.RemoveStateAsync($"{lockId}-lock");
        }
        await DropExpiredAsync(locks.Select(l => l.Blob).ToList());
        return locks.Count;
    }

    /// <summary>Splits items, in order, into runs of at most TurnInlineMaxBytes of inline bytes, each with at least one item.</summary>
    private List<List<T>> InlineBatches<T>(IEnumerable<T> items, Func<T, int> inlineSize)
    {
        var batches = new List<List<T>>();
        long used = 0;
        foreach (var item in items)
        {
            int size = inlineSize(item);
            if (batches.Count == 0 || used + size > _payloadConfig.TurnInlineMaxBytes)
            {
                batches.Add([]);
                used = 0;
            }
            batches[^1].Add(item);
            used += size;
        }
        return batches;
    }

    /// <summary>
    /// Returns reclaimed items to the exact position they were taken from, by merging them into the
    /// head segment in Sequence order.
    ///
    /// Sequence is what makes this independent of *how* the reclaim arrives. Restoring "to the front"
    /// is only correct for a single uncapped batch: a backlog split by SweepBatchSize, or locks
    /// lapsing across separate sweeps, hands back a later run after an earlier one is already back in
    /// the queue, and prepending each run would reverse them. Merging by Sequence gets the same
    /// answer whatever the arrival order.
    ///
    /// The head segment is always the right place to merge into, and the work is bounded by it. An
    /// item in a segment beyond the head has never been dequeued (restores only ever write at or
    /// below the head), so everything that *has* been dequeued - which is every item reaching this
    /// method - carries a lower Sequence than anything past the head segment.
    ///
    /// Segment numbers are free to go negative - every consumer of them is relative arithmetic, and the
    /// offload/load ranges always sit ahead of head, so a restored segment is never offload-eligible.
    /// Staged for the caller to commit, but call it before staging anything else: moving a very large head
    /// item takes a save of its own (see MergeAtHeadAsync).
    /// </summary>
    private async Task RestoreInOrderInternal(IReadOnlyList<QueueSegmentItem> items, int priority)
    {
        if (items.Count == 0)
        {
            return;
        }

        var metadata = await GetMetadataAsync();

        // A drained priority has had its entry removed entirely, which is the usual case when a
        // consumer had locked everything; the merge then restores into segment 0, keeping the
        // restore in the live range. The batch arrives in whatever order the buckets were walked;
        // the merge sorts it by Sequence, the order the items originally held.
        metadata.Queues.TryGetValue(priority, out var queueMeta);
        queueMeta = await Segments(priority).MergeAtHeadAsync(queueMeta, items, i => i.Sequence, SaveStateAndReapAsync);
        metadata = metadata with
        {
            Queues = new Dictionary<int, QueueMetadata>(metadata.Queues) { [priority] = queueMeta }
        };

        await SetMetadataAsync(metadata);
    }

    /// <summary>
    /// Rebuilds the queue entry a lock was holding, with its delivery count advanced for the lapse
    /// that is putting it back. Sequence is carried through untouched - that is what lets the restore
    /// find the item's original position.
    /// </summary>
    private static QueueSegmentItem ReclaimedItem(LockState lockData, int deliveryCount) =>
        new()
        {
            Payload = lockData.Payload,
            DeliveryCount = deliveryCount,
            Sequence = lockData.Sequence,
            ExpiryAt = lockData.ExpiryAt,
            ExpiryTtlSeconds = lockData.ExpiryTtlSeconds,
            OriginalExpiryTtlSeconds = lockData.OriginalExpiryTtlSeconds,
            PayloadBase64 = lockData.PayloadBase64,
            ContentType = lockData.ContentType,
            Blob = lockData.Blob,
            ApplicationProperties = lockData.ApplicationProperties
        };

    /// <summary>
    /// Routes a poison item out to the dead-letter queue instead of requeueing it.
    ///
    /// Unlike the rest of the sweep this reaches another actor, and does so *before* the local state
    /// commit - so it commits per item rather than sharing the sweep's batch. Batching would mean a
    /// failure partway through left earlier items already in the DLQ with nothing committed locally,
    /// duplicating them on the retry. DLQ-first ordering is kept deliberately: at-least-once beats
    /// risking loss.
    /// </summary>
    private async Task DeadLetterExpiredLockAsync(string lockId, LockState lockData)
    {
        try
        {
            var result = await EnqueueToDeadLetterAsync([DeadLetterItem(lockData)]);

            if (!result.Success)
            {
                Logger.LogError("DLQ enqueue rejected for lock {LockId}; leaving it for a later sweep", lockId);
                return;
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "DLQ enqueue failed for lock {LockId}; leaving it for a later sweep", lockId);
            return;
        }

        // The sweep left the lock indexed and counted until now. The bucketed index entry is left for
        // the sweep to discard, as on Acknowledge; the session index is pruned, as there.
        await StateManager.RemoveStateAsync($"{lockId}-lock");
        await DeindexSessionLockAsync(lockId);
        var metadata = await GetMetadataAsync();
        await SetMetadataAsync(metadata with { LockCount = Math.Max(0, metadata.LockCount - 1) });
        await SaveStateAndReapAsync();
        RememberSettled(lockId);

        Logger.LogWarning(
            "Lock {LockId} exceeded MaxDeliveryCount {MaxDeliveryCount}; dead-lettered",
            lockId, _lockConfig.MaxDeliveryCount);
    }

    /// <summary>
    /// Internal enqueue that stages changes without committing.
    /// Returns true if enqueue succeeded, false otherwise.
    /// </summary>
    private async Task<bool> EnqueueInternal(EnqueueItem item)
    {
        int priority = item.Priority;

        // Validation
        if (item.Stored().Length == 0 && item.Blob == null)
        {
            Logger.LogWarning("Enqueue failed: Payload is empty");
            return false;
        }

        if (priority < 0)
        {
            Logger.LogWarning($"Enqueue failed: priority must be >= 0, got {priority}");
            return false;
        }

        var metadata = await GetMetadataAsync();
        metadata.Queues.TryGetValue(priority, out var queueMeta);

        var segmentItem = new QueueSegmentItem
        {
            Payload = item.Payload,
            DeliveryCount = 0,
            Sequence = metadata.NextSequence,
            ExpiryAt = item.ExpiryAt,
            ExpiryTtlSeconds = item.ExpiryTtlSeconds,
            OriginalExpiryTtlSeconds = item.OriginalExpiryTtlSeconds,
            PayloadBase64 = item.PayloadBase64,
            ContentType = item.ContentType,
            Blob = item.Blob,
            ApplicationProperties = item.ApplicationProperties
        };
        queueMeta = await Segments(priority).AppendAsync(queueMeta, segmentItem);

        // Stage segment and metadata (don't commit)
        metadata = metadata with
        {
            NextSequence = metadata.NextSequence + 1,
            Queues = new Dictionary<int, QueueMetadata>(metadata.Queues) { [priority] = queueMeta }
        };
        await SetMetadataAsync(metadata);

        Logger.LogDebug($"Staged enqueue to priority {priority}, count now {queueMeta.Count}");

        return true;
    }

    public async Task TestUnsafeUnload(UnsafeUnloadRequest request)
    {
        var metadata = await GetMetadataAsync();
        metadata = metadata with { Queues = new Dictionary<int, QueueMetadata>() };
        await SetMetadataAsync(metadata);

        // this should blow up as it is an unload of unsaved data
        await this.StateManager.UnloadStateAsync("metadata", new UnloadStateOptions { AllowUnloadingWhenStateModified = true });
    }

    /// <summary>
    /// Enqueue items to the queue with optional priority per item.
    /// </summary>
    public async Task<EnqueueResponse> Enqueue(EnqueueRequest request)
    {
        // Get metadata
        var metadata = await GetMetadataAsync();

        // Check for corrupted state
        if (IsQueueCorrupted(metadata))
        {
            throw new InvalidOperationException($"Queue corrupted: {metadata.ErrorMessage}");
        }

        try
        {
            // Validate items array
            if (request.Items == null || request.Items.Count == 0)
            {
                Logger.LogWarning("Enqueue failed: Items array is empty or null");
                return new EnqueueResponse
                {
                    Success = false,
                    ItemsEnqueued = 0,
                    ErrorMessage = "Items array cannot be empty"
                };
            }

            if (request.Items.Count > 10000)
            {
                Logger.LogWarning($"Enqueue failed: Items count {request.Items.Count} exceeds maximum of 10000");
                return new EnqueueResponse
                {
                    Success = false,
                    ItemsEnqueued = 0,
                    ErrorMessage = "Maximum 10000 items per enqueue"
                };
            }

            // Validate all items before processing (fail fast)
            foreach (var item in request.Items)
            {
                // An offloaded item's payload is in its Blob, so only its Payload is empty.
                if (item.Stored().Length == 0 && item.Blob == null)
                {
                    Logger.LogWarning("Enqueue failed: Item JSON is empty");
                    return new EnqueueResponse
                    {
                        Success = false,
                        ItemsEnqueued = 0,
                        ErrorMessage = "Item JSON cannot be empty"
                    };
                }

                if (item.Priority < 0)
                {
                    Logger.LogWarning($"Enqueue failed: Priority {item.Priority} must be >= 0");
                    return new EnqueueResponse
                    {
                        Success = false,
                        ItemsEnqueued = 0,
                        ErrorMessage = $"Priority must be >= 0, got {item.Priority}"
                    };
                }

                if (item.IdempotencyKey != null && !IsValidIdempotencyKey(item.IdempotencyKey))
                {
                    Logger.LogWarning($"Enqueue failed: IdempotencyKey exceeds {MaxIdempotencyKeyLength} chars or contains control characters");
                    return new EnqueueResponse
                    {
                        Success = false,
                        ItemsEnqueued = 0,
                        ErrorMessage = $"IdempotencyKey must be <= {MaxIdempotencyKeyLength} characters and contain no control characters"
                    };
                }
            }

            // Group by priority and process in order
            var groupedItems = request.Items
                .Select((item, index) => (item, index))
                .GroupBy(entry => entry.item.Priority)
                .OrderBy(g => g.Key);

            // Read everything the batch depends on before staging any of it. Dapr saves what a turn
            // staged even when the catch below turns a failure into an error response, so a read
            // failing after earlier items were staged would commit them while the response says none
            // were enqueued - and a client retrying would enqueue them twice. Once read, each marker
            // and tail segment is served from the state manager's cache below, a miss included
            // (dotnet-sdk #1913), so nothing after this point goes to the store.
            if (metadata.Config.DedupEnabled)
            {
                foreach (var key in request.Items.Select(i => i.IdempotencyKey).Where(k => !string.IsNullOrEmpty(k)).Distinct())
                {
                    await StateManager.TryGetStateAsync<IdempotencyMarker>($"idem_{key}");
                }
            }
            var rewritten = new List<string>(); // items already in the tails this batch appends to
            foreach (var priority in request.Items.Select(i => i.Priority).Distinct())
            {
                int tail = metadata.Queues.TryGetValue(priority, out var queueMeta) ? queueMeta.TailSegment : 0;
                var segment = await StateManager.TryGetStateAsync<Queue<QueueSegmentItem>>($"queue_{priority}_seg_{tail}");
                // The smallest item is the likeliest to be added to the tail rather than to a new segment.
                var smallest = request.Items.Where(i => i.Priority == priority).MinBy(i => i.Stored().Length)!;
                if (segment.HasValue
                    && await Segments(priority).NextSegmentAsync(queueMeta, new QueueSegmentItem { Payload = smallest.Payload, PayloadBase64 = smallest.PayloadBase64, ApplicationProperties = smallest.ApplicationProperties, Sequence = 0 }) == tail)
                {
                    rewritten.AddRange(segment.Value.Select(i => i.Stored()));
                }
            }

            if (SaveLimit.CheckAppend(_payloadConfig, request.Items, rewritten) is { } tooLarge)
            {
                Logger.LogWarning("Refused an enqueue of {Count} item(s) to {ActorId}: {Reason}", request.Items.Count, Id.GetId(), tooLarge);
                return new EnqueueResponse { Success = false, ItemsEnqueued = 0, ErrorCode = SaveLimit.ErrorCode, ErrorMessage = tooLarge };
            }

            // Before anything is staged: a session the coordinator may not know about must have a
            // durable way to be registered before this enqueue can succeed.
            if (!await TryArmRegistrationBackstopAsync(metadata))
            {
                return new EnqueueResponse
                {
                    Success = false,
                    ItemsEnqueued = 0,
                    ErrorCode = "UNAVAILABLE",
                    ErrorMessage = "Session registration backstop could not be armed; nothing was enqueued"
                };
            }

            int totalEnqueued = 0;
            int totalDeduplicated = 0;
            var deduplicatedIndexes = new List<int>();
            var touchedIdempotencyKeys = new List<string>();
            var processedPriorities = new HashSet<int>();
            long? relayedThrough = metadata.RelayedThroughSequence;

            // Process each priority group
            foreach (var group in groupedItems)
            {
                int priority = group.Key;
                processedPriorities.Add(priority);

                foreach (var (item, index) in group)
                {
                    // A topic relay resend: this queue already holds the item. Independent of DedupEnabled.
                    if (item.RelaySequence is long relaySequence && relaySequence <= relayedThrough)
                    {
                        totalDeduplicated++;
                        deduplicatedIndexes.Add(index);
                        continue;
                    }

                    if (!string.IsNullOrEmpty(item.IdempotencyKey) && metadata.Config.DedupEnabled)
                    {
                        var idemKey = $"idem_{item.IdempotencyKey}";
                        var existingMarker = await StateManager.TryGetStateAsync<IdempotencyMarker>(idemKey);
                        if (existingMarker.HasValue)
                        {
                            totalDeduplicated++;
                            deduplicatedIndexes.Add(index);
                            touchedIdempotencyKeys.Add(idemKey);
                            continue; // skip EnqueueInternal - already seen within the TTL window
                        }

                        await StateManager.SetStateAsync(
                            idemKey,
                            new IdempotencyMarker { CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() },
                            TimeSpan.FromSeconds(_idempotencyConfig.TtlSeconds));
                        touchedIdempotencyKeys.Add(idemKey);
                    }

                    // Enqueue and stage changes (reuse existing EnqueueInternal)
                    bool success = await EnqueueInternal(item);

                    if (!success)
                    {
                        // All-or-nothing: if any item fails, rollback not needed
                        // because SaveStateAsync hasn't been called yet
                        Logger.LogError($"Enqueue failed for item at priority {priority}");
                        return new EnqueueResponse
                        {
                            Success = false,
                            ItemsEnqueued = 0,
                            ErrorMessage = "Failed to enqueue item"
                        };
                    }

                    totalEnqueued++;
                }

                // Check and offload segments for this priority (non-blocking, best-effort). It
                // stages the metadata it's given, so it must be the metadata after this batch:
                // `metadata` was read before EnqueueInternal staged the items, and offloading
                // from it would write the batch's count, tail and sequence back out.
                await CheckAndOffloadSegmentsAsync(priority, await GetMetadataAsync());
            }

            // Staged with the items, so the mark and what it covers commit together.
            if (request.Items.Max(i => i.RelaySequence) is long highest && (relayedThrough is not long mark || highest > mark))
            {
                await SetMetadataAsync(await GetMetadataAsync() with { RelayedThroughSequence = highest });
            }

            // Commit all staged changes atomically (all items across all priorities)
            await SaveStateAndReapAsync();

            // Bound actor in-memory growth: once committed, idempotency markers are safe to
            // unload from the state manager's tracker (best-effort, controlled by config).
            if (_idempotencyConfig.UnloadAfterCommit)
            {
                foreach (var idemKey in touchedIdempotencyKeys)
                {
                    try
                    {
                        await StateManager.UnloadStateAsync(idemKey);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning(ex, "Failed to unload idempotency key state {IdemKey}", idemKey);
                    }
                }
            }

            Logger.LogDebug($"Enqueued {totalEnqueued} items across {processedPriorities.Count} priorities");

            return new EnqueueResponse
            {
                Success = true,
                ItemsEnqueued = totalEnqueued,
                ItemsDeduplicated = totalDeduplicated,
                DeduplicatedIndexes = deduplicatedIndexes
            };
        }
        catch (InvalidOperationException)
        {
            // Re-throw corruption errors - queue must be repaired before continuing
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error in Enqueue");
            return new EnqueueResponse
            {
                Success = false,
                ItemsEnqueued = 0,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    /// Configures whether this queue honors IdempotencyKey dedup on Enqueue. Defaults to enabled;
    /// callable directly for a plain queue, or by TopicActor.Subscribe to opt a subscriber's
    /// provisioned queue out of dedup for items relayed from the topic.
    /// </summary>
    public async Task<ConfigureDedupResponse> ConfigureDedup(ConfigureDedupRequest request)
    {
        var metadata = await GetMetadataAsync();
        metadata = metadata with { Config = metadata.Config with { DedupEnabled = request.Enabled } };
        await SetMetadataAsync(metadata);
        await SaveStateAndReapAsync();
        return new ConfigureDedupResponse { Success = true };
    }

    /// <summary>
    /// Dequeue one or more items from the queue (FIFO, lowest priority first).
    /// </summary>
    public async Task<DequeueResponse> Dequeue(DequeueRequest request)
    {
        // Before anything reads LockCount: a queue whose locks have all lapsed must serve, not report
        // itself locked.
        await SweepExpiredLocksAsync();

        var metadata = await GetMetadataAsync();

        // Check for corrupted state
        if (IsQueueCorrupted(metadata))
        {
            throw new InvalidOperationException($"Queue corrupted: {metadata.ErrorMessage}");
        }

        if (!TryAuthorizeSessionLease(metadata, request.LeaseId, out var leaseErrorCode, out var leaseErrorMessage))
        {
            return new DequeueResponse
            {
                Items = new List<DequeueItem>(),
                IsEmpty = false,
                Locked = false,
                Message = leaseErrorMessage,
                ErrorCode = leaseErrorCode
            };
        }

        // Validate count parameter
        if (request.Count < 0 || request.Count > 1000)
        {
            return new DequeueResponse
            {
                Items = new List<DequeueItem>(),
                IsEmpty = false,
                Locked = false,
                Message = "Count must be between 0 and 1000"
            };
        }

        var items = new List<DequeueItem>();
        var expired = new ExpiredRemovals(_expiryConfig.ExpirySweepBatchSize, _payloadConfig.TurnInlineMaxBytes);
        var unavailable = new DequeueResponse { ErrorCode = "UNAVAILABLE", Message = ExpiredDeadLetterFailedMessage };

        // Expired items first: if dead-lettering them fails, the turn is discarded, so the commit
        // must not have happened.
        async Task<bool> CommitAsync()
        {
            if (!await RemoveExpiredAsync(expired))
            {
                return false;
            }

            await SaveStateAndReapAsync();
            return true;
        }

        // Dequeue up to Count items, stopping before the batch passes its budget
        var budget = new BatchBudget(_payloadConfig);
        for (int i = 0; i < request.Count; i++)
        {
            var (response, priority, segmentItem) = await DequeueWithPriorityAsync(expired, fits: budget.Fits);

            // Out of expiry budget: commit the removals, and the caller calls again unless it already
            // has items.
            if (response.ExpiredMore)
            {
                return await CommitAsync()
                    ? new DequeueResponse { Items = items, ExpiredMore = items.Count == 0 }
                    : unavailable;
            }

            // If locked, return what we have so far with lock info
            if (response.Locked)
            {
                if (!await CommitAsync())
                {
                    return unavailable;
                }
                return new DequeueResponse
                {
                    Items = items,
                    Locked = true,
                    IsEmpty = false,
                    Message = response.Message,
                    LockExpiresAt = response.LockExpiresAt
                };
            }

            // If empty, return what we have so far
            if (response.IsEmpty)
            {
                if (!await CommitAsync())
                {
                    return unavailable;
                }
                return new DequeueResponse
                {
                    Items = items,
                    Locked = false,
                    IsEmpty = items.Count == 0  // Only mark empty if we didn't dequeue anything
                };
            }

            // Add the dequeued item
            items.Add(new DequeueItem
            {
                Payload = segmentItem!.Payload,
                Priority = priority,
                ExpiryAt = segmentItem!.ExpiryAt,
                ExpiryTtlSeconds = segmentItem.ExpiryTtlSeconds,
                OriginalExpiryTtlSeconds = segmentItem.OriginalExpiryTtlSeconds,
                PayloadBase64 = segmentItem.PayloadBase64,
                ContentType = segmentItem.ContentType,
                Blob = segmentItem.Blob,
                ApplicationProperties = segmentItem.ApplicationProperties
            });
            budget.Add(segmentItem);
            // Handed out for good: the blob goes once the turn commits.
            StageReap(segmentItem.Blob);
        }

        // Commit all changes atomically
        if (!await CommitAsync())
        {
            return unavailable;
        }

        return new DequeueResponse
        {
            Items = items,
            Locked = false,
            IsEmpty = false
        };
    }

    /// <summary>
    /// Internal Dequeue method that returns item JSON, priority, and response metadata.
    /// This is used by DequeueLocked to track the original priority for expired lock restoration.
    /// Returns a tuple where:
    /// - response: Contains only metadata (Locked, IsEmpty, Message, LockExpiresAt)
    /// - priority: The priority level the item was dequeued from
    /// - item: The dequeued segment entry - payload, delivery count and Sequence (null if none)
    /// Expired items it reaches at the head are removed into <paramref name="expired"/> and skipped. Once
    /// that turn-wide budget is spent it stops with ExpiredMore set and no item.
    /// </summary>
    /// <param name="skipLockCheck">If true, skip the lock check (used for competing consumers)</param>
    /// <param name="fits">If given, the live item at the head is taken only if this accepts it; otherwise
    /// the call stops as if the queue were empty, leaving the item in place.</param>
    private async Task<(DequeueResponse response, int priority, QueueSegmentItem? item)> DequeueWithPriorityAsync(
        ExpiredRemovals expired, bool skipLockCheck = false, Func<QueueSegmentItem, bool>? fits = null)
    {

        var metadata = await GetMetadataAsync();

        try
        {
            // Check if queue is locked (any active lock blocks Dequeue)
            if (!skipLockCheck)
            {
                if (metadata.LockCount > 0)
                {
                    Logger.LogDebug("Queue is locked, cannot dequeue");
                    return (new DequeueResponse
                    {
                        Locked = true,
                        IsEmpty = false,
                        Message = "Queue is locked by another operation"
                    }, -1, null);
                }
            }

            if (metadata.Queues.Count == 0)
            {
                return (new DequeueResponse { Locked = false, IsEmpty = true }, -1, null);
            }

            // Find lowest priority with items
            var sortedPriorities = metadata.Queues.Keys.OrderBy(p => p).ToList();

            foreach (var priority in sortedPriorities)
            {
                // Pops until a live item, the end of this priority, or the expiry budget.
                while (true)
                {
                    // Load any offloaded segments that are needed - again on each pop, since a run of
                    // expired items can carry the head across segments.
                    metadata = await CheckAndLoadSegmentsAsync(priority, metadata);

                    if (!metadata.Queues.TryGetValue(priority, out var queueMeta) || queueMeta.Count == 0) break;

                    if ((await Segments(priority).PeekHeadAsync(queueMeta, 1)).FirstOrDefault() is { } head)
                    {
                        if (IsExpired(head.ExpiryAt, expired.Now))
                        {
                            if (!expired.Fits(head))
                            {
                                return (new DequeueResponse { ExpiredMore = true }, -1, null);
                            }
                        }
                        else if (fits != null && !fits(head))
                        {
                            return (new DequeueResponse { Locked = false, IsEmpty = true }, -1, null);
                        }
                    }

                    var (segmentItem, newQueueMeta, desync) = await Segments(priority).PopHeadAsync(queueMeta);

                    // A drained priority, or one whose count claimed items its head segment doesn't have
                    // (defensive desync repair), loses its record.
                    var updatedQueues = new Dictionary<int, QueueMetadata>(metadata.Queues);
                    if (newQueueMeta == null)
                    {
                        updatedQueues.Remove(priority);
                    }
                    else
                    {
                        updatedQueues[priority] = newQueueMeta;
                    }
                    metadata = metadata with { Queues = updatedQueues };
                    await SetMetadataAsync(metadata);

                    if (desync)
                    {
                        Logger.LogWarning($"Count desync detected for priority {priority}, removing queue metadata");
                        break;
                    }

                    if (IsExpired(segmentItem!.ExpiryAt, expired.Now))
                    {
                        expired.Add(segmentItem, priority);
                        if (expired.BudgetSpent)
                        {
                            return (new DequeueResponse { ExpiredMore = true }, -1, null);
                        }
                        continue;
                    }

                    Logger.LogDebug($"Dequeued item from priority {priority}, count now {newQueueMeta?.Count ?? 0}");

                    return (new DequeueResponse { Locked = false, IsEmpty = false }, priority, segmentItem);
                }
            }

            return (new DequeueResponse { Locked = false, IsEmpty = true }, -1, null);
        }
        catch (InvalidOperationException)
        {
            // Re-throw corruption errors - queue must be repaired before continuing
            throw;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error in DequeueAsync");
            return (new DequeueResponse { Locked = false, IsEmpty = true }, -1, null);
        }
    }

    /// <summary>
    /// Expired items one turn's dequeue removed from the head. Shared by every pop in the turn, so the
    /// turn as a whole removes at most ExpirySweepBatchSize of them.
    /// </summary>
    /// <summary>
    /// What a buffered dequeue has taken so far: the bytes the caller will receive, by the delivery rule,
    /// and the inline bytes this turn returns and, for a locked dequeue, saves. The first item always
    /// fits; later ones only while both stay within BatchBudgetBytes and TurnInlineMaxBytes.
    /// </summary>
    private sealed class BatchBudget(PayloadStoreConfig config)
    {
        private long _used;
        private long _inline;
        private bool _any;

        public bool Fits(QueueSegmentItem item) =>
            !_any || (_used + (config.DeliverySize(item) + PayloadStoreConfig.PropertiesSize(item.ApplicationProperties)) <= config.BatchBudgetBytes
                && _inline + PayloadStoreConfig.InlineSize(item.Stored(), item.ApplicationProperties) <= config.TurnInlineMaxBytes);

        public void Add(QueueSegmentItem item)
        {
            _used += (config.DeliverySize(item) + PayloadStoreConfig.PropertiesSize(item.ApplicationProperties));
            _inline += PayloadStoreConfig.InlineSize(item.Stored(), item.ApplicationProperties);
            _any = true;
        }
    }

    private sealed class ExpiredRemovals(int budget, int inlineBudget)
    {
        public double Now { get; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        public List<(QueueSegmentItem Item, int Priority)> Items { get; } = new();
        private long _inline;

        private bool _full;

        /// <summary>By count, or by inline bytes: they may all go to the dead-letter queue in one call.</summary>
        public bool BudgetSpent => _full || Items.Count >= budget || _inline >= inlineBudget;

        /// <summary>Whether another item stays within the inline budget; the first always does. Spends the budget if not.</summary>
        public bool Fits(QueueSegmentItem item)
        {
            _full = Items.Count > 0 && _inline + PayloadStoreConfig.InlineSize(item.Stored(), item.ApplicationProperties) > inlineBudget;
            return !_full;
        }

        public void Add(QueueSegmentItem item, int priority)
        {
            Items.Add((item, priority));
            _inline += PayloadStoreConfig.InlineSize(item.Stored(), item.ApplicationProperties);
        }
    }

    /// <summary>A null ExpiryAt never expires.</summary>
    private static bool IsExpired(double? expiryAt, double now) => expiryAt is double at && now >= at;

    /// <summary>
    /// Disposes of expired items already staged out of the queue or their lock: logs the count and
    /// stages their blobs for reaping once the caller commits.
    /// </summary>
    private Task DropExpiredAsync(IReadOnlyCollection<BlobRef?> blobs)
    {
        if (blobs.Count == 0)
        {
            return Task.CompletedTask;
        }

        foreach (var blob in blobs)
        {
            StageReap(blob);
        }
        Logger.LogInformation("Dropped {Count} expired item(s) from {ActorId}", blobs.Count, Id.GetId());
        return Task.CompletedTask;
    }

    /// <summary>
    /// Schedules the blob's deletion after the turn commits (see SaveStateAndReapAsync). Not a Shared
    /// blob: other subscribers' copies still reference it, and its deletion at expiry is already scheduled.
    /// </summary>
    private void StageReap(BlobRef? blob)
    {
        if (blob is { Shared: false })
        {
            _blobsToReap.Add(blob);
        }
    }

    /// <summary>
    /// Commits the turn, then schedules deletion of the blobs it finished with. After, not before: a
    /// failed commit leaves the items in place, and their blobs must outlive them. Best-effort: a blob
    /// whose reap can't be scheduled is still deleted at the deletion the API server scheduled for its
    /// item's expiry.
    /// </summary>
    private async Task SaveStateAndReapAsync()
    {
        try
        {
            await StateManager.SaveStateAsync();
        }
        catch (Exception ex) when (SaveLimit.DescribeRefusedSave(_payloadConfig, ex) is { } refused)
        {
            Logger.LogError(ex, "{ActorId}: {Refused}", Id.GetId(), refused);
            throw;
        }
        if (_blobsToReap.Count == 0)
        {
            return;
        }

        var blobs = _blobsToReap.ToList();
        _blobsToReap.Clear();
        foreach (var blob in blobs)
        {
            try
            {
                await BlobReaping.ScheduleDeletionAsync(_blobReaperActorInvoker, blob.Key, _blobReapConfig.BackstopSeconds);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to schedule deletion of blob {BlobKey}; it is deleted at its expiry instead", blob.Key);
            }
        }
    }

    /// <summary>
    /// Disposes of the expired items a dequeue removed from the head: dropped, or dead-lettered in one
    /// call before the turn commits. If that call fails, everything the turn staged is discarded, so the
    /// items stay where they were for a later turn, and false is returned: the dequeue wasn't performed.
    /// </summary>
    private async Task<bool> RemoveExpiredAsync(ExpiredRemovals expired)
    {
        if (expired.Items.Count == 0)
        {
            return true;
        }

        if (!DeadLettersOnExpiry)
        {
            await DropExpiredAsync(expired.Items.Select(e => e.Item.Blob).ToList());
            return true;
        }

        var items = expired.Items
            .Select(e => DeadLetterItem(e.Item, e.Priority, e.Item.ExpiryTtlSeconds, e.Item.ApplicationProperties))
            .ToList();
        if (!await TryDeadLetterAsync(items))
        {
            await StateManager.ClearCacheAsync();
            _blobsToReap.Clear();
            return false;
        }

        Logger.LogInformation("Dead-lettered {Count} expired item(s) from {ActorId}", items.Count, Id.GetId());
        return true;
    }

    private const string ExpiredDeadLetterFailedMessage = "Expired items could not be dead-lettered; nothing was dequeued";

    /// <summary>
    /// An item as it is enqueued to the dead-letter queue: its expiry replaced by the dead-letter period
    /// from now, and the producer's time to live kept in OriginalExpiryTtlSeconds.
    /// </summary>
    private EnqueueItem DeadLetterItem(ITypedPayload payload, int priority, int? expiryTtlSeconds,
        IReadOnlyDictionary<string, string>? applicationProperties) =>
        new()
        {
            Payload = payload.Payload,
            PayloadBase64 = payload.PayloadBase64,
            ContentType = payload.ContentType,
            Blob = payload.Blob,
            ApplicationProperties = applicationProperties,
            Priority = priority,
            ExpiryAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + _expiryConfig.DeadLetterExpiryTtlSeconds,
            ExpiryTtlSeconds = _expiryConfig.DeadLetterExpiryTtlSeconds,
            OriginalExpiryTtlSeconds = expiryTtlSeconds
        };

    private EnqueueItem DeadLetterItem(LockState lockData) =>
        DeadLetterItem(lockData, lockData.Priority, lockData.ExpiryTtlSeconds, lockData.ApplicationProperties);

    /// <summary>Enqueues items to this queue's dead-letter queue in one call. False on any failure.</summary>
    /// <summary>
    /// Enqueues items to this queue's dead-letter queue. Each blob's deletion is first moved to the
    /// dead-letter expiry plus the grace period, if that is later, so the blob outlives the item it now
    /// belongs to. A failure to move it throws, like a failure of the enqueue itself.
    /// </summary>
    private async Task<EnqueueResponse> EnqueueToDeadLetterAsync(List<EnqueueItem> items)
    {
        foreach (var item in items.Where(i => i.Blob != null))
        {
            await BlobReaping.PostponeDeletionAsync(_blobReaperActorInvoker, item.Blob!.Key,
                BlobReaping.DelayUntilExpiryGrace(item.ExpiryAt, TimeProvider.System));
        }

        return await _actorInvoker.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
            new ActorId($"{Id.GetId()}{DeadLetterActorIdSuffix}"),
            "Enqueue",
            new EnqueueRequest { Items = items });
    }

    private async Task<bool> TryDeadLetterAsync(List<EnqueueItem> items)
    {
        try
        {
            var result = await EnqueueToDeadLetterAsync(items);
            if (!result.Success)
            {
                Logger.LogError("DLQ enqueue of {Count} expired item(s) rejected: {Error}", items.Count, result.ErrorMessage);
            }
            return result.Success;
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "DLQ enqueue of {Count} expired item(s) failed", items.Count);
            return false;
        }
    }

    // Helper methods follow in next section...

    private async Task<ActorMetadata> GetMetadataAsync()
    {
        var result = await StateManager.TryGetStateAsync<ActorMetadata>("metadata");
        // Metadata is guaranteed to exist - initialized in OnActivateAsync before any methods are called
        return result.Value;
    }

    private async Task SetMetadataAsync(ActorMetadata metadata)
    {
        await StateManager.SetStateAsync("metadata", metadata);
    }

    /// <summary>
    /// Dequeue items with acknowledgement requirement (creates a lock).
    /// </summary>
    public async Task<DequeueLockedResponse> DequeueLocked(DequeueLockedRequest request)
    {
        // Before MaxConcurrency capacity and the legacy single-lock gate are computed, so neither is
        // sized against locks that are already dead.
        await SweepExpiredLocksAsync();

        var metadata = await GetMetadataAsync();

        // Check for corrupted state
        if (IsQueueCorrupted(metadata))
        {
            throw new InvalidOperationException($"Queue corrupted: {metadata.ErrorMessage}");
        }

        if (!TryAuthorizeSessionLease(metadata, request.LeaseId, out var leaseErrorCode, out var leaseErrorMessage))
        {
            return new DequeueLockedResponse
            {
                Locked = false,
                IsEmpty = false,
                Message = leaseErrorMessage,
                ErrorCode = leaseErrorCode
            };
        }

        try
        {
            // Get TTL (default 30, clamped to 1-300)
            int ttlSeconds = Math.Max(MinLockTtlSeconds, Math.Min(MaxLockTtlSeconds, request.TtlSeconds));

            // Get count (default 1, clamped to 1-1000)
            int count = Math.Max(1, Math.Min(1000, request.Count));

            // Apply MaxConcurrency limit if specified
            if (request.MaxConcurrency.HasValue)
            {
                int availableCapacity = Math.Max(0, request.MaxConcurrency.Value - metadata.LockCount);
                count = Math.Min(count, availableCapacity);

                if (count == 0)
                {
                    return new DequeueLockedResponse
                    {
                        Locked = false,
                        IsEmpty = false,
                        MaxConcurrencyReached = true,
                        Message = $"MaxConcurrency limit reached ({metadata.LockCount}/{request.MaxConcurrency.Value})"
                    };
                }
            }

            // Legacy mode: block if ANY lock exists
            if (!request.AllowCompetingConsumers && metadata.LockCount > 0)
            {
                return new DequeueLockedResponse
                {
                    Locked = true,
                    Message = "Queue is locked by another operation"
                };
            }

            // Competing consumer mode: proceed regardless of existing locks

            // Dequeue multiple items and create locks
            var lockedItems = new List<DequeueLockedItem>();
            var newLockIds = new List<string>();
            double nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            // On a session actor the lease is the authority and per-item TTL means nothing, so mirror
            // the lease expiry instead. The client still gets a meaningful LockExpiresAt, but nothing
            // here consults it - see ReclaimLapsedSessionLocksAsync.
            double lockExpiresAt = IsSessionActor() && metadata.ActiveSessionLeaseExpiresAt.HasValue
                ? metadata.ActiveSessionLeaseExpiresAt.Value
                : nowUnix + ttlSeconds;

            // Read the index entry these locks will be filed under before staging anything: Dapr saves
            // what a turn staged even when the catch below turns a failure into an error response, so a
            // read failing after the loop would commit items taken off the queue under locks that are
            // neither counted nor indexed - lost. Skipped when nothing is ready, so an idle poll costs no
            // extra read.
            var lockIndex = metadata.Queues.Values.Any(q => q.Count > 0) ? await ReadLockIndexAsync(lockExpiresAt) : null;
            var expired = new ExpiredRemovals(_expiryConfig.ExpirySweepBatchSize, _payloadConfig.TurnInlineMaxBytes);
            var budget = new BatchBudget(_payloadConfig);

            for (int i = 0; lockIndex != null && i < count; i++)
            {
                // Dequeue item (removes from queue) and store in lock
                // Skip lock check to allow parallel locks
                var (dequeueResult, priority, segmentItem) = await DequeueWithPriorityAsync(expired, skipLockCheck: true, fits: budget.Fits);

                // If queue is empty, or the expiry budget is spent, return partial results
                if (segmentItem == null)
                {
                    break;
                }

                // Create lock (stores dequeued item data)
                string lockId = GenerateLockId();

                var lockData = new LockState
                {
                    LockId = lockId,
                    CreatedAt = nowUnix,
                    ExpiresAt = lockExpiresAt,
                    Priority = priority,
                    Payload = segmentItem.Payload,
                    CompetingConsumerMode = request.AllowCompetingConsumers,
                    DeliveryCount = segmentItem!.DeliveryCount,
                    Sequence = segmentItem.Sequence,
                    ExpiryAt = segmentItem.ExpiryAt,
                    ExpiryTtlSeconds = segmentItem.ExpiryTtlSeconds,
                    OriginalExpiryTtlSeconds = segmentItem.OriginalExpiryTtlSeconds,
                    PayloadBase64 = segmentItem.PayloadBase64,
                    ContentType = segmentItem.ContentType,
                    Blob = segmentItem.Blob,
                    ApplicationProperties = segmentItem.ApplicationProperties
                };

                await StateManager.SetStateAsync($"{lockId}-lock", lockData);

                // Track lock ID for reminder registration
                newLockIds.Add(lockId);

                // Add to response items
                lockedItems.Add(new DequeueLockedItem
                {
                    Payload = segmentItem.Payload,
                    Priority = priority,
                    LockId = lockId,
                    LockExpiresAt = lockExpiresAt,
                    DeliveryCount = segmentItem.DeliveryCount,
                    ExpiryAt = segmentItem.ExpiryAt,
                    ExpiryTtlSeconds = segmentItem.ExpiryTtlSeconds,
                    OriginalExpiryTtlSeconds = segmentItem.OriginalExpiryTtlSeconds,
                    PayloadBase64 = segmentItem.PayloadBase64,
                    ContentType = segmentItem.ContentType,
                    Blob = segmentItem.Blob,
                    ApplicationProperties = segmentItem.ApplicationProperties
                });
                budget.Add(segmentItem);

                Logger.LogDebug("Created lock {LockId} ({Index}/{Count}) with TTL {TtlSeconds}s", lockId, i + 1, count, ttlSeconds);
            }

            if (!await RemoveExpiredAsync(expired))
            {
                return new DequeueLockedResponse { ErrorCode = "UNAVAILABLE", Message = ExpiredDeadLetterFailedMessage };
            }

            // Check if we got any items
            if (lockedItems.Count == 0)
            {
                if (expired.Items.Count > 0)
                {
                    await SaveStateAndReapAsync();
                }

                // Out of expiry budget with nothing live found yet: the caller calls again.
                if (expired.BudgetSpent)
                {
                    return new DequeueLockedResponse
                    {
                        ExpiredMore = true,
                        Message = $"Removed {expired.Items.Count} expired item(s)"
                    };
                }

                return new DequeueLockedResponse
                {
                    Locked = false,
                    IsEmpty = true,
                    Message = "Queue is empty"
                };
            }

            // Re-fetch metadata to get staged updates from dequeue loop (count decrements, headSegment advancements)
            metadata = await GetMetadataAsync();
            // Save all state atomically - increment lock counter
            metadata = metadata with { LockCount = metadata.LockCount + lockedItems.Count };
            // Index the whole batch in one write: every lock here shares lockExpiresAt, so they share
            // a bucket. This is what makes these locks findable again without a per-lock reminder.
            metadata = await IndexLocksAsync(metadata, newLockIds, lockExpiresAt, lockIndex!);
            await SetMetadataAsync(metadata);
            await SaveStateAndReapAsync();

            Logger.LogInformation("Created {Count} locks with TTL {TtlSeconds}s, expires at {LockExpiresAt}", lockedItems.Count, ttlSeconds, lockExpiresAt);

            return new DequeueLockedResponse
            {
                Items = lockedItems,
                Locked = false,
                IsEmpty = false,
                Message = $"Locked {lockedItems.Count} item(s)"
            };
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error in DequeueLockedAsync");
            return new DequeueLockedResponse
            {
                Locked = false,
                IsEmpty = true,
                Message = $"Error: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// Acknowledge dequeued items using lock ID. Delegates to the batch settlement path with one id,
    /// keeping this endpoint's response and error codes as they were.
    /// </summary>
    public async Task<AcknowledgeResponse> Acknowledge(AcknowledgeRequest request)
    {
        try
        {
            var metadata = await GetMetadataAsync();
            if (!TryAuthorizeSessionLease(metadata, request.LeaseId, out var leaseErrorCode, out var leaseErrorMessage))
            {
                return new AcknowledgeResponse
                {
                    Success = false,
                    Message = leaseErrorMessage ?? string.Empty,
                    ErrorCode = leaseErrorCode
                };
            }

            var outcome = (await SettleLocksAsync(metadata, [request.LockId]))[0].Outcome;

            return outcome switch
            {
                AckOutcomeAcknowledged => new AcknowledgeResponse
                {
                    Success = true,
                    Message = "Successfully acknowledged 1 item",
                    ItemsAcknowledged = 1
                },
                "INVALID_LOCK_ID" => new AcknowledgeResponse { Success = false, Message = "lock_id cannot be empty", ErrorCode = outcome },
                "LOCK_NOT_FOUND" => new AcknowledgeResponse { Success = false, Message = "Lock not found", ErrorCode = outcome },
                _ => new AcknowledgeResponse { Success = false, Message = "Lock has expired", ErrorCode = outcome }
            };
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error in AcknowledgeAsync");
            return new AcknowledgeResponse
            {
                Success = false,
                Message = $"Error: {ex.Message}",
                ErrorCode = "INTERNAL_ERROR"
            };
        }
    }

    /// <summary>
    /// Acknowledge up to MaxAcknowledgeBatchSize locks in one turn and one state transaction. Each lock
    /// gets its own outcome; only an invalid request or a bad session lease fails the whole call.
    /// </summary>
    public async Task<AcknowledgeBatchResponse> AcknowledgeBatch(AcknowledgeBatchRequest request)
    {
        try
        {
            var lockIds = request.LockIds ?? [];
            if (lockIds.Count == 0 || lockIds.Count > MaxAcknowledgeBatchSize)
            {
                return new AcknowledgeBatchResponse
                {
                    Success = false,
                    Message = $"lockIds must contain between 1 and {MaxAcknowledgeBatchSize} ids",
                    ErrorCode = "VALIDATION_ERROR"
                };
            }

            if (lockIds.Distinct().Count() != lockIds.Count)
            {
                return new AcknowledgeBatchResponse
                {
                    Success = false,
                    Message = "lockIds must not contain duplicates",
                    ErrorCode = "VALIDATION_ERROR"
                };
            }

            var metadata = await GetMetadataAsync();
            if (!TryAuthorizeSessionLease(metadata, request.LeaseId, out var leaseErrorCode, out var leaseErrorMessage))
            {
                return new AcknowledgeBatchResponse
                {
                    Success = false,
                    Message = leaseErrorMessage ?? string.Empty,
                    ErrorCode = leaseErrorCode
                };
            }

            var results = await SettleLocksAsync(metadata, lockIds);
            int settled = results.Count(r => r.Outcome == AckOutcomeAcknowledged);

            return new AcknowledgeBatchResponse
            {
                Success = true,
                Message = $"Acknowledged {settled} of {lockIds.Count} locks",
                ItemsAcknowledged = settled,
                Results = results
            };
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error in AcknowledgeBatch");
            return new AcknowledgeBatchResponse
            {
                Success = false,
                Message = $"Error: {ex.Message}",
                ErrorCode = "INTERNAL_ERROR"
            };
        }
    }

    private const string AckOutcomeAcknowledged = "ACKNOWLEDGED";

    /// <summary>
    /// The one settlement implementation behind Acknowledge and AcknowledgeBatch. The caller has
    /// already authorised the session lease. Every settled lock is removed in a single save, so
    /// either all ACKNOWLEDGED outcomes are durable or the call throws and none are.
    ///
    /// Every lock is read before anything is staged. The callers turn an exception into an error
    /// response, and Dapr saves whatever is staged when a method returns - so a removal staged before
    /// a later read failed would be committed without the LockCount decrement.
    /// </summary>
    private async Task<List<AcknowledgeResult>> SettleLocksAsync(ActorMetadata metadata, IReadOnlyList<string> lockIds)
    {
        var results = new List<AcknowledgeResult>(lockIds.Count);
        var settledIds = new List<string>();
        double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        foreach (var lockId in lockIds)
        {
            string outcome;
            if (string.IsNullOrEmpty(lockId))
            {
                outcome = "INVALID_LOCK_ID";
            }
            else
            {
                var lockState = await StateManager.TryGetStateAsync<LockState>($"{lockId}-lock");
                if (!lockState.HasValue)
                {
                    outcome = "LOCK_NOT_FOUND";
                }
                // On a plain queue the per-item TTL is the authority, so an expired lock can no longer be
                // settled - its item is already on its way back to the queue. Matches ExtendLock and
                // DeadLetter, which have always refused here. Session actors are exempt: their locks are
                // governed by the lease (checked by the caller), and LockState.ExpiresAt is only
                // informational, so a renewed lease must not be second-guessed by a stale per-item value.
                else if (!IsSessionActor() && now >= lockState.Value.ExpiresAt)
                {
                    outcome = "LOCK_EXPIRED";
                }
                else
                {
                    settledIds.Add(lockId);
                    StageReap(lockState.Value.Blob);
                    outcome = AckOutcomeAcknowledged;
                }
            }

            results.Add(new AcknowledgeResult { LockId = lockId ?? string.Empty, Outcome = outcome });
        }

        if (settledIds.Count == 0)
        {
            return results;
        }

        await DeindexSessionLocksAsync(settledIds);
        // Item already dequeued during DequeueLocked - just remove lock state. Each lock was read
        // above, so these are staged from the cache without another store call.
        foreach (var lockId in settledIds)
        {
            await StateManager.RemoveStateAsync($"{lockId}-lock");
        }
        await SetMetadataAsync(metadata with { LockCount = metadata.LockCount - settledIds.Count });

        await SaveStateAndReapAsync();
        settledIds.ForEach(RememberSettled);

        Logger.LogDebug("Acknowledged {Count} lock(s)", settledIds.Count);

        return results;
    }

    public async Task<ExtendLockResponse> ExtendLock(ExtendLockRequest request)
    {
        try
        {
            var metadata = await GetMetadataAsync();
            if (!TryAuthorizeSessionLease(metadata, request.LeaseId, out var leaseErrorCode, out var leaseErrorMessage))
            {
                return new ExtendLockResponse
                {
                    Success = false,
                    NewExpiresAt = 0,
                    ErrorCode = leaseErrorCode,
                    ErrorMessage = leaseErrorMessage
                };
            }

            // Validate lock_id
            if (string.IsNullOrEmpty(request.LockId))
            {
                return new ExtendLockResponse
                {
                    Success = false,
                    NewExpiresAt = 0,
                    ErrorCode = "INVALID_LOCK_ID",
                    ErrorMessage = "lock_id cannot be empty"
                };
            }

            // Validate additional_ttl_seconds
            if (request.AdditionalTtlSeconds <= 0)
            {
                return new ExtendLockResponse
                {
                    Success = false,
                    NewExpiresAt = 0,
                    ErrorCode = "INVALID_TTL",
                    ErrorMessage = "additional_ttl_seconds must be positive"
                };
            }

            string lockId = request.LockId;

            // Get lock state
            var lockState = await StateManager.TryGetStateAsync<LockState>($"{lockId}-lock");
            if (!lockState.HasValue)
            {
                return new ExtendLockResponse
                {
                    Success = false,
                    NewExpiresAt = 0,
                    ErrorCode = "LOCK_NOT_FOUND",
                    ErrorMessage = "Lock not found"
                };
            }

            var lockData = lockState.Value;

            // Check if lock expired
            double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (now >= lockData.ExpiresAt)
            {
                return new ExtendLockResponse
                {
                    Success = false,
                    NewExpiresAt = 0,
                    ErrorCode = "LOCK_EXPIRED",
                    ErrorMessage = "Lock has expired"
                };
            }

            // Calculate new expiry time (add to current ExpiresAt, not now)
            double newExpiresAt = lockData.ExpiresAt + request.AdditionalTtlSeconds;

            // Update lock state with new expiry
            var updatedLock = lockData with { ExpiresAt = newExpiresAt };
            await StateManager.SetStateAsync($"{lockId}-lock", updatedLock);

            // File the id under its new expiry bucket so the sweep will still find it once the
            // extension runs out. The old entry is left behind on purpose, rather than rewriting a
            // potentially huge bucket here: once the old bucket comes due, the sweep sees the lock's
            // real ExpiresAt falls in an indexed later bucket and drops the duplicate.
            if (!IsSessionActor() && ExpiryBucketFor(newExpiresAt) != ExpiryBucketFor(lockData.ExpiresAt))
            {
                metadata = await IndexLocksAsync(metadata, [lockId], newExpiresAt);
                await SetMetadataAsync(metadata);
            }

            await SaveStateAndReapAsync();


            Logger.LogDebug($"Extended lock {lockId} by {request.AdditionalTtlSeconds}s, new expiry: {newExpiresAt}");

            return new ExtendLockResponse
            {
                Success = true,
                NewExpiresAt = newExpiresAt,
                ErrorCode = null,
                ErrorMessage = null
            };
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error in ExtendLockAsync");
            return new ExtendLockResponse
            {
                Success = false,
                NewExpiresAt = 0,
                ErrorCode = "INTERNAL_ERROR",
                ErrorMessage = $"Error: {ex.Message}"
            };
        }
    }

    private const string ExtendOutcomeExtended = "EXTENDED";

    /// <summary>
    /// Renews up to MaxAcknowledgeBatchSize locks in one turn, each checked as ExtendLock checks it,
    /// with every change in a single save. A lock is renewed to expire TtlSeconds from now rather
    /// than having time added, so a renewer that runs late, or renews twice, can't let it drift.
    /// </summary>
    public async Task<ExtendLockBatchResponse> ExtendLockBatch(ExtendLockBatchRequest request)
    {
        try
        {
            var lockIds = request.LockIds ?? [];
            string? validationError =
                lockIds.Count == 0 || lockIds.Count > MaxAcknowledgeBatchSize ? $"lockIds must contain between 1 and {MaxAcknowledgeBatchSize} ids"
                : lockIds.Distinct().Count() != lockIds.Count ? "lockIds must not contain duplicates"
                : request.TtlSeconds <= 0 ? "ttlSeconds must be positive"
                : null;
            if (validationError != null)
            {
                return new ExtendLockBatchResponse { Success = false, Message = validationError, ErrorCode = "VALIDATION_ERROR" };
            }

            var metadata = await GetMetadataAsync();
            if (!TryAuthorizeSessionLease(metadata, request.LeaseId, out var leaseErrorCode, out var leaseErrorMessage))
            {
                return new ExtendLockBatchResponse { Success = false, Message = leaseErrorMessage ?? string.Empty, ErrorCode = leaseErrorCode };
            }

            var results = new List<ExtendLockResult>(lockIds.Count);
            var reindex = new List<(string LockId, double NewExpiresAt)>();
            // Sub-second, unlike the whole seconds elsewhere: truncating now would cost a renewed
            // lock up to a second of its TTL, which a short TTL can't spare between renewals.
            double now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

            foreach (var lockId in lockIds)
            {
                if (string.IsNullOrEmpty(lockId))
                {
                    results.Add(new ExtendLockResult { LockId = string.Empty, Outcome = "INVALID_LOCK_ID" });
                    continue;
                }

                var lockState = await StateManager.TryGetStateAsync<LockState>($"{lockId}-lock");
                if (!lockState.HasValue)
                {
                    results.Add(new ExtendLockResult { LockId = lockId, Outcome = "LOCK_NOT_FOUND" });
                    continue;
                }

                var lockData = lockState.Value;
                if (now >= lockData.ExpiresAt)
                {
                    results.Add(new ExtendLockResult { LockId = lockId, Outcome = "LOCK_EXPIRED" });
                    continue;
                }

                double newExpiresAt = Math.Max(lockData.ExpiresAt, now + request.TtlSeconds);
                if (newExpiresAt == lockData.ExpiresAt)
                {
                    results.Add(new ExtendLockResult { LockId = lockId, Outcome = ExtendOutcomeExtended, NewExpiresAt = newExpiresAt });
                    continue;
                }
                await StateManager.SetStateAsync($"{lockId}-lock", lockData with { ExpiresAt = newExpiresAt });
                if (!IsSessionActor() && ExpiryBucketFor(newExpiresAt) != ExpiryBucketFor(lockData.ExpiresAt))
                {
                    reindex.Add((lockId, newExpiresAt));
                }

                results.Add(new ExtendLockResult { LockId = lockId, Outcome = ExtendOutcomeExtended, NewExpiresAt = newExpiresAt });
            }

            if (results.Any(r => r.Outcome == ExtendOutcomeExtended))
            {
                // File each moved lock under its new expiry bucket, one index write per bucket. As in
                // ExtendLock, the stale entry in the old bucket is left for the sweep to drop.
                foreach (var bucket in reindex.GroupBy(r => ExpiryBucketFor(r.NewExpiresAt)))
                {
                    metadata = await IndexLocksAsync(metadata, bucket.Select(r => r.LockId).ToList(), bucket.First().NewExpiresAt);
                }
                if (reindex.Count > 0)
                {
                    await SetMetadataAsync(metadata);
                }

                await SaveStateAndReapAsync();
            }

            int extended = results.Count(r => r.Outcome == ExtendOutcomeExtended);
            return new ExtendLockBatchResponse
            {
                Success = true,
                Message = $"Extended {extended} of {lockIds.Count} locks",
                Results = results
            };
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error in ExtendLockBatch");
            return new ExtendLockBatchResponse { Success = false, Message = $"Error: {ex.Message}", ErrorCode = "INTERNAL_ERROR" };
        }
    }

    public async Task<DeadLetterResponse> DeadLetter(DeadLetterRequest request)
    {
        try
        {
            var metadata = await GetMetadataAsync();
            if (!TryAuthorizeSessionLease(metadata, request.LeaseId, out var leaseErrorCode, out var leaseErrorMessage))
            {
                return new DeadLetterResponse
                {
                    Status = "ERROR",
                    ErrorCode = leaseErrorCode,
                    Message = leaseErrorMessage
                };
            }

            // Nothing leaves a dead-letter queue for another one; the lock is left as it was.
            if (IsDeadLetterQueue())
            {
                return new DeadLetterResponse
                {
                    Status = "ERROR",
                    ErrorCode = "DEADLETTER_NOT_ALLOWED",
                    Message = "Items in a dead-letter queue cannot be dead-lettered"
                };
            }

            // Validate lock_id
            if (string.IsNullOrEmpty(request.LockId))
            {
                return new DeadLetterResponse
                {
                    Status = "ERROR",
                    ErrorCode = "INVALID_LOCK_ID",
                    Message = "lock_id cannot be empty"
                };
            }

            string lockId = request.LockId;

            // Get lock state
            var lockState = await StateManager.TryGetStateAsync<LockState>($"{lockId}-lock");
            if (!lockState.HasValue)
            {
                return new DeadLetterResponse
                {
                    Status = "ERROR",
                    ErrorCode = "LOCK_NOT_FOUND",
                    Message = "Lock not found"
                };
            }

            var lockData = lockState.Value;

            // Check if lock expired
            double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            if (now >= lockData.ExpiresAt)
            {
                // Lock expired - return error without restoring to queue
                return new DeadLetterResponse
                {
                    Status = "ERROR",
                    ErrorCode = "LOCK_EXPIRED",
                    Message = "Lock has expired"
                };
            }

            // Before the DLQ enqueue too: a failure after it would leave the item for a retry to dead-letter twice.
            await ReadSessionLockIndexAsync();
            string? dlqActorId = await MoveLockToDeadLetterAsync(lockId, lockData, metadata);
            if (dlqActorId == null)
            {
                return new DeadLetterResponse
                {
                    Status = "ERROR",
                    ErrorCode = "DLQ_ENQUEUE_FAILED",
                    Message = "Failed to enqueue item to dead letter queue"
                };
            }

            return new DeadLetterResponse
            {
                Status = "SUCCESS",
                DlqId = dlqActorId,
                Message = "Item moved to dead letter queue and removed from main queue"
            };
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error in DeadLetterAsync");
            return new DeadLetterResponse
            {
                Status = "ERROR",
                ErrorCode = "INTERNAL_ERROR",
                Message = $"Error: {ex.Message}"
            };
        }
    }

    /// <summary>
    /// Enqueues a locked item to the dead-letter queue, then voids its lock and commits. DLQ-first,
    /// so a failure leaves the lock in place rather than losing the item. Returns the DLQ actor id,
    /// or null if the DLQ refused it.
    /// </summary>
    private async Task<string?> MoveLockToDeadLetterAsync(string lockId, LockState lockData, ActorMetadata metadata)
    {
        string dlqActorId = $"{Id.GetId()}{DeadLetterActorIdSuffix}";
        var enqueueResult = await EnqueueToDeadLetterAsync([DeadLetterItem(lockData)]);

        if (!enqueueResult.Success)
        {
            return null;
        }

        // Item already removed from the main queue during DequeueLocked - just void the lock.
        await StateManager.RemoveStateAsync($"{lockId}-lock");

        await DeindexSessionLockAsync(lockId);
        await SetMetadataAsync(metadata with { LockCount = metadata.LockCount - 1 });

        await SaveStateAndReapAsync();
        RememberSettled(lockId);

        return dlqActorId;
    }

    /// <summary>
    /// Returns a locked item to the position it was taken from and voids the lock - an immediate,
    /// holder-initiated version of lock expiry. Counts as a delivery attempt, so past
    /// MaxDeliveryCount the item is dead-lettered instead, which stops a nack loop spinning forever.
    /// </summary>
    public async Task<NackResponse> Nack(NackRequest request)
    {
        try
        {
            var metadata = await GetMetadataAsync();
            if (!TryAuthorizeSessionLease(metadata, request.LeaseId, out var leaseErrorCode, out var leaseErrorMessage))
            {
                return new NackResponse
                {
                    Success = false,
                    Message = leaseErrorMessage ?? string.Empty,
                    ErrorCode = leaseErrorCode
                };
            }

            if (string.IsNullOrEmpty(request.LockId))
            {
                return new NackResponse
                {
                    Success = false,
                    Message = "lock_id cannot be empty",
                    ErrorCode = "INVALID_LOCK_ID"
                };
            }

            string lockId = request.LockId;

            var lockState = await StateManager.TryGetStateAsync<LockState>($"{lockId}-lock");
            if (!lockState.HasValue)
            {
                return new NackResponse
                {
                    Success = false,
                    Message = "Lock not found",
                    ErrorCode = "LOCK_NOT_FOUND"
                };
            }

            var lockData = lockState.Value;

            // Same rule as Acknowledge: on a plain queue an expired lock already belongs to the sweep;
            // on a session actor the lease (checked above) is the only authority.
            if (!IsSessionActor() && DateTimeOffset.UtcNow.ToUnixTimeSeconds() >= lockData.ExpiresAt)
            {
                return new NackResponse
                {
                    Success = false,
                    Message = "Lock has expired",
                    ErrorCode = "LOCK_EXPIRED"
                };
            }

            // Before the restore, the removal, or the DLQ enqueue past the max - see ReadSessionLockIndexAsync.
            await ReadSessionLockIndexAsync();

            // Going back into the queue is where message expiry is checked again. An expired item is
            // removed rather than restored, and the nack isn't counted as a delivery.
            if (IsExpired(lockData.ExpiryAt, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
            {
                if (DeadLettersOnExpiry)
                {
                    string? expiredDlqActorId = await MoveLockToDeadLetterAsync(lockId, lockData, metadata);
                    return expiredDlqActorId == null
                        ? new NackResponse
                        {
                            Success = false,
                            Message = "Failed to enqueue item to dead letter queue",
                            ErrorCode = "DLQ_ENQUEUE_FAILED",
                            DeliveryCount = lockData.DeliveryCount
                        }
                        : new NackResponse
                        {
                            Success = true,
                            Message = "Item expired and was moved to dead letter queue",
                            DeadLettered = true,
                            DeliveryCount = lockData.DeliveryCount,
                            DlqId = expiredDlqActorId
                        };
                }

                await StateManager.RemoveStateAsync($"{lockId}-lock");
                await DeindexSessionLockAsync(lockId);
                await SetMetadataAsync(metadata with { LockCount = Math.Max(0, metadata.LockCount - 1) });
                await DropExpiredAsync([lockData.Blob]);
                await SaveStateAndReapAsync();
                RememberSettled(lockId);

                return new NackResponse
                {
                    Success = true,
                    Message = "Item expired and was removed",
                    DeliveryCount = lockData.DeliveryCount
                };
            }

            int deliveryCount = lockData.DeliveryCount + (request.Undelivered ? 0 : 1);

            if (ExceedsMaxDeliveryCount(deliveryCount))
            {
                string? dlqActorId = await MoveLockToDeadLetterAsync(lockId, lockData, metadata);
                if (dlqActorId == null)
                {
                    return new NackResponse
                    {
                        Success = false,
                        Message = "Failed to enqueue item to dead letter queue",
                        ErrorCode = "DLQ_ENQUEUE_FAILED",
                        DeliveryCount = lockData.DeliveryCount
                    };
                }

                Logger.LogWarning(
                    "Nack of lock {LockId} exceeded MaxDeliveryCount {MaxDeliveryCount}; dead-lettered",
                    lockId, _lockConfig.MaxDeliveryCount);

                return new NackResponse
                {
                    Success = true,
                    Message = "Item exceeded max delivery count and was moved to dead letter queue",
                    DeadLettered = true,
                    DeliveryCount = deliveryCount,
                    DlqId = dlqActorId
                };
            }

            await RestoreInOrderInternal([ReclaimedItem(lockData, deliveryCount)], lockData.Priority);
            await StateManager.RemoveStateAsync($"{lockId}-lock");
            await DeindexSessionLockAsync(lockId);

            // Re-read: the restore staged queue/metadata updates of its own.
            metadata = await GetMetadataAsync();
            await SetMetadataAsync(metadata with { LockCount = Math.Max(0, metadata.LockCount - 1) });

            await SaveStateAndReapAsync();
            RememberSettled(lockId);

            Logger.LogDebug("Nacked lock {LockId}; item returned to its original position", lockId);

            return new NackResponse
            {
                Success = true,
                Message = "Item returned to queue",
                DeliveryCount = deliveryCount
            };
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error in NackAsync");
            return new NackResponse
            {
                Success = false,
                Message = $"Error: {ex.Message}",
                ErrorCode = "INTERNAL_ERROR"
            };
        }
    }

    /// <summary>
    /// Generate a cryptographically secure 11-character alphanumeric lock ID.
    /// </summary>
    private string GenerateLockId()
    {
        // Generate 11-character alphanumeric string 
        const string chars = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var bytes = new byte[LockIdLength];
        using (var rng = RandomNumberGenerator.Create())
        {
            rng.GetBytes(bytes);
        }

        var result = new StringBuilder(LockIdLength);
        foreach (var b in bytes)
        {
            result.Append(chars[b % chars.Length]);
        }

        return result.ToString();
    }

    /// <summary>A priority's segmented list. Segments live at "queue_{priority}_seg_{n}" (see SegmentKey).</summary>
    private SegmentedQueue<QueueSegmentItem> Segments(int priority) =>
        new(StateManager, $"queue_{priority}", MaxSegmentSize, Logger, _payloadConfig.SegmentMaxBytes,
            i => PayloadStoreConfig.InlineSize(i.Stored(), i.ApplicationProperties));

    /// <summary>
    /// Offloads a priority's full segments beyond the buffer, and stages the updated range. Called after
    /// Enqueue. Best-effort: failures are logged, never thrown.
    /// </summary>
    private async Task CheckAndOffloadSegmentsAsync(int priority, ActorMetadata metadata)
    {
        if (!metadata.Queues.TryGetValue(priority, out var queueMeta))
            return;

        var updated = await Segments(priority).OffloadAsync(queueMeta, metadata.Config.BufferSegments);
        if (updated != queueMeta)
        {
            await SetMetadataAsync(metadata with { Queues = new Dictionary<int, QueueMetadata>(metadata.Queues) { [priority] = updated } });
        }
    }

    /// <summary>
    /// Loads back a priority's offloaded segments that are now within the buffer, and stages the updated
    /// range. Called before Dequeue. A missing segment marks the queue corrupted (saved at once, so it
    /// survives this turn) and throws: serving past it would lose items.
    /// </summary>
    private async Task<ActorMetadata> CheckAndLoadSegmentsAsync(int priority, ActorMetadata metadata)
    {
        if (!metadata.Queues.TryGetValue(priority, out var queueMeta))
            return metadata;

        QueueMetadata updated;
        try
        {
            updated = await Segments(priority).LoadAsync(queueMeta, metadata.Config.BufferSegments);
        }
        catch (SegmentMissingException ex)
        {
            string errorMsg = $"CORRUPTED: Segment {ex.Segment} priority {priority} missing or empty. " +
                              $"Offloaded range: {(ex.Range.HeadOffloadedSegment, ex.Range.TailOffloadedSegment)}. " +
                              $"Actor ID: {Id.GetId()}. Manual intervention required.";

            await SetMetadataAsync(metadata with
            {
                Queues = new Dictionary<int, QueueMetadata>(metadata.Queues) { [priority] = ex.Range },
                ErrorMessage = errorMsg
            });
            await SaveStateAndReapAsync();  // Persist error state immediately

            Logger.LogCritical($"[LOAD-MISSING] Actor {Id.GetId()}, Segment {ex.Segment}, Priority {priority}: {errorMsg}");
            throw new InvalidOperationException(errorMsg);
        }

        if (updated == queueMeta)
            return metadata;

        metadata = metadata with { Queues = new Dictionary<int, QueueMetadata>(metadata.Queues) { [priority] = updated } };
        await SetMetadataAsync(metadata);
        return metadata;
    }
}
