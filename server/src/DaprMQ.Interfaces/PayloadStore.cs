using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace DaprMQ.Interfaces;

/// <summary>Storage rule of large-payload-offload.md: JSON over InlineMaxBytes goes to the Binary Store.</summary>
public partial class PayloadStoreConfig
{
    /// <summary>Largest JSON kept inline, in bytes as stored (PayloadConverter.StoredSize). 0 turns offload off.</summary>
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
    public static int InlineSize(string itemJson) => itemJson.Length == 0 ? 0 : PayloadConverter.StoredSize(itemJson);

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

    /// <summary>The delivery rule: whether a buffered call returns this payload inline, whatever its format.</summary>
    public bool DeliversInline(BlobRef? blob) => blob == null || blob.Size <= InlineDeliveryMaxBytes;

    /// <summary>The bytes an item adds to a buffered response, by the delivery rule: base64 for a byte payload.</summary>
    public long DeliverySize(ITypedPayload item) =>
        item.Blob is not { } blob ? Encoding.UTF8.GetByteCount(item.Stored())
        : !DeliversInline(blob) ? ClaimTokenAllowanceBytes
        : blob.IsText ? blob.Size
        : (blob.Size + 2) / 3 * 4;

    /// <summary>
    /// The most raw bytes a streamed payload can have and stay inline: its base64 is at most
    /// InlineMaxBytes, as base64 needs no JSON escaping.
    /// </summary>
    public int InlineMaxRawBytes => InlineMaxBytes / 4 * 3;
}

/// <summary>
/// How a buffered call returns one item's payload: inline in the form it was sent (Payload or
/// PayloadBase64), or, when the delivery rule says not to, as a signed claim token with the payload's
/// size, and whether it was sent as text (PayloadIsText). ContentType is always set.
/// </summary>
public record DeliveredPayload(string? Payload, string? PayloadBase64, string ContentType, string? ObjectClaimToken = null, long? PayloadSize = null, bool? PayloadIsText = null);

public enum ClaimStatus { Ok, Invalid, Expired, NotFound }

/// <summary>A streamed payload as stored: inline as base64, or a Blob. ContentType is as stored (null for JSON).</summary>
public record StoredPayload(string? PayloadBase64, BlobRef? Blob, string? ContentType);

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
    /// The storage rule for a streamed payload, of any content type: one whose base64 is no larger than
    /// InlineMaxBytes is returned inline as base64; anything else streams into the Binary Store, its
    /// deletion scheduled first for the item's expiry plus a grace period. A contentLength over the limit
    /// skips reading ahead. Over ObjectMaxBytes, throws ObjectTooLargeException and deletes what was
    /// uploaded. Memory held is at most InlineMaxRawBytes + 1, never the whole payload.
    /// </summary>
    Task<StoredPayload> StoreStreamAsync(string queueId, Stream body, string? contentType, long? contentLength, double? expiryAt, CancellationToken cancellationToken = default);

    /// <summary>
    /// StoreStreamAsync for a topic publish-stream: the blob goes under ownerId's prefix and is marked
    /// Shared, as every subscriber's copy references it.
    /// </summary>
    Task<StoredPayload> StoreSharedStreamAsync(string ownerId, Stream body, string? contentType, long? contentLength, double? expiryAt, CancellationToken cancellationToken = default);

    /// <summary>Why these items can't be saved in one go, and what to change, or null if they can (SaveLimit).</summary>
    string? CheckRequestSize(IReadOnlyList<EnqueueItem> items);

    /// <summary>Largest payload any enqueue accepts, in bytes.</summary>
    long ObjectMaxBytes { get; }

    /// <summary>The blob's content as a stream; the caller disposes it.</summary>
    Task<Stream> OpenAsync(BlobRef blob, CancellationToken cancellationToken = default);

    /// <summary>
    /// The delivery rule for buffered calls: the payload inline, in the form it was sent, when it is no
    /// larger than InlineDeliveryMaxBytes, otherwise a claim token for it, issued for queueId. Throws
    /// ObjectNotFoundException if a blob to be read back is gone.
    /// </summary>
    Task<DeliveredPayload> DeliverAsync(string queueId, ITypedPayload item, CancellationToken cancellationToken = default);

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
            .Where(i => result[i].Blob == null && PayloadStoreConfig.InlineSize(result[i].Stored()) > config.InlineMaxBytes)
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
                    // Uploaded as its raw bytes: a text payload as UTF-8, a base64 one decoded.
                    var bytes = item.Bytes();
                    using var content = new MemoryStream(bytes);
                    var stored = await objectStore.UploadAsync(prefix, objectId, content, item.MediaType(), ct);
                    uploaded[i] = new BlobRef(stored, bytes.Length, item.IsText(), shared);
                });
        }
        catch
        {
            await DeleteAsync(uploaded);
            throw;
        }

        foreach (var i in large)
        {
            result[i] = result[i] with { Payload = null, PayloadBase64 = null, Blob = uploaded[i] };
        }
        return result;
    }

    public string? CheckRequestSize(IReadOnlyList<EnqueueItem> items) => SaveLimit.CheckRequest(config, items);

    public long ObjectMaxBytes => config.ObjectMaxBytes;

    public Task<Stream> OpenAsync(BlobRef blob, CancellationToken cancellationToken = default) =>
        objectStore.DownloadAsync(blob.Key, cancellationToken);

    public Task<StoredPayload> StoreStreamAsync(string queueId, Stream body, string? contentType, long? contentLength, double? expiryAt, CancellationToken cancellationToken = default) =>
        StoreStreamAsync(queueId, body, contentType, contentLength, expiryAt, shared: false, cancellationToken);

    public Task<StoredPayload> StoreSharedStreamAsync(string ownerId, Stream body, string? contentType, long? contentLength, double? expiryAt, CancellationToken cancellationToken = default) =>
        StoreStreamAsync(ownerId, body, contentType, contentLength, expiryAt, shared: true, cancellationToken);

    private async Task<StoredPayload> StoreStreamAsync(string queueId, Stream body, string? contentType, long? contentLength, double? expiryAt, bool shared, CancellationToken cancellationToken)
    {
        var type = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType;
        var stored = TypedPayload.Normalize(type);

        // Read ahead only as far as deciding needs: a body that ends within the inline limit is kept
        // inline as base64. A Content-Length already over it decides without reading.
        var limit = config.InlineMaxBytes > 0 ? config.InlineMaxRawBytes : -1;
        var readAhead = limit >= 0 && (contentLength == null || contentLength <= limit);
        var prefix = readAhead ? new byte[limit + 1] : [];
        var prefixLength = readAhead ? await body.ReadAtLeastAsync(prefix, prefix.Length, throwOnEndOfStream: false, cancellationToken) : 0;
        if (readAhead && prefixLength <= limit)
        {
            return new StoredPayload(Convert.ToBase64String(prefix, 0, prefixLength), null, stored);
        }

        var keyPrefix = KeyPrefix(queueId);
        var objectId = Guid.NewGuid().ToString("N");
        var key = $"{keyPrefix}/{objectId}";
        // Scheduled first: a blob that exists always has a deletion coming.
        await BlobReaping.ScheduleDeletionAsync(reaper, key, BlobReaping.DelayUntilExpiryGrace(expiryAt, time));

        var content = new CappedStream(prefix, prefixLength, body, config.ObjectMaxBytes, key);
        string storedKey;
        try
        {
            storedKey = await objectStore.UploadAsync(keyPrefix, objectId, content, type, cancellationToken);
        }
        catch
        {
            await DeleteAsync([new BlobRef(key, content.BytesRead, IsText: false)]);
            throw;
        }
        // The server can't know a stream's bytes are text, so it is never IsText.
        return new StoredPayload(null, new BlobRef(storedKey, content.BytesRead, IsText: false, shared), stored);
    }

    public async Task<DeliveredPayload> DeliverAsync(string queueId, ITypedPayload item, CancellationToken cancellationToken = default)
    {
        var contentType = item.MediaType();
        if (item.Blob is not { } blob)
        {
            return new DeliveredPayload(item.Payload, item.PayloadBase64, contentType);
        }
        if (!config.DeliversInline(blob))
        {
            return new DeliveredPayload(null, null, contentType, tokens.Issue(queueId, blob, contentType), blob.Size, blob.IsText);
        }
        await using var stream = await objectStore.DownloadAsync(blob.Key, cancellationToken);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        return blob.IsText
            ? new DeliveredPayload(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length), null, contentType)
            : new DeliveredPayload(null, Convert.ToBase64String(buffer.GetBuffer(), 0, (int)buffer.Length), contentType);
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
