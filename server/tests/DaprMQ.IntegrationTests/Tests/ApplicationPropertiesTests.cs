using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// Application properties (proposals/done/pubsub-application-properties.md, Phase 1): string key/value pairs set by the
/// producer, stored with the item and delivered with it through every move. Sent as raw JSON so the HTTP contract is
/// what is tested.
/// </summary>
[Collection("Dapr Collection")]
public partial class ApplicationPropertiesTests(DaprTestFixture fixture)
{
    private static readonly Dictionary<string, string> Props = new()
    {
        ["tenant"] = "acme",
        ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01",
        ["unicode"] = "héllo ✓",
    };

    private string NewQueueId(string name) => $"{fixture.QueueId}-props-{name}-{Guid.NewGuid():N}";

    private static JsonObject Item(int id, IDictionary<string, string>? props = null, DateTimeOffset? deliverAt = null)
    {
        var item = new JsonObject { ["payload"] = new JsonObject { ["id"] = id }.ToJsonString(), ["priority"] = 1 };
        if (props != null)
        {
            var map = new JsonObject();
            foreach (var (k, v) in props) map[k] = v;
            item["applicationProperties"] = map;
        }
        if (deliverAt != null) item["deliverAt"] = deliverAt.Value.ToString("O");
        return item;
    }

    private static JsonObject Request(params JsonObject[] items) => new() { ["items"] = new JsonArray(items) };

    private async Task<HttpResponseMessage> PostEnqueueAsync(string queueId, params JsonObject[] items) =>
        await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue", Request(items));

    private async Task EnqueueAsync(string queueId, params JsonObject[] items)
    {
        var response = await PostEnqueueAsync(queueId, items);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Enqueue failed: {response.StatusCode} - {content}");
    }

    private async Task<JsonElement?> DequeueAsync(string queueId, bool locked = false, int ttlSeconds = 30)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        if (locked)
        {
            request.Headers.Add("daprmq-require-ack", "true");
            request.Headers.Add("daprmq-ttl-seconds", ttlSeconds.ToString());
        }
        var response = await fixture.ApiClient.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Dequeue failed: {response.StatusCode} - {content}");
        var items = JsonDocument.Parse(content).RootElement.GetProperty("items");
        return items.GetArrayLength() == 0 ? null : items[0].Clone();
    }

    private async Task<JsonElement> DequeueEventuallyAsync(string queueId, TimeSpan timeout, bool locked = false)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var item = await DequeueAsync(queueId, locked);
            if (item != null) return item.Value;
            await Task.Delay(500);
        }
        Assert.Fail($"Nothing delivered on {queueId} within {timeout}");
        return default;
    }

    private static Dictionary<string, string>? PropertiesOf(JsonElement item) =>
        item.TryGetProperty("applicationProperties", out var p) && p.ValueKind == JsonValueKind.Object
            ? p.Deserialize<Dictionary<string, string>>()
            : null;

    private static void AssertProps(JsonElement item) => Assert.Equal(Props, PropertiesOf(item));

    [Fact]
    public async Task Dequeue_ReturnsThePropertiesTheItemWasEnqueuedWith()
    {
        var queueId = NewQueueId("dequeue");
        await EnqueueAsync(queueId, Item(1, Props));

        AssertProps((await DequeueAsync(queueId))!.Value);
    }

    [Fact]
    public async Task ItemWithoutProperties_HasNoPropertiesField()
    {
        var queueId = NewQueueId("none");
        await EnqueueAsync(queueId, Item(1));

        var item = (await DequeueAsync(queueId))!.Value;
        Assert.False(item.TryGetProperty("applicationProperties", out _));
    }

    [Fact]
    public async Task DequeueLocked_ThenNack_KeepsTheProperties()
    {
        var queueId = NewQueueId("nack");
        await EnqueueAsync(queueId, Item(1, Props));

        var locked = (await DequeueAsync(queueId, locked: true))!.Value;
        AssertProps(locked);

        var lockId = locked.GetProperty("lockId").GetString();
        var nack = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/nack", new { lockId });
        Assert.Equal(HttpStatusCode.OK, nack.StatusCode);

        AssertProps((await DequeueAsync(queueId))!.Value);
    }

    [Fact]
    public async Task ExpiredLock_RestoresTheItemWithItsProperties()
    {
        var queueId = NewQueueId("lapse");
        await EnqueueAsync(queueId, Item(1, Props));

        AssertProps((await DequeueAsync(queueId, locked: true, ttlSeconds: 2))!.Value);
        await Task.Delay(TimeSpan.FromSeconds(3));

        AssertProps(await DequeueEventuallyAsync(queueId, TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task DeadLetter_KeepsTheProperties()
    {
        var queueId = NewQueueId("dlq");
        await EnqueueAsync(queueId, Item(1, Props));

        var locked = (await DequeueAsync(queueId, locked: true))!.Value;
        var lockId = locked.GetProperty("lockId").GetString();
        var dl = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/deadletter", new { lockId });
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);

        AssertProps((await DequeueAsync($"{queueId}-deadletter"))!.Value);
    }

    [Fact]
    public async Task ScheduledItem_IsDeliveredWithItsProperties()
    {
        var queueId = NewQueueId("sched");
        await EnqueueAsync(queueId, Item(1, Props, DateTimeOffset.UtcNow.AddSeconds(2)));

        AssertProps(await DequeueEventuallyAsync(queueId, TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task Publish_ReachesTheSubscriberWithItsProperties()
    {
        var topicId = $"{fixture.QueueId}-props-topic-{Guid.NewGuid():N}";
        var sub = await fixture.ApiClient.PostAsync($"/topic/{topicId}/subscribers/sub-a", null);
        Assert.Equal(HttpStatusCode.Created, sub.StatusCode);

        var publish = await fixture.ApiClient.PostAsJsonAsync($"/topic/{topicId}/publish", Request(Item(1, Props)));
        Assert.True(publish.IsSuccessStatusCode, await publish.Content.ReadAsStringAsync());

        AssertProps(await DequeueEventuallyAsync($"{topicId}-sub-sub-a", TimeSpan.FromSeconds(20)));
    }

    public static TheoryData<string, Dictionary<string, string>> InvalidProperties()
    {
        var tooMany = Enumerable.Range(0, 65).ToDictionary(i => $"k{i}", _ => "v");
        var tooBig = new Dictionary<string, string> { ["big"] = new string('x', 64 * 1024) };
        return new()
        {
            { "too many", tooMany },
            { "too big", tooBig },
            { "empty key", new() { [""] = "v" } },
            { "key too long", new() { [new string('k', 257)] = "v" } },
            { "key not a header token", new() { ["has space"] = "v" } },
            { "keys differ only in case", new() { ["Tenant"] = "a", ["tenant"] = "b" } },
        };
    }

    [Theory]
    [MemberData(nameof(InvalidProperties))]
    public async Task Enqueue_WithInvalidProperties_Returns400(string _, Dictionary<string, string> props)
    {
        var response = await PostEnqueueAsync(NewQueueId("invalid"), Item(1, props));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Enqueue_AtTheLimits_IsAccepted()
    {
        // 64 properties, 64 KiB in all (keys + values, UTF-8).
        var props = Enumerable.Range(0, 64).ToDictionary(i => $"k{i:D2}", _ => "");
        var each = (64 * 1024 - props.Keys.Sum(k => k.Length)) / 64;
        foreach (var k in props.Keys.ToList()) props[k] = new string('v', each);

        var queueId = NewQueueId("limits");
        await EnqueueAsync(queueId, Item(1, props));

        Assert.Equal(props, PropertiesOf((await DequeueAsync(queueId))!.Value));
    }
}
