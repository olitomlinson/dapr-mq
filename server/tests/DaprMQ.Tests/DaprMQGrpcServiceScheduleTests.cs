using Dapr.Actors;
using Google.Protobuf.WellKnownTypes;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using DaprMQ.ApiServer.Constants;
using DaprMQ.ApiServer.Services;
using DaprMQ.Interfaces;
using Rpc = DaprMQ.ApiServer.Grpc;

namespace DaprMQ.Tests;

/// <summary>DaprMQGrpcService's side of scheduled delivery: routing a scheduled enqueue, and CancelScheduled.</summary>
public class DaprMQGrpcServiceScheduleTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly Mock<IQueueActorInvoker> _queue = new();
    private readonly Mock<IScheduleActorInvoker> _schedule = new();
    private readonly Mock<ServerCallContext> _context = new();
    private ActorId? _actor;
    private ScheduleRequest? _scheduled;

    public DaprMQGrpcServiceScheduleTests()
    {
        _queue.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                It.IsAny<ActorId>(), ActorMethodNames.Enqueue, It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnqueueResponse { Success = true, ItemsEnqueued = 1 });
        _schedule.Setup(i => i.InvokeMethodAsync<ScheduleRequest, ScheduleResponse>(
                It.IsAny<ActorId>(), ActorMethodNames.Schedule, It.IsAny<ScheduleRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ScheduleRequest, CancellationToken>((id, _, req, _) => (_actor, _scheduled) = (id, req))
            .ReturnsAsync((ActorId _, string _, ScheduleRequest req, CancellationToken _) =>
                new ScheduleResponse { Success = true, ScheduleIds = req.Items.Select((_, i) => $"id-{i}").ToList() });
    }

    private DaprMQGrpcService CreateService() =>
        new(Mock.Of<ILogger<DaprMQGrpcService>>(), _queue.Object, Mock.Of<ISessionCoordinatorActorInvoker>(),
            expiryStamper: new MessageExpiryStamper(new ExpiryConfig(), new FakeTimeProvider(Now)),
            scheduleActorInvoker: _schedule.Object);

    private static Rpc.EnqueueItem Item(DateTimeOffset? deliverAt = null, string? sessionId = null, int? expiryTtlSeconds = null)
    {
        var item = new Rpc.EnqueueItem { ItemJson = "{\"id\":1}", Priority = 1 };
        if (deliverAt is { } at) item.DeliverAt = Timestamp.FromDateTimeOffset(at);
        if (sessionId != null) item.SessionId = sessionId;
        if (expiryTtlSeconds is int ttl) item.ExpiryTtlSeconds = ttl;
        return item;
    }

    [Fact]
    public async Task Enqueue_WithAFutureDeliverAt_MakesOneScheduleCall_AndReturnsScheduleIds()
    {
        var request = new Rpc.EnqueueRequest { QueueId = "orders", Items = { Item(Now.AddMinutes(5), "s1", 3600), Item(sessionId: "s1", expiryTtlSeconds: 3600) } };

        var response = await CreateService().Enqueue(request, _context.Object);

        Assert.Equal("queue:orders-session-s1", _actor!.GetId());
        Assert.Equal("s1", _scheduled!.SessionId);
        Assert.Equal(Now.AddMinutes(5).ToUnixTimeSeconds(), _scheduled.Items[0].DeliverAt);
        Assert.Null(_scheduled.Items[1].DeliverAt);
        Assert.Equal(Now.AddMinutes(5).ToUnixTimeSeconds() + 3600, _scheduled.Items[0].Item.ExpiryAt);
        Assert.Equal(Now.ToUnixTimeSeconds() + 3600, _scheduled.Items[1].Item.ExpiryAt);
        Assert.Equal(2, response.ItemsScheduled);
        Assert.Equal(["id-0", "id-1"], response.ScheduleIds);
        _queue.Verify(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
            It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Enqueue_WithNoFutureDeliverAt_TakesTheImmediatePath()
    {
        var response = await CreateService().Enqueue(new Rpc.EnqueueRequest { QueueId = "orders", Items = { Item(Now.AddSeconds(-1)) } }, _context.Object);

        Assert.Equal(0, response.ItemsScheduled);
        Assert.Empty(response.ScheduleIds);
        Assert.Null(_scheduled);
    }

    private void SetupCancel(CancelScheduledResponse response) =>
        _schedule.Setup(i => i.InvokeMethodAsync<CancelScheduledRequest, CancelScheduledResponse>(
                It.IsAny<ActorId>(), ActorMethodNames.CancelScheduled, It.IsAny<CancelScheduledRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, CancelScheduledRequest, CancellationToken>((id, _, _, _) => _actor = id)
            .ReturnsAsync(response);

    [Fact]
    public async Task CancelScheduled_SessionId_CallsTheSessionsScheduleActor()
    {
        SetupCancel(new CancelScheduledResponse { Success = true });
        var scheduleId = new ScheduleId(1794223200, 0, "k3Jq9xZ2LmA", "s1").ToString();

        var response = await CreateService().CancelScheduled(new Rpc.CancelScheduledRequest { QueueId = "orders", ScheduleId = scheduleId }, _context.Object);

        Assert.True(response.Success);
        Assert.Equal("queue:orders-session-s1", _actor!.GetId());
    }

    [Fact]
    public async Task CancelScheduled_NotFound_IsNotFound()
    {
        SetupCancel(new CancelScheduledResponse { Success = false, ErrorCode = "SCHEDULE_NOT_FOUND" });

        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            CreateService().CancelScheduled(new Rpc.CancelScheduledRequest { QueueId = "orders", ScheduleId = "1794223200.0.k3Jq9xZ2LmA" }, _context.Object));

        Assert.Equal(StatusCode.NotFound, ex.StatusCode);
    }

    [Fact]
    public async Task CancelScheduled_MalformedId_IsInvalidArgument()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(() =>
            CreateService().CancelScheduled(new Rpc.CancelScheduledRequest { QueueId = "orders", ScheduleId = "nope" }, _context.Object));

        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
        _schedule.VerifyNoOtherCalls();
    }
}
