using Dapr.Actors;
using DaprMQ.ApiServer.Grpc;
using DaprMQ.ApiServer.Services;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Moq;
using ActorModels = DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>Phase 2a over gRPC: Enqueue offloads large payloads; Dequeue reads them back inline.</summary>
public class DaprMQGrpcServiceOffloadTests
{
    private static readonly ActorModels.BlobRef Blob = new("q/a", 100_000, IsText: true);
    private readonly Mock<ActorModels.IQueueActorInvoker> _invoker = new();
    private readonly Mock<ActorModels.IPayloadStore> _payloads = new();
    private readonly Mock<ServerCallContext> _context = new();

    private DaprMQGrpcService Service() => new(
        Mock.Of<ILogger<DaprMQGrpcService>>(), _invoker.Object, Mock.Of<ActorModels.ISessionCoordinatorActorInvoker>(),
        payloads: _payloads.Object);

    [Fact]
    public async Task Enqueue_SendsTheOffloadedItemsToTheActor()
    {
        _payloads.Setup(p => p.OffloadAsync("q", It.IsAny<IReadOnlyList<ActorModels.EnqueueItem>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IReadOnlyList<ActorModels.EnqueueItem> items, CancellationToken _) =>
                items.Select(i => i with { Payload = string.Empty, Blob = Blob }).ToList());
        ActorModels.EnqueueRequest? sent = null;
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.EnqueueRequest, ActorModels.EnqueueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ActorModels.EnqueueRequest, CancellationToken>((_, _, r, _) => sent = r)
            .ReturnsAsync(new ActorModels.EnqueueResponse { Success = true, ItemsEnqueued = 1 });
        var request = new EnqueueRequest { QueueId = "q" };
        request.Items.Add(new EnqueueItem { Payload = "{\"big\":true}", Priority = 1 });

        var response = await Service().Enqueue(request, _context.Object);

        Assert.True(response.Success);
        Assert.Equal(Blob, Assert.Single(sent!.Items).Blob);
    }

    [Fact]
    public async Task Enqueue_ObjectTooLarge_IsResourceExhausted()
    {
        _payloads.Setup(p => p.OffloadAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<ActorModels.EnqueueItem>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ActorModels.ObjectTooLargeException("q/a"));
        var request = new EnqueueRequest { QueueId = "q" };
        request.Items.Add(new EnqueueItem { Payload = "{}", Priority = 1 });

        var ex = await Assert.ThrowsAsync<RpcException>(() => Service().Enqueue(request, _context.Object));

        Assert.Equal(StatusCode.ResourceExhausted, ex.StatusCode);
    }

    [Fact]
    public async Task Dequeue_ReadsAnOffloadedPayloadBackInline()
    {
        _payloads.Setup(p => p.DeliverAsync("q", It.Is<ActorModels.ITypedPayload>(i => i.Blob == Blob), It.IsAny<CancellationToken>())).ReturnsAsync(new ActorModels.DeliveredPayload("{\"big\":true}", null, "application/json"));
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueRequest, ActorModels.DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.DequeueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActorModels.DequeueResponse { Items = [new ActorModels.DequeueItem { Payload = string.Empty, Priority = 1, Blob = Blob }] });

        var response = await Service().Dequeue(new DequeueRequest { QueueId = "q", Count = 1 }, _context.Object);

        Assert.Equal("{\"big\":true}", Assert.Single(response.Success.Payload).Payload);
    }

    [Fact]
    public async Task DequeueLocked_ReadsAnOffloadedPayloadBackInline()
    {
        _payloads.Setup(p => p.DeliverAsync("q", It.Is<ActorModels.ITypedPayload>(i => i.Blob == Blob), It.IsAny<CancellationToken>())).ReturnsAsync(new ActorModels.DeliveredPayload("{\"big\":true}", null, "application/json"));
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueLockedRequest, ActorModels.DequeueLockedResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.DequeueLockedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActorModels.DequeueLockedResponse
            {
                Items = [new ActorModels.DequeueLockedItem { Payload = string.Empty, Priority = 1, Blob = Blob, LockId = "l1", LockExpiresAt = 1 }]
            });

        var response = await Service().DequeueLocked(new DequeueLockedRequest { QueueId = "q", TtlSeconds = 30, Count = 1 }, _context.Object);

        Assert.Equal("{\"big\":true}", Assert.Single(response.Success.Payload).Payload);
    }

    [Fact]
    public async Task Dequeue_OverTheDeliveryCap_ReturnsTheClaimToken()
    {
        _payloads.Setup(p => p.DeliverAsync("q", It.Is<ActorModels.ITypedPayload>(i => i.Blob == Blob), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActorModels.DeliveredPayload(null, null, "application/json", "token-a", 5_000_000, PayloadIsText: true));
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueRequest, ActorModels.DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.DequeueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActorModels.DequeueResponse
            {
                Items =
                [
                    new ActorModels.DequeueItem { Payload = "{}", Priority = 1 },
                    new ActorModels.DequeueItem { Payload = string.Empty, Priority = 1, Blob = Blob }
                ]
            });
        _payloads.Setup(p => p.DeliverAsync("q", It.Is<ActorModels.ITypedPayload>(i => i.Payload == "{}" && i.Blob == null), It.IsAny<CancellationToken>())).ReturnsAsync(new ActorModels.DeliveredPayload("{}", null, "application/json"));

        var response = await Service().Dequeue(new DequeueRequest { QueueId = "q", Count = 2 }, _context.Object);

        Assert.Equal(["{}", ""], response.Success.Payload.Select(p => p.Payload));
        Assert.Equal(["", "token-a"], response.Success.ObjectClaimToken);
        Assert.Equal([0L, 5_000_000L], response.Success.PayloadSize);
        Assert.Equal([false, true], response.Success.PayloadIsText);
        Assert.Equal(["application/json", "application/json"], response.Success.ContentType);
        Assert.Equal(ItemPayload.BodyOneofCase.None, response.Success.Payload[1].BodyCase);
    }

    [Fact]
    public async Task GetObject_StreamsThePayloadIn64KiBChunks_TypeAndSizeOnTheFirst()
    {
        var bytes = new byte[150 * 1024];
        new Random(1).NextBytes(bytes);
        _payloads.Setup(p => p.OpenClaimAsync("token-a", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActorModels.ClaimedObject(ActorModels.ClaimStatus.Ok, new MemoryStream(bytes), "application/json", bytes.Length));
        var chunks = new List<ObjectChunk>();
        var writer = new Mock<IServerStreamWriter<ObjectChunk>>();
        writer.Setup(w => w.WriteAsync(It.IsAny<ObjectChunk>())).Callback((ObjectChunk c) => chunks.Add(c.Clone())).Returns(Task.CompletedTask);

        await Service().GetObject(new GetObjectRequest { ObjectClaimToken = "token-a" }, writer.Object, _context.Object);

        Assert.All(chunks, c => Assert.True(c.Data.Length <= 64 * 1024));
        Assert.Equal(bytes, chunks.SelectMany(c => c.Data).ToArray());
        Assert.Equal("application/json", chunks[0].ContentType);
        Assert.Equal(bytes.Length, chunks[0].Size);
        Assert.All(chunks.Skip(1), c => Assert.Equal(string.Empty, c.ContentType));
    }

    [Theory]
    [InlineData(ActorModels.ClaimStatus.Invalid, StatusCode.InvalidArgument)]
    [InlineData(ActorModels.ClaimStatus.Expired, StatusCode.FailedPrecondition)]
    [InlineData(ActorModels.ClaimStatus.NotFound, StatusCode.NotFound)]
    public async Task GetObject_UnredeemableToken_MapsToAStatus(ActorModels.ClaimStatus status, StatusCode expected)
    {
        _payloads.Setup(p => p.OpenClaimAsync("token-a", It.IsAny<CancellationToken>())).ReturnsAsync(new ActorModels.ClaimedObject(status));

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            Service().GetObject(new GetObjectRequest { ObjectClaimToken = "token-a" }, Mock.Of<IServerStreamWriter<ObjectChunk>>(), _context.Object));

        Assert.Equal(expected, ex.StatusCode);
    }
}
