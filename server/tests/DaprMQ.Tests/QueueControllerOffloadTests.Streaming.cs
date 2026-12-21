using DaprMQ.ApiServer.Models;
using System.Text;
using Dapr.Actors;
using DaprMQ.ApiServer.Controllers;
using DaprMQ.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace DaprMQ.Tests;

/// <summary>Phase 3: enqueue-stream and dequeue-stream.</summary>
public partial class QueueControllerOffloadTests
{
    private const long ObjectCap = 1024L * 1024 * 1024;

    private QueueController StreamingController(byte[] body, string contentType, long? contentLength = null)
    {
        _payloads.SetupGet(p => p.ObjectMaxBytes).Returns(ObjectCap);
        var controller = Controller();
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentType = contentType;
        context.Request.ContentLength = contentLength ?? body.Length;
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        return controller;
    }

    private void Stores(StoredPayload stored) =>
        _payloads.Setup(p => p.StoreStreamAsync("q", It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);

    [Fact]
    public async Task EnqueueStream_SendsTheStoredPayloadToTheActor()
    {
        Stores(new StoredPayload(string.Empty, BlobA));
        ActorReturns(new EnqueueResponse { Success = true, ItemsEnqueued = 1 });

        var result = await StreamingController([1, 2, 3], "image/png").EnqueueStream("q", priority: 2);

        Assert.Equal(200, StatusOf(result));
        var item = Assert.Single(_sent!.Items);
        Assert.Equal(BlobA, item.Blob);
        Assert.Equal(2, item.Priority);
        Assert.NotNull(item.ExpiryAt);
    }

    [Fact]
    public async Task EnqueueStream_SchedulesTheBlobsDeletionForTheStampedExpiry()
    {
        double? expiryAt = null;
        _payloads.Setup(p => p.StoreStreamAsync("q", It.IsAny<Stream>(), "image/png", It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, string?, double?, CancellationToken>((_, _, _, e, _) => expiryAt = e)
            .ReturnsAsync(new StoredPayload(string.Empty, BlobA));
        ActorReturns(new EnqueueResponse { Success = true, ItemsEnqueued = 1 });

        await StreamingController([1], "image/png").EnqueueStream("q");

        Assert.Equal(_sent!.Items[0].ExpiryAt, expiryAt);
    }

    [Fact]
    public async Task EnqueueStream_DeclaredLengthOverTheCap_Is413WithoutReading()
    {
        var result = await StreamingController([1], "application/octet-stream", contentLength: ObjectCap + 1).EnqueueStream("q");

        Assert.Equal(413, StatusOf(result));
        _payloads.Verify(p => p.StoreStreamAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("too-large", 413)]
    [InlineData("full", 507)]
    [InlineData("invalid", 400)]
    [InlineData("other", 503)]
    public async Task EnqueueStream_StoringFails_MapsTheFailure(string failure, int status)
    {
        Exception ex = failure switch
        {
            "too-large" => new ObjectTooLargeException("q/a"),
            "full" => new ObjectStoreFullException("q/a"),
            "invalid" => new InvalidPayloadException("not JSON"),
            _ => new InvalidOperationException("reaper down")
        };
        _payloads.Setup(p => p.StoreStreamAsync("q", It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);

        var result = await StreamingController([1], "application/json").EnqueueStream("q");

        Assert.Equal(status, StatusOf(result));
        _invoker.VerifyNoOtherCalls();
    }

    /// <summary>Not a 503: retrying never helps, and the message has to say what does.</summary>
    [Fact]
    public async Task EnqueueStream_WithoutABinaryStore_Is501_AndSaysWhatToSet()
    {
        _payloads.Setup(p => p.StoreStreamAsync("q", It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ObjectStoreNotConfiguredException());

        var result = await StreamingController([1], "image/png").EnqueueStream("q");

        Assert.Equal(501, StatusOf(result));
        var error = Assert.IsType<ApiErrorResponse>(Assert.IsType<ObjectResult>(result).Value);
        Assert.Equal("BINARY_STORE_NOT_CONFIGURED", error.ErrorCode);
        Assert.Contains("blobStore.storeName", error.Message);
        Assert.Contains("DAPRMQ_BLOB_STORE_NAME", error.Message);
        _invoker.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnqueueStream_ActorRejects_DeletesTheBlob()
    {
        Stores(new StoredPayload(string.Empty, BlobA));
        ActorReturns(new EnqueueResponse { Success = false, ErrorMessage = "bad" });

        await StreamingController([1], "image/png").EnqueueStream("q");

        Assert.Equal([BlobA], _deleted);
    }

    [Fact]
    public async Task DequeueStream_Locked_StreamsTheBlobWithItsHeaders()
    {
        var blob = new BlobRef("q/a", 3, "image/png");
        _payloads.Setup(p => p.OpenAsync(blob, It.IsAny<CancellationToken>())).ReturnsAsync(new MemoryStream([1, 2, 3]));
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueLockedRequest, DequeueLockedResponse>(It.IsAny<ActorId>(), It.IsAny<string>(),
                It.Is<DequeueLockedRequest>(r => r.Count == 1), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueLockedResponse
            {
                Items = [new DequeueLockedItem { ItemJson = string.Empty, Priority = 2, Blob = blob, LockId = "l1", LockExpiresAt = 1234.5, DeliveryCount = 1 }]
            });
        var controller = StreamingController([], "application/octet-stream");

        var result = Assert.IsType<FileStreamResult>(await controller.DequeueStream("q", require_ack: true));

        Assert.Equal("image/png", result.ContentType);
        Assert.Equal(3, controller.Response.ContentLength);
        Assert.Equal("l1", controller.Response.Headers["lock-id"]);
        Assert.Equal("1234.5", controller.Response.Headers["lock-expires-at"]);
        Assert.Equal("2", controller.Response.Headers["priority"]);
        Assert.Equal("2", controller.Response.Headers["delivery-count"]);
    }

    [Fact]
    public async Task DequeueStream_InlineItem_ReturnsItsJson()
    {
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueRequest, DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(),
                It.Is<DequeueRequest>(r => r.Count == 1), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueResponse { Items = [new DequeueItem { ItemJson = "{\"n\":7}", Priority = 1 }] });
        var controller = StreamingController([], "application/octet-stream");

        var result = Assert.IsType<ContentResult>(await controller.DequeueStream("q"));

        Assert.Equal("{\"n\":7}", result.Content);
        Assert.Equal("application/json", result.ContentType);
        Assert.False(controller.Response.Headers.ContainsKey("lock-id"));
    }

    [Fact]
    public async Task DequeueStream_Empty_Is204()
    {
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueRequest, DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<DequeueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueResponse { IsEmpty = true });

        var result = await StreamingController([], "application/octet-stream").DequeueStream("q");

        Assert.Equal(204, StatusOf(result));
    }
}
