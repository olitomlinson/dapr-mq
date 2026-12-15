using System.Security.Cryptography;
using System.Text;
using Dapr.Actors;
using DaprMQ.Interfaces;
using Microsoft.Extensions.Logging;

namespace DaprMQ;

/// <summary>Schedules deletion of an offloaded blob. Shared by every actor that can discard a blob-reference item.</summary>
internal static class BlobReaping
{
    /// <summary>
    /// If itemJson is a blob-reference envelope, schedules deletion of its blob on BlobReaperActor after
    /// the backstop delay. Best-effort: a failure is logged, never thrown.
    /// </summary>
    public static async Task ScheduleIfNeededAsync(IBlobReaperActorInvoker invoker, BlobReapConfig config, string? itemJson, ILogger logger)
    {
        if (itemJson == null || !BlobReferenceEnvelope.TryParse(itemJson, out var blobReference))
        {
            return;
        }

        // Blob references contain '/' (e.g. "prefix/objectId"), which breaks Dapr's actor HTTP
        // routing if used directly as an ActorId (the id is embedded as a URL path segment).
        // Derive a stable, slash-free id instead, so repeated calls for the same blob target the
        // same reaper actor instance rather than fanning out unboundedly.
        var reaperActorId = new ActorId(HashBlobReference(blobReference!));
        try
        {
            await invoker.InvokeMethodAsync<ScheduleDeletionRequest>(
                reaperActorId,
                "ScheduleDeletion",
                new ScheduleDeletionRequest
                {
                    BlobReference = blobReference!,
                    DelaySeconds = config.BackstopSeconds
                });
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to schedule blob reaping for {BlobReference}", blobReference);
        }
    }

    public static string HashBlobReference(string blobReference) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blobReference)));
}
