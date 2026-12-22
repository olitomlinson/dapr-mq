using DaprMQ.ApiServer.Services;
using DaprMQ.Interfaces;
using Moq;

namespace DaprMQ.Tests;

/// <summary>
/// A batch too large to save is refused before anything is stored, with a message that says why and what
/// to change, whether or not large payload offload is on.
/// </summary>
public class SizeRejectionTests
{
    private const int MiB = 1024 * 1024;
    private static PayloadStoreConfig Config(int inline = 65536, long body = 16 * MiB) => new() { InlineMaxBytes = inline, DaprMaxBodyBytes = body };
    private static EnqueueItem Item(int bytes) => new() { ItemJson = new string('1', bytes) };
    private static List<EnqueueItem> Items(int count, int bytes) => Enumerable.Range(0, count).Select(_ => Item(bytes)).ToList();

    [Fact]
    public void Fits_ReturnsNull() => Assert.Null(SaveLimit.CheckRequest(Config(), Items(100, 65_000)));

    [Fact]
    public void OffloadedItems_DoNotCount() =>
        Assert.Null(SaveLimit.CheckRequest(Config(), [new EnqueueItem { Blob = new BlobRef("q/a", 900 * MiB, "application/json") }]));

    [Fact]
    public void Escaping_Counts() =>
        Assert.NotNull(SaveLimit.CheckRequest(Config(0), [new EnqueueItem { ItemJson = "[" + string.Join(",", Enumerable.Repeat("\"\"", 3_500_000)) + "]" }]));

    [Fact]
    public void TooLarge_SaysTheSizesAndHowToRaiseTheLimit()
    {
        var message = SaveLimit.CheckRequest(Config(), Items(300, 65_000))!;

        Assert.Contains("18.7 MiB", message);
        Assert.Contains("13.0 MiB", message);
        Assert.Contains("Nothing was stored", message);
        Assert.Contains("fewer items per request", message);
        Assert.Contains("dapr.maxBodySize", message);
        Assert.Contains("dapr.io/max-body-size", message);
        Assert.Contains("DAPRMQ_DAPR_MAX_BODY_SIZE", message);
        Assert.DoesNotContain("DAPRMQ_INLINE_MAX_BYTES", message);
        Assert.DoesNotContain("actor", message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TooLarge_WithOffloadOff_AlsoSuggestsTurningItOn() =>
        Assert.Contains("DAPRMQ_INLINE_MAX_BYTES", SaveLimit.CheckRequest(Config(0), [Item(17 * MiB)]));

    [Fact]
    public void TooLarge_WithoutABinaryStore_SuggestsNamingOne()
    {
        var message = SaveLimit.CheckRequest(new PayloadStoreConfig { InlineMaxBytes = 0, BinaryStoreConfigured = false }, [Item(17 * MiB)])!;

        Assert.Contains("blobStore.storeName", message);
        Assert.Contains("DAPRMQ_BLOB_STORE_NAME", message);
        Assert.DoesNotContain("DAPRMQ_INLINE_MAX_BYTES", message);
    }

    [Fact]
    public void TooLarge_OneItem_DoesNotSuggestFewerItems() =>
        Assert.DoesNotContain("fewer items", SaveLimit.CheckRequest(Config(0), [Item(17 * MiB)]));

    [Fact]
    public void ARaisedLimit_AcceptsMore() => Assert.Null(SaveLimit.CheckRequest(Config(0, 32 * MiB), [Item(17 * MiB)]));

    [Fact]
    public void ALargeTail_IsReportedSeparately()
    {
        var message = SaveLimit.CheckAppend(Config(0), Items(5, MiB), Items(1, 12 * MiB).Select(i => i.ItemJson))!;

        Assert.Contains("12.0 MiB", message);
        Assert.Contains("once consumers have taken", message);
    }

    [Fact]
    public async Task RunAsync_TooLarge_DeletesTheBlobsAndNeverCallsTheActor()
    {
        var payloads = new Mock<IPayloadStore>();
        var blob = new BlobRef("q/a", 1, "application/json");
        payloads.Setup(p => p.OffloadAsync("q", It.IsAny<IReadOnlyList<EnqueueItem>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new EnqueueItem { Blob = blob }]);
        payloads.Setup(p => p.CheckRequestSize(It.IsAny<IReadOnlyList<EnqueueItem>>())).Returns("too big");
        var called = false;

        var ex = await Assert.ThrowsAsync<RequestTooLargeException>(() => OffloadedEnqueue.RunAsync(payloads.Object, "q", [Item(1)],
            _ => { called = true; return Task.FromResult(new EnqueueResponse { Success = true }); }, r => OffloadedEnqueue.Unkept(r, 1)));

        Assert.Equal("too big", ex.Message);
        Assert.False(called);
        payloads.Verify(p => p.DeleteAsync(It.Is<IEnumerable<BlobRef?>>(b => b.Single() == blob)), Times.Once);
    }

    [Fact]
    public void ARefusalFromTheQueue_IsThrownAsTooLarge() =>
        Assert.Equal("full", Assert.Throws<RequestTooLargeException>(() => DeliveryFailures.ThrowIfNotPerformed("PAYLOAD_TOO_LARGE", "full")).Message);
}
