namespace DaprMQ.ApiServer.Constants;

/// <summary>
/// DaprMQ's own HTTP headers (daprmq-header-prefix.md). All take the daprmq- prefix, so they stay apart from
/// generic header names and from app-property-*, which carries application properties.
/// </summary>
public static class HeaderNames
{
    // Enqueue and publish streams.
    public const string Priority = "daprmq-priority";
    public const string IdempotencyKey = "daprmq-idempotency-key";
    public const string SessionId = "daprmq-session-id";
    public const string DeliverAt = "daprmq-deliver-at";
    public const string ExpiryTtlSeconds = "daprmq-expiry-ttl-seconds";

    // Dequeue and settlement.
    public const string RequireAck = "daprmq-require-ack";
    public const string TtlSeconds = "daprmq-ttl-seconds";
    public const string AllowCompetingConsumers = "daprmq-allow-competing-consumers";
    public const string LeaseId = "daprmq-lease-id";
    public const string Count = "daprmq-count";

    // dequeue-stream responses.
    public const string LockId = "daprmq-lock-id";
    public const string LockExpiresAt = "daprmq-lock-expires-at";
    public const string DeliveryCount = "daprmq-delivery-count";
    public const string ExpiryAt = "daprmq-expiry-at";
}
