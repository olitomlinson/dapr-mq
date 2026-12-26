using System.Net;
using DaprMQ.Client.Exceptions;
using Grpc.Net.Client;

namespace DaprMQ.Client.Tests;

/// <summary>EnqueueStreamAsync, DequeueStreamAsync and OpenObjectAsync against a fake server.</summary>
public class DaprMQClientStreamingTests
{
    private const string Ok = """{"success":true,"message":"ok","itemsEnqueued":1,"itemsDeduplicated":0}""";

    private static readonly DaprMQRetryOptions Fast = new()
    {
        Timeout = TimeSpan.FromSeconds(5),
        MinAttemptWindow = TimeSpan.FromMilliseconds(10),
        InitialBackoff = TimeSpan.FromMilliseconds(1),
        MaxBackoff = TimeSpan.FromMilliseconds(5),
    };

    private static DaprMQClient CreateClient(FakeHttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") }, GrpcChannel.ForAddress("http://localhost:5001"), Fast);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private static HttpResponseMessage NotDelivered()
    {
        var r = Json(HttpStatusCode.ServiceUnavailable, """{"message":"unavailable","success":false,"errorCode":"UNAVAILABLE"}""");
        r.Headers.Add("daprmq-delivery", "not-delivered");
        return r;
    }

    /// <summary>A stream that can't seek, as a network or pipe source can't.</summary>
    private sealed class ForwardOnlyStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    /// <summary>A body that never ends: reading it to the end would hang.</summary>
    private sealed class EndlessStream : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) => count;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task EnqueueStream_SendsTheBodyAndTheItemsFieldsAsHeaders()
    {
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(Json(HttpStatusCode.OK, Ok)));
        var content = new MemoryStream("abc"u8.ToArray());

        await CreateClient(handler).EnqueueStreamAsync("q", content, "image/png",
            new EnqueueStreamOptions(Priority: 2, IdempotencyKey: "k", SessionId: "s", ExpiryTtlSeconds: 600));

        var request = handler.LastRequest!;
        Assert.Equal("/queue/q/enqueue-stream", request.RequestUri!.AbsolutePath);
        Assert.Equal("image/png", request.Content!.Headers.ContentType!.MediaType);
        Assert.Equal(3, request.Content.Headers.ContentLength);
        Assert.Equal("abc", handler.LastRequestBody);
        Assert.Equal("2", request.Headers.GetValues("daprmq-priority").Single());
        Assert.Equal("k", request.Headers.GetValues("daprmq-idempotency-key").Single());
        Assert.Equal("s", request.Headers.GetValues("daprmq-session-id").Single());
        Assert.Equal("600", request.Headers.GetValues("daprmq-expiry-ttl-seconds").Single());
        Assert.True(content.CanRead, "the caller's stream must be left open");
    }

    [Fact]
    public async Task EnqueueStream_SeekableBody_IsResentWholeOnRetry()
    {
        var bodies = new List<string>();
        var handler = new FakeHttpMessageHandler(async request =>
        {
            bodies.Add(await request.Content!.ReadAsStringAsync());
            return bodies.Count == 1 ? NotDelivered() : Json(HttpStatusCode.OK, Ok);
        });

        await CreateClient(handler).EnqueueStreamAsync("q", new MemoryStream("abc"u8.ToArray()), "text/plain");

        Assert.Equal(["abc", "abc"], bodies);
    }

    [Fact]
    public async Task EnqueueStream_ForwardOnlyBody_IsNotRetried()
    {
        var calls = 0;
        var handler = new FakeHttpMessageHandler(_ =>
        {
            calls++;
            return Task.FromResult(NotDelivered());
        });

        await Assert.ThrowsAsync<DaprMQUnavailableException>(() =>
            CreateClient(handler).EnqueueStreamAsync("q", new ForwardOnlyStream("abc"u8.ToArray()), "text/plain"));
        Assert.Equal(1, calls);
    }

    [Theory]
    [InlineData(HttpStatusCode.RequestEntityTooLarge, typeof(PayloadTooLargeException))]
    [InlineData(HttpStatusCode.InsufficientStorage, typeof(ObjectStoreFullException))]
    [InlineData(HttpStatusCode.BadRequest, typeof(ValidationException))]
    public async Task EnqueueStream_MapsFailures(HttpStatusCode status, Type expected)
    {
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(Json(status, """{"message":"no"}""")));

        var ex = await Assert.ThrowsAnyAsync<DaprMQException>(() =>
            CreateClient(handler).EnqueueStreamAsync("q", new MemoryStream([1]), "application/octet-stream"));
        Assert.IsType(expected, ex);
    }

    [Fact]
    public async Task DequeueStream_ReturnsOnTheHeaders_WithoutReadingTheBody()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new EndlessStream()) };
            response.Content.Headers.ContentType = new("video/mp4");
            response.Headers.Add("daprmq-lock-id", "l1");
            response.Headers.Add("daprmq-lock-expires-at", "1234.5");
            response.Headers.Add("daprmq-priority", "2");
            response.Headers.Add("daprmq-delivery-count", "3");
            response.Headers.Add("daprmq-expiry-at", "9999.25");
            return Task.FromResult(response);
        });

        var result = await CreateClient(handler).DequeueStreamAsync("q", lockTtlSeconds: 90).WaitAsync(TimeSpan.FromSeconds(5));

        await using var item = result!.Item!;
        Assert.Equal("video/mp4", item.ContentType);
        Assert.Equal("l1", item.LockId);
        Assert.Equal(1234.5, item.LockExpiresAt);
        Assert.Equal(2, item.Priority);
        Assert.Equal(3, item.DeliveryCount);
        Assert.Equal(9999.25, item.ExpiryAt);
        Assert.Equal(16, await item.Content.ReadAsync(new byte[16]));
        Assert.Equal("true", handler.LastRequest!.Headers.GetValues("daprmq-require-ack").Single());
        Assert.Equal("90", handler.LastRequest!.Headers.GetValues("daprmq-ttl-seconds").Single());
    }

    [Fact]
    public async Task DequeueStream_Locked_ReportsLocked()
    {
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(Json(HttpStatusCode.Locked, """{"message":"locked","lockExpiresAt":1}""")));

        var result = await CreateClient(handler).DequeueStreamAsync("q");

        Assert.True(result!.Locked);
        Assert.Null(result.Item);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, typeof(ValidationException))]
    [InlineData(HttpStatusCode.Gone, typeof(ObjectClaimExpiredException))]
    [InlineData(HttpStatusCode.NotFound, typeof(ObjectNotFoundException))]
    public async Task OpenObject_MapsFailures(HttpStatusCode status, Type expected)
    {
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(Json(status, """{"message":"no"}""")));

        var ex = await Assert.ThrowsAnyAsync<DaprMQException>(() => CreateClient(handler).OpenObjectAsync("tok"));
        Assert.IsType(expected, ex);
    }

    [Fact]
    public async Task OpenObject_StreamsTheBody_WithItsType()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new EndlessStream()) };
            response.Content.Headers.ContentType = new("application/json");
            return Task.FromResult(response);
        });

        await using var payload = await CreateClient(handler).OpenObjectAsync("a/b+c").WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal("application/json", payload.ContentType);
        Assert.Equal("/object/a%2Fb%2Bc", handler.LastRequest!.RequestUri!.AbsolutePath);
    }
}
