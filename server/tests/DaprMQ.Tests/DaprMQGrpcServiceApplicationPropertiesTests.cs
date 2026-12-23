using Dapr.Actors;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Moq;
using DaprMQ.ApiServer.Services;
using DaprMQ.Interfaces;
using ActorModels = DaprMQ.Interfaces;
using G = DaprMQ.ApiServer.Grpc;

namespace DaprMQ.Tests;

public class DaprMQGrpcServiceApplicationPropertiesTests
{
    private static readonly Dictionary<string, string> Props = new() { ["tenant"] = "acme" };
    private readonly Mock<IQueueActorInvoker> _invoker = new();
    private readonly ServerCallContext _context = new Mock<ServerCallContext>().Object;

    private DaprMQGrpcService Service() =>
        new(Mock.Of<ILogger<DaprMQGrpcService>>(), _invoker.Object, Mock.Of<ISessionCoordinatorActorInvoker>());

    private static G.EnqueueRequest EnqueueRequest(IDictionary<string, string> props)
    {
        var item = new G.EnqueueItem { ItemJson = "{}", Priority = 1 };
        item.ApplicationProperties.Add(props);
        return new G.EnqueueRequest { QueueId = "q", Items = { item } };
    }

    [Fact]
    public async Task Enqueue_PassesThePropertiesToTheActor()
    {
        ActorModels.EnqueueRequest? captured = null;
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.EnqueueRequest, ActorModels.EnqueueResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ActorModels.EnqueueRequest, CancellationToken>((_, _, r, _) => captured = r)
            .ReturnsAsync(new ActorModels.EnqueueResponse { Success = true, ItemsEnqueued = 1 });

        await Service().Enqueue(EnqueueRequest(Props), _context);

        Assert.Equal(Props, captured!.Items[0].ApplicationProperties);
    }

    [Fact]
    public async Task Enqueue_NoProperties_PassesNull()
    {
        ActorModels.EnqueueRequest? captured = null;
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.EnqueueRequest, ActorModels.EnqueueResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ActorModels.EnqueueRequest, CancellationToken>((_, _, r, _) => captured = r)
            .ReturnsAsync(new ActorModels.EnqueueResponse { Success = true, ItemsEnqueued = 1 });

        await Service().Enqueue(EnqueueRequest(new Dictionary<string, string>()), _context);

        Assert.Null(captured!.Items[0].ApplicationProperties);
    }

    [Fact]
    public async Task Enqueue_InvalidProperties_IsInvalidArgument()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            Service().Enqueue(EnqueueRequest(new Dictionary<string, string> { ["has space"] = "v" }), _context));

        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
        _invoker.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Dequeue_ReturnsThePropertiesInStepWithTheItems()
    {
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueRequest, ActorModels.DequeueResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.DequeueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActorModels.DequeueResponse
            {
                Items = [new() { ItemJson = "{}", Priority = 1, ApplicationProperties = Props }, new() { ItemJson = "{}", Priority = 1 }]
            });

        var response = await Service().Dequeue(new G.DequeueRequest { QueueId = "q", Count = 2 }, _context);

        Assert.Equal(2, response.Success.ApplicationProperties.Count);
        Assert.Equal(Props, response.Success.ApplicationProperties[0].Values);
        Assert.Empty(response.Success.ApplicationProperties[1].Values);
    }

    [Fact]
    public async Task DequeueLocked_ReturnsThePropertiesInStepWithTheItems()
    {
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueLockedRequest, ActorModels.DequeueLockedResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.DequeueLockedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActorModels.DequeueLockedResponse
            {
                Items = [new() { ItemJson = "{}", Priority = 1, LockId = "l1", LockExpiresAt = 1, ApplicationProperties = Props }]
            });

        var response = await Service().DequeueLocked(new G.DequeueLockedRequest { QueueId = "q", Count = 1, TtlSeconds = 30 }, _context);

        Assert.Equal(Props, Assert.Single(response.Success.ApplicationProperties).Values);
    }

    [Fact]
    public async Task DequeueLocked_ReturnsEachItemsDeliveryCountCountingThisDelivery()
    {
        _invoker.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueLockedRequest, ActorModels.DequeueLockedResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ActorModels.DequeueLockedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ActorModels.DequeueLockedResponse
            {
                Items =
                [
                    new() { ItemJson = "{}", Priority = 1, LockId = "l1", LockExpiresAt = 1 },
                    new() { ItemJson = "{}", Priority = 1, LockId = "l2", LockExpiresAt = 1, DeliveryCount = 2 }
                ]
            });

        var response = await Service().DequeueLocked(new G.DequeueLockedRequest { QueueId = "q", Count = 2, TtlSeconds = 30 }, _context);

        Assert.Equal([1, 3], response.Success.DeliveryCount);
    }
}
