using DaprMQ.IntegrationTests.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaprMQ.ApiServer.Models;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// Phase 2a of large-payload-offload.md: JSON over DAPRMQ_INLINE_MAX_BYTES (64 KiB) is stored in the
/// Binary Store under the queue's prefix and read back inline on every delivery path.
/// </summary>
[Collection("Dapr Collection")]
public partial class TransparentOffloadTests(DaprTestFixture fixture)
{
    private const int Large = 100 * 1024;
    private static readonly TimeSpan ReapWait = TimeSpan.FromSeconds(60);

    private string NewQueueId(string name) => $"{fixture.QueueId}-offload-{name}-{Guid.NewGuid():N}";

    private static string JsonOfSize(int bytes) => JsonSerializer.Serialize(new { data = new string('a', bytes) });

    private static void AssertSameJson(string expected, JsonElement actual) =>
        Assert.Equal(expected, JsonSerializer.Serialize(actual));

    private async Task<int> BlobCountAsync(string queueId)
    {
        var count = 0;
        await foreach (var _ in fixture.BlobContainer.GetBlobsAsync(Azure.Storage.Blobs.Models.BlobTraits.None, Azure.Storage.Blobs.Models.BlobStates.None, $"{queueId}/", CancellationToken.None))
        {
            count++;
        }
        return count;
    }

    private async Task WaitForNoBlobsAsync(string queueId)
    {
        var deadline = DateTime.UtcNow + ReapWait;
        while (await BlobCountAsync(queueId) > 0)
        {
            Assert.True(DateTime.UtcNow < deadline, $"blobs under {queueId}/ were not reaped");
            await Task.Delay(2000);
        }
    }

    private async Task EnqueueAsync(string queueId, string json, DateTimeOffset? deliverAt = null)
    {
        var item = new ApiEnqueueItem(JsonDocument.Parse(json).RootElement.Clone().GetRawText(), Priority: 1, DeliverAt: deliverAt);
        var response = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue", new ApiEnqueueRequest([item]));
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"enqueue returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
    }

    private async Task<HttpResponseMessage> DequeueAsync(string queueId, bool requireAck)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("daprmq-require-ack", requireAck ? "true" : "false");
        return await fixture.ApiClient.SendAsync(request);
    }

    private async Task<JsonElement> DequeueOneAsync(string queueId, bool requireAck)
    {
        var response = await DequeueAsync(queueId, requireAck);
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            $"dequeue returned {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("items")[0].Clone();
    }

    [Fact]
    public async Task SmallItem_IsNotOffloaded()
    {
        var queueId = NewQueueId("small");
        var json = JsonOfSize(1024);
        await EnqueueAsync(queueId, json);

        Assert.Equal(0, await BlobCountAsync(queueId));
        AssertSameJson(json, (await DequeueOneAsync(queueId, requireAck: false)).PayloadJson());
    }

    [Fact]
    public async Task PlainDequeue_LargeItem_IsOffloadedDeliveredIdenticalAndReaped()
    {
        var queueId = NewQueueId("plain");
        var json = JsonOfSize(Large);
        await EnqueueAsync(queueId, json);

        Assert.Equal(1, await BlobCountAsync(queueId));
        var item = (await DequeueOneAsync(queueId, requireAck: false)).PayloadJson();
        AssertSameJson(json, item);

        await WaitForNoBlobsAsync(queueId);
    }

    [Fact]
    public async Task LockedDequeue_LargeItem_IsDeliveredIdenticalAndReapedAfterAck()
    {
        var queueId = NewQueueId("locked");
        var json = JsonOfSize(Large);
        await EnqueueAsync(queueId, json);

        var delivered = await DequeueOneAsync(queueId, requireAck: true);
        AssertSameJson(json, delivered.PayloadJson());
        Assert.Equal(1, await BlobCountAsync(queueId));

        var ack = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/acknowledge",
            new ApiAcknowledgeRequest(delivered.GetProperty("lockId").GetString()!));
        Assert.Equal(HttpStatusCode.OK, ack.StatusCode);

        await WaitForNoBlobsAsync(queueId);
    }

    [Fact]
    public async Task DeadLetteredLargeItem_KeepsItsPayload()
    {
        var queueId = NewQueueId("dlq");
        var json = JsonOfSize(Large);
        await EnqueueAsync(queueId, json);

        var delivered = await DequeueOneAsync(queueId, requireAck: true);
        var deadLetter = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/deadletter",
            new ApiDeadLetterRequest(delivered.GetProperty("lockId").GetString()!));
        Assert.Equal(HttpStatusCode.OK, deadLetter.StatusCode);

        AssertSameJson(json, (await DequeueOneAsync($"{queueId}-deadletter", requireAck: false)).PayloadJson());
    }

    [Fact]
    public async Task ScheduledLargeItem_IsDeliveredIdentical()
    {
        var queueId = NewQueueId("sched");
        var json = JsonOfSize(Large);
        await EnqueueAsync(queueId, json, deliverAt: DateTimeOffset.UtcNow.AddSeconds(2));

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (true)
        {
            var response = await DequeueAsync(queueId, requireAck: false);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                AssertSameJson(json, body.RootElement.GetProperty("items")[0].PayloadJson());
                return;
            }
            Assert.True(DateTime.UtcNow < deadline, "scheduled item was not delivered");
            await Task.Delay(500);
        }
    }
}
