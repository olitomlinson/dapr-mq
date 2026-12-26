using DaprMQ.IntegrationTests.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaprMQ.ApiServer.Models;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// Payloads larger than Dapr's default limits must cross every hop. Items over 64 KiB are now offloaded,
/// so the largest response is a batch, or one item at the 4 MiB delivery cap (large-payload-offload.md,
/// open question 6).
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
            new ApiEnqueueRequest(items.Select(i => new ApiEnqueueItem(i.GetRawText())).ToList()));
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"enqueue returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<JsonElement[]> DequeueAsync(string queueId, int count)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("daprmq-require-ack", "false");
        request.Headers.Add("daprmq-count", count.ToString());
        var response = await fixture.ApiClient.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"dequeue returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("items").EnumerateArray().Select(i => i.PayloadJson().Clone()).ToArray();
    }

    [Fact]
    public async Task SingleItemAtTheDeliveryCap_RoundTripsInline()
    {
        var queueId = $"{fixture.QueueId}-limit-single-{Guid.NewGuid():N}";
        // {"data":"..."} adds 11 bytes, so the payload is exactly 4 MiB.
        await EnqueueAsync(queueId, ItemOfSize(4 * OneMiB - 11));

        var items = await DequeueAsync(queueId, count: 1);

        Assert.Equal(4 * OneMiB - 11, Assert.Single(items).GetProperty("data").GetString()!.Length);
    }

    // Payload crosses the sidecar as a JSON string, so its escaped size is what counts. This is just
    // under the 64 KiB inline limit, leaving room for the item's own quotes to be escaped.
    private const int InlineItem = 65_000;

    /// <summary>JSON of exactly <paramref name="bytes"/> UTF-8 bytes whose string is all '<'.</summary>
    private static string HtmlHeavyItemOfSize(int bytes) => "{\"d\":\"" + new string('<', bytes - 8) + "\"}";

    /// <summary>JSON of at most <paramref name="bytes"/> UTF-8 bytes: an array of short strings, mostly quotes.</summary>
    private static string StringArrayItemOfSize(int bytes)
    {
        var strings = new List<string>();
        var size = 2;
        for (var i = 0; size + 8 <= bytes; i++)
        {
            strings.Add($"s{i % 100000:D5}");
            size += 9;
        }
        return JsonSerializer.Serialize(strings);
    }

    /// <summary>
    /// Enqueues the items' JSON exactly as given. Serializing a JsonElement would escape '<' as \u003C on
    /// the way, so the server would see six times the bytes and offload them.
    /// </summary>
    private async Task EnqueueRawAsync(string queueId, IEnumerable<string> itemsJson)
    {
        var body = "{\"items\":[" + string.Join(",", itemsJson.Select(i => "{\"payload\":" + JsonSerializer.Serialize(i) + "}")) + "]}";
        var response = await fixture.ApiClient.PostAsync($"/queue/{queueId}/enqueue",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"enqueue returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    /// <summary>Asserts that nothing was offloaded, so every item stayed inline in the segment.</summary>
    private async Task AssertNothingOffloadedAsync(string queueId)
    {
        await foreach (var blob in fixture.BlobContainer.GetBlobsAsync(Azure.Storage.Blobs.Models.BlobTraits.None,
            Azure.Storage.Blobs.Models.BlobStates.None, $"{queueId}/", CancellationToken.None))
        {
            Assert.Fail($"{blob.Name} was offloaded");
        }
    }

    [Fact]
    public async Task FullSegmentOfHtmlHeavyItemsAtTheInlineLimit_IsAccepted()
    {
        var queueId = $"{fixture.QueueId}-limit-escape-segment-{Guid.NewGuid():N}";
        for (var call = 0; call < 10; call++)
        {
            // Every enqueue rewrites the tail segment, which ends up holding 100 items at the inline limit.
            await EnqueueRawAsync(queueId, Enumerable.Range(0, 10).Select(_ => HtmlHeavyItemOfSize(InlineItem)));
        }
        await AssertNothingOffloadedAsync(queueId);

        var items = await DequeueAsync(queueId, count: 1);

        Assert.Equal(InlineItem - 8, Assert.Single(items).GetProperty("d").GetString()!.Length);
    }

    /// <summary>An inline item with nothing to escape: only the number of them makes a turn large.</summary>
    private static string PlainItem(int number) => $"{{\"n\":{number},\"d\":\"{new string('a', InlineItem - 20)}\"}}";

    private async Task EnqueuePlainAsync(string queueId, int count)
    {
        foreach (var chunk in Enumerable.Range(0, count).Chunk(50))
        {
            await EnqueueRawAsync(queueId, chunk.Select(PlainItem));
        }
    }

    private async Task<HttpResponseMessage> SendDequeueAsync(string queueId, int count, int? lockTtlSeconds = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("daprmq-require-ack", lockTtlSeconds == null ? "false" : "true");
        request.Headers.Add("daprmq-count", count.ToString());
        if (lockTtlSeconds != null)
        {
            request.Headers.Add("daprmq-ttl-seconds", lockTtlSeconds.ToString());
            request.Headers.Add("daprmq-allow-competing-consumers", "true");
        }
        return await fixture.ApiClient.SendAsync(request);
    }

    /// <summary>Dequeues until the queue is empty. A batch may hold fewer items than asked for, but none may be lost.</summary>
    private async Task<List<JsonElement>> DrainAsync(string queueId, int? lockTtlSeconds = null)
    {
        var all = new List<JsonElement>();
        while (true)
        {
            var response = await SendDequeueAsync(queueId, 1000, lockTtlSeconds);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                return all;
            }
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK,
                $"dequeue returned {(int)response.StatusCode} after {all.Count} items: {body[..Math.Min(300, body.Length)]}");
            using var json = JsonDocument.Parse(body);
            all.AddRange(json.RootElement.GetProperty("items").EnumerateArray().Select(i => i.PayloadJson().Clone()));
        }
    }

    private static void AssertInOrder(int count, IEnumerable<JsonElement> items) =>
        Assert.Equal(Enumerable.Range(0, count), items.Select(i => i.GetProperty("n").GetInt32()));

    [Fact]
    public async Task StringArrayItemsTotalling12MB_AreAllDequeued()
    {
        var queueId = $"{fixture.QueueId}-limit-escape-batch-{Guid.NewGuid():N}";
        for (var call = 0; call < 10; call++)
        {
            await EnqueueRawAsync(queueId, Enumerable.Range(0, 20).Select(_ => StringArrayItemOfSize(60_000)));
        }

        Assert.Equal(200, (await DrainAsync(queueId)).Count);
    }

    [Fact]
    public async Task LockedDequeueOfManyInlineItems_CommitsTheLocksAndTheRestOfTheSegment()
    {
        // One turn writes every lock and rewrites the head segment it stopped in.
        var queueId = $"{fixture.QueueId}-limit-lock-{Guid.NewGuid():N}";
        await EnqueuePlainAsync(queueId, 300);
        // Offset so that a batch filling 12 MiB (193 items) would stop with 99 items left in its segment.
        var first = await DequeueAsync(queueId, count: 8);

        AssertInOrder(300, first.Concat(await DrainAsync(queueId, lockTtlSeconds: 300)));
    }

    [Fact]
    public async Task ManyLapsedLocks_AreRestoredInOrder()
    {
        // The first dequeue after the lapse sweeps up to 200 locks back into the queue.
        var queueId = $"{fixture.QueueId}-limit-lapse-{Guid.NewGuid():N}";
        await EnqueuePlainAsync(queueId, 300);
        for (var locked = 0; locked < 200; locked += 50)
        {
            using var response = await SendDequeueAsync(queueId, 50, lockTtlSeconds: 10);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }
        await Task.Delay(TimeSpan.FromSeconds(13));

        AssertInOrder(300, await DrainAsync(queueId));
    }

    [Fact]
    public async Task ManyScheduledInlineItemsDueTogether_AreAllDelivered()
    {
        var queueId = $"{fixture.QueueId}-limit-schedule-{Guid.NewGuid():N}";
        var deliverAt = DateTimeOffset.UtcNow.AddSeconds(10).ToString("O");
        foreach (var chunk in Enumerable.Range(0, 300).Chunk(100))
        {
            var body = "{\"items\":[" + string.Join(",", chunk.Select(n => $"{{\"payload\":{JsonSerializer.Serialize(PlainItem(n))},\"deliverAt\":\"{deliverAt}\"}}")) + "]}";
            var response = await fixture.ApiClient.PostAsync($"/queue/{queueId}/enqueue",
                new StringContent(body, System.Text.Encoding.UTF8, "application/json"));
            Assert.True(response.IsSuccessStatusCode, $"schedule returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        }

        var items = new List<JsonElement>();
        var deadline = DateTime.UtcNow.AddSeconds(40);
        while (items.Count < 300 && DateTime.UtcNow < deadline)
        {
            items.AddRange(await DrainAsync(queueId));
            await Task.Delay(500);
        }

        AssertInOrder(300, items);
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
