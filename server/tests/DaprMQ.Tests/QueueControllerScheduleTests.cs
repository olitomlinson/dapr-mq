using System.Text.Json;
using Dapr.Actors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Moq;
using DaprMQ.ApiServer.Constants;
using DaprMQ.ApiServer.Controllers;
using DaprMQ.ApiServer.Models;
using DaprMQ.ApiServer.Services;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>QueueController's side of scheduled delivery: routing a scheduled enqueue, and cancel.</summary>
public class QueueControllerScheduleTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private readonly Mock<IQueueActorInvoker> _queue = new();
    private readonly Mock<IScheduleActorInvoker> _schedule = new();
    private ActorId? _scheduleActor;
    private ScheduleRequest? _scheduled;
    private CancelScheduledRequest? _cancelled;

    public QueueControllerScheduleTests()
    {
        _queue.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                It.IsAny<ActorId>(), ActorMethodNames.Enqueue, It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnqueueResponse { Success = true, ItemsEnqueued = 1 });
        _schedule.Setup(i => i.InvokeMethodAsync<ScheduleRequest, ScheduleResponse>(
                It.IsAny<ActorId>(), ActorMethodNames.Schedule, It.IsAny<ScheduleRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ScheduleRequest, CancellationToken>((id, _, req, _) => (_scheduleActor, _scheduled) = (id, req))
            .ReturnsAsync((ActorId _, string _, ScheduleRequest req, CancellationToken _) =>
                new ScheduleResponse { Success = true, ScheduleIds = req.Items.Select((_, i) => $"id-{i}").ToList() });
    }

    private QueueController CreateController() =>
        new(
            Mock.Of<ILogger<QueueController>>(),
            _queue.Object,
            Mock.Of<IHttpSinkActorInvoker>(),
            Mock.Of<Dapr.Actors.Client.IActorProxyFactory>(),
            Mock.Of<IObjectStore>(),
            new ObjectStoreConfig { StoreName = "daprmq-blobstore", MaxObjectBytes = 1024 },
            new ObjectClaimTokenIssuer(new ObjectClaimTokenConfig
            {
                SigningKey = "test-signing-key-that-is-long-enough-for-hmac-sha256"u8.ToArray(),
                TokenTtl = TimeSpan.FromMinutes(5)
            }),
            Mock.Of<IBlobReaperActorInvoker>(),
            new BlobReapConfig { BackstopSeconds = 86400, PostDownloadSeconds = 86400 },
            Mock.Of<ISessionCoordinatorActorInvoker>(),
            new MessageExpiryStamper(new ExpiryConfig(), new FakeTimeProvider(Now)),
            _schedule.Object);

    private static ApiEnqueueItem Item(int id, DateTimeOffset? deliverAt = null, string? sessionId = null, int? expiryTtlSeconds = null) =>
        new(JsonSerializer.SerializeToElement(new { id }), SessionId: sessionId, ExpiryTtlSeconds: expiryTtlSeconds, DeliverAt: deliverAt);

    [Fact]
    public async Task Enqueue_WithAFutureDeliverAt_MakesOneScheduleCall_CarryingEveryItem_AndNoEnqueue()
    {
        var result = await CreateController().Enqueue("orders", new ApiEnqueueRequest([Item(1, Now.AddMinutes(5)), Item(2)]));

        var ok = Assert.IsType<OkObjectResult>(result);
        var body = Assert.IsType<ApiEnqueueResponse>(ok.Value);
        Assert.Equal("queue:orders", _scheduleActor!.GetId());
        Assert.Equal(2, _scheduled!.Items.Count);
        Assert.Equal(Now.AddMinutes(5).ToUnixTimeMilliseconds() / 1000.0, _scheduled.Items[0].DeliverAt);
        Assert.Null(_scheduled.Items[1].DeliverAt);
        Assert.Equal(2, body.ItemsScheduled);
        Assert.Equal(["id-0", "id-1"], body.ScheduleIds);
        VerifyNoEnqueue();
    }

    [Fact]
    public async Task Enqueue_SessionBatchWithAFutureDeliverAt_SchedulesOnTheSessionsScheduleActor()
    {
        await CreateController().Enqueue("orders", new ApiEnqueueRequest([Item(1, Now.AddMinutes(5), sessionId: "order-42")]));

        Assert.Equal("queue:orders-session-order-42", _scheduleActor!.GetId());
        Assert.Equal("order-42", _scheduled!.SessionId);
    }

    [Fact]
    public async Task Enqueue_WithNoFutureDeliverAt_MakesOneEnqueueCall_AndReturnsNoScheduleIds()
    {
        var result = await CreateController().Enqueue("orders", new ApiEnqueueRequest([Item(1, Now.AddSeconds(-5)), Item(2)]));

        var body = Assert.IsType<ApiEnqueueResponse>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Null(body.ScheduleIds);
        Assert.Equal(0, body.ItemsScheduled);
        _queue.Verify(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
            It.Is<ActorId>(a => a.GetId() == "orders"), ActorMethodNames.Enqueue, It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        VerifyNoSchedule();
    }

    [Fact]
    public async Task Enqueue_ScheduledItemsExpiryCountsFromDeliverAt_AndTheBatchsOtherItemsFromNow()
    {
        var deliverAt = Now.AddHours(2);

        await CreateController().Enqueue("orders", new ApiEnqueueRequest([Item(1, deliverAt, expiryTtlSeconds: 3600), Item(2, expiryTtlSeconds: 3600)]));

        Assert.Equal(deliverAt.ToUnixTimeSeconds() + 3600, _scheduled!.Items[0].Item.ExpiryAt);
        Assert.Equal(Now.ToUnixTimeSeconds() + 3600, _scheduled.Items[1].Item.ExpiryAt);
    }

    [Fact]
    public async Task Enqueue_ScheduleRejected_Returns400()
    {
        _schedule.Setup(i => i.InvokeMethodAsync<ScheduleRequest, ScheduleResponse>(
                It.IsAny<ActorId>(), ActorMethodNames.Schedule, It.IsAny<ScheduleRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ScheduleResponse { Success = false, ErrorCode = "VALIDATION_ERROR", ErrorMessage = "bad" });

        var result = await CreateController().Enqueue("orders", new ApiEnqueueRequest([Item(1, Now.AddMinutes(5))]));

        Assert.IsType<BadRequestObjectResult>(result);
    }

    private void SetupCancel(CancelScheduledResponse response) =>
        _schedule.Setup(i => i.InvokeMethodAsync<CancelScheduledRequest, CancelScheduledResponse>(
                It.IsAny<ActorId>(), ActorMethodNames.CancelScheduled, It.IsAny<CancelScheduledRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, CancelScheduledRequest, CancellationToken>((id, _, req, _) => (_scheduleActor, _cancelled) = (id, req))
            .ReturnsAsync(response);

    [Fact]
    public async Task Cancel_PlainQueueId_CallsTheQueuesScheduleActor()
    {
        SetupCancel(new CancelScheduledResponse { Success = true });
        var scheduleId = new ScheduleId(1794223200, 1, "k3Jq9xZ2LmA", null).ToString();

        var result = await CreateController().CancelScheduled("orders", scheduleId);

        Assert.IsType<OkObjectResult>(result);
        Assert.Equal("queue:orders", _scheduleActor!.GetId());
        Assert.Equal(scheduleId, _cancelled!.ScheduleId);
    }

    [Fact]
    public async Task Cancel_SessionId_CallsTheSessionsScheduleActor()
    {
        SetupCancel(new CancelScheduledResponse { Success = true });

        await CreateController().CancelScheduled("orders", new ScheduleId(1794223200, 1, "k3Jq9xZ2LmA", "order-42").ToString());

        Assert.Equal("queue:orders-session-order-42", _scheduleActor!.GetId());
    }

    [Fact]
    public async Task Cancel_ScheduleNotFound_Returns404()
    {
        SetupCancel(new CancelScheduledResponse { Success = false, ErrorCode = "SCHEDULE_NOT_FOUND" });

        var result = await CreateController().CancelScheduled("orders", "1794223200.1.k3Jq9xZ2LmA");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Theory]
    [InlineData("x.1.k3Jq9xZ2LmA")]
    [InlineData("1794223200.1")]
    [InlineData("1794223200.1.k3Jq9xZ2LmA.!!")]
    [InlineData("1794223200.1.k3Jq9xZ2LmA.ICA")]
    public async Task Cancel_MalformedId_Returns400_WithoutCallingTheActor(string scheduleId)
    {
        var result = await CreateController().CancelScheduled("orders", scheduleId);

        Assert.IsType<BadRequestObjectResult>(result);
        _schedule.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Cancel_ActorCallUnavailable_MapsThroughDeliveryFailures()
    {
        _schedule.Setup(i => i.InvokeMethodAsync<CancelScheduledRequest, CancelScheduledResponse>(
                It.IsAny<ActorId>(), ActorMethodNames.CancelScheduled, It.IsAny<CancelScheduledRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ActorCallException(DeliveryOutcome.NotDelivered, new Exception("down")));

        var result = await CreateController().CancelScheduled("orders", "1794223200.1.k3Jq9xZ2LmA");

        Assert.IsType<DeliveryFailureResult>(result);
    }

    private void VerifyNoEnqueue() =>
        _queue.Verify(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
            It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()), Times.Never);

    private void VerifyNoSchedule() =>
        _schedule.Verify(i => i.InvokeMethodAsync<ScheduleRequest, ScheduleResponse>(
            It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ScheduleRequest>(), It.IsAny<CancellationToken>()), Times.Never);
}
