using DaprMQ.IntegrationTests.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaprMQ.ApiServer.Models;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// Open question 2 of large-payload-offload.md: a large published item is uploaded once and shared by
/// every subscriber queue, so one subscriber settling it must not delete it for the others.
/// </summary>
[Collection("Dapr Collection")]
public class TopicOffloadTests(DaprTestFixture fixture)
{
    private const int Large = 100 * 1024;
    // Past the 30 s backstop the test stack reaps settled blobs after (DAPRMQ_BLOB_REAP_BACKSTOP_SECONDS).
    private static readonly TimeSpan PastTheBackstop = TimeSpan.FromSeconds(50);

    private static string NewTopicId() => $"topic-offload-{Guid.NewGuid():N}";

    private static string JsonOfSize(int bytes) => JsonSerializer.Serialize(new { data = new string('a', bytes) });

    private async Task<int> BlobCountAsync(string prefix)
    {
        var count = 0;
        await foreach (var _ in fixture.BlobContainer.GetBlobsAsync(Azure.Storage.Blobs.Models.BlobTraits.None, Azure.Storage.Blobs.Models.BlobStates.None, $"{prefix}/", CancellationToken.None))
        {
            count++;
        }
        return count;
    }

    /// <summary>
    /// Publishes json to a topic with subscribers a and b, waits until both have it, and returns their
    /// queue ids ({topicId}-sub-{subscriberId}).
    /// </summary>
    private async Task<(string A, string B)> PublishToTwoSubscribersAsync(string topicId, string json)
    {
        foreach (var subscriber in new[] { "a", "b" })
        {
            var subscribed = await fixture.ApiClient.PostAsync($"/topic/{topicId}/subscribers/{subscriber}", null);
            Assert.True(subscribed.IsSuccessStatusCode, $"subscribe returned {(int)subscribed.StatusCode}");
        }

        var item = new ApiEnqueueItem(JsonDocument.Parse(json).RootElement.Clone().GetRawText(), Priority: 1);
        var published = await fixture.ApiClient.PostAsJsonAsync($"/topic/{topicId}/publish", new ApiPublishRequest([item]));
        Assert.True(published.StatusCode == HttpStatusCode.Accepted,
            $"publish returned {(int)published.StatusCode}: {await published.Content.ReadAsStringAsync()}");
        var publishId = (await published.Content.ReadFromJsonAsync<ApiPublishResponse>())!.PublishId;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (true)
        {
            var status = await fixture.ApiClient.GetFromJsonAsync<ApiPublishStatusResponse>($"/topic/{topicId}/publish/{publishId}");
            if (status!.Complete)
            {
                return ($"{topicId}-sub-a", $"{topicId}-sub-b");
            }
            Assert.True(DateTime.UtcNow < deadline, "the publish did not reach both subscribers");
            await Task.Delay(250);
        }
    }

    private async Task<JsonElement> DequeueItemAsync(string queueId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("daprmq-require-ack", "false");
        var response = await fixture.ApiClient.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"dequeue from {queueId} returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("items")[0].PayloadJson().Clone();
    }

    [Fact]
    public async Task Publish_LargeItem_IsStoredOnceAndEverySubscriberReceivesItIdentical()
    {
        var topicId = NewTopicId();
        var json = JsonOfSize(Large);

        var (a, b) = await PublishToTwoSubscribersAsync(topicId, json);

        Assert.Equal(1, await BlobCountAsync($"topic_{topicId}"));
        Assert.Equal(json, JsonSerializer.Serialize(await DequeueItemAsync(a)));
        Assert.Equal(json, JsonSerializer.Serialize(await DequeueItemAsync(b)));
    }

    [Fact]
    public async Task Publish_LargeItem_OneSubscriberSettling_LeavesItForTheOthers()
    {
        var topicId = NewTopicId();
        var json = JsonOfSize(Large);
        var (a, b) = await PublishToTwoSubscribersAsync(topicId, json);

        // A plain dequeue settles the item on a.
        Assert.Equal(json, JsonSerializer.Serialize(await DequeueItemAsync(a)));
        await Task.Delay(PastTheBackstop);

        Assert.Equal(1, await BlobCountAsync($"topic_{topicId}"));
        Assert.Equal(json, JsonSerializer.Serialize(await DequeueItemAsync(b)));
    }
}
