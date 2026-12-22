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

        Assert.Contains("DAPRMQ_BLOB_STORE_NAME", message);
    }

    [Fact]
    public async Task ItemOverTheInlineLimit_IsStoredInlineAndDequeued()
    {
        var queueId = $"no-store-{Guid.NewGuid():N}";
        using var response = await SizeRejection.PostAsync(fixture.ApiClient, $"/queue/{queueId}/enqueue", SizeRejection.Item(200_000));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, await SizeRejection.DequeueAsync(fixture.ApiClient, queueId));
    }

    [Fact]
    public async Task EnqueueStream_Is501_AndSaysWhatToSet()
    {
        using var response = await fixture.ApiClient.PostAsync($"/queue/no-store-{Guid.NewGuid():N}/enqueue-stream", new ByteArrayContent([1, 2, 3]));

        Assert.Equal(HttpStatusCode.NotImplemented, response.StatusCode);
        Assert.Contains("blobStore.storeName", await response.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// 300 items of 200 KB, 60 MB in all, are queued with nothing consuming, locked, left to lapse, and
    /// drained in order: no save may depend on how much is queued.
    /// </summary>
    [Fact]
    public async Task QueueFarOverTheLimit_IsFilledLockedRestoredAndDrainedInOrder()
    {
        var queueId = $"deep-{Guid.NewGuid():N}";
        var padding = new string('a', 200_000);
        for (int batch = 0; batch < 6; batch++)
        {
            using var response = await SizeRejection.PostAsync(fixture.ApiClient, $"/queue/{queueId}/enqueue",
                Enumerable.Range(batch * 50, 50).Select(n => $"\"{n:D3}{padding}\"").ToArray());
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"batch {batch} returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }

        for (int i = 0; i < 3; i++)
        {
            Assert.NotEmpty(await TakeAsync(queueId, 40, lockSeconds: 3));
        }
        await Task.Delay(TimeSpan.FromSeconds(5));

        var received = new List<int>();
        while (await TakeAsync(queueId, 40) is { Count: > 0 } taken)
        {
            received.AddRange(taken);
        }
        Assert.Equal(Enumerable.Range(0, 300), received);
    }

    /// <summary>Items near the maximum: one save never has room for two, in the queue, on nack, or on lapse.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ItemsNearTheMaximum_AreQueuedReturnedAndDrainedInOrder(bool nack)
    {
        var queueId = $"large-{Guid.NewGuid():N}";
        for (int n = 0; n < 3; n++)
        {
            using var response = await SizeRejection.PostAsync(fixture.ApiClient, $"/queue/{queueId}/enqueue", $"\"{n:D3}{new string('a', 12 * MiB)}\"");
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"item {n} returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }

        var lockIds = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            await TakeAsync(queueId, 1, lockSeconds: nack ? 60 : 4 + i, lockIds);
        }
        if (nack)
        {
            foreach (var lockId in lockIds)
            {
                using var response = await fixture.ApiClient.PostAsync($"/queue/{queueId}/nack",
                    new StringContent($"{{\"lockId\":\"{lockId}\"}}", Encoding.UTF8, "application/json"));
                Assert.True(response.IsSuccessStatusCode, $"nack returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
            }
        }
        else
        {
            await Task.Delay(TimeSpan.FromSeconds(7));
        }

        var received = new List<int>();
        while (await TakeAsync(queueId, 1) is { Count: > 0 } taken)
        {
            received.AddRange(taken);
        }
        Assert.Equal([0, 1, 2], received);
    }

    /// <summary>Dequeues, with locks when lockSeconds is given, and returns each item's leading number.</summary>
    private async Task<List<int>> TakeAsync(string queueId, int count, int? lockSeconds = null, List<string>? lockIds = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("require-ack", lockSeconds == null ? "false" : "true");
        request.Headers.Add("count", count.ToString());
        if (lockSeconds is int seconds)
        {
            request.Headers.Add("ttl-seconds", seconds.ToString());
            request.Headers.Add("allow-competing-consumers", "true");
        }

        using var response = await fixture.ApiClient.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return [];
        }
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"dequeue returned {(int)response.StatusCode}: {body[..Math.Min(500, body.Length)]}");
        using var json = JsonDocument.Parse(body);
        var items = json.RootElement.GetProperty("items").EnumerateArray().ToList();
        lockIds?.AddRange(items.Select(i => i.GetProperty("lockId").GetString()!));
        return items.Select(i => int.Parse(i.GetProperty("item").GetString()![..3])).ToList();
    }

    /// <summary>
    /// 180 items of 200 KB wait in the topic, so 100 of them (the relay's item cap) are more than the
    /// sidecar accepts in one call. The subscriber's consumer keeps up throughout.
    /// </summary>
    [Fact]
    public async Task TopicBacklogOverTheLimit_ReachesASubscriberInOrder()
    {
        var topicId = $"relay-{Guid.NewGuid():N}";
        (await fixture.ApiClient.PostAsync($"/topic/{topicId}/subscribers/a", null)).EnsureSuccessStatusCode();

        var padding = new string('a', 200_000);
        for (int publish = 0; publish < 3; publish++)
        {
            var items = Enumerable.Range(publish * 60, 60).Select(n => $"\"{n:D3}{padding}\"").ToArray();
            Assert.Equal(HttpStatusCode.Accepted, (await SizeRejection.PostAsync(fixture.ApiClient, $"/topic/{topicId}/publish", items)).StatusCode);
        }

        var received = new List<int>();
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (received.Count < 180 && DateTime.UtcNow < deadline)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{topicId}-sub-a/dequeue");
            request.Headers.Add("require-ack", "false");
            request.Headers.Add("count", "20");
            using var response = await fixture.ApiClient.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
                await Task.Delay(100);
                continue;
            }

            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            received.AddRange(json.RootElement.GetProperty("items").EnumerateArray()
                .Select(i => int.Parse(i.GetProperty("item").GetString()![..3])));
        }

        Assert.Equal(Enumerable.Range(0, 180), received);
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
