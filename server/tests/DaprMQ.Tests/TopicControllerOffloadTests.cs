using System.Text.Json;
using Dapr.Actors;
using DaprMQ.ApiServer.Constants;
using DaprMQ.ApiServer.Controllers;
using DaprMQ.ApiServer.Models;
using DaprMQ.ApiServer.Services;
using DaprMQ.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;

namespace DaprMQ.Tests;

/// <summary>
/// Open question 2 of large-payload-offload.md: publish uploads a large payload once, as a shared blob
/// under the topic's prefix, before the topic actor call, and deletes it when nothing kept it.
/// </summary>
public partial class TopicControllerOffloadTests
{
    private static readonly BlobRef Shared = new("topic_t/a", 100_000, IsText: true, Shared: true);
    private readonly Mock<ITopicActorInvoker> _topic = new();
    private readonly Mock<IScheduleActorInvoker> _schedule = new();
    private readonly Mock<IPayloadStore> _payloads = new();
    private readonly List<BlobRef?> _deleted = new();
    private string? _prefix;
    private PublishRequest? _published;
    private ScheduleRequest? _scheduled;

    public TopicControllerOffloadTests()
    {
        _payloads.Setup(p => p.OffloadSharedAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<EnqueueItem>>(), It.IsAny<CancellationToken>()))
            .Callback((string prefix, IReadOnlyList<EnqueueItem> _, CancellationToken _) => _prefix = prefix)
            .ReturnsAsync((string _, IReadOnlyList<EnqueueItem> items, CancellationToken _) =>
                items.Select(item => item with { Payload = string.Empty, Blob = Shared }).ToList());
        _payloads.Setup(p => p.DeleteAsync(It.IsAny<IEnumerable<BlobRef?>>()))
            .Callback((IEnumerable<BlobRef?> blobs) => _deleted.AddRange(blobs))
            .Returns(Task.CompletedTask);
    }

    private TopicController Controller() => new(
        Mock.Of<ILogger<TopicController>>(), _topic.Object,
        new MessageExpiryStamper(new ExpiryConfig(), TimeProvider.System), _schedule.Object, _payloads.Object);

    private void TopicReturns(PublishResponse response) =>
        _topic.Setup(i => i.InvokeMethodAsync<PublishRequest, PublishResponse>(It.IsAny<ActorId>(), ActorMethodNames.Publish, It.IsAny<PublishRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, PublishRequest, CancellationToken>((_, _, r, _) => _published = r)
            .ReturnsAsync(response);

    private void TopicThrows(DeliveryOutcome outcome) =>
        _topic.Setup(i => i.InvokeMethodAsync<PublishRequest, PublishResponse>(It.IsAny<ActorId>(), ActorMethodNames.Publish, It.IsAny<PublishRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ActorCallException(outcome, new Exception("boom")));

    private static ApiPublishRequest OneItem(DateTimeOffset? deliverAt = null) =>
        new([new ApiEnqueueItem(JsonDocument.Parse("{\"n\":1}").RootElement.GetRawText(), DeliverAt: deliverAt)]);

    private static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => throw new InvalidOperationException(result.GetType().Name)
    };

    [Fact]
    public async Task Publish_SendsTheSharedBlobToTheTopic_UnderTheTopicsPrefix()
    {
        TopicReturns(new PublishResponse { Accepted = true, PublishId = "p", Sequence = 0 });

        var result = await Controller().Publish("t", OneItem());

        Assert.Equal(202, StatusOf(result));
        Assert.Equal("topic:t", _prefix);
        Assert.Equal(Shared, Assert.Single(_published!.Items).Blob);
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Publish_Rejected_DeletesTheBlob()
    {
        TopicReturns(new PublishResponse { Accepted = false, PublishId = string.Empty, Sequence = -1, ErrorMessage = "bad" });

        Assert.Equal(400, StatusOf(await Controller().Publish("t", OneItem())));
        Assert.Equal([Shared], _deleted);
    }

    [Fact]
    public async Task Publish_NotDelivered_DeletesTheBlob()
    {
        TopicThrows(DeliveryOutcome.NotDelivered);

        Assert.Equal(503, StatusOf(await Controller().Publish("t", OneItem())));
        Assert.Equal([Shared], _deleted);
    }

    [Fact]
    public async Task Publish_OutcomeUnknown_KeepsTheBlob()
    {
        TopicThrows(DeliveryOutcome.Unknown);

        Assert.Equal(504, StatusOf(await Controller().Publish("t", OneItem())));
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Publish_Scheduled_SendsTheSharedBlobToTheScheduleActor()
    {
        _schedule.Setup(i => i.InvokeMethodAsync<ScheduleRequest, ScheduleResponse>(It.IsAny<ActorId>(), ActorMethodNames.Schedule, It.IsAny<ScheduleRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ScheduleRequest, CancellationToken>((_, _, r, _) => _scheduled = r)
            .ReturnsAsync(new ScheduleResponse { Success = true, ScheduleIds = ["s1"] });

        var result = await Controller().Publish("t", OneItem(DateTimeOffset.UtcNow.AddHours(1)));

        Assert.Equal(202, StatusOf(result));
        Assert.Equal(Shared, Assert.Single(_scheduled!.Items).Item.Blob);
    }

    [Theory]
    [InlineData(true, 413)]
    [InlineData(false, 507)]
    public async Task Publish_PayloadNotStorable_MapsTo413Or507(bool tooLarge, int status)
    {
        _payloads.Setup(p => p.OffloadSharedAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<EnqueueItem>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(tooLarge ? new ObjectTooLargeException("x", new Exception()) : new ObjectStoreFullException("x", new Exception()));

        Assert.Equal(status, StatusOf(await Controller().Publish("t", OneItem())));
    }

    [Fact]
    public async Task Publish_TooLargeToSave_Returns413WithTheReason()
    {
        _payloads.Setup(p => p.CheckRequestSize(It.IsAny<IReadOnlyList<EnqueueItem>>())).Returns("raise the limit");

        var result = Assert.IsType<ObjectResult>(await Controller().Publish("t", OneItem()));

        var error = Assert.IsType<ApiErrorResponse>(result.Value);
        Assert.Equal((413, "raise the limit", "PAYLOAD_TOO_LARGE"), (result.StatusCode, error.Message, error.ErrorCode));
        Assert.Null(_published);
    }
}
