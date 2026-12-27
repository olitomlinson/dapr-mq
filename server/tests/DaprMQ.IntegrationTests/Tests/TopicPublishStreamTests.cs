using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using DaprMQ.ApiServer.Models;
using DaprMQ.IntegrationTests.Fixtures;
using static DaprMQ.IntegrationTests.Tests.HttpStreamingTests;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// topic-publish-stream.md: POST /topic/{id}/publish-stream takes one payload as the raw body, stores it
/// once as a shared blob under the topic's prefix, and fans it out to every subscriber.
/// </summary>
[Collection("Dapr Collection")]
public class TopicPublishStreamTests(DaprTestFixture fixture)
{
    private const int TenMiB = 10 * 1024 * 1024;
    private const long OneGiB = 1024L * 1024 * 1024;
    // Past the 30 s backstop the test stack reaps settled blobs after (DAPRMQ_BLOB_REAP_BACKSTOP_SECONDS).
    private static readonly TimeSpan PastTheBackstop = TimeSpan.FromSeconds(50);

    private static string NewTopicId(string name) => $"topic-stream-{name}-{Guid.NewGuid():N}";

    private async Task<int> BlobCountAsync(string prefix)
    {
        var count = 0;
        await foreach (var _ in fixture.BlobContainer.GetBlobsAsync(
            Azure.Storage.Blobs.Models.BlobTraits.None, Azure.Storage.Blobs.Models.BlobStates.None, $"{prefix}/", CancellationToken.None))
        {
            count++;
        }
        return count;
    }

    private async Task SubscribeAsync(string topicId, params string[] subscribers)
    {
        foreach (var subscriber in subscribers)
        {
            var subscribed = await fixture.ApiClient.PostAsync($"/topic/{topicId}/subscribers/{subscriber}", null);
            Assert.True(subscribed.IsSuccessStatusCode, $"subscribe returned {(int)subscribed.StatusCode}");
        }
    }

    private async Task<HttpResponseMessage> PublishStreamAsync(string topicId, HttpContent content, bool expectContinue = false, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/topic/{topicId}/publish-stream") { Content = content };
        request.Headers.ExpectContinue = expectContinue;
        foreach (var (name, value) in headers)
        {
            request.Headers.Add(name, value);
        }
        return await fixture.ApiClient.SendAsync(request);
    }

    private async Task WaitForRelayAsync(string topicId, HttpResponseMessage published)
    {
        Assert.True(published.StatusCode == HttpStatusCode.Accepted,
            $"publish-stream returned {(int)published.StatusCode}: {await published.Content.ReadAsStringAsync()}");
        var publishId = (await published.Content.ReadFromJsonAsync<ApiPublishResponse>())!.PublishId;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!(await fixture.ApiClient.GetFromJsonAsync<ApiPublishStatusResponse>($"/topic/{topicId}/publish/{publishId}"))!.Complete)
        {
            Assert.True(DateTime.UtcNow < deadline, "the publish did not reach every subscriber");
            await Task.Delay(250);
        }
    }

    private Task<HttpResponseMessage> DequeueStreamAsync(string queueId, bool requireAck)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue-stream");
        request.Headers.Add("daprmq-require-ack", requireAck ? "true" : "false");
        return fixture.ApiClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private static StreamContent Pdf(long length)
    {
        var content = new StreamContent(new PatternStream(length));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        content.Headers.ContentLength = length;
        return content;
    }

    private static async Task AssertPdfAsync(HttpResponseMessage dequeue, long length)
    {
        Assert.Equal(HttpStatusCode.OK, dequeue.StatusCode);
        Assert.Equal("application/pdf", dequeue.Content.Headers.ContentType?.MediaType);
        Assert.Equal(length, dequeue.Content.Headers.ContentLength);
        await using var body = await dequeue.Content.ReadAsStreamAsync();
        Assert.Equal(await SHA256.HashDataAsync(new PatternStream(length)), await SHA256.HashDataAsync(body));
    }

    [Fact]
    public async Task PublishStream_ReachesEverySubscriber_FromOneSharedBlob()
    {
        var topicId = NewTopicId("fanout");
        await SubscribeAsync(topicId, "a", "b");

        await WaitForRelayAsync(topicId, await PublishStreamAsync(topicId, Pdf(TenMiB), headers: ("daprmq-priority", "2")));

        Assert.Equal(1, await BlobCountAsync($"topic_{topicId}"));
        foreach (var queueId in new[] { $"{topicId}-sub-a", $"{topicId}-sub-b" })
        {
            using var dequeue = await DequeueStreamAsync(queueId, requireAck: false);
            Assert.Equal("2", dequeue.Headers.GetValues("daprmq-priority").Single());
            await AssertPdfAsync(dequeue, TenMiB);
        }
    }

    [Fact]
    public async Task PublishStream_OneSubscriberSettling_LeavesItForTheOther()
    {
        var topicId = NewTopicId("settle");
        await SubscribeAsync(topicId, "a", "b");
        await WaitForRelayAsync(topicId, await PublishStreamAsync(topicId, Pdf(1024)));

        using (var locked = await DequeueStreamAsync($"{topicId}-sub-a", requireAck: true))
        {
            await AssertPdfAsync(locked, 1024);
            var lockId = locked.Headers.GetValues("daprmq-lock-id").Single();
            var ack = await fixture.ApiClient.PostAsJsonAsync($"/queue/{topicId}-sub-a/acknowledge", new { lockId });
            Assert.Equal(HttpStatusCode.OK, ack.StatusCode);
        }
        await Task.Delay(PastTheBackstop);

        using var other = await DequeueStreamAsync($"{topicId}-sub-b", requireAck: false);
        await AssertPdfAsync(other, 1024);
    }

    [Fact]
    public async Task PublishStream_FutureDeliverAt_IsScheduled_AndDeliveredWhenDue()
    {
        var topicId = NewTopicId("sched");
        await SubscribeAsync(topicId, "a");

        var response = await PublishStreamAsync(topicId, Pdf(1024),
            headers: ("daprmq-deliver-at", DateTimeOffset.UtcNow.AddSeconds(3).ToString("O")));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Single((await response.Content.ReadFromJsonAsync<ApiScheduledPublishResponse>())!.ScheduleIds);
        var queueId = $"{topicId}-sub-a";
        using (var early = await DequeueStreamAsync(queueId, requireAck: false))
        {
            Assert.Equal(HttpStatusCode.NoContent, early.StatusCode);
        }

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (true)
        {
            using var dequeue = await DequeueStreamAsync(queueId, requireAck: false);
            if (dequeue.StatusCode == HttpStatusCode.OK)
            {
                await AssertPdfAsync(dequeue, 1024);
                return;
            }
            Assert.True(DateTime.UtcNow < deadline, "the scheduled publish was not delivered");
            await Task.Delay(500);
        }
    }

    [Fact]
    public async Task PublishStream_DeclaredLengthOverTheCap_Is413_BeforeAnythingIsStored()
    {
        var topicId = NewTopicId("too-big");

        var response = await PublishStreamAsync(topicId, Pdf(OneGiB + 1), expectContinue: true);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, await BlobCountAsync($"topic_{topicId}"));
    }

    [Fact]
    public async Task PublishStream_Chunked_ExactlyAtTheCap_IsStored()
    {
        var topicId = NewTopicId("chunked-at-cap");

        var response = await PublishStreamAsync(topicId, HttpStreamingTests.Chunked(OneGiB, "application/pdf"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(1, await BlobCountAsync($"topic_{topicId}"));
    }

    [Fact]
    public async Task PublishStream_Chunked_OverTheCap_Is413_AndNothingIsKept()
    {
        var topicId = NewTopicId("chunked-too-big");

        var response = await PublishStreamAsync(topicId, HttpStreamingTests.Chunked(OneGiB + 1, "application/pdf"));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(0, await BlobCountAsync($"topic_{topicId}"));
    }

    [Fact]
    public async Task PublishStream_WithASessionId_Is400()
    {
        var response = await PublishStreamAsync(NewTopicId("session"), Pdf(16), headers: ("daprmq-session-id", "s1"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task PublishStream_SmallJson_StaysInline()
    {
        var topicId = NewTopicId("inline");
        await SubscribeAsync(topicId, "a");

        await WaitForRelayAsync(topicId, await PublishStreamAsync(topicId, new StringContent("{\"n\":1}", Encoding.UTF8, "application/json")));

        Assert.Equal(0, await BlobCountAsync($"topic_{topicId}"));
        using var dequeue = await DequeueStreamAsync($"{topicId}-sub-a", requireAck: false);
        Assert.Equal("{\"n\":1}", await dequeue.Content.ReadAsStringAsync());
    }
}
