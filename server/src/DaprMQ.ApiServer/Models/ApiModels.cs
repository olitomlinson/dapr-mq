using System.Text.Json.Serialization;
using System.Text.Json;

namespace DaprMQ.ApiServer.Models;

// Request models
public record ApiEnqueueRequest(
    List<ApiEnqueueItem> Items
);

public record ApiEnqueueItem(
    // The payload as text, as is. Exactly one of Payload and PayloadBase64 is set (typed-items.md).
    string? Payload = null,
    int Priority = 1,
    string? IdempotencyKey = null,
    string? SessionId = null,
    int? ExpiryTtlSeconds = null,
    // No sooner than this time. A future one sends the whole enqueue to the target's ScheduleActor.
    DateTimeOffset? DeliverAt = null,
    // The producer's string key/value pairs, stored and delivered with the item.
    IReadOnlyDictionary<string, string>? ApplicationProperties = null,
    // The payload's bytes, base64-encoded.
    string? PayloadBase64 = null,
    // A media type, at most 255 characters, parameters allowed. Defaults to application/json.
    string? ContentType = null
);

public record ApiAcknowledgeRequest(
    string LockId
);

public record ApiAcknowledgeBatchRequest(
    List<string> LockIds
);

public record ApiNackRequest(
    string LockId
);

public record ApiExtendLockRequest(
    string LockId,
    int AdditionalTtlSeconds = 30
);

// Response models
public record ApiEnqueueResponse(
    bool Success,
    string Message,
    int ItemsEnqueued,
    int ItemsDeduplicated = 0,
    int ItemsScheduled = 0,
    // Parallel to the request's items when the enqueue was scheduled; null when it took the immediate path.
    List<string>? ScheduleIds = null
);

public record ApiDequeueResponse(
    List<ApiDequeueItem> Items
);

public record ApiDequeueItem(
    // The payload in the form it was sent: text in Payload, bytes base64-encoded in PayloadBase64.
    // Neither is set for a claim token.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Payload,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PayloadBase64,
    int Priority,
    double? ExpiryAt = null,
    int? ExpiryTtlSeconds = null,
    int? OriginalExpiryTtlSeconds = null,
    // A payload too large to return inline (large-payload-offload.md): neither payload field is set, and the
    // payload is fetched with GET /object/{ObjectClaimToken}.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObjectClaimToken = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PayloadSize = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContentType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? ApplicationProperties = null,
    // With a claim token: whether the payload was sent as text (payload) rather than bytes.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PayloadIsText = null
);

public record ApiDequeueLockedResponse(
    List<ApiDequeueLockedItem> Items,
    bool Locked,
    string? Message = null
);

public record ApiDequeueLockedItem(
    // The payload in the form it was sent: text in Payload, bytes base64-encoded in PayloadBase64.
    // Neither is set for a claim token.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Payload,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PayloadBase64,
    int Priority,
    string LockId,
    double LockExpiresAt,
    double? ExpiryAt = null,
    int? ExpiryTtlSeconds = null,
    int? OriginalExpiryTtlSeconds = null,
    // A payload too large to return inline (large-payload-offload.md): neither payload field is set, and the
    // payload is fetched with GET /object/{ObjectClaimToken}.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObjectClaimToken = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PayloadSize = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContentType = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? ApplicationProperties = null,
    // How many times the item has been delivered, counting this delivery (1 on the first).
    int DeliveryCount = 1,
    // With a claim token: whether the payload was sent as text (payload) rather than bytes.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PayloadIsText = null
);

public record ApiAcknowledgeResponse(
    bool Success,
    string Message,
    int ItemsAcknowledged = 0,
    string? ErrorCode = null
);

public record ApiAcknowledgeBatchResponse(
    bool Success,
    string Message,
    int ItemsAcknowledged,
    List<ApiAcknowledgeResult> Results,
    string? ErrorCode = null
);

public record ApiAcknowledgeResult(
    string LockId,
    string Outcome
);

public record ApiNackResponse(
    bool Success,
    string Message,
    bool DeadLettered = false,
    int DeliveryCount = 0,
    string? DlqId = null,
    string? ErrorCode = null
);

public record ApiErrorResponse(
    string Message,
    bool Success = false,
    // Machine-readable reason where one exists (e.g. UNAVAILABLE, DELIVERY_UNKNOWN); omitted otherwise.
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    string? ErrorCode = null
);

public record ApiLockedResponse(
    string? Message,
    double? LockExpiresAt
);

public record ApiExtendLockResponse(
    long NewExpiresAt,
    string LockId
);

public record ApiDeadLetterRequest(
    string LockId
);

public record ApiDeadLetterResponse(
    bool Success,
    string Message,
    string? ErrorCode = null,
    string? DlqId = null
);

public record ApiRegisterHttpSinkRequest(
    string Url,
    int MaxConcurrency = 5,
    int LockTtlSeconds = 30
);

public record ApiRegisterHttpSinkResponse(
    bool Success,
    string Message,
    string? HttpSinkActorId = null
);

public record ApiUnregisterHttpSinkResponse(
    bool Success,
    string Message
);

// Topic (pub/sub) models

public record ApiPublishRequest(
    List<ApiEnqueueItem> Items
);

public record ApiPublishResponse(
    bool Accepted,
    string PublishId,
    long Sequence
);

/// <summary>A scheduled publish: the topic hasn't received the items yet, so there is no publish id or sequence.</summary>
public record ApiScheduledPublishResponse(
    bool Accepted,
    List<string> ScheduleIds
);

public record ApiCancelScheduledResponse(
    bool Success
);

public record ApiSubscribeRequest(
    ApiRegisterHttpSinkRequest? HttpSink = null,
    bool? DedupEnabled = null
);

public record ApiSubscribeResponse(
    bool Success,
    string QueueActorId
);

public record ApiUnsubscribeResponse(
    bool Success
);

public record ApiListSubscribersResponse(
    List<string> SubscriberIds
);

public record ApiPublishStatusResponse(
    bool Complete,
    List<string> TargetSubscriberIds,
    List<string> DeliveredSubscriberIds
);

public record ApiResetCircuitBreakerResponse(
    bool Success
);

public record ApiCircuitBreakerStatusResponse(
    int ConsecutiveFailures,
    double? FirstFailureAt,
    double? NextRetryAt,
    bool Blacklisted
);

// Session models

public record ApiAcceptSessionRequest(
    string? SessionId = null,
    int LeaseSeconds = 30
);

public record ApiAcceptSessionResponse(
    string SessionId,
    string LeaseId,
    double LeaseExpiresAt
);

public record ApiRenewSessionLeaseRequest(
    string LeaseId,
    int AdditionalSeconds = 30
);

public record ApiRenewSessionLeaseResponse(
    double NewExpiresAt
);

public record ApiReleaseSessionRequest(
    string LeaseId
);

public record ApiReleaseSessionResponse(
    bool Success
);
