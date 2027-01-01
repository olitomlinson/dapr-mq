namespace DaprMQ.Client;

public interface IDaprMQClient
{
    Task<EnqueueResult> EnqueueAsync(string queueId, IEnumerable<EnqueueItemDto> items, CancellationToken ct = default);

    /// <summary>
    /// Cancels a scheduled item before it is delivered. Throws ScheduleNotFoundException once it has been
    /// delivered, was already cancelled, or never existed.
    /// </summary>
    Task CancelScheduledAsync(string queueId, string scheduleId, CancellationToken ct = default);

    /// <summary>
    /// Enqueues one item whose payload is <paramref name="content"/>, streamed to the server (up to its
    /// DAPRMQ_OBJECT_MAX_BYTES, 1 GiB by default) without being buffered. JSON small enough is stored
    /// inline; anything else goes to the Binary Store. Retried only when the stream can seek back.
    /// </summary>
    Task<EnqueueResult> EnqueueStreamAsync(string queueId, Stream content, string contentType, EnqueueStreamOptions? options = null, CancellationToken ct = default);

    /// <summary>
    /// Locks and returns one item with its payload as a stream, however large; null when the queue is
    /// empty. Dispose the item when done, then settle it by LockId.
    /// </summary>
    Task<DequeueStreamResult?> DequeueStreamAsync(string queueId, int lockTtlSeconds = 30, string? leaseId = null, bool allowCompetingConsumers = false, CancellationToken ct = default);

    /// <summary>Fetches a payload by the claim token a dequeue or Consume delivery carried. Dispose it.</summary>
    Task<PayloadStream> OpenObjectAsync(string objectClaimToken, CancellationToken ct = default);

    Task<DequeueLockedResult?> DequeueLockedAsync(string queueId, int count = 1, int lockTtlSeconds = 30, string? leaseId = null, bool allowCompetingConsumers = false, CancellationToken ct = default);

    Task AcknowledgeAsync(string queueId, string lockId, string? leaseId = null, CancellationToken ct = default);

    /// <summary>
    /// Acknowledges up to 1,000 locks in one call, with an outcome per lock: one lock that expired or
    /// was already settled does not fail the rest. Throws only for whole-call failures (bad lease,
    /// invalid request). An unknown outcome is retried automatically, since re-sending is harmless;
    /// after such a retry, <see cref="AcknowledgeOutcomes.LockNotFound"/> can mean "already settled".
    /// </summary>
    Task<AcknowledgeBatchResult> AcknowledgeBatchAsync(string queueId, IReadOnlyList<string> lockIds, string? leaseId = null, CancellationToken ct = default);

    Task ExtendLockAsync(string queueId, string lockId, int additionalTtlSeconds, string? leaseId = null, CancellationToken ct = default);

    Task DeadLetterAsync(string queueId, string lockId, string? leaseId = null, CancellationToken ct = default);

    /// <summary>
    /// Returns a locked item to its original position in the queue. Counts as a delivery attempt:
    /// past the server's max delivery count the item is dead-lettered instead
    /// (<see cref="NackResult.DeadLettered"/>).
    /// </summary>
    Task<NackResult> NackAsync(string queueId, string lockId, string? leaseId = null, CancellationToken ct = default);

    Task<SessionLease?> AcceptSessionAsync(string queueId, string? sessionId = null, int leaseSeconds = 30, CancellationToken ct = default);

    Task<SessionLease> RenewSessionLeaseAsync(string queueId, string sessionId, string leaseId, int additionalSeconds = 30, CancellationToken ct = default);

    Task ReleaseSessionAsync(string queueId, string sessionId, string leaseId, CancellationToken ct = default);

    /// <summary>
    /// Claims a session (any available one if <paramref name="sessionId"/> is null) and streams its items
    /// until it has been empty for <paramref name="sessionIdleTimeoutSeconds"/> (0 = the lease length).
    /// Stopping - by token, break or error - half-closes the stream, so the server applies every
    /// settlement already sent and releases the session. If the stream breaks, the session stays this
    /// client's until its lease runs out: see <see cref="ConsumeSessionOptions.Resume"/>.
    /// </summary>
    IAsyncEnumerable<SessionDelivery> ConsumeSessionAsync(
        string queueId, string? sessionId, int leaseSeconds, int prefetchCount, CancellationToken ct = default,
        int sessionIdleTimeoutSeconds = 0, ConsumeSessionOptions? options = null);

    /// <summary>
    /// Opens a Consume stream on a plain queue: the server keeps up to
    /// <see cref="ConsumeOptions.PrefetchCount"/> locked items delivered, refills as they are settled,
    /// and renews their locks. Stopping - by token, break or error - half-closes the stream, so the
    /// server applies every settlement already sent and returns the unsettled items straight away.
    /// </summary>
    IAsyncEnumerable<QueueDelivery> ConsumeAsync(string queueId, ConsumeOptions? options = null, CancellationToken ct = default);

    Task WaitForReadyAsync(string service = DaprMQClient.OperationsHealthService, CancellationToken ct = default);
}
