using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Azure.Storage.Blobs.Models;
using Google.Protobuf.WellKnownTypes;
using Grpc.Net.Client;
using DaprMQ.IntegrationTests.Fixtures;
using DaprMQ.ApiServer.Models;
using Rpc = DaprMQ.ApiServer.Grpc;
using GrpcService = DaprMQ.ApiServer.Grpc.DaprMQ;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>Scheduled delivery (proposals/open/scheduled-delivery.md): deliverAt on enqueue and publish, and cancel.</summary>
[Collection("Dapr Collection")]
public class ScheduledDeliveryTests(DaprTestFixture fixture)
{
    // A second is delivered once it has fully passed, plus reminder latency.
    private static readonly TimeSpan DeliveryWait = TimeSpan.FromSeconds(20);

    private static ApiEnqueueItem Item(int id, DateTimeOffset? deliverAt = null, string? sessionId = null) =>
        new(JsonSerializer.SerializeToElement(new { id }).GetRawText(), Priority: 1, SessionId: sessionId, DeliverAt: deliverAt);

    private async Task<ApiEnqueueResponse> EnqueueAsync(string queueId, params ApiEnqueueItem[] items)
    {
        var response = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue", new ApiEnqueueRequest([.. items]));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ApiEnqueueResponse>())!;
    }

    private Task<HttpResponseMessage> DequeueAsync(string queueId, string? leaseId = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        if (leaseId != null)
        {
            request.Headers.Add("daprmq-lease-id", leaseId);
        }
        return fixture.ApiClient.SendAsync(request);
    }

    private static int IdOf(string? payload) => JsonDocument.Parse(payload!).RootElement.GetProperty("id").GetInt32();

    /// <summary>Dequeues until an item arrives or the wait runs out; null if none did.</summary>
    private async Task<int?> DequeueWhenDueAsync(string queueId)
    {
        var deadline = DateTime.UtcNow + DeliveryWait;
        while (DateTime.UtcNow < deadline)
        {
            var response = await DequeueAsync(queueId);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                var result = await response.Content.ReadFromJsonAsync<ApiDequeueResponse>();
                return IdOf(Assert.Single(result!.Items).Payload);
            }
            await Task.Delay(500);
        }
        return null;
    }

    private async Task<ApiAcceptSessionResponse?> AcceptWhenDueAsync(string queueId, string sessionId)
    {
        var deadline = DateTime.UtcNow + DeliveryWait;
        while (DateTime.UtcNow < deadline)
        {
            var response = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/sessions/accept", new ApiAcceptSessionRequest(sessionId, 30));
            if (response.StatusCode == HttpStatusCode.OK)
            {
                return await response.Content.ReadFromJsonAsync<ApiAcceptSessionResponse>();
            }
            await Task.Delay(500);
        }
        return null;
    }

    private Task<HttpResponseMessage> CancelAsync(string queueId, string scheduleId) =>
        fixture.ApiClient.DeleteAsync($"/queue/{queueId}/scheduled/{Uri.EscapeDataString(scheduleId)}");

    [Fact]
    public async Task ScheduledItem_IsNotDeliveredBeforeItIsDue_ThenIs()
    {
        var queueId = $"{fixture.QueueId}-sched-basic-{Guid.NewGuid():N}";

        var result = await EnqueueAsync(queueId, Item(1, DateTimeOffset.UtcNow.AddSeconds(3)));

        Assert.Equal(1, result.ItemsScheduled);
        Assert.Single(result.ScheduleIds!);
        Assert.Equal(HttpStatusCode.NoContent, (await DequeueAsync(queueId)).StatusCode);
        Assert.Equal(1, await DequeueWhenDueAsync(queueId));
    }

    [Fact]
    public async Task ImmediateEnqueue_ReturnsNoScheduleIds()
    {
        var queueId = $"{fixture.QueueId}-sched-none-{Guid.NewGuid():N}";

        var result = await EnqueueAsync(queueId, Item(1));

        Assert.Equal(0, result.ItemsScheduled);
        Assert.Null(result.ScheduleIds);
        Assert.Equal(HttpStatusCode.OK, (await DequeueAsync(queueId)).StatusCode);
    }

    [Fact]
    public async Task ItemsScheduledOutOfOrder_AreDeliveredInDueTimeOrder()
    {
        var queueId = $"{fixture.QueueId}-sched-order-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;

        await EnqueueAsync(queueId, Item(2, now.AddSeconds(4)));
        await EnqueueAsync(queueId, Item(1, now.AddSeconds(2)));

        Assert.Equal(1, await DequeueWhenDueAsync(queueId));
        Assert.Equal(2, await DequeueWhenDueAsync(queueId));
    }

    [Fact]
    public async Task ScheduledSessionItem_IsOfferedOnlyAfterItIsDue()
    {
        var queueId = $"{fixture.QueueId}-sched-session-{Guid.NewGuid():N}";

        await EnqueueAsync(queueId, Item(1, DateTimeOffset.UtcNow.AddSeconds(3), sessionId: "s1"));

        var early = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/sessions/accept", new ApiAcceptSessionRequest("s1", 30));
        Assert.NotEqual(HttpStatusCode.OK, early.StatusCode);

        var lease = await AcceptWhenDueAsync(queueId, "s1");
        Assert.NotNull(lease);
        var dequeue = await DequeueAsync($"{queueId}-session-s1", lease!.LeaseId);
        Assert.Equal(HttpStatusCode.OK, dequeue.StatusCode);
    }

    [Fact]
    public async Task TwoSessionsScheduledForTheSameTime_AreBothDelivered()
    {
        var queueId = $"{fixture.QueueId}-sched-twosessions-{Guid.NewGuid():N}";
        var due = DateTimeOffset.UtcNow.AddSeconds(2);

        await EnqueueAsync(queueId, Item(1, due, sessionId: "a"));
        await EnqueueAsync(queueId, Item(2, due, sessionId: "b"));

        Assert.NotNull(await AcceptWhenDueAsync(queueId, "a"));
        Assert.NotNull(await AcceptWhenDueAsync(queueId, "b"));
    }

    [Fact]
    public async Task Cancel_ThenCancelAgain_Returns200Then404_AndTheItemIsNeverDelivered()
    {
        var queueId = $"{fixture.QueueId}-sched-cancel-{Guid.NewGuid():N}";
        var result = await EnqueueAsync(queueId, Item(1, DateTimeOffset.UtcNow.AddSeconds(2)));
        var scheduleId = Assert.Single(result.ScheduleIds!);

        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(queueId, scheduleId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await CancelAsync(queueId, scheduleId)).StatusCode);

        await Task.Delay(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.NoContent, (await DequeueAsync(queueId)).StatusCode);
    }

    [Fact]
    public async Task CancelSessionItem_NeedsOnlyTheQueueIdAndScheduleId()
    {
        var queueId = $"{fixture.QueueId}-sched-cancelsession-{Guid.NewGuid():N}";
        var result = await EnqueueAsync(queueId, Item(1, DateTimeOffset.UtcNow.AddSeconds(2), sessionId: "order-42.x"));
        var scheduleId = Assert.Single(result.ScheduleIds!);

        Assert.Equal(HttpStatusCode.OK, (await CancelAsync(queueId, scheduleId)).StatusCode);

        await Task.Delay(TimeSpan.FromSeconds(5));
        var accept = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/sessions/accept", new ApiAcceptSessionRequest("order-42.x", 30));
        Assert.NotEqual(HttpStatusCode.OK, accept.StatusCode);
    }

    [Fact]
    public async Task Cancel_MalformedId_Returns400()
    {
        var queueId = $"{fixture.QueueId}-sched-badid-{Guid.NewGuid():N}";

        Assert.Equal(HttpStatusCode.BadRequest, (await CancelAsync(queueId, "not-an-id")).StatusCode);
    }

    [Fact]
    public async Task ScheduledPublish_Returns202WithScheduleIds_AndReachesTheSubscriberAfterItIsDue()
    {
        var topicId = $"{fixture.QueueId}-sched-topic-{Guid.NewGuid():N}";
        (await fixture.ApiClient.PostAsync($"/topic/{topicId}/subscribers/sub-a", null)).EnsureSuccessStatusCode();

        var response = await fixture.ApiClient.PostAsJsonAsync($"/topic/{topicId}/publish",
            new ApiPublishRequest([Item(1, DateTimeOffset.UtcNow.AddSeconds(3))]));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var published = await response.Content.ReadFromJsonAsync<ApiScheduledPublishResponse>();
        Assert.Single(published!.ScheduleIds);
        var subscriberQueue = $"{topicId}-sub-sub-a";
        Assert.Equal(HttpStatusCode.NoContent, (await DequeueAsync(subscriberQueue)).StatusCode);
        Assert.Equal(1, await DequeueWhenDueAsync(subscriberQueue));
    }

    [Fact]
    public async Task CancelScheduledPublish_Returns200()
    {
        var topicId = $"{fixture.QueueId}-sched-topiccancel-{Guid.NewGuid():N}";
        var response = await fixture.ApiClient.PostAsJsonAsync($"/topic/{topicId}/publish",
            new ApiPublishRequest([Item(1, DateTimeOffset.UtcNow.AddMinutes(5))]));
        var scheduleId = Assert.Single((await response.Content.ReadFromJsonAsync<ApiScheduledPublishResponse>())!.ScheduleIds);

        var cancel = await fixture.ApiClient.DeleteAsync($"/topic/{topicId}/scheduled/{Uri.EscapeDataString(scheduleId)}");

        Assert.Equal(HttpStatusCode.OK, cancel.StatusCode);
    }

    private GrpcService.DaprMQClient CreateGrpcClient()
    {
        // The dedicated gRPC port speaks HTTP/2 without TLS (h2c).
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        return new(GrpcChannel.ForAddress(fixture.GrpcUrl, new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler() }));
    }

    [Fact]
    public async Task Grpc_ScheduledEnqueue_ReturnsScheduleIds_AndCancelScheduledCancels()
    {
        var queueId = $"{fixture.QueueId}-sched-grpc-{Guid.NewGuid():N}";
        var client = CreateGrpcClient();
        var request = new Rpc.EnqueueRequest { QueueId = queueId };
        request.Items.Add(new Rpc.EnqueueItem
        {
            Payload = "{\"id\":1}",
            Priority = 1,
            DeliverAt = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow.AddMinutes(5))
        });

        var response = await client.EnqueueAsync(request);

        Assert.Equal(1, response.ItemsScheduled);
        var scheduleId = Assert.Single(response.ScheduleIds);
        await client.CancelScheduledAsync(new Rpc.CancelScheduledRequest { QueueId = queueId, ScheduleId = scheduleId });
        var again = await Assert.ThrowsAsync<Grpc.Core.RpcException>(async () =>
            await client.CancelScheduledAsync(new Rpc.CancelScheduledRequest { QueueId = queueId, ScheduleId = scheduleId }));
        Assert.Equal(Grpc.Core.StatusCode.NotFound, again.StatusCode);
    }
}
