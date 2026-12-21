using System.Net;
using System.Text;
using System.Text.Json;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>A batch the sidecar couldn't save gets a 413 that explains itself, and leaves the queue working.</summary>
internal static class SizeRejection
{
    public static string Item(int bytes) => $"\"{new string('a', bytes - 2)}\"";

    public static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, params string[] itemsJson) =>
        await client.PostAsync(path, new StringContent(
            "{\"items\":[" + string.Join(",", itemsJson.Select(i => "{\"item\":" + i + "}")) + "]}", Encoding.UTF8, "application/json"));

    public static async Task<string> AssertRefusedAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.RequestEntityTooLarge, $"returned {(int)response.StatusCode}: {body}");
        using var json = JsonDocument.Parse(body);
        Assert.Equal("PAYLOAD_TOO_LARGE", json.RootElement.GetProperty("errorCode").GetString());
        var message = json.RootElement.GetProperty("message").GetString()!;
        Assert.Contains("dapr.maxBodySize", message);
        Assert.Contains("DAPRMQ_DAPR_MAX_BODY_SIZE", message);
        return message;
    }

    public static async Task<HttpStatusCode> DequeueAsync(HttpClient client, string queueId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("require-ack", "false");
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }
}

[Collection("Dapr Collection")]
public class SizeRejectionTests(DaprTestFixture fixture)
{
    [Theory]
    [InlineData("queue", "enqueue")]
    [InlineData("topic", "publish")]
    public async Task InlineItemsOverTheLimit_AreRefusedWithTheRemedy(string kind, string operation)
    {
        var id = $"too-large-{Guid.NewGuid():N}";
        var items = Enumerable.Repeat(SizeRejection.Item(65_000), 270).ToArray();

        var message = await SizeRejection.AssertRefusedAsync(
            await SizeRejection.PostAsync(fixture.ApiClient, $"/{kind}/{id}/{operation}", items));

        Assert.Contains("fewer items per request", message);
        if (kind == "queue")
        {
            Assert.Equal(HttpStatusCode.NoContent, await SizeRejection.DequeueAsync(fixture.ApiClient, id));
        }
    }
}

[Collection("Dapr Offload Off Collection")]
public class OffloadOffSizeRejectionTests(OffloadOffTestFixture fixture)
{
    private const int MiB = 1024 * 1024;

    [Fact]
    public async Task OneItemOverTheLimit_IsRefused_AndOffloadIsSuggested()
    {
        var message = await SizeRejection.AssertRefusedAsync(
            await SizeRejection.PostAsync(fixture.ApiClient, $"/queue/big-{Guid.NewGuid():N}/enqueue", SizeRejection.Item(17 * MiB)));

        Assert.Contains("DAPRMQ_INLINE_MAX_BYTES", message);
    }

    [Fact]
    public async Task QueueWhoseLastSegmentIsFull_RefusesMore_UntilItemsAreTaken()
    {
        var queueId = $"full-{Guid.NewGuid():N}";
        Assert.Equal(HttpStatusCode.OK, (await SizeRejection.PostAsync(fixture.ApiClient, $"/queue/{queueId}/enqueue", SizeRejection.Item(9 * MiB))).StatusCode);

        var message = await SizeRejection.AssertRefusedAsync(
            await SizeRejection.PostAsync(fixture.ApiClient, $"/queue/{queueId}/enqueue", SizeRejection.Item(9 * MiB)));
        Assert.Contains("once consumers have taken", message);

        Assert.Equal(HttpStatusCode.OK, await SizeRejection.DequeueAsync(fixture.ApiClient, queueId));
        Assert.Equal(HttpStatusCode.OK, (await SizeRejection.PostAsync(fixture.ApiClient, $"/queue/{queueId}/enqueue", SizeRejection.Item(9 * MiB))).StatusCode);
    }
}

/// <summary>Raising the limit, as the 413 advises, lets the refused item through.</summary>
[Collection("Dapr Raised Body Limit Collection")]
public class RaisedBodyLimitTests(RaisedBodyLimitTestFixture fixture)
{
    private const int MiB = 1024 * 1024;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ItemOverTheDefaultLimit_IsStoredAndDelivered(bool locked)
    {
        var queueId = $"raised-{Guid.NewGuid():N}";
        var item = SizeRejection.Item(20 * MiB);

        using var enqueued = await SizeRejection.PostAsync(fixture.ApiClient, $"/queue/{queueId}/enqueue", item);
        Assert.True(enqueued.StatusCode == HttpStatusCode.OK, $"enqueue returned {(int)enqueued.StatusCode}: {await enqueued.Content.ReadAsStringAsync()}");

        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("require-ack", locked ? "true" : "false");
        using var dequeued = await fixture.ApiClient.SendAsync(request);
        var body = await dequeued.Content.ReadAsStringAsync();

        Assert.True(dequeued.StatusCode == HttpStatusCode.OK, $"dequeue returned {(int)dequeued.StatusCode}: {body[..Math.Min(body.Length, 500)]}");
        Assert.True(body.Contains(item), "the item was not returned whole");
    }
}
