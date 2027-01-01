namespace DaprMQ.ApiServer.Constants;

/// <summary>
/// Actor method names for nonremoting invocations.
/// </summary>
public static class ActorMethodNames
{
    public const string Enqueue = "Enqueue";
    public const string Dequeue = "Dequeue";
    public const string DequeueLocked = "DequeueLocked";
    public const string Acknowledge = "Acknowledge";
    public const string AcknowledgeBatch = "AcknowledgeBatch";
    public const string Nack = "Nack";
    public const string ExtendLock = "ExtendLock";
    public const string ExtendLockBatch = "ExtendLockBatch";
    public const string DeadLetter = "DeadLetter";
    public const string InitializeHttpSink = "InitializeHttpSink";
    public const string UninitializeHttpSink = "UninitializeHttpSink";
    public const string ConfigureDedup = "ConfigureDedup";

    public const string TestUnsafeUnload = "TestUnsafeUnload";

    public const string Publish = "Publish";
    public const string Subscribe = "Subscribe";
    public const string Unsubscribe = "Unsubscribe";
    public const string ListSubscribers = "ListSubscribers";
    public const string GetPublishStatus = "GetPublishStatus";
    public const string ResetCircuitBreaker = "ResetCircuitBreaker";
    public const string GetCircuitBreakerStatus = "GetCircuitBreakerStatus";

    public const string AcceptSession = "AcceptSession";
    public const string RenewSessionLease = "RenewSessionLease";
    public const string ReleaseSession = "ReleaseSession";
    public const string ReleaseAndAcceptSession = "ReleaseAndAcceptSession";
    public const string ResumeSession = "ResumeSession";
    public const string ReportSessionChanges = "ReportSessionChanges";

    public const string Schedule = "Schedule";
    public const string CancelScheduled = "CancelScheduled";

    public const string RegisterCatalogBatch = "RegisterBatchAsync";
    public const string RegisterScaledObjects = "RegisterAsync";
}
