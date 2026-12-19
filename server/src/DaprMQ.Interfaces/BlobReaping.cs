using System.Security.Cryptography;
using System.Text;
using Dapr.Actors;

namespace DaprMQ.Interfaces;

/// <summary>
/// Schedules deletion of an offloaded blob on its BlobReaperActor. Shared by the API server, which
/// schedules a blob's deletion before uploading it, and every actor that settles or moves a blob item.
/// </summary>
public static class BlobReaping
{
    /// <summary>How long a blob outlives its item's expiry, so a late reader still finds it.</summary>
    public const int ExpiryGraceSeconds = 86400;

    public const string ScheduleDeletionMethod = nameof(IBlobReaperActor.ScheduleDeletion);
    public const string PostponeDeletionMethod = nameof(IBlobReaperActor.PostponeDeletion);

    /// <summary>Seconds from now until a blob whose item expires at expiryAt should be deleted.</summary>
    public static int DelayUntilExpiryGrace(double? expiryAt, TimeProvider time)
    {
        if (expiryAt is not { } at)
        {
            return int.MaxValue;
        }
        var seconds = at - time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0 + ExpiryGraceSeconds;
        return (int)Math.Clamp(Math.Ceiling(seconds), 1, int.MaxValue);
    }

    /// <summary>Replaces the blob's scheduled deletion with one delaySeconds from now. Throws on failure.</summary>
    public static Task ScheduleDeletionAsync(IBlobReaperActorInvoker invoker, string key, int delaySeconds) =>
        invoker.InvokeMethodAsync(ReaperId(key), ScheduleDeletionMethod,
            new ScheduleDeletionRequest { BlobReference = key, DelaySeconds = delaySeconds });

    /// <summary>Moves the blob's scheduled deletion to delaySeconds from now, only if that is later. Throws on failure.</summary>
    public static Task PostponeDeletionAsync(IBlobReaperActorInvoker invoker, string key, int delaySeconds) =>
        invoker.InvokeMethodAsync(ReaperId(key), PostponeDeletionMethod,
            new PostponeDeletionRequest { BlobReference = key, NewDelaySeconds = delaySeconds });

    /// <summary>
    /// Blob keys contain '/', which breaks Dapr's actor HTTP routing as an ActorId, so the reaper's id
    /// is a stable hash of the key.
    /// </summary>
    public static ActorId ReaperId(string key) => new(HashBlobReference(key));

    public static string HashBlobReference(string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
