using DaprMQ.IntegrationTests.Infrastructure;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// Phase 3 of large-payload-offload.md: POST /queue/{id}/enqueue-stream takes the payload as the request
/// body, and POST /queue/{id}/dequeue-stream returns one item's payload as the response body, both
/// streamed between the client and the Binary Store, up to DAPRMQ_OBJECT_MAX_BYTES (1 GiB).
/// </summary>
[Collection("Dapr Collection")]
public class HttpStreamingTests(DaprTestFixture fixture)
{
    private const long OneGiB = 1024L * 1024 * 1024;

    private string NewQueueId(string name) => $"{fixture.QueueId}-stream-{name}-{Guid.NewGuid():N}";

    private async Task<int> BlobCountAsync(string queueId)
    {
        var count = 0;
        await foreach (var _ in fixture.BlobContainer.GetBlobsAsync(
            Azure.Storage.Blobs.Models.BlobTraits.None, Azure.Storage.Blobs.Models.BlobStates.None, $"{queueId}/", CancellationToken.None))
        {
            count++;
        }
        return count;
    }

    private async Task<HttpResponseMessage> EnqueueStreamAsync(string queueId, HttpContent content, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/enqueue-stream") { Content = content };
        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }
        return await fixture.ApiClient.SendAsync(request);
    }

    private Task<HttpResponseMessage> DequeueStreamAsync(string queueId, bool requireAck)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue-stream");
        request.Headers.Add("daprmq-require-ack", requireAck ? "true" : "false");
        return fixture.ApiClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private static string Header(HttpResponseMessage response, string name) => response.Headers.GetValues(name).Single();

    [Fact]
    public async Task OneGiB_StreamsInAndOutUnchanged()
    {
        var queueId = NewQueueId("1gib");
        var content = new StreamContent(new PatternStream(OneGiB));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = OneGiB;

        var enqueue = await EnqueueStreamAsync(queueId, content, ("daprmq-priority", "2"));
        Assert.True(enqueue.StatusCode == HttpStatusCode.OK,
            $"enqueue-stream returned {(int)enqueue.StatusCode}: {await enqueue.Content.ReadAsStringAsync()}");

        using var dequeue = await DequeueStreamAsync(queueId, requireAck: true);
        Assert.Equal(HttpStatusCode.OK, dequeue.StatusCode);
        Assert.Equal(OneGiB, dequeue.Content.Headers.ContentLength);
        Assert.Equal("application/octet-stream", dequeue.Content.Headers.ContentType?.MediaType);
        Assert.Equal("2", Header(dequeue, "daprmq-priority"));
        Assert.Equal("1", Header(dequeue, "daprmq-delivery-count"));
        var lockId = Header(dequeue, "daprmq-lock-id");

        using var sha = SHA256.Create();
        await using (var body = await dequeue.Content.ReadAsStreamAsync())
        {
            Assert.Equal(await sha.ComputeHashAsync(new PatternStream(OneGiB)), await SHA256.HashDataAsync(body));
        }

        var ack = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/acknowledge", new { lockId });
        Assert.Equal(HttpStatusCode.OK, ack.StatusCode);
    }

    [Fact]
    public async Task SmallJson_IsStoredInline_AndBufferedDequeueReturnsItAsBase64()
    {
        var queueId = NewQueueId("json");
        var enqueue = await EnqueueStreamAsync(queueId, new StringContent("{\"n\":1}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.OK, enqueue.StatusCode);
        Assert.Equal(0, await BlobCountAsync(queueId));

        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        var dequeue = await fixture.ApiClient.SendAsync(request);
        using var body = JsonDocument.Parse(await dequeue.Content.ReadAsStringAsync());
        // The server can't know a stream is text, so a buffered call returns it as payloadBase64.
        var item = body.RootElement.GetProperty("items")[0];
        Assert.Equal("{\"n\":1}", Encoding.UTF8.GetString(Convert.FromBase64String(item.GetProperty("payloadBase64").GetString()!)));
        Assert.Equal("application/json; charset=utf-8", item.GetProperty("contentType").GetString()); // parameters kept
    }

    [Fact]
    public async Task SmallBinary_IsStoredInline_AndBufferedDequeueReturnsItAsBase64()
    {
        var queueId = NewQueueId("binary");
        var bytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        Assert.Equal(HttpStatusCode.OK, (await EnqueueStreamAsync(queueId, content)).StatusCode);
        Assert.Equal(0, await BlobCountAsync(queueId));

        var dequeue = await fixture.ApiClient.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue"));
        using var body = JsonDocument.Parse(await dequeue.Content.ReadAsStringAsync());
        var item = body.RootElement.GetProperty("items")[0];
        Assert.Equal("image/png", item.GetProperty("contentType").GetString());
        Assert.Equal(bytes, Convert.FromBase64String(item.GetProperty("payloadBase64").GetString()!));
    }

    [Fact]
    public async Task DequeueStream_InlineItem_ReturnsItsJsonAsTheBody()
    {
        var queueId = NewQueueId("inline-out");
        var enqueue = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue",
            new { items = new[] { new { payload = JsonSerializer.Serialize(new { n = 7 }), priority = 1 } } });
        Assert.Equal(HttpStatusCode.OK, enqueue.StatusCode);

        using var dequeue = await DequeueStreamAsync(queueId, requireAck: false);

        Assert.Equal(HttpStatusCode.OK, dequeue.StatusCode);
        Assert.Equal("application/json", dequeue.Content.Headers.ContentType?.MediaType);
        Assert.Equal("{\"n\":7}", await dequeue.Content.ReadAsStringAsync());
        Assert.False(dequeue.Headers.Contains("daprmq-lock-id"));
    }

    [Fact]
    public async Task DequeueStream_EmptyQueue_Is204()
    {
        using var dequeue = await DequeueStreamAsync(NewQueueId("empty"), requireAck: false);

        Assert.Equal(HttpStatusCode.NoContent, dequeue.StatusCode);
    }

    [Fact]
    public async Task EnqueueStream_DeclaredLengthOverTheCap_Is413_BeforeAnythingIsStored()
    {
        var queueId = NewQueueId("too-big");
        var content = new StreamContent(new PatternStream(OneGiB + 1));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        content.Headers.ContentLength = OneGiB + 1;

        // Expect: 100-continue lets the server refuse before the client sends the body.
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/enqueue-stream") { Content = content };
        request.Headers.ExpectContinue = true;
        var response = await fixture.ApiClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, await BlobCountAsync(queueId));
    }

    /// <summary>
    /// A chunked body has no Content-Length, so the cap is checked as it is read. It must be the same cap:
    /// chunk framing doesn't count, and one byte over is 413, not a retryable 503.
    /// </summary>
    [Fact]
    public async Task EnqueueStream_Chunked_ExactlyAtTheCap_IsStored()
    {
        var queueId = NewQueueId("chunked-at-cap");

        var enqueue = await EnqueueStreamAsync(queueId, Chunked(OneGiB));

        Assert.Equal(HttpStatusCode.OK, enqueue.StatusCode);
        Assert.Equal(1, await BlobCountAsync(queueId));
    }

    [Fact]
    public async Task EnqueueStream_Chunked_OverTheCap_Is413_AndNothingIsKept()
    {
        var queueId = NewQueueId("chunked-too-big");

        var enqueue = await EnqueueStreamAsync(queueId, Chunked(OneGiB + 1));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, enqueue.StatusCode);
        Assert.Equal(0, await BlobCountAsync(queueId));
    }

    /// <summary>A body of <paramref name="length"/> bytes sent with Transfer-Encoding: chunked.</summary>
    internal static StreamContent Chunked(long length, string contentType = "application/octet-stream")
    {
        var content = new StreamContent(new PatternStream(length));
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return content;
    }

    /// <summary>A read-only stream of a repeating byte pattern, generated as it is read.</summary>
    internal sealed class PatternStream(long length) : Stream
    {
        private long _position;

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - _position);
            for (var i = 0; i < n; i++)
            {
                var p = _position + i;
                buffer[offset + i] = (byte)(p * 31 + (p >> 13));
            }
            _position += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
