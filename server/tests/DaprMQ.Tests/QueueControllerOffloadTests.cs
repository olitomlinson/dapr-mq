using System.Text.Json;
using Dapr.Actors;
using DaprMQ.ApiServer.Controllers;
using DaprMQ.ApiServer.Models;
using DaprMQ.ApiServer.Services;
using DaprMQ.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;

namespace DaprMQ.Tests;

/// <summary>Phase 2a: the controller offloads large payloads before the actor call and reads them back after.</summary>
public partial class QueueControllerOffloadTests
{
    private static readonly BlobRef BlobA = new("q/a", 100_000, IsText: true);
    private static readonly BlobRef BlobB = new("q/b", 100_000, IsText: true);
    private readonly Mock<IQueueActorInvoker> _invoker = new();
    private readonly Mock<IScheduleActorInvoker> _schedule = new();
    private readonly Mock<IPayloadStore> _payloads = new();
    private readonly List<BlobRef?> _deleted = new();
    private EnqueueRequest? _sent;

    public QueueControllerOffloadTests()
    {
        // Offload every item: item i gets BlobA for i = 0, BlobB otherwise.
        _payloads.Setup(p => p.OffloadAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<EnqueueItem>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IReadOnlyList<EnqueueItem> items, CancellationToken _) =>
                items.Select((item, i) => item with { Payload = string.Empty, Blob = i == 0 ? BlobA : BlobB }).ToList());
        _payloads.Setup(p => p.DeleteAsync(It.IsAny<IEnumerable<BlobRef?>>()))
            .Callback((IEnumerable<BlobRef?> blobs) => _deleted.AddRange(blobs))
            .Returns(Task.CompletedTask);
    }

    private QueueController Controller() => new(
        Mock.Of<ILogger<QueueController>>(),
        _invoker.Object,
        Mock.Of<IHttpSinkActorInvoker>(),
        Mock.Of<Dapr.Actors.Client.IActorProxyFactory>(),
        Mock.Of<IObjectStore>(),
        Mock.Of<IObjectClaimTokenIssuer>(),
        Mock.Of<IBlobReaperActorInvoker>(),
        new BlobReapConfig { BackstopSeconds = 30, PostDownloadSeconds = 30 },
        Mock.Of<ISessionCoordinatorActorInvoker>(),
        new MessageExpiryStamper(new ExpiryConfig(), TimeProvider.System),
        _schedule.Object,
        _payloads.Object);

    private void ActorReturns(EnqueueResponse response) =>
        _invoker.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, EnqueueRequest, CancellationToken>((_, _, r, _) => _sent = r)
            .ReturnsAsync(response);

    private void ActorThrows(DeliveryOutcome outcome) =>
        _invoker.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ActorCallException(outcome, new Exception("boom")));

    private static ApiEnqueueRequest TwoItems(DateTimeOffset? deliverAt = null) => new(
    [
        new ApiEnqueueItem(JsonDocument.Parse("{\"n\":1}").RootElement.GetRawText(), IdempotencyKey: "a", DeliverAt: deliverAt),
        new ApiEnqueueItem(JsonDocument.Parse("{\"n\":2}").RootElement.GetRawText(), IdempotencyKey: "a", DeliverAt: deliverAt)
    ]);

    private static int StatusOf(IActionResult result) => result switch
    {
        ObjectResult o => o.StatusCode ?? 200,
        StatusCodeResult s => s.StatusCode,
        _ => throw new InvalidOperationException(result.GetType().Name)
    };

    [Fact]
    public async Task Enqueue_SendsTheOffloadedItemsToTheActor()
    {
        ActorReturns(new EnqueueResponse { Success = true, ItemsEnqueued = 2 });

        var result = await Controller().Enqueue("q", TwoItems());

        Assert.Equal(200, StatusOf(result));
        Assert.Equal([BlobA, BlobB], _sent!.Items.Select(i => i.Blob));
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task Enqueue_DeletesTheBlobsOfDeduplicatedItems()
    {
        ActorReturns(new EnqueueResponse { Success = true, ItemsEnqueued = 1, ItemsDeduplicated = 1, DeduplicatedIndexes = [1] });

        await Controller().Enqueue("q", TwoItems());

        Assert.Equal([BlobB], _deleted);
    }

    [Fact]
    public async Task Enqueue_ActorRejects_DeletesEveryBlob()
    {
        ActorReturns(new EnqueueResponse { Success = false, ErrorMessage = "bad" });

        var result = await Controller().Enqueue("q", TwoItems());

        Assert.Equal(400, StatusOf(result));
        Assert.Equal([BlobA, BlobB], _deleted);
    }

    [Fact]
    public async Task Enqueue_NotDelivered_DeletesEveryBlob()
    {
        ActorThrows(DeliveryOutcome.NotDelivered);

        var result = await Controller().Enqueue("q", TwoItems());

        Assert.Equal(503, StatusOf(result));
        Assert.Equal([BlobA, BlobB], _deleted);
    }

    [Fact]
    public async Task Enqueue_OutcomeUnknown_KeepsTheBlobs()
    {
        ActorThrows(DeliveryOutcome.Unknown);

        var result = await Controller().Enqueue("q", TwoItems());

        Assert.Equal(504, StatusOf(result));
        Assert.Empty(_deleted);
    }

    [Theory]
    [InlineData("too-large", 413)]
    [InlineData("full", 507)]
    [InlineData("other", 503)]
    public async Task Enqueue_StoringAPayloadFails_MapsTheFailure(string failure, int status)
    {
        Exception ex = failure switch
        {
            "too-large" => new ObjectTooLargeException("q/a"),
            "full" => new ObjectStoreFullException("q/a"),
            _ => new InvalidOperationException("store down")
        };
        _payloads.Setup(p => p.OffloadAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<EnqueueItem>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);

        var result = await Controller().Enqueue("q", TwoItems());

        Assert.Equal(status, StatusOf(result));
        _invoker.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Enqueue_Scheduled_SendsTheOffloadedItemsToTheScheduleActor()
    {
        ScheduleRequest? scheduled = null;
        _schedule.Setup(s => s.InvokeMethodAsync<ScheduleRequest, ScheduleResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<ScheduleRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ScheduleRequest, CancellationToken>((_, _, r, _) => scheduled = r)
            .ReturnsAsync(new ScheduleResponse { Success = true, ScheduleIds = ["1", "2"] });

        var result = await Controller().Enqueue("q", TwoItems(DateTimeOffset.UtcNow.AddMinutes(5)));

        Assert.Equal(200, StatusOf(result));
        Assert.Equal([BlobA, BlobB], scheduled!.Items.Select(i => i.Item.Blob));
    }
}
