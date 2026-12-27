using Dapr.Actors;
using DaprMQ.ApiServer.Constants;
using DaprMQ.ApiServer.Controllers;
using DaprMQ.Interfaces;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace DaprMQ.Tests;

/// <summary>topic-publish-stream.md: publish-stream.</summary>
public partial class TopicControllerOffloadTests
{
    private const long ObjectCap = 1024L * 1024 * 1024;

    private TopicController StreamingController(byte[] body, string contentType, long? contentLength = null, params (string Name, string Value)[] headers)
    {
        _payloads.SetupGet(p => p.ObjectMaxBytes).Returns(ObjectCap);
        // Items already stored pass through the shared offload unchanged.
        _payloads.Setup(p => p.OffloadSharedAsync(It.IsAny<string>(), It.IsAny<IReadOnlyList<EnqueueItem>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, IReadOnlyList<EnqueueItem> items, CancellationToken _) => items.ToList());
        var controller = Controller();
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(body);
        context.Request.ContentType = contentType;
        context.Request.ContentLength = contentLength ?? body.Length;
        foreach (var (name, value) in headers)
        {
            context.Request.Headers[name] = value;
        }
        controller.ControllerContext = new ControllerContext { HttpContext = context };
        return controller;
    }

    private void StoresShared(StoredPayload stored, Action<string, double?>? callback = null) =>
        _payloads.Setup(p => p.StoreSharedStreamAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .Callback<string, Stream, string?, long?, double?, CancellationToken>((owner, _, _, _, expiryAt, _) => callback?.Invoke(owner, expiryAt))
            .ReturnsAsync(stored);

    [Fact]
    public async Task PublishStream_SendsTheSharedBlobToTheTopic_WithTheStampedExpiry()
    {
        string? owner = null;
        double? expiryAt = null;
        StoresShared(new StoredPayload(null, Shared, null), (o, e) => (owner, expiryAt) = (o, e));
        TopicReturns(new PublishResponse { Accepted = true, PublishId = "p", Sequence = 3 });

        var result = await StreamingController([1, 2, 3], "application/pdf").PublishStream("t", priority: 2, idempotency_key: "k", expiry_ttl_seconds: 86400);

        Assert.Equal(202, StatusOf(result));
        Assert.Equal("topic:t", owner);
        var item = Assert.Single(_published!.Items);
        Assert.Equal((Shared, 2, "k"), (item.Blob, item.Priority, item.IdempotencyKey));
        Assert.Equal(86400, item.ExpiryTtlSeconds);
        Assert.Equal(item.ExpiryAt, expiryAt);
        Assert.Empty(_deleted);
    }

    [Fact]
    public async Task PublishStream_CarriesApplicationProperties()
    {
        StoresShared(new StoredPayload(null, Shared, null));
        TopicReturns(new PublishResponse { Accepted = true, PublishId = "p", Sequence = 0 });

        await StreamingController([1], "application/pdf", headers: ("app-property-tenant", "acme")).PublishStream("t");

        Assert.Equal("acme", Assert.Single(_published!.Items).ApplicationProperties!["tenant"]);
    }

    [Fact]
    public async Task PublishStream_FutureDeliverAt_GoesToTheTopicsScheduleActor()
    {
        ActorId? scheduleActor = null;
        StoresShared(new StoredPayload(null, Shared, null));
        _schedule.Setup(i => i.InvokeMethodAsync<ScheduleRequest, ScheduleResponse>(It.IsAny<ActorId>(), ActorMethodNames.Schedule, It.IsAny<ScheduleRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ScheduleRequest, CancellationToken>((id, _, r, _) => (scheduleActor, _scheduled) = (id, r))
            .ReturnsAsync(new ScheduleResponse { Success = true, ScheduleIds = ["s1"] });

        var result = await StreamingController([1], "application/pdf").PublishStream("t", deliver_at: DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(202, StatusOf(result));
        Assert.Equal(ScheduleActorIds.ForTopic("t"), scheduleActor!.GetId());
        Assert.Equal(Shared, Assert.Single(_scheduled!.Items).Item.Blob);
        Assert.Null(_published);
    }

    [Fact]
    public async Task PublishStream_WithASessionId_Is400()
    {
        var result = await StreamingController([1], "application/pdf", headers: ("daprmq-session-id", "s1")).PublishStream("t");

        Assert.Equal(400, StatusOf(result));
        _payloads.Verify(p => p.StoreSharedStreamAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(-1, null)]
    [InlineData(1, 1)]
    public async Task PublishStream_InvalidHeaders_Are400(int priority, int? expiryTtlSeconds)
    {
        var result = await StreamingController([1], "application/pdf").PublishStream("t", priority: priority, expiry_ttl_seconds: expiryTtlSeconds);

        Assert.Equal(400, StatusOf(result));
        _topic.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PublishStream_DeclaredLengthOverTheCap_Is413WithoutReading()
    {
        var result = await StreamingController([1], "application/pdf", contentLength: ObjectCap + 1).PublishStream("t");

        Assert.Equal(413, StatusOf(result));
        _payloads.Verify(p => p.StoreSharedStreamAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("too-large", 413)]
    [InlineData("full", 507)]
    [InlineData("other", 503)]
    [InlineData("body-too-large", 413)]
    [InlineData("bad-body", 400)]
    public async Task PublishStream_StoringFails_MapsTheFailure(string failure, int status)
    {
        Exception ex = failure switch
        {
            "too-large" => new ObjectTooLargeException("t/a"),
            "full" => new ObjectStoreFullException("t/a"),
            // Kestrel's own refusal of the request body is the client's fault, not DaprMQ being unavailable.
            "body-too-large" => new Microsoft.AspNetCore.Http.BadHttpRequestException("Request body too large.", 413),
            "bad-body" => new Microsoft.AspNetCore.Http.BadHttpRequestException("Unexpected end of request content.", 400),
            _ => new InvalidOperationException("reaper down")
        };
        _payloads.Setup(p => p.StoreSharedStreamAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string?>(), It.IsAny<long?>(), It.IsAny<double?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(ex);

        var result = await StreamingController([1], "application/json").PublishStream("t");

        Assert.Equal(status, StatusOf(result));
        _topic.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task PublishStream_Rejected_DeletesTheBlob()
    {
        StoresShared(new StoredPayload(null, Shared, null));
        TopicReturns(new PublishResponse { Accepted = false, PublishId = string.Empty, Sequence = -1, ErrorMessage = "bad" });

        Assert.Equal(400, StatusOf(await StreamingController([1], "application/pdf").PublishStream("t")));
        Assert.Equal([Shared], _deleted);
    }

    /// <summary>
    /// Kestrel counts a chunked body's framing against MaxRequestBodySize, so its limit is lifted here:
    /// the payload cap is applied to the payload bytes as they are read.
    /// </summary>
    [Fact]
    public async Task PublishStream_LiftsKestrelsBodyLimit()
    {
        var controller = StreamingController([1], "application/octet-stream");
        var limit = new BodySizeLimit { MaxRequestBodySize = 30_000_000 };
        controller.HttpContext.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>(limit);

        await controller.PublishStream("t");

        Assert.Null(limit.MaxRequestBodySize);
    }

    private sealed class BodySizeLimit : Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature
    {
        public bool IsReadOnly => false;
        public long? MaxRequestBodySize { get; set; }
    }
}
