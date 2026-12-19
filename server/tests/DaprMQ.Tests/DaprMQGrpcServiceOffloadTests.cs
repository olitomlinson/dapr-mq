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
    private static readonly ActorModels.BlobRef Blob = new("q/a", 100_000, "application/json");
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
                items.Select(i => i with { ItemJson = string.Empty, Blob = Blob }).ToList());
        ActorModels.EnqueueRequest? sent = null;
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.EnqueueRequest, ActorModels.EnqueueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ActorModels.EnqueueRequest, CancellationToken>((_, _, r, _) => sent = r)
            .ReturnsAsync(new ActorModels.EnqueueResponse { Success = true, ItemsEnqueued = 1 });
        var request = new EnqueueRequest { QueueId = "q" };
        request.Items.Add(new EnqueueItem { ItemJson = "{\"big\":true}", Priority = 1 });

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
        request.Items.Add(new EnqueueItem { ItemJson = "{}", Priority = 1 });

        var ex = await Assert.ThrowsAsync<RpcException>(() => Service().Enqueue(request, _context.Object));

        Assert.Equal(StatusCode.ResourceExhausted, ex.StatusCode);
    }

    [Fact]
    public async Task Dequeue_ReadsAnOffloadedPayloadBackInline()
    {
        _payloads.Setup(p => p.ReadAsync(It.IsAny<string>(), Blob, It.IsAny<CancellationToken>())).ReturnsAsync("{\"big\":true}");
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueRequest, ActorModels.DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.DequeueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActorModels.DequeueResponse { Items = [new ActorModels.DequeueItem { ItemJson = string.Empty, Priority = 1, Blob = Blob }] });

        var response = await Service().Dequeue(new DequeueRequest { QueueId = "q", Count = 1 }, _context.Object);

        Assert.Equal("{\"big\":true}", Assert.Single(response.Success.ItemJson));
    }

    [Fact]
    public async Task DequeueLocked_ReadsAnOffloadedPayloadBackInline()
    {
        _payloads.Setup(p => p.ReadAsync(It.IsAny<string>(), Blob, It.IsAny<CancellationToken>())).ReturnsAsync("{\"big\":true}");
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueLockedRequest, ActorModels.DequeueLockedResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.DequeueLockedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActorModels.DequeueLockedResponse
            {
                Items = [new ActorModels.DequeueLockedItem { ItemJson = string.Empty, Priority = 1, Blob = Blob, LockId = "l1", LockExpiresAt = 1 }]
            });

        var response = await Service().DequeueLocked(new DequeueLockedRequest { QueueId = "q", TtlSeconds = 30, Count = 1 }, _context.Object);

        Assert.Equal("{\"big\":true}", Assert.Single(response.Success.ItemJson));
    }
}
