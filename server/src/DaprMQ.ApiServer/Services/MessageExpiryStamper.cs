using DaprMQ.Interfaces;

namespace DaprMQ.ApiServer.Services;

/// <summary>
/// Validates a producer's time to live and turns it into an absolute expiry, once, when the API server
/// receives the request. Actors never compute an expiry or apply the default.
/// </summary>
public class MessageExpiryStamper(ExpiryConfig config, TimeProvider timeProvider)
{
    /// <summary>The 400 / InvalidArgument message for an out-of-range time to live, or null if it is valid or omitted.</summary>
    public string? Validate(int? expiryTtlSeconds) =>
        expiryTtlSeconds is int ttl && !config.IsValidExpiryTtl(ttl)
            ? $"expiryTtlSeconds must be between {config.MinExpiryTtlSeconds} and {ExpiryConfig.MaxExpiryTtlSeconds}"
            : null;

    /// <summary>The API server's clock, which also decides whether a deliverAt is in the future.</summary>
    public DateTimeOffset UtcNow => timeProvider.GetUtcNow();

    /// <summary>True if <paramref name="deliverAt"/> is set and later than now: the enqueue must be scheduled.</summary>
    public bool IsFuture(DateTimeOffset? deliverAt) => deliverAt > UtcNow;

    /// <summary>
    /// Sets ExpiryTtlSeconds (the producer's, or the default) and ExpiryAt = from + ExpiryTtlSeconds, where
    /// from is a future deliverAt (a message can't expire before it is due) or otherwise now.
    /// </summary>
    public EnqueueItem Stamp(EnqueueItem item, int? expiryTtlSeconds, DateTimeOffset? deliverAt = null)
    {
        int ttl = expiryTtlSeconds ?? config.DefaultExpiryTtlSeconds;
        var from = IsFuture(deliverAt) ? deliverAt!.Value : UtcNow;
        return item with
        {
            ExpiryTtlSeconds = ttl,
            ExpiryAt = from.ToUnixTimeSeconds() + ttl
        };
    }
}
