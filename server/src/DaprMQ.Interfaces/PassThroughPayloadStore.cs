
namespace DaprMQ.Interfaces;

/// <summary>Never offloads; reads only inline JSON. The default where no Binary Store is wired in.</summary>
public sealed class PassThroughPayloadStore : IPayloadStore
{
    public static readonly PassThroughPayloadStore Instance = new();

    public Task<List<EnqueueItem>> OffloadAsync(string queueId, IReadOnlyList<EnqueueItem> items, CancellationToken cancellationToken = default) =>
        Task.FromResult(items.ToList());

    public Task<List<EnqueueItem>> OffloadSharedAsync(string ownerId, IReadOnlyList<EnqueueItem> items, CancellationToken cancellationToken = default) =>
        Task.FromResult(items.ToList());

    public Task<string> ReadAsync(string itemJson, BlobRef? blob, CancellationToken cancellationToken = default) =>
        blob == null ? Task.FromResult(itemJson) : throw new ObjectNotFoundException(blob.Key);

    public async Task<DeliveredPayload> DeliverAsync(string queueId, string itemJson, BlobRef? blob, CancellationToken cancellationToken = default) =>
        new(await ReadAsync(itemJson, blob, cancellationToken));

    public Task<ClaimedObject> OpenClaimAsync(string token, CancellationToken cancellationToken = default) =>
        Task.FromResult(new ClaimedObject(ClaimStatus.Invalid));

    public Task<StoredPayload> StoreStreamAsync(string queueId, Stream body, string? contentType, double? expiryAt, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("No Binary Store is configured");

    public Task<StoredPayload> StoreSharedStreamAsync(string ownerId, Stream body, string? contentType, double? expiryAt, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("No Binary Store is configured");

    public string? CheckRequestSize(IReadOnlyList<EnqueueItem> items) => null;

    public long ObjectMaxBytes => 0;

    public Task<Stream> OpenAsync(BlobRef blob, CancellationToken cancellationToken = default) =>
        throw new ObjectNotFoundException(blob.Key);

    public Task DeleteAsync(IEnumerable<BlobRef?> blobs) => Task.CompletedTask;
}
