using System.Text.Json;

namespace DaprMQ.Client;

// Mirrors DaprMQ.ApiServer.Models.ApiModels.cs, client side. Field names/casing match the
// server's camelCase JSON convention (System.Text.Json, PropertyNamingPolicy.CamelCase).

internal record EnqueueResponseWire(bool Success, string Message, int ItemsEnqueued, int ItemsDeduplicated = 0, int ItemsScheduled = 0, List<string>? ScheduleIds = null);

internal record DequeueLockedItemWire(
    string? Payload, string? PayloadBase64, int Priority, string LockId, double LockExpiresAt,
    double? ExpiryAt = null, int? ExpiryTtlSeconds = null, int? OriginalExpiryTtlSeconds = null,
    string? ObjectClaimToken = null, long? PayloadSize = null, string? ContentType = null,
    Dictionary<string, string>? ApplicationProperties = null, int DeliveryCount = 1, bool? PayloadIsText = null);

internal record DequeueLockedResponseWire(List<DequeueLockedItemWire> Items, bool Locked, string? Message = null);

internal record LockedResponseWire(string? Message, double? LockExpiresAt);

internal record AcknowledgeResponseWire(bool Success, string Message, int ItemsAcknowledged = 0, string? ErrorCode = null);

internal record LockAcknowledgeResultWire(string LockId, string Outcome);

internal record AcknowledgeBatchResponseWire(bool Success, string Message, int ItemsAcknowledged, List<LockAcknowledgeResultWire>? Results = null, string? ErrorCode = null);

internal record ExtendLockResponseWire(long NewExpiresAt, string LockId);

internal record DeadLetterResponseWire(bool Success, string Message, string? ErrorCode = null, string? DlqId = null);

internal record NackResponseWire(bool Success, string Message, bool DeadLettered = false, int DeliveryCount = 0, string? DlqId = null, string? ErrorCode = null);

internal record ErrorResponseWire(string Message, bool Success = false);

internal record AcceptSessionResponseWire(string SessionId, string LeaseId, double LeaseExpiresAt);

internal record RenewSessionLeaseResponseWire(double NewExpiresAt);

internal record ReleaseSessionResponseWire(bool Success);
