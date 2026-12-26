using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DaprMQ.ApiServer.Models;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// daprmq-header-prefix.md: DaprMQ's own headers are named daprmq-*. The old unprefixed names are no longer
/// read, so a request using one gets that setting's default.
/// </summary>
[Collection("Dapr Collection")]
public class HeaderPrefixTests(DaprTestFixture fixture)
{
    private string NewQueueId(string name) => $"{fixture.QueueId}-hdr-{name}-{Guid.NewGuid():N}";

    [Fact]
    public async Task Dequeue_OldHeaderNames_AreIgnored()
    {
        var queueId = NewQueueId("dequeue");
        for (var i = 0; i < 3; i++)
        {
            await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue",
                new ApiEnqueueRequest([new ApiEnqueueItem($$"""{"id":{{i}}}""", Priority: 1)]));
        }

        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("count", "3");
        request.Headers.Add("require-ack", "true");
        var response = await fixture.ApiClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.GetProperty("items");
        Assert.Equal(1, items.GetArrayLength());
        Assert.False(items[0].TryGetProperty("lockId", out _));

        // Not locked: a plain dequeue still gets the next item rather than 423.
        var next = await fixture.ApiClient.PostAsync($"/queue/{queueId}/dequeue", null);
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);
    }

    [Fact]
    public async Task Stream_OldHeaderNames_AreIgnored_AndResponseHeadersArePrefixed()
    {
        var queueId = NewQueueId("stream");
        var enqueue = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/enqueue-stream")
        {
            Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } }
        };
        enqueue.Headers.Add("priority", "0");
        Assert.Equal(HttpStatusCode.OK, (await fixture.ApiClient.SendAsync(enqueue)).StatusCode);

        var dequeue = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue-stream");
        dequeue.Headers.Add("daprmq-require-ack", "true");
        var response = await fixture.ApiClient.SendAsync(dequeue);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("1", response.Headers.GetValues("daprmq-priority").Single());
        Assert.NotEmpty(response.Headers.GetValues("daprmq-lock-id").Single());
        Assert.Equal("1", response.Headers.GetValues("daprmq-delivery-count").Single());
        Assert.True(response.Headers.Contains("daprmq-lock-expires-at"));
        Assert.True(response.Headers.Contains("daprmq-expiry-at"));
        foreach (var old in new[] { "priority", "lock-id", "lock-expires-at", "delivery-count", "expiry-at" })
        {
            Assert.False(response.Headers.Contains(old), old);
        }
    }
}
