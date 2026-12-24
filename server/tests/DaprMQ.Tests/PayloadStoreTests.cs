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

    private const int DeliveryCap = 1000;
    private const long ObjectCap = 5000;
    private readonly ObjectClaimTokenIssuer _issuer = new(new ObjectClaimTokenConfig
    {
        SigningKey = "test-signing-key-that-is-long-enough-for-hmac-sha256"u8.ToArray(),
        TokenTtl = TimeSpan.FromMinutes(5)
    });

    private PayloadStore Create(int limit = Limit) =>
        new(_store.Object, _reaper.Object, _issuer,
            new PayloadStoreConfig { InlineMaxBytes = limit, InlineDeliveryMaxBytes = DeliveryCap, ObjectMaxBytes = ObjectCap },
            new BlobReapConfig { BackstopSeconds = 30, PostDownloadSeconds = 60 }, _time, NullLogger<PayloadStore>.Instance);

    private static EnqueueItem Item(int bytes, double? expiryAt = 1_000_100) =>
        new() { ItemJson = $"\"{new string('a', bytes - 2)}\"", ExpiryAt = expiryAt };

    [Fact]
    public async Task Offload_AtTheLimit_StaysInline()
    {
        var result = await Create().OffloadAsync("q", [new EnqueueItem { ItemJson = new string('1', Limit) }]);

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

    [Fact]
    public async Task Deliver_InlineItem_ReturnsItsJson()
    {
        var delivered = await Create().DeliverAsync("q", "{}", null);

        Assert.Equal("{}", delivered.Json);
        Assert.Null(delivered.ObjectClaimToken);
    }

    [Fact]
    public async Task Deliver_JsonBlobAtTheCap_IsReadBackInline()
    {
        _store.Setup(s => s.DownloadAsync("q/1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MemoryStream(Encoding.UTF8.GetBytes("{\"big\":true}")));

        var delivered = await Create().DeliverAsync("q", string.Empty, new BlobRef("q/1", DeliveryCap, "application/json"));

        Assert.Equal("{\"big\":true}", delivered.Json);
        Assert.Null(delivered.ObjectClaimToken);
    }

    [Fact]
    public async Task Deliver_BlobOverTheCap_ReturnsAClaimTokenWithoutDownloading()
    {
        var blob = new BlobRef("q/1", DeliveryCap + 1, "application/json");

        var delivered = await Create().DeliverAsync("orders", string.Empty, blob);

        Assert.Null(delivered.Json);
        Assert.Equal(DeliveryCap + 1, delivered.PayloadSize);
        Assert.Equal("application/json", delivered.ContentType);
        Assert.True(_issuer.TryResolve(delivered.ObjectClaimToken!, out var claim, out _));
        Assert.Equal("q/1", claim!.BlobReference);
        Assert.Equal("orders", claim.QueueId);
        _store.Verify(s => s.DownloadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Deliver_SmallBlobThatIsNotJson_ReturnsAClaimToken()
    {
        var delivered = await Create().DeliverAsync("q", string.Empty, new BlobRef("q/1", 10, "application/pdf"));

        Assert.Null(delivered.Json);
        Assert.NotNull(delivered.ObjectClaimToken);
    }

    [Fact]
    public async Task OpenClaim_ValidToken_OpensThePayloadAndPostponesItsDeletion()
    {
        var blob = new BlobRef("q/1", 12, "application/json");
        _store.Setup(s => s.DownloadAsync("q/1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MemoryStream(Encoding.UTF8.GetBytes("{\"big\":true}")));

        var claimed = await Create().OpenClaimAsync(_issuer.Issue("q", blob));

        Assert.Equal(ClaimStatus.Ok, claimed.Status);
        Assert.Equal("application/json", claimed.ContentType);
        Assert.Equal(12, claimed.Size);
        Assert.Equal("{\"big\":true}", await new StreamReader(claimed.Content!).ReadToEndAsync());
        _reaper.Verify(r => r.InvokeMethodAsync(BlobReaping.ReaperId("q/1"), BlobReaping.PostponeDeletionMethod,
            It.Is<PostponeDeletionRequest>(p => p.BlobReference == "q/1" && p.NewDelaySeconds == 60), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OpenClaim_InvalidToken_IsInvalid()
    {
        Assert.Equal(ClaimStatus.Invalid, (await Create().OpenClaimAsync("not-a-token")).Status);
    }

    [Fact]
    public async Task OpenClaim_ExpiredToken_IsExpired()
    {
        var expired = ObjectClaimToken.Create("q/1", "application/json", TimeSpan.FromSeconds(-1),
            "test-signing-key-that-is-long-enough-for-hmac-sha256"u8.ToArray());

        Assert.Equal(ClaimStatus.Expired, (await Create().OpenClaimAsync(expired)).Status);
    }

    [Fact]
    public async Task OpenClaim_BlobGone_IsNotFound()
    {
        _store.Setup(s => s.DownloadAsync("q/1", It.IsAny<CancellationToken>())).ThrowsAsync(new ObjectNotFoundException("q/1"));

        var claimed = await Create().OpenClaimAsync(_issuer.Issue("q", new BlobRef("q/1", 12, "application/json")));

        Assert.Equal(ClaimStatus.NotFound, claimed.Status);
    }

    private static MemoryStream Body(string text) => new(Encoding.UTF8.GetBytes(text));

    private static MemoryStream Bytes(int n) => new(new byte[n]);

    [Fact]
    public async Task StoreStream_SmallJson_IsInline()
    {
        var stored = await Create().StoreStreamAsync("q", Body("{\"n\":1}"), "application/json; charset=utf-8", null);

        Assert.Equal("{\"n\":1}", stored.ItemJson);
        Assert.Null(stored.Blob);
        Assert.Empty(_calls);
    }

    [Fact]
    public async Task StoreStream_InvalidJson_IsRejected()
    {
        await Assert.ThrowsAsync<InvalidPayloadException>(() => Create().StoreStreamAsync("q", Body("{nope"), "application/json", null));
    }

    [Fact]
    public async Task StoreStream_JsonOverTheInlineLimit_IsUploadedWhole()
    {
        byte[]? uploaded = null;
        _store.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string p, string o, Stream content, string? _, CancellationToken _) =>
            {
                using var copy = new MemoryStream();
                await content.CopyToAsync(copy);
                uploaded = copy.ToArray();
                return $"{p}/{o}";
            });
        var json = $"\"{new string('a', 3000)}\"";

        var stored = await Create().StoreStreamAsync("q", Body(json), "application/json", 1_000_100);

        Assert.Equal(string.Empty, stored.ItemJson);
        Assert.Equal(json.Length, stored.Blob!.Size);
        Assert.Equal("application/json", stored.Blob.ContentType);
        Assert.Equal(json, Encoding.UTF8.GetString(uploaded!));
        Assert.StartsWith("schedule ", _calls[0]);
    }

    [Fact]
    public async Task StoreStream_SmallBinary_IsUploadedWithItsContentType()
    {
        byte[]? uploaded = null;
        _store.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(), "image/png", It.IsAny<CancellationToken>()))
            .Returns(async (string p, string o, Stream content, string? _, CancellationToken _) =>
            {
                using var copy = new MemoryStream();
                await content.CopyToAsync(copy);
                uploaded = copy.ToArray();
                return $"{p}/{o}";
            });

        var stored = await Create().StoreStreamAsync("q", Bytes(4), "image/png", null);

        Assert.Equal(new BlobRef(stored.Blob!.Key, 4, "image/png"), stored.Blob);
        Assert.Equal(4, uploaded!.Length);
    }

    [Fact]
    public async Task StoreStream_OverTheObjectCap_IsTooLarge_AndThePartialBlobIsDeleted()
    {
        _store.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string p, string o, Stream content, string? _, CancellationToken _) =>
            {
                await content.CopyToAsync(Stream.Null);
                return $"{p}/{o}";
            });

        await Assert.ThrowsAsync<ObjectTooLargeException>(() => Create().StoreStreamAsync("q", Bytes((int)ObjectCap + 1), "application/octet-stream", null));

        _store.Verify(s => s.DeleteAsync(It.Is<string>(k => k.StartsWith("q/")), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StoreStream_AtTheObjectCap_IsStored()
    {
        _store.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Returns(async (string p, string o, Stream content, string? _, CancellationToken _) =>
            {
                await content.CopyToAsync(Stream.Null);
                return $"{p}/{o}";
            });

        var stored = await Create().StoreStreamAsync("q", Bytes((int)ObjectCap), "application/octet-stream", null);

        Assert.Equal(ObjectCap, stored.Blob!.Size);
    }

    [Fact]
    public async Task StoreSharedStream_IsUploadedUnderTheOwnersPrefix_AndShared()
    {
        string? prefix = null;
        _store.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Stream>(), "application/pdf", It.IsAny<CancellationToken>()))
            .Returns(async (string p, string o, Stream content, string? _, CancellationToken _) =>
            {
                await content.CopyToAsync(Stream.Null);
                prefix = p;
                return $"{p}/{o}";
            });

        var stored = await Create().StoreSharedStreamAsync("topic:t", Bytes(4), "application/pdf", null);

        Assert.Equal("topic_t", prefix);
        Assert.StartsWith("topic_t/", stored.Blob!.Key);
        Assert.True(stored.Blob.Shared);
        Assert.Equal(4, stored.Blob.Size);
    }

    [Fact]
    public async Task StoreSharedStream_SmallJson_IsInline()
    {
        var stored = await Create().StoreSharedStreamAsync("topic:t", Body("{\"n\":1}"), "application/json", null);

        Assert.Equal("{\"n\":1}", stored.ItemJson);
        Assert.Null(stored.Blob);
    }

    [Fact]
    public async Task Offload_MeasuresTheSizeAsStored()
    {
        // Under the limit as sent, over it once its quotes are escaped inside the actor's state.
        var json = "[" + string.Join(",", Enumerable.Repeat("\"a\"", 24)) + "]"; // 97 bytes

        Assert.NotNull((await Create().OffloadAsync("q", [new EnqueueItem { ItemJson = json }]))[0].Blob);
        Assert.NotNull((await Create().StoreStreamAsync("q", new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)), "application/json", null)).Blob);
    }
}
