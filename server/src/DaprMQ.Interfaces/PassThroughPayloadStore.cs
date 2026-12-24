
namespace DaprMQ.Interfaces;

/// <summary>Never offloads; delivers only inline payloads. The default where no Binary Store is wired in.</summary>
public sealed class PassThroughPayloadStore : IPayloadStore
{
    public static readonly PassThroughPayloadStore Instance = new();

    public Task<List<EnqueueItem>> OffloadAsync(string queueId, IReadOnlyList<EnqueueItem> items, CancellationToken cancellationToken = default) =>
        Task.FromResult(items.ToList());

    public Task<List<EnqueueItem>> OffloadSharedAsync(string ownerId, IReadOnlyList<EnqueueItem> items, CancellationToken cancellationToken = default) =>
        Task.FromResult(items.ToList());

    public Task<DeliveredPayload> DeliverAsync(string queueId, ITypedPayload item, CancellationToken cancellationToken = default) =>
        item.Blob == null
            ? Task.FromResult(new DeliveredPayload(item.Payload, item.PayloadBase64, item.MediaType()))
            : throw new ObjectNotFoundException(item.Blob.Key);

    public Task<ClaimedObject> OpenClaimAsync(string token, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ClaimedObject(ClaimStatus.Invalid));

    public Task<StoredPayload> StoreStreamAsync(string queueId, Stream body, string? contentType, long? contentLength, double? expiryAt, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("No Binary Store is configured");

    public Task<StoredPayload> StoreSharedStreamAsync(string ownerId, Stream body, string? contentType, long? contentLength, double? expiryAt, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("No Binary Store is configured");

    public string? CheckRequestSize(IReadOnlyList<EnqueueItem> items) => null;

    public long ObjectMaxBytes => 0;

    public Task<Stream> OpenAsync(BlobRef blob, CancellationToken cancellationToken = default) =>
        throw new ObjectNotFoundException(blob.Key);

    public Task DeleteAsync(IEnumerable<BlobRef?> blobs) => Task.CompletedTask;
}
