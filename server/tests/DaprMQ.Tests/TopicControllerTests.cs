using System.Text.Json;
using Dapr.Actors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using DaprMQ.ApiServer.Controllers;
using DaprMQ.ApiServer.Models;
using DaprMQ.ApiServer.Services;
using Microsoft.Extensions.Time.Testing;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

public class TopicControllerTests
{
    private readonly Mock<ILogger<TopicController>> _mockLogger = new();

    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private TopicController CreateController(ITopicActorInvoker invoker, ExpiryConfig? expiryConfig = null, IScheduleActorInvoker? schedule = null) =>
        new(_mockLogger.Object, invoker, new MessageExpiryStamper(expiryConfig ?? new ExpiryConfig(), new FakeTimeProvider(Now)), schedule ?? Mock.Of<IScheduleActorInvoker>(), PassThroughPayloadStore.Instance);

    [Fact]
    public async Task Publish_WithAFutureDeliverAt_SchedulesOnTheTopicsScheduleActor_AndReturns202WithScheduleIds()
    {
        var (invoker, captured) = CapturingInvoker();
        var schedule = new Mock<IScheduleActorInvoker>();
        ActorId? actor = null;
        ScheduleRequest? scheduled = null;
        schedule.Setup(i => i.InvokeMethodAsync<ScheduleRequest, ScheduleResponse>(
                It.IsAny<ActorId>(), DaprMQ.ApiServer.Constants.ActorMethodNames.Schedule, It.IsAny<ScheduleRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ScheduleRequest, CancellationToken>((id, _, req, _) => (actor, scheduled) = (id, req))
            .ReturnsAsync(new ScheduleResponse { Success = true, ScheduleIds = ["s1"] });
        var request = new ApiPublishRequest([new ApiEnqueueItem(JsonSerializer.SerializeToElement(new { a = 1 }).GetRawText(), ExpiryTtlSeconds: 3600, DeliverAt: Now.AddHours(1))]);

        var result = await CreateController(invoker.Object, schedule: schedule.Object).Publish("topic-a", request);

        var accepted = Assert.IsType<ObjectResult>(result);
        Assert.Equal(202, accepted.StatusCode);
        Assert.Equal(["s1"], Assert.IsType<ApiScheduledPublishResponse>(accepted.Value).ScheduleIds);
        Assert.Equal("topic:topic-a", actor!.GetId());
        Assert.Null(scheduled!.SessionId);
        Assert.Equal(Now.AddHours(1).ToUnixTimeSeconds() + 3600, Assert.Single(scheduled.Items).Item.ExpiryAt);
        Assert.Null(captured());
    }

    [Fact]
    public async Task CancelScheduled_CallsTheTopicsScheduleActor_AndMapsNotFoundTo404()
    {
        var schedule = new Mock<IScheduleActorInvoker>();
        ActorId? actor = null;
        schedule.Setup(i => i.InvokeMethodAsync<CancelScheduledRequest, CancelScheduledResponse>(
                It.IsAny<ActorId>(), DaprMQ.ApiServer.Constants.ActorMethodNames.CancelScheduled, It.IsAny<CancelScheduledRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, CancelScheduledRequest, CancellationToken>((id, _, _, _) => actor = id)
            .ReturnsAsync(new CancelScheduledResponse { Success = false, ErrorCode = "SCHEDULE_NOT_FOUND" });

        var result = await CreateController(Mock.Of<ITopicActorInvoker>(), schedule: schedule.Object).CancelScheduled("topic-a", "1794223200.0.k3Jq9xZ2LmA");

        Assert.IsType<NotFoundObjectResult>(result);
        Assert.Equal("topic:topic-a", actor!.GetId());
    }

    [Theory]
    [InlineData("garbage")]
    [InlineData("1794223200.0.k3Jq9xZ2LmA.b3JkZXItNDI")]
    public async Task CancelScheduled_MalformedOrSessionId_Returns400(string scheduleId)
    {
        var result = await CreateController(Mock.Of<ITopicActorInvoker>()).CancelScheduled("topic-a", scheduleId);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    private static ApiPublishRequest PublishRequestWithExpiry(int? expiryTtlSeconds) => new(new List<ApiEnqueueItem>
    {
        new ApiEnqueueItem(JsonSerializer.SerializeToElement(new { hello = "world" }).GetRawText(), ExpiryTtlSeconds: expiryTtlSeconds)
    });

    private static (Mock<ITopicActorInvoker> Invoker, Func<PublishRequest?> Captured) CapturingInvoker()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        PublishRequest? captured = null;
        mockInvoker.Setup(i => i.InvokeMethodAsync<PublishRequest, PublishResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<PublishRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, PublishRequest, CancellationToken>((_, _, req, _) => captured = req)
            .ReturnsAsync(new PublishResponse { Accepted = true, PublishId = "p1", Sequence = 0 });
        return (mockInvoker, () => captured);
    }

    [Theory]
    [InlineData(599)]
    [InlineData(0)]
    [InlineData(ExpiryConfig.MaxExpiryTtlSeconds + 1)]
    public async Task Publish_ExpiryTtlSecondsOutOfRange_Returns400(int expiryTtlSeconds)
    {
        var (invoker, captured) = CapturingInvoker();

        var result = await CreateController(invoker.Object).Publish("topic-a", PublishRequestWithExpiry(expiryTtlSeconds));

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(captured());
    }

    [Fact]
    public async Task Publish_StampsExpiryAtOnceFromTheControllersClock()
    {
        var (invoker, captured) = CapturingInvoker();

        await CreateController(invoker.Object).Publish("topic-a", PublishRequestWithExpiry(3600));

        var item = Assert.Single(captured()!.Items);
        Assert.Equal(3600, item.ExpiryTtlSeconds);
        Assert.Equal(Now.ToUnixTimeSeconds() + 3600, item.ExpiryAt);
    }

    [Fact]
    public async Task Publish_WithoutATimeToLive_UsesTheConfiguredDefault()
    {
        var (invoker, captured) = CapturingInvoker();

        await CreateController(invoker.Object, new ExpiryConfig { DefaultExpiryTtlSeconds = 7200 }).Publish("topic-a", PublishRequestWithExpiry(null));

        Assert.Equal(7200, Assert.Single(captured()!.Items).ExpiryTtlSeconds);
    }

    private static ApiPublishRequest SinglePublishRequest() => new(new List<ApiEnqueueItem>
    {
        new ApiEnqueueItem(JsonSerializer.SerializeToElement(new { hello = "world" }).GetRawText())
    });

    [Fact]
    public async Task Publish_ValidItems_Returns202WithPublishId()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<PublishRequest, PublishResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<PublishRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PublishResponse { Accepted = true, PublishId = "p1", Sequence = 0 });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.Publish("topic-a", SinglePublishRequest());

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(202, objectResult.StatusCode);
        var response = Assert.IsType<ApiPublishResponse>(objectResult.Value);
        Assert.Equal("p1", response.PublishId);
    }

    [Fact]
    public async Task Publish_WithIdempotencyKeyOnItem_MapsToActorEnqueueItem()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        PublishRequest? captured = null;
        mockInvoker.Setup(i => i.InvokeMethodAsync<PublishRequest, PublishResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<PublishRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, PublishRequest, CancellationToken>((_, _, req, _) => captured = req)
            .ReturnsAsync(new PublishResponse { Accepted = true, PublishId = "p1", Sequence = 0 });

        var controller = CreateController(mockInvoker.Object);
        var request = new ApiPublishRequest(new List<ApiEnqueueItem>
        {
            new ApiEnqueueItem(JsonSerializer.SerializeToElement(new { hello = "world" }).GetRawText(), IdempotencyKey: "topic-key-1")
        });

        await controller.Publish("topic-a", request);

        Assert.NotNull(captured);
        Assert.Equal("topic-key-1", captured!.Items[0].IdempotencyKey);
    }

    [Fact]
    public async Task Publish_EmptyItems_Returns400()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        var controller = CreateController(mockInvoker.Object);

        var result = await controller.Publish("topic-a", new ApiPublishRequest(new List<ApiEnqueueItem>()));

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Subscribe_NewSubscriber_Returns201WithQueueActorId()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<SubscribeRequest, SubscribeResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SubscribeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubscribeResponse { Success = true, QueueActorId = "topic-a-sub-s1" });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.Subscribe("topic-a", "s1", null);

        var objectResult = Assert.IsType<ObjectResult>(result);
        Assert.Equal(201, objectResult.StatusCode);
        var response = Assert.IsType<ApiSubscribeResponse>(objectResult.Value);
        Assert.Equal("topic-a-sub-s1", response.QueueActorId);
    }

    [Fact]
    public async Task Subscribe_WithValidHttpSink_PassesConfigToActor()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        SubscribeRequest? captured = null;
        mockInvoker.Setup(i => i.InvokeMethodAsync<SubscribeRequest, SubscribeResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SubscribeRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, SubscribeRequest, CancellationToken>((_, _, req, _) => captured = req)
            .ReturnsAsync(new SubscribeResponse { Success = true, QueueActorId = "topic-a-sub-s1" });

        var controller = CreateController(mockInvoker.Object);
        var request = new ApiSubscribeRequest(new ApiRegisterHttpSinkRequest("https://example.com/webhook", 10, 60));
        var result = await controller.Subscribe("topic-a", "s1", request);

        Assert.IsType<ObjectResult>(result);
        Assert.NotNull(captured?.HttpSink);
        Assert.Equal("https://example.com/webhook", captured!.HttpSink!.Url);
        Assert.Equal(10, captured.HttpSink.MaxConcurrency);
        Assert.Equal(60, captured.HttpSink.LockTtlSeconds);
    }

    [Fact]
    public async Task Subscribe_WithDedupEnabledFalse_PassesFlagToActor()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        SubscribeRequest? captured = null;
        mockInvoker.Setup(i => i.InvokeMethodAsync<SubscribeRequest, SubscribeResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SubscribeRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, SubscribeRequest, CancellationToken>((_, _, req, _) => captured = req)
            .ReturnsAsync(new SubscribeResponse { Success = true, QueueActorId = "topic-a-sub-s1" });

        var controller = CreateController(mockInvoker.Object);
        var request = new ApiSubscribeRequest(DedupEnabled: false);
        await controller.Subscribe("topic-a", "s1", request);

        Assert.NotNull(captured);
        Assert.Equal(false, captured!.DedupEnabled);
    }

    [Fact]
    public async Task Subscribe_WithDedupEnabledOmitted_LeavesFlagNull()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        SubscribeRequest? captured = null;
        mockInvoker.Setup(i => i.InvokeMethodAsync<SubscribeRequest, SubscribeResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SubscribeRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, SubscribeRequest, CancellationToken>((_, _, req, _) => captured = req)
            .ReturnsAsync(new SubscribeResponse { Success = true, QueueActorId = "topic-a-sub-s1" });

        var controller = CreateController(mockInvoker.Object);
        await controller.Subscribe("topic-a", "s1", null);

        Assert.NotNull(captured);
        Assert.Null(captured!.DedupEnabled);
    }

    [Fact]
    public async Task Subscribe_HttpSinkInvalidUrl_Returns400()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        var controller = CreateController(mockInvoker.Object);

        var request = new ApiSubscribeRequest(new ApiRegisterHttpSinkRequest("not-a-url", 5, 30));
        var result = await controller.Subscribe("topic-a", "s1", request);

        Assert.IsType<BadRequestObjectResult>(result);
        mockInvoker.Verify(i => i.InvokeMethodAsync<SubscribeRequest, SubscribeResponse>(
            It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SubscribeRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Subscribe_HttpSinkMaxConcurrencyOutOfRange_Returns400()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        var controller = CreateController(mockInvoker.Object);

        var request = new ApiSubscribeRequest(new ApiRegisterHttpSinkRequest("https://example.com/webhook", 0, 30));
        var result = await controller.Subscribe("topic-a", "s1", request);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Subscribe_HttpSinkLockTtlOutOfRange_Returns400()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        var controller = CreateController(mockInvoker.Object);

        var request = new ApiSubscribeRequest(new ApiRegisterHttpSinkRequest("https://example.com/webhook", 5, 301));
        var result = await controller.Subscribe("topic-a", "s1", request);

        Assert.IsType<BadRequestObjectResult>(result);
    }

    [Fact]
    public async Task Subscribe_DuplicateSubscriber_Returns409()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<SubscribeRequest, SubscribeResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SubscribeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SubscribeResponse { Success = false, QueueActorId = string.Empty, ErrorCode = "SUBSCRIBER_EXISTS" });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.Subscribe("topic-a", "s1", null);

        Assert.IsType<ConflictObjectResult>(result);
    }

    [Fact]
    public async Task Unsubscribe_Existing_Returns200()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<UnsubscribeRequest, UnsubscribeResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<UnsubscribeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnsubscribeResponse { Success = true });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.Unsubscribe("topic-a", "s1");

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task Unsubscribe_NotFound_Returns404()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<UnsubscribeRequest, UnsubscribeResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<UnsubscribeRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UnsubscribeResponse { Success = false, ErrorCode = "SUBSCRIBER_NOT_FOUND" });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.Unsubscribe("topic-a", "ghost");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetPublishStatus_NotFound_Returns404()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<GetPublishStatusRequest, PublishStatusResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<GetPublishStatusRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PublishStatusResponse { Found = false });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.GetPublishStatus("topic-a", "does-not-exist");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetPublishStatus_Found_Returns200()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<GetPublishStatusRequest, PublishStatusResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<GetPublishStatusRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PublishStatusResponse { Found = true, Complete = true, TargetSubscriberIds = new() { "a" }, DeliveredSubscriberIds = new() { "a" } });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.GetPublishStatus("topic-a", "p1");

        var okResult = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<ApiPublishStatusResponse>(okResult.Value);
        Assert.True(response.Complete);
    }

    [Fact]
    public async Task ResetCircuitBreaker_Success_Returns200()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<ResetCircuitBreakerRequest, ResetCircuitBreakerResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ResetCircuitBreakerRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResetCircuitBreakerResponse { Success = true });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.ResetCircuitBreaker("topic-a", "s1");

        Assert.IsType<OkObjectResult>(result);
    }

    [Fact]
    public async Task ResetCircuitBreaker_SubscriberNotFound_Returns404()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<ResetCircuitBreakerRequest, ResetCircuitBreakerResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ResetCircuitBreakerRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResetCircuitBreakerResponse { Success = false, ErrorCode = "SUBSCRIBER_NOT_FOUND" });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.ResetCircuitBreaker("topic-a", "ghost");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task GetCircuitBreakerStatus_Found_Returns200WithFields()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<GetCircuitBreakerStatusRequest, CircuitBreakerStatusResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<GetCircuitBreakerStatusRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CircuitBreakerStatusResponse { Found = true, ConsecutiveFailures = 3, Blacklisted = false });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.GetCircuitBreakerStatus("topic-a", "s1");

        var okResult = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<ApiCircuitBreakerStatusResponse>(okResult.Value);
        Assert.Equal(3, response.ConsecutiveFailures);
    }

    [Fact]
    public async Task GetCircuitBreakerStatus_NotFound_Returns404()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<GetCircuitBreakerStatusRequest, CircuitBreakerStatusResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<GetCircuitBreakerStatusRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CircuitBreakerStatusResponse { Found = false });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.GetCircuitBreakerStatus("topic-a", "s1");

        Assert.IsType<NotFoundObjectResult>(result);
    }

    [Fact]
    public async Task ListSubscribers_ReturnsList()
    {
        var mockInvoker = new Mock<ITopicActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<ListSubscribersResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ListSubscribersResponse { SubscriberIds = new() { "a", "b" } });

        var controller = CreateController(mockInvoker.Object);
        var result = await controller.ListSubscribers("topic-a");

        var okResult = Assert.IsType<OkObjectResult>(result);
        var response = Assert.IsType<ApiListSubscribersResponse>(okResult.Value);
        Assert.Equal(new List<string> { "a", "b" }, response.SubscriberIds);
    }

    [Fact]
    public async Task Publish_PassesApplicationPropertiesToTheTopic()
    {
        var (invoker, captured) = CapturingInvoker();
        var props = new Dictionary<string, string> { ["tenant"] = "acme" };
        var request = new ApiPublishRequest([new ApiEnqueueItem(JsonSerializer.SerializeToElement(new { a = 1 }).GetRawText(), ApplicationProperties: props)]);

        await CreateController(invoker.Object).Publish("topic-a", request);

        Assert.Equal(props, Assert.Single(captured()!.Items).ApplicationProperties);
    }

    [Fact]
    public async Task Publish_InvalidApplicationProperties_Returns400()
    {
        var (invoker, captured) = CapturingInvoker();
        var request = new ApiPublishRequest([new ApiEnqueueItem(JsonSerializer.SerializeToElement(new { a = 1 }).GetRawText(),
            ApplicationProperties: new Dictionary<string, string> { [""] = "v" })]);

        var result = await CreateController(invoker.Object).Publish("topic-a", request);

        Assert.IsType<BadRequestObjectResult>(result);
        Assert.Null(captured());
    }
}
