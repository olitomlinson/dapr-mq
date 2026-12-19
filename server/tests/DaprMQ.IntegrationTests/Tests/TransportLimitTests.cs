using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaprMQ.ApiServer.Models;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// Payloads larger than Dapr's default limits must cross every hop: API server to actor and back,
/// through both sidecars. 5 MiB sits above a 4 MiB limit and below a 16 MiB one.
/// </summary>
[Collection("Dapr Collection")]
public class TransportLimitTests(DaprTestFixture fixture)
{
    private const int OneMiB = 1024 * 1024;

    private static JsonElement ItemOfSize(int bytes) =>
        JsonDocument.Parse(JsonSerializer.Serialize(new { data = new string('a', bytes) })).RootElement.Clone();

    private async Task EnqueueAsync(string queueId, params JsonElement[] items)
    {
        var response = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue",
            new ApiEnqueueRequest(items.Select(i => new ApiEnqueueItem(i)).ToList()));
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"enqueue returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<JsonElement[]> DequeueAsync(string queueId, int count)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("require-ack", "false");
        request.Headers.Add("count", count.ToString());
        var response = await fixture.ApiClient.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"dequeue returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("item").Clone()).ToArray();
    }

    [Fact]
    public async Task SingleItemOf5MiB_RoundTrips()
    {
        var queueId = $"{fixture.QueueId}-limit-single-{Guid.NewGuid():N}";
        await EnqueueAsync(queueId, ItemOfSize(5 * OneMiB));

        var items = await DequeueAsync(queueId, count: 1);

        Assert.Equal(5 * OneMiB, Assert.Single(items).GetProperty("data").GetString()!.Length);
    }

    [Fact]
    public async Task BatchDequeueTotalling5MiB_ReturnsEveryItem()
    {
        var queueId = $"{fixture.QueueId}-limit-batch-{Guid.NewGuid():N}";
        for (var i = 0; i < 5; i++)
        {
            // One per call, so only the dequeue response crosses the limit.
            await EnqueueAsync(queueId, ItemOfSize(OneMiB));
        }

        var items = await DequeueAsync(queueId, count: 5);

        Assert.Equal(5, items.Length);
    }
}
