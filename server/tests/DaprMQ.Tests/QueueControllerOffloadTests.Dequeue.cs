using System.Text.Json;
using Dapr.Actors;
using DaprMQ.ApiServer.Models;
using DaprMQ.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace DaprMQ.Tests;

public partial class QueueControllerOffloadTests
{
    private void BlobContains(BlobRef blob, string json) =>
        _payloads.Setup(p => p.DeliverAsync("q", It.Is<ITypedPayload>(i => i.Blob == blob), It.IsAny<CancellationToken>())).ReturnsAsync(new DeliveredPayload(json, null, "application/json"));

    [Fact]
    public async Task Dequeue_ReadsAnOffloadedPayloadBackInline()
    {
        BlobContains(BlobA, "{\"big\":true}");
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueRequest, DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<DequeueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueResponse { Items = [new DequeueItem { Payload = string.Empty, Priority = 1, Blob = BlobA }] });

        var result = Assert.IsType<OkObjectResult>(await Controller().Dequeue("q", require_ack: false));

        var item = Assert.Single(Assert.IsType<ApiDequeueResponse>(result.Value).Items);
        Assert.True((JsonDocument.Parse(item.Payload!).RootElement).GetProperty("big").GetBoolean());
    }

    [Fact]
    public async Task DequeueLocked_ReadsAnOffloadedPayloadBackInline()
    {
        BlobContains(BlobA, "{\"big\":true}");
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueLockedRequest, DequeueLockedResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<DequeueLockedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueLockedResponse
            {
                Items = [new DequeueLockedItem { Payload = string.Empty, Priority = 1, Blob = BlobA, LockId = "l1", LockExpiresAt = 1 }]
            });

        var result = Assert.IsType<OkObjectResult>(await Controller().Dequeue("q", require_ack: true));

        var item = Assert.Single(Assert.IsType<ApiDequeueLockedResponse>(result.Value).Items);
        Assert.True((JsonDocument.Parse(item.Payload!).RootElement).GetProperty("big").GetBoolean());
    }

    [Fact]
    public async Task Dequeue_MissingBlob_Is500()
    {
        _payloads.Setup(p => p.DeliverAsync(It.IsAny<string>(), It.Is<ITypedPayload>(i => i.Blob == BlobA), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ObjectNotFoundException(BlobA.Key));
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueRequest, DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<DequeueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueResponse { Items = [new DequeueItem { Payload = string.Empty, Priority = 1, Blob = BlobA }] });

        var result = await Controller().Dequeue("q", require_ack: false);

        Assert.Equal(500, StatusOf(result));
    }

    [Fact]
    public async Task Dequeue_OverTheDeliveryCap_ReturnsTheClaimTokenInsteadOfTheItem()
    {
        _payloads.Setup(p => p.DeliverAsync("q", It.Is<ITypedPayload>(i => i.Blob == BlobA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeliveredPayload(null, null, "application/json", "token-a", 5_000_000, PayloadIsText: true));
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueRequest, DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<DequeueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueResponse { Items = [new DequeueItem { Payload = string.Empty, Priority = 1, Blob = BlobA }] });

        var result = Assert.IsType<OkObjectResult>(await Controller().Dequeue("q", require_ack: false));

        var item = Assert.Single(Assert.IsType<ApiDequeueResponse>(result.Value).Items);
        Assert.Null(item.Payload);
        Assert.Equal("token-a", item.ObjectClaimToken);
        Assert.Equal(5_000_000, item.PayloadSize);
        Assert.True(item.PayloadIsText);
        Assert.Equal("application/json", item.ContentType);
    }

    [Fact]
    public async Task DequeueLocked_OverTheDeliveryCap_ReturnsTheClaimTokenInsteadOfTheItem()
    {
        _payloads.Setup(p => p.DeliverAsync("q", It.Is<ITypedPayload>(i => i.Blob == BlobA), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DeliveredPayload(null, null, "application/json", "token-a", 5_000_000, PayloadIsText: true));
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueLockedRequest, DequeueLockedResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<DequeueLockedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueLockedResponse
            {
                Items = [new DequeueLockedItem { Payload = string.Empty, Priority = 1, Blob = BlobA, LockId = "l1", LockExpiresAt = 1 }]
            });

        var result = Assert.IsType<OkObjectResult>(await Controller().Dequeue("q", require_ack: true));

        var item = Assert.Single(Assert.IsType<ApiDequeueLockedResponse>(result.Value).Items);
        Assert.Null(item.Payload);
        Assert.Equal("token-a", item.ObjectClaimToken);
        Assert.True(item.PayloadIsText);
        Assert.Equal("l1", item.LockId);
    }
}
