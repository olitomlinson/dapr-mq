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
        _payloads.Setup(p => p.StoreStreamAsync("q", It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(stored);

    [Fact]
    public async Task EnqueueStream_SendsTheStoredPayloadToTheActor()
    {
        Stores(new StoredPayload(null, BlobA, null));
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
        _payloads.Setup(p => p.StoreStreamAsync("q", It.IsAny<Stream>(), "image/png", It.IsAny<long?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, string?, long?, double?, CancellationToken>((_, _, _, _, e, _) => expiryAt = e)
            .ReturnsAsync(new StoredPayload(null, BlobA, null));
        ActorReturns(new EnqueueResponse { Success = true, ItemsEnqueued = 1 });

        await StreamingController([1], "image/png").EnqueueStream("q");

        Assert.Equal(_sent!.Items[0].ExpiryAt, expiryAt);
    }

    [Fact]
    public async Task EnqueueStream_DeclaredLengthOverTheCap_Is413WithoutReading()
    {
        var result = await StreamingController([1], "application/octet-stream", contentLength: ObjectCap + 1).EnqueueStream("q");

        Assert.Equal(413, StatusOf(result));
        _payloads.Verify(p => p.StoreStreamAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("too-large", 413)]
    [InlineData("full", 507)]
    [InlineData("other", 503)]
    [InlineData("body-too-large", 413)]
    [InlineData("bad-body", 400)]
    public async Task EnqueueStream_StoringFails_MapsTheFailure(string failure, int status)
    {
        Exception ex = failure switch
        {
            "too-large" => new ObjectTooLargeException("q/a"),
            "full" => new ObjectStoreFullException("q/a"),
            // Kestrel's own refusal of the request body is the client's fault, not DaprMQ being unavailable.
            "body-too-large" => new Microsoft.AspNetCore.Http.BadHttpRequestException("Request body too large.", 413),
            "bad-body" => new Microsoft.AspNetCore.Http.BadHttpRequestException("Unexpected end of request content.", 400),
            _ => new InvalidOperationException("reaper down")
        };
        _payloads.Setup(p => p.StoreStreamAsync("q", It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);

        var result = await StreamingController([1], "application/json").EnqueueStream("q");

        Assert.Equal(status, StatusOf(result));
        _invoker.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnqueueStream_ActorRejects_DeletesTheBlob()
    {
        Stores(new StoredPayload(null, BlobA, null));
        ActorReturns(new EnqueueResponse { Success = false, ErrorMessage = "bad" });

        await StreamingController([1], "image/png").EnqueueStream("q");

        Assert.Equal([BlobA], _deleted);
    }

    [Fact]
    public async Task DequeueStream_Locked_StreamsTheBlobWithItsHeaders()
    {
        var blob = new BlobRef("q/a", 3, IsText: false);
        _payloads.Setup(p => p.OpenAsync(blob, It.IsAny<CancellationToken>())).ReturnsAsync(new MemoryStream([1, 2, 3]));
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueLockedRequest, DequeueLockedResponse>(It.IsAny<ActorId>(), It.IsAny<string>(),
                It.Is<DequeueLockedRequest>(r => r.Count == 1), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueLockedResponse
            {
                Items = [new DequeueLockedItem { ContentType = "image/png", Priority = 2, Blob = blob, LockId = "l1", LockExpiresAt = 1234.5, DeliveryCount = 1 }]
            });
        var controller = StreamingController([], "application/octet-stream");

        var result = Assert.IsType<FileStreamResult>(await controller.DequeueStream("q", require_ack: true));

        Assert.Equal("image/png", result.ContentType);
        Assert.Equal(3, controller.Response.ContentLength);
        Assert.Equal("l1", controller.Response.Headers["daprmq-lock-id"]);
        Assert.Equal("1234.5", controller.Response.Headers["daprmq-lock-expires-at"]);
        Assert.Equal("2", controller.Response.Headers["daprmq-priority"]);
        Assert.Equal("2", controller.Response.Headers["daprmq-delivery-count"]);
    }

    [Fact]
    public async Task DequeueStream_InlineItem_ReturnsItsJson()
    {
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueRequest, DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(),
                It.Is<DequeueRequest>(r => r.Count == 1), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueResponse { Items = [new DequeueItem { Payload = "{\"n\":7}", Priority = 1 }] });
        var controller = StreamingController([], "application/octet-stream");

        var result = Assert.IsType<FileContentResult>(await controller.DequeueStream("q"));

        Assert.Equal("{\"n\":7}"u8.ToArray(), result.FileContents);
        Assert.Equal("application/json", result.ContentType);
        Assert.False(controller.Response.Headers.ContainsKey("daprmq-lock-id"));
    }

    [Fact]
    public async Task DequeueStream_InlineBase64Item_ReturnsTheDecodedBytesWithItsContentType()
    {
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueRequest, DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(),
                It.Is<DequeueRequest>(r => r.Count == 1), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueResponse { Items = [new DequeueItem { PayloadBase64 = "AQID", ContentType = "image/png", Priority = 1 }] });
        var controller = StreamingController([], "application/octet-stream");

        var result = Assert.IsType<FileContentResult>(await controller.DequeueStream("q"));

        Assert.Equal(new byte[] { 1, 2, 3 }, result.FileContents);
        Assert.Equal("image/png", result.ContentType);
    }

    [Fact]
    public async Task DequeueStream_Empty_Is204()
    {
        _invoker.Setup(i => i.InvokeMethodAsync<DequeueRequest, DequeueResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<DequeueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DequeueResponse { IsEmpty = true });

        var result = await StreamingController([], "application/octet-stream").DequeueStream("q");

        Assert.Equal(204, StatusOf(result));
    }

    /// <summary>
    /// Kestrel counts a chunked body's framing against MaxRequestBodySize, so its limit is lifted here:
    /// the payload cap is applied to the payload bytes as they are read.
    /// </summary>
    [Fact]
    public async Task EnqueueStream_LiftsKestrelsBodyLimit()
    {
        var controller = StreamingController([1], "application/octet-stream");
        var limit = new BodySizeLimit { MaxRequestBodySize = 30_000_000 };
        controller.HttpContext.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>(limit);

        await controller.EnqueueStream("q");

        Assert.Null(limit.MaxRequestBodySize);
    }

    private sealed class BodySizeLimit : Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; }
    }
}
