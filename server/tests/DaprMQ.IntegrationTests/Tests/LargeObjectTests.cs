using DaprMQ.IntegrationTests.Infrastructure;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DaprMQ.ApiServer.Models;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// Phase 1 of large-payload-offload.md: enqueue-object is gone, and an item's JSON is never read as a
/// blob reference, so a producer can't use one to read or delete a blob it didn't create.
/// </summary>
[Collection("Dapr Collection")]
public class LargeObjectTests(DaprTestFixture fixture)
{
    private static string Forged(string blobKey) => $"{{\"__daprmq_blob_ref__\":\"{blobKey}\"}}";

    private async Task EnqueueAsync(string queueId, string itemJson)
    {
        var request = new ApiEnqueueRequest([new ApiEnqueueItem(JsonDocument.Parse(itemJson).RootElement.GetRawText())]);
        var response = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue", request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<JsonElement> DequeueAsync(string queueId, bool requireAck)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        request.Headers.Add("daprmq-require-ack", requireAck ? "true" : "false");
        var response = await fixture.ApiClient.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("items")[0].Clone();
    }

    [Fact]
    public async Task EnqueueObject_IsGone()
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{fixture.QueueId}-gone/enqueue-object")
        {
            Content = new ByteArrayContent([1, 2, 3])
        };

        var response = await fixture.ApiClient.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ForgedReference_PlainDequeue_ComesBackAsOrdinaryJsonWithoutAToken()
    {
        var queueId = $"{fixture.QueueId}-forged-plain-{Guid.NewGuid():N}";
        await EnqueueAsync(queueId, Forged("victim/blob"));

        var item = (await DequeueAsync(queueId, requireAck: false)).PayloadJson();

        Assert.Equal("victim/blob", item.GetProperty("__daprmq_blob_ref__").GetString());
        Assert.False(item.TryGetProperty("objectClaimToken", out _));
    }

    [Fact]
    public async Task ForgedReference_LockedAndAcknowledged_GetsNoTokenAndLeavesTheRealBlobInPlace()
    {
        var victimKey = $"victim-{Guid.NewGuid():N}/blob";
        var blob = fixture.BlobContainer.GetBlobClient(victimKey);
        await blob.UploadAsync(new BinaryData(new byte[] { 1, 2, 3 }));

        var queueId = $"{fixture.QueueId}-forged-locked-{Guid.NewGuid():N}";
        await EnqueueAsync(queueId, Forged(victimKey));

        var delivered = await DequeueAsync(queueId, requireAck: true);
        Assert.False(delivered.PayloadJson().TryGetProperty("objectClaimToken", out _));

        var ack = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/acknowledge",
            new ApiAcknowledgeRequest(delivered.GetProperty("lockId").GetString()!));
        Assert.Equal(HttpStatusCode.OK, ack.StatusCode);

        // The test environment reaps 30s after settlement, so a reap would have run by now.
        await Task.Delay(TimeSpan.FromSeconds(45));
        Assert.True((await blob.ExistsAsync()).Value);
    }

    [Fact]
    public async Task GetObject_InvalidToken_Returns400()
    {
        var response = await fixture.ApiClient.GetAsync("/object/not-a-valid-token");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
