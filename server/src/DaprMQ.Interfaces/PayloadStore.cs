using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace DaprMQ.Interfaces;

/// <summary>Storage rule of large-payload-offload.md: JSON over InlineMaxBytes goes to the Binary Store.</summary>
public class PayloadStoreConfig
{
    /// <summary>Largest JSON, in UTF-8 bytes, kept inline. 0 turns offload off.</summary>
    public int InlineMaxBytes { get; init; } = 65536;
}

/// <summary>Moves payloads between items and the Binary Store on the API server's side of the actor call.</summary>
public interface IPayloadStore
{
    /// <summary>
    /// Returns the items with every payload over the inline limit uploaded and replaced by a Blob. Each
    /// blob's deletion is scheduled for its item's expiry plus a grace period before it is uploaded. If
    /// any upload fails, the blobs already uploaded are deleted and the failure is thrown.
    /// </summary>
    Task<List<EnqueueItem>> OffloadAsync(string queueId, IReadOnlyList<EnqueueItem> items, CancellationToken cancellationToken = default);

    /// <summary>The item's JSON: itemJson itself, or the blob's content. Throws ObjectNotFoundException if the blob is gone.</summary>
    Task<string> ReadAsync(string itemJson, BlobRef? blob, CancellationToken cancellationToken = default);

    /// <summary>Deletes the blobs now. Best-effort: a failure is logged and left to the reaper.</summary>
    Task DeleteAsync(IEnumerable<BlobRef?> blobs);
}

public partial class PayloadStore(
    IObjectStore objectStore,
    IBlobReaperActorInvoker reaper,
    PayloadStoreConfig config,
    TimeProvider time,
    ILogger<PayloadStore> logger) : IPayloadStore
{
    private const int MaxParallelUploads = 8;
    private const string JsonContentType = "application/json";

    [GeneratedRegex("[^A-Za-z0-9_-]")]
    private static partial Regex InvalidPrefixChars();

    /// <summary>The queue id with every character the store won't take in a key replaced by '_'.</summary>
    public static string KeyPrefix(string queueId) =>
        queueId.Length == 0 ? "_" : InvalidPrefixChars().Replace(queueId, "_");

    public async Task<List<EnqueueItem>> OffloadAsync(string queueId, IReadOnlyList<EnqueueItem> items, CancellationToken cancellationToken = default)
    {
        var result = items.ToList();
        if (config.InlineMaxBytes <= 0)
        {
            return result;
        }

        var large = Enumerable.Range(0, result.Count)
            .Where(i => result[i].Blob == null && Encoding.UTF8.GetByteCount(result[i].ItemJson) > config.InlineMaxBytes)
            .ToList();
        if (large.Count == 0)
        {
            return result;
        }

        var prefix = KeyPrefix(queueId);
        var uploaded = new BlobRef?[result.Count];
        try
        {
            await Parallel.ForEachAsync(large,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelUploads, CancellationToken = cancellationToken },
                async (i, ct) =>
                {
                    var item = result[i];
                    var objectId = Guid.NewGuid().ToString("N");
                    var key = $"{prefix}/{objectId}";
                    // Scheduled first: a blob that exists always has a deletion coming.
                    await BlobReaping.ScheduleDeletionAsync(reaper, key, BlobReaping.DelayUntilExpiryGrace(item.ExpiryAt, time));
                    var bytes = Encoding.UTF8.GetBytes(item.ItemJson);
                    using var content = new MemoryStream(bytes);
                    var stored = await objectStore.UploadAsync(prefix, objectId, content, JsonContentType, ct);
                    uploaded[i] = new BlobRef(stored, bytes.Length, JsonContentType);
                });
        }
        catch
        {
            await DeleteAsync(uploaded);
            throw;
        }

        foreach (var i in large)
        {
            result[i] = result[i] with { ItemJson = string.Empty, Blob = uploaded[i] };
        }
        return result;
    }

    public async Task<string> ReadAsync(string itemJson, BlobRef? blob, CancellationToken cancellationToken = default)
    {
        if (blob == null)
        {
            return itemJson;
        }
        await using var stream = await objectStore.DownloadAsync(blob.Key, cancellationToken);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    public async Task DeleteAsync(IEnumerable<BlobRef?> blobs)
    {
        foreach (var blob in blobs)
        {
            if (blob == null)
            {
                continue;
            }
            try
            {
                await objectStore.DeleteAsync(blob.Key);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to delete blob {BlobKey}; its reaper will delete it later", blob.Key);
            }
        }
    }
}
