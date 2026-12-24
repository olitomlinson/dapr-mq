using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace DaprMQ.Interfaces;

/// <summary>Storage rule of large-payload-offload.md: JSON over InlineMaxBytes goes to the Binary Store.</summary>
public partial class PayloadStoreConfig
{
    /// <summary>Largest JSON kept inline, in bytes as stored (ItemJsonConverter.StoredSize). 0 turns offload off.</summary>
    public int InlineMaxBytes { get; init; } = 65536;

    /// <summary>Largest payload a buffered call returns inline; a larger one gets a claim token.</summary>
    public int InlineDeliveryMaxBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>
    /// A buffered dequeue stops adding items before its payloads pass this many bytes, so a batch stays
    /// under the 16 MiB sidecar and SDK limits. It always returns at least one item.
    /// </summary>
    public int BatchBudgetBytes { get; init; } = 12 * 1024 * 1024;

    /// <summary>
    /// Inline item bytes, as stored, that one save or actor call moves: returned or locked by a dequeue, restored
    /// from lapsed locks, dead-lettered on expiry, or delivered from a schedule. A turn's save can also
    /// rewrite one segment, so this plus SegmentMaxBytes must fit the sidecar's body limit (see Validate).
    /// At least one item always moves.
    /// </summary>
    public int TurnInlineMaxBytes { get; init; } = 8 * 1024 * 1024;

    /// <summary>The largest body the sidecar accepts (dapr.io/max-body-size), so the most one actor turn can save.</summary>
    public long DaprMaxBodyBytes { get; init; } = 16L * 1024 * 1024;

    /// <summary>
    /// Inline item bytes, as stored, in one queue segment. It bounds what an enqueue adds to its save by
    /// rewriting the last segment. An item over it gets a segment to itself.
    /// </summary>
    public int SegmentMaxBytes { get; init; } = 2 * 1024 * 1024;

    /// <summary>
    /// The most one request, and so one item, can hold inline. Saved with a segment and everything besides
    /// payloads, it fits the sidecar's body limit, so whether it is accepted doesn't depend on what is queued.
    /// </summary>
    public long RequestMaxBytes => DaprMaxBodyBytes - SegmentMaxBytes - EnvelopeBytes;

    /// <summary>The most items in one queue segment.</summary>
    public const int SegmentItems = 100;

    /// <summary>Room for everything besides payloads in one save or response: up to 1,000 items' own fields, and metadata.</summary>
    public const int EnvelopeBytes = 1024 * 1024;

    /// <summary>What every SDK accepts in one gRPC message (MaxReceiveMessageBytes).</summary>
    public const long SdkReceiveMaxBytes = 16L * 1024 * 1024;

    /// <summary>An item's bytes against TurnInlineMaxBytes. An offloaded item's are not in the actor.</summary>
    public static int InlineSize(string itemJson) => itemJson.Length == 0 ? 0 : ItemJsonConverter.StoredSize(itemJson);

    /// <summary>The quotes around a property's key and value, its colon and its comma.</summary>
    public const int PropertyOverheadBytes = 6;

    /// <summary>
    /// An item's ApplicationProperties as stored: escaped JSON of each key and value. Always inline, so they count
    /// toward the segment and turn budgets beside InlineSize, even when the payload is offloaded.
    /// </summary>
    public static int PropertiesSize(IReadOnlyDictionary<string, string>? properties) =>
        properties == null ? 0 : properties.Sum(p => InlineSize(p.Key) + InlineSize(p.Value) + PropertyOverheadBytes);

    /// <summary>An item's inline bytes: its JSON, if not offloaded, plus its properties.</summary>
    public static int InlineSize(string itemJson, IReadOnlyDictionary<string, string>? properties) =>
        InlineSize(itemJson) + PropertiesSize(properties);

    /// <summary>
    /// Throws unless the largest save, actor response and delivery these settings allow fit the sidecar's
    /// body limit and the SDKs' receive limit.
    /// </summary>
    public void Validate(long daprMaxBodyBytes)
    {
        if (InlineDeliveryMaxBytes < InlineMaxBytes)
        {
            throw new InvalidOperationException(
                "DAPRMQ_INLINE_DELIVERY_MAX_BYTES must be at least DAPRMQ_INLINE_MAX_BYTES: a payload stored inline is always returned inline.");
        }

        if (SegmentMaxBytes < 1)
        {
            throw new InvalidOperationException("DAPRMQ_SEGMENT_MAX_BYTES must be positive.");
        }

        var largestSave = (long)SegmentMaxBytes + Math.Max(TurnInlineMaxBytes, InlineMaxBytes) + EnvelopeBytes;
        if (largestSave > daprMaxBodyBytes)
        {
            throw new InvalidOperationException(
                $"DAPRMQ_SEGMENT_MAX_BYTES ({SegmentMaxBytes}) and DAPRMQ_INLINE_MAX_BYTES ({InlineMaxBytes}) allow an actor to save {largestSave} bytes at once, over the sidecar's " +
                $"limit of {daprMaxBodyBytes} (DAPRMQ_DAPR_MAX_BODY_SIZE, which must match dapr.io/max-body-size). Lower the first two or raise both others.");
        }

        var largestDelivery = (long)Math.Max(InlineDeliveryMaxBytes, BatchBudgetBytes) + EnvelopeBytes;
        if (largestDelivery > SdkReceiveMaxBytes)
        {
            throw new InvalidOperationException(
                $"DAPRMQ_INLINE_DELIVERY_MAX_BYTES ({InlineDeliveryMaxBytes}) allows a delivery of {largestDelivery} bytes, over the {SdkReceiveMaxBytes} the SDKs receive.");
        }
    }

    /// <summary>Reads a byte count written as a Kubernetes quantity, the form dapr.io/max-body-size takes: 16Mi, 16M or 16777216.</summary>
    public static long ParseSize(string value)
    {
        var match = SizePattern().Match(value);
        if (!match.Success || !long.TryParse(match.Groups[1].Value, out var number))
        {
            throw new InvalidOperationException($"'{value}' is not a size such as 16Mi");
        }
        return checked(number * match.Groups[2].Value switch
        {
            "Ki" => 1L << 10, "Mi" => 1L << 20, "Gi" => 1L << 30,
            "k" => 1_000L, "M" => 1_000_000L, "G" => 1_000_000_000L,
            _ => 1L
        });
    }

    [GeneratedRegex("^([0-9]+)(Ki|Mi|Gi|k|M|G)?$")]
    private static partial Regex SizePattern();

    /// <summary>Largest payload any enqueue accepts, in bytes.</summary>
    public long ObjectMaxBytes { get; init; } = 1024L * 1024 * 1024;

    /// <summary>What an item returned as a claim token counts against the batch budget.</summary>
    public const int ClaimTokenAllowanceBytes = 512;

    /// <summary>The delivery rule: whether a buffered call returns this payload inline.</summary>
    public bool DeliversInline(BlobRef? blob) =>
        blob == null || (blob.ContentType == "application/json" && blob.Size <= InlineDeliveryMaxBytes);

    /// <summary>The bytes an item adds to a buffered response, by the delivery rule.</summary>
    public long DeliverySize(string itemJson, BlobRef? blob) =>
        blob == null ? Encoding.UTF8.GetByteCount(itemJson)
        : DeliversInline(blob) ? blob.Size
        : ClaimTokenAllowanceBytes;
}

/// <summary>
/// How a buffered call returns one item's payload: inline as Json, or, when the delivery rule says not
/// to, as a signed claim token with the payload's size and content type.
/// </summary>
public record DeliveredPayload(string? Json, string? ObjectClaimToken = null, long? PayloadSize = null, string? ContentType = null);

public enum ClaimStatus { Ok, Invalid, Expired, NotFound }

/// <summary>A streamed payload as stored: inline JSON, or a Blob with ItemJson empty.</summary>
public record StoredPayload(string ItemJson, BlobRef? Blob);

/// <summary>A claim token redeemed: on Ok, the payload's content (the caller disposes it), type and size.</summary>
public record ClaimedObject(ClaimStatus Status, Stream? Content = null, string? ContentType = null, long? Size = null);

/// <summary>Moves payloads between items and the Binary Store on the API server's side of the actor call.</summary>
public interface IPayloadStore
{
    /// <summary>
    /// Returns the items with every payload over the inline limit uploaded and replaced by a Blob. Each
    /// blob's deletion is scheduled for its item's expiry plus a grace period before it is uploaded. If
    /// any upload fails, the blobs already uploaded are deleted and the failure is thrown.
    /// </summary>
    Task<List<EnqueueItem>> OffloadAsync(string queueId, IReadOnlyList<EnqueueItem> items, CancellationToken cancellationToken = default);

    /// <summary>
    /// OffloadAsync for a topic publish: the blobs go under ownerId's prefix and are marked Shared, as
    /// every subscriber's copy of an item references the one blob.
    /// </summary>
    Task<List<EnqueueItem>> OffloadSharedAsync(string ownerId, IReadOnlyList<EnqueueItem> items, CancellationToken cancellationToken = default);

    /// <summary>
    /// The storage rule for a streamed payload: JSON no larger than InlineMaxBytes is returned inline;
    /// anything else streams into the Binary Store, its deletion scheduled first for the item's expiry
    /// plus a grace period. JSON small enough to be delivered inline is checked to be valid
    /// (InvalidPayloadException). Over ObjectMaxBytes, throws ObjectTooLargeException and deletes what
    /// was uploaded. Memory held is at most InlineDeliveryMaxBytes, never the whole payload.
    /// </summary>
    Task<StoredPayload> StoreStreamAsync(string queueId, Stream body, string? contentType, double? expiryAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// StoreStreamAsync for a topic publish-stream: the blob goes under ownerId's prefix and is marked
    /// Shared, as every subscriber's copy references it.
    /// </summary>
    Task<StoredPayload> StoreSharedStreamAsync(string ownerId, Stream body, string? contentType, double? expiryAt, CancellationToken cancellationToken = default);

    /// <summary>Why these items can't be saved in one go, and what to change, or null if they can (SaveLimit).</summary>
    string? CheckRequestSize(IReadOnlyList<EnqueueItem> items);

    /// <summary>Largest payload any enqueue accepts, in bytes.</summary>
    long ObjectMaxBytes { get; }

    /// <summary>The blob's content as a stream; the caller disposes it.</summary>
    Task<Stream> OpenAsync(BlobRef blob, CancellationToken cancellationToken = default);

    /// <summary>The item's JSON: itemJson itself, or the blob's content. Throws ObjectNotFoundException if the blob is gone.</summary>
    Task<string> ReadAsync(string itemJson, BlobRef? blob, CancellationToken cancellationToken = default);

    /// <summary>
    /// The delivery rule for buffered calls: the payload inline when it is JSON no larger than
    /// InlineDeliveryMaxBytes, otherwise a claim token for it, issued for queueId. Throws
    /// ObjectNotFoundException if a blob to be read back is gone.
    /// </summary>
    Task<DeliveredPayload> DeliverAsync(string queueId, string itemJson, BlobRef? blob, CancellationToken cancellationToken = default);

    /// <summary>
    /// Redeems a claim token: verifies it, opens the payload, and postpones the blob's deletion to
    /// BlobReapConfig.PostDownloadSeconds from now, best-effort. Never calls a queue actor.
    /// </summary>
    Task<ClaimedObject> OpenClaimAsync(string token, CancellationToken cancellationToken = default);

    /// <summary>Deletes the blobs now. Best-effort: a failure is logged and left to the reaper.</summary>
    Task DeleteAsync(IEnumerable<BlobRef?> blobs);
}

public partial class PayloadStore(
    IObjectStore objectStore,
    IBlobReaperActorInvoker reaper,
    IObjectClaimTokenIssuer tokens,
    PayloadStoreConfig config,
    BlobReapConfig reapConfig,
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

    public Task<List<EnqueueItem>> OffloadAsync(string queueId, IReadOnlyList<EnqueueItem> items, CancellationToken cancellationToken = default) =>
        OffloadAsync(queueId, items, shared: false, cancellationToken);

    public Task<List<EnqueueItem>> OffloadSharedAsync(string ownerId, IReadOnlyList<EnqueueItem> items, CancellationToken cancellationToken = default) =>
        OffloadAsync(ownerId, items, shared: true, cancellationToken);

    private async Task<List<EnqueueItem>> OffloadAsync(string queueId, IReadOnlyList<EnqueueItem> items, bool shared, CancellationToken cancellationToken)
    {
        var result = items.ToList();
        if (config.InlineMaxBytes <= 0)
        {
            return result;
        }

        var large = Enumerable.Range(0, result.Count)
            .Where(i => result[i].Blob == null && ItemJsonConverter.StoredSize(result[i].ItemJson) > config.InlineMaxBytes)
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
                    uploaded[i] = new BlobRef(stored, bytes.Length, JsonContentType, shared);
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

    public string? CheckRequestSize(IReadOnlyList<EnqueueItem> items) => SaveLimit.CheckRequest(config, items);

    public long ObjectMaxBytes => config.ObjectMaxBytes;

    public Task<Stream> OpenAsync(BlobRef blob, CancellationToken cancellationToken = default) =>
        objectStore.DownloadAsync(blob.Key, cancellationToken);

    public Task<StoredPayload> StoreStreamAsync(string queueId, Stream body, string? contentType, double? expiryAt, CancellationToken cancellationToken = default) =>
        StoreStreamAsync(queueId, body, contentType, expiryAt, shared: false, cancellationToken);

    public Task<StoredPayload> StoreSharedStreamAsync(string ownerId, Stream body, string? contentType, double? expiryAt, CancellationToken cancellationToken = default) =>
        StoreStreamAsync(ownerId, body, contentType, expiryAt, shared: true, cancellationToken);

    private async Task<StoredPayload> StoreStreamAsync(string queueId, Stream body, string? contentType, double? expiryAt, bool shared, CancellationToken cancellationToken)
    {
        var mediaType = NormalizeContentType(contentType);
        var isJson = mediaType == JsonContentType;

        // JSON is read up to the delivery cap: enough to store it inline, or to check that a payload
        // buffered calls will return inline parses. Anything else is never inline, so nothing is read.
        var prefix = isJson ? new byte[Math.Max(config.InlineMaxBytes, config.InlineDeliveryMaxBytes) + 1] : [];
        var prefixLength = isJson ? await body.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, cancellationToken) : 0;
        if (isJson && prefixLength <= config.InlineDeliveryMaxBytes)
        {
            try
            {
                using var _ = System.Text.Json.JsonDocument.Parse(prefix.AsMemory(0, prefixLength));
            }
            catch (System.Text.Json.JsonException ex)
            {
                throw new InvalidPayloadException("The body is not valid JSON", ex);
            }
            // Escaping only adds bytes, so a payload already over the limit needn't be measured.
            if (config.InlineMaxBytes > 0 && prefixLength <= config.InlineMaxBytes
                && Encoding.UTF8.GetString(prefix, 0, prefixLength) is var json
                && ItemJsonConverter.StoredSize(json) <= config.InlineMaxBytes)
            {
                return new StoredPayload(json, null);
            }
        }

        var keyPrefix = KeyPrefix(queueId);
        var objectId = Guid.NewGuid().ToString("N");
        var key = $"{keyPrefix}/{objectId}";
        // Scheduled first: a blob that exists always has a deletion coming.
        await BlobReaping.ScheduleDeletionAsync(reaper, key, BlobReaping.DelayUntilExpiryGrace(expiryAt, time));

        var content = new CappedStream(prefix, prefixLength, body, config.ObjectMaxBytes, key);
        string stored;
        try
        {
            stored = await objectStore.UploadAsync(keyPrefix, objectId, content, mediaType, cancellationToken);
        }
        catch
        {
            await DeleteAsync([new BlobRef(key, content.BytesRead, mediaType)]);
            throw;
        }
        return new StoredPayload(string.Empty, new BlobRef(stored, content.BytesRead, mediaType, shared));
    }

    /// <summary>The media type without parameters, lower-cased; application/octet-stream when none was given.</summary>
    private static string NormalizeContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return "application/octet-stream";
        }
        var semicolon = contentType.IndexOf(';');
        return (semicolon < 0 ? contentType : contentType[..semicolon]).Trim().ToLowerInvariant();
    }

    public async Task<DeliveredPayload> DeliverAsync(string queueId, string itemJson, BlobRef? blob, CancellationToken cancellationToken = default)
    {
        if (config.DeliversInline(blob))
        {
            return new DeliveredPayload(await ReadAsync(itemJson, blob, cancellationToken));
        }
        return new DeliveredPayload(null, tokens.Issue(queueId, blob!), blob!.Size, blob.ContentType);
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

    public async Task<ClaimedObject> OpenClaimAsync(string token, CancellationToken cancellationToken = default)
    {
        if (!tokens.TryResolve(token, out var claim, out var isExpired))
        {
            return new ClaimedObject(isExpired ? ClaimStatus.Expired : ClaimStatus.Invalid);
        }

        Stream content;
        try
        {
            content = await objectStore.DownloadAsync(claim!.BlobReference, cancellationToken);
        }
        catch (ObjectNotFoundException)
        {
            return new ClaimedObject(ClaimStatus.NotFound);
        }

        try
        {
            await BlobReaping.PostponeDeletionAsync(reaper, claim.BlobReference, reapConfig.PostDownloadSeconds);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to postpone deletion of blob {BlobKey} after a download", claim.BlobReference);
        }
        return new ClaimedObject(ClaimStatus.Ok, content, claim.ContentType, claim.Size);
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
