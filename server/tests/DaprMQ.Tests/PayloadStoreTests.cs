using System.Text;
using Dapr.Actors;
using DaprMQ.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace DaprMQ.Tests;

public class PayloadStoreTests
{
    private const int Limit = 100;
    private readonly Mock<IObjectStore> _store = new();
    private readonly Mock<IBlobReaperActorInvoker> _reaper = new();
    private readonly FakeTimeProvider _time = new(DateTimeOffset.FromUnixTimeSeconds(1_000_000));
    private readonly List<string> _calls = new();

    public PayloadStoreTests()
    {
        _store.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, Stream, string?, CancellationToken>((p, o, _, _, _) => _calls.Add($"upload {p}/{o}"))
            .ReturnsAsync((string p, string o, Stream _, string? _, CancellationToken _) => $"{p}/{o}");
        _reaper.Setup(r => r.InvokeMethodAsync(It.IsAny<ActorId>(), BlobReaping.ScheduleDeletionMethod, It.IsAny<ScheduleDeletionRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ScheduleDeletionRequest, CancellationToken>((_, _, r, _) => _calls.Add($"schedule {r.BlobReference} {r.DelaySeconds}"))
            .Returns(Task.CompletedTask);
    }

    private PayloadStore Create(int limit = Limit) =>
        new(_store.Object, _reaper.Object, new PayloadStoreConfig { InlineMaxBytes = limit }, _time, NullLogger<PayloadStore>.Instance);

    private static EnqueueItem Item(int bytes, double? expiryAt = 1_000_100) =>
        new() { ItemJson = $"\"{new string('a', bytes - 2)}\"", ExpiryAt = expiryAt };

    [Fact]
    public async Task Offload_AtTheLimit_StaysInline()
    {
        var result = await Create().OffloadAsync("q", [Item(Limit)]);

        Assert.Null(result[0].Blob);
        Assert.Equal(Limit, result[0].ItemJson.Length);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task Offload_OverTheLimit_UploadsUnderTheQueuePrefixAfterSchedulingDeletion()
    {
        var result = await Create().OffloadAsync("orders:eu.1", [Item(Limit + 1)]);

        var blob = Assert.IsType<BlobRef>(result[0].Blob);
        Assert.StartsWith("orders_eu_1/", blob.Key);
        Assert.Equal(Limit + 1, blob.Size);
        Assert.Equal("application/json", blob.ContentType);
        Assert.Equal(string.Empty, result[0].ItemJson);
        // Expiry 100s away plus the grace period, scheduled before the upload.
        Assert.Equal([$"schedule {blob.Key} {100 + BlobReaping.ExpiryGraceSeconds}", $"upload {blob.Key}"], _calls);
    }

    [Fact]
    public async Task Offload_CountsUtf8Bytes()
    {
        var item = new EnqueueItem { ItemJson = $"\"{new string('é', 50)}\"" }; // 102 bytes, 52 chars

        var result = await Create().OffloadAsync("q", [item]);

        Assert.NotNull(result[0].Blob);
    }

    [Fact]
    public async Task Offload_LimitZero_TurnsOffloadOff()
    {
        var result = await Create(limit: 0).OffloadAsync("q", [Item(10_000)]);

        Assert.Null(result[0].Blob);
    }

    [Fact]
    public async Task Offload_SchedulingFails_UploadsNothing()
    {
        _reaper.Setup(r => r.InvokeMethodAsync(It.IsAny<ActorId>(), BlobReaping.ScheduleDeletionMethod, It.IsAny<ScheduleDeletionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("reaper down"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => Create().OffloadAsync("q", [Item(Limit + 1)]));

        _store.Verify(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Offload_OneUploadFails_DeletesTheOthersAndThrows()
    {
        var uploads = 0;
        _store.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns((string p, string o, Stream _, string? _, CancellationToken _) =>
                Interlocked.Increment(ref uploads) == 2
                    ? Task.FromException<string>(new ObjectStoreFullException($"{p}/{o}"))
                    : Task.FromResult($"{p}/{o}"));

        await Assert.ThrowsAsync<ObjectStoreFullException>(() =>
            Create().OffloadAsync("q", [Item(Limit + 1), Item(Limit + 1), Item(Limit + 1)]));

        _store.Verify(s => s.DeleteAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Between(1, 2, Moq.Range.Inclusive));
    }

    [Fact]
    public async Task Read_WithoutBlob_ReturnsTheJson()
    {
        Assert.Equal("{}", await Create().ReadAsync("{}", null));
    }

    [Fact]
    public async Task Read_WithBlob_ReturnsItsContent()
    {
        _store.Setup(s => s.DownloadAsync("q/1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MemoryStream(Encoding.UTF8.GetBytes("{\"big\":true}")));

        Assert.Equal("{\"big\":true}", await Create().ReadAsync(string.Empty, new BlobRef("q/1", 12, "application/json")));
    }

    [Fact]
    public async Task Delete_IgnoresNullsAndSwallowsFailures()
    {
        _store.Setup(s => s.DeleteAsync("q/1", It.IsAny<CancellationToken>())).ThrowsAsync(new Exception("boom"));

        await Create().DeleteAsync([null, new BlobRef("q/1", 1, null), new BlobRef("q/2", 1, null)]);

        _store.Verify(s => s.DeleteAsync("q/2", It.IsAny<CancellationToken>()), Times.Once);
    }
}
