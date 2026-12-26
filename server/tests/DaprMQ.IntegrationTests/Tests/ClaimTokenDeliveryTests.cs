using DaprMQ.IntegrationTests.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DaprMQ.ApiServer.Models;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// Phase 2b of large-payload-offload.md: a buffered call returns a payload over
/// DAPRMQ_INLINE_DELIVERY_MAX_BYTES (4 MiB) as a signed claim token, fetched with GET /object/{token}
/// or gRPC GetObject; and a batch stops before its response passes 12 MiB.
/// </summary>
[Collection("Dapr Collection")]
public partial class ClaimTokenDeliveryTests(DaprTestFixture fixture)
{
    private const int OneMiB = 1024 * 1024;
    private const int DeliveryCap = 4 * OneMiB;

    private string NewQueueId(string name) => $"{fixture.QueueId}-token-{name}-{Guid.NewGuid():N}";

    /// <summary>JSON of exactly the given size in UTF-8 bytes.</summary>
    private static string JsonOfSize(int bytes) => $"{{\"data\":\"{new string('a', bytes - 11)}\"}}";

    private async Task EnqueueAsync(string queueId, string json)
    {
        var item = new ApiEnqueueItem(JsonDocument.Parse(json).RootElement.Clone().GetRawText());
        var response = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue", new ApiEnqueueRequest([item]));
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"enqueue returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<JsonElement[]> DequeueAsync(string queueId, bool requireAck, int count = 1)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("daprmq-require-ack", requireAck ? "true" : "false");
        request.Headers.Add("daprmq-count", count.ToString());
        var response = await fixture.ApiClient.SendAsync(request);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"dequeue returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("items").EnumerateArray().Select(i => i.Clone()).ToArray();
    }

    private static void AssertNoInlineItem(JsonElement delivered) =>
        Assert.True(!delivered.TryGetProperty("payload", out var item) || item.ValueKind == JsonValueKind.Null,
            "an item over the delivery cap was returned inline");

    private async Task<string> FetchAsync(string token)
    {
        var response = await fixture.ApiClient.GetAsync($"/object/{Uri.EscapeDataString(token)}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        return Encoding.UTF8.GetString(await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task PlainDequeue_OverTheCap_ReturnsAClaimTokenThatFetchesThePayload()
    {
        var queueId = NewQueueId("plain");
        var json = JsonOfSize(DeliveryCap + 1024);
        await EnqueueAsync(queueId, json);

        var delivered = Assert.Single(await DequeueAsync(queueId, requireAck: false));

        AssertNoInlineItem(delivered);
        Assert.Equal(json.Length, delivered.GetProperty("payloadSize").GetInt64());
        Assert.Equal("application/json", delivered.GetProperty("contentType").GetString());
        Assert.Equal(json, await FetchAsync(delivered.GetProperty("objectClaimToken").GetString()!));
    }

    [Fact]
    public async Task LockedDequeue_OverTheCap_ReturnsAClaimTokenThatFetchesThePayload()
    {
        var queueId = NewQueueId("locked");
        var json = JsonOfSize(DeliveryCap + 1024);
        await EnqueueAsync(queueId, json);

        var delivered = Assert.Single(await DequeueAsync(queueId, requireAck: true));

        AssertNoInlineItem(delivered);
        Assert.False(string.IsNullOrEmpty(delivered.GetProperty("lockId").GetString()));
        Assert.Equal(json, await FetchAsync(delivered.GetProperty("objectClaimToken").GetString()!));
    }

    [Fact]
    public async Task Dequeue_AtTheCap_IsStillInline()
    {
        var queueId = NewQueueId("at-cap");
        var json = JsonOfSize(DeliveryCap);
        await EnqueueAsync(queueId, json);

        var delivered = Assert.Single(await DequeueAsync(queueId, requireAck: false));

        Assert.Equal(DeliveryCap - 11, delivered.PayloadJson().GetProperty("data").GetString()!.Length);
        Assert.False(delivered.TryGetProperty("objectClaimToken", out var token) && token.ValueKind != JsonValueKind.Null);
    }

    [Fact]
    public async Task BatchDequeue_StopsBeforeTheResponsePasses12MiB()
    {
        var queueId = NewQueueId("budget");
        for (var i = 0; i < 4; i++)
        {
            await EnqueueAsync(queueId, JsonOfSize(3 * OneMiB + OneMiB / 2)); // 3.5 MiB each, inline
        }

        var first = await DequeueAsync(queueId, requireAck: false, count: 4);
        var rest = await DequeueAsync(queueId, requireAck: false, count: 4);

        Assert.Equal(3, first.Length);
        Assert.Single(rest);
    }

    [Fact]
    public async Task GetObject_TokenCarriesTheQueueId()
    {
        var queueId = NewQueueId("qid");
        await EnqueueAsync(queueId, JsonOfSize(DeliveryCap + 1024));

        var token = Assert.Single(await DequeueAsync(queueId, requireAck: false)).GetProperty("objectClaimToken").GetString()!;

        // A signed, not encrypted, JWT: its payload is readable.
        var payload = token.Split('.')[1].Replace('-', '+').Replace('_', '/');
        payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
        using var claims = JsonDocument.Parse(Convert.FromBase64String(payload));
        Assert.Equal(queueId, claims.RootElement.GetProperty("queueId").GetString());
    }
}
