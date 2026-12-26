using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaprMQ.ApiServer.Models;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>A relay call that times out after committing is resent; the subscriber must keep only one copy.</summary>
[Collection("Dapr Relay Timeout Collection")]
public class RelayTimeoutTests(RelayTimeoutTestFixture fixture)
{
    [Fact]
    public async Task RelayResentAfterATimeout_ReachesTheSubscriberOnce()
    {
        var topicId = $"relay-timeout-{Guid.NewGuid():N}";
        (await fixture.ApiClient.PostAsync($"/topic/{topicId}/subscribers/a", null)).EnsureSuccessStatusCode();

        var items = Enumerable.Range(0, 5)
            .Select(n => new ApiEnqueueItem(JsonSerializer.SerializeToElement(n).GetRawText(), 1))
            .ToList();
        var published = await fixture.ApiClient.PostAsJsonAsync($"/topic/{topicId}/publish", new ApiPublishRequest(items));
        Assert.Equal(HttpStatusCode.Accepted, published.StatusCode);

        // Each call times out, so the relay resends after a 2 s and then a 4 s backoff.
        await Task.Delay(TimeSpan.FromSeconds(10));

        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{topicId}-sub-a/dequeue");
        request.Headers.Add("daprmq-require-ack", "false");
        request.Headers.Add("daprmq-count", "100");
        using var response = await fixture.ApiClient.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var dequeued = await response.Content.ReadFromJsonAsync<ApiDequeueResponse>();
        var received = dequeued!.Items.Select(i => (JsonDocument.Parse(i.Payload!).RootElement).GetInt32()).ToList();
        Assert.Equal(Enumerable.Range(0, 5), received);
    }
}

/// <summary>
/// A backlog of 8 MiB relay calls against a 100 ms timeout: some calls time out after committing and
/// are resent, yet the relay keeps moving and the subscriber gets every item once, in order.
/// </summary>
[Collection("Dapr Slow Relay Collection")]
public class SlowRelayTests(SlowRelayTestFixture fixture)
{
    [Fact]
    public async Task BacklogWithRelayTimeouts_ReachesTheSubscriberOnceInOrder()
    {
        var topicId = $"slow-relay-{Guid.NewGuid():N}";
        (await fixture.ApiClient.PostAsync($"/topic/{topicId}/subscribers/a", null)).EnsureSuccessStatusCode();

        // 180 items of 200 KB: a relay call carries 41 of them (8 MiB), so the backlog takes 5 calls.
        var padding = new string('a', 200_000);
        for (int publish = 0; publish < 3; publish++)
        {
            var items = Enumerable.Range(publish * 60, 60)
                .Select(n => new ApiEnqueueItem(JsonSerializer.SerializeToElement($"{n:D3}{padding}").GetRawText(), 1))
                .ToList();
            var published = await fixture.ApiClient.PostAsJsonAsync($"/topic/{topicId}/publish", new ApiPublishRequest(items));
            Assert.Equal(HttpStatusCode.Accepted, published.StatusCode);
        }

        var received = new List<int>();
        var deadline = DateTime.UtcNow.AddSeconds(90);
        while (received.Count < 180 && DateTime.UtcNow < deadline)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{topicId}-sub-a/dequeue");
            request.Headers.Add("daprmq-require-ack", "false");
            request.Headers.Add("daprmq-count", "20");
            using var response = await fixture.ApiClient.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                await Task.Delay(200);
                continue;
            }

            var dequeued = await response.Content.ReadFromJsonAsync<ApiDequeueResponse>();
            received.AddRange(dequeued!.Items.Select(i => int.Parse((JsonDocument.Parse(i.Payload!).RootElement).GetString()![..3])));
        }

        // Anything resent would show up after a short wait.
        await Task.Delay(TimeSpan.FromSeconds(5));
        var extra = new HttpRequestMessage(HttpMethod.Post, $"/queue/{topicId}-sub-a/dequeue");
        extra.Headers.Add("daprmq-require-ack", "false");
        extra.Headers.Add("daprmq-count", "100");
        using var extraResponse = await fixture.ApiClient.SendAsync(extra);

        var logs = await fixture.Environment.GetActorHostLogsAsync();
        int timeouts = logs.Split('\n').Count(l => l.Contains(topicId) && l.Contains("Relay enqueue timed out"));

        Assert.True(timeouts > 0, $"No relay call timed out at {SlowRelayTestFixture.RelayTimeoutMilliseconds} ms, so this test proved nothing");
        Assert.Equal(Enumerable.Range(0, 180), received);
        Assert.Equal(HttpStatusCode.NoContent, extraResponse.StatusCode);
    }
}
