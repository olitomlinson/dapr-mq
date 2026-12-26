using System.Net;
using System.Net.Http.Json;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>Each form, inline and offloaded, comes back as it was sent through every move.</summary>
public partial class TypedItemsTests
{
    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Dequeue_ReturnsThePayloadInTheFormItWasSent(Form form)
    {
        var queueId = NewQueueId("dequeue");
        await EnqueueAsync(queueId, Item(form));

        AssertDelivered(form, (await DequeueAsync(queueId))!.Value);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task DequeueLocked_ThenNack_KeepsTheForm(Form form)
    {
        var queueId = NewQueueId("nack");
        await EnqueueAsync(queueId, Item(form));

        var locked = (await DequeueAsync(queueId, locked: true))!.Value;
        AssertDelivered(form, locked);

        var nack = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/nack", new { lockId = locked.GetProperty("lockId").GetString() });
        Assert.Equal(HttpStatusCode.OK, nack.StatusCode);

        AssertDelivered(form, (await DequeueAsync(queueId))!.Value);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task DeadLetter_KeepsTheForm(Form form)
    {
        var queueId = NewQueueId("dlq");
        await EnqueueAsync(queueId, Item(form));

        var locked = (await DequeueAsync(queueId, locked: true))!.Value;
        var dl = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/deadletter", new { lockId = locked.GetProperty("lockId").GetString() });
        Assert.Equal(HttpStatusCode.OK, dl.StatusCode);

        AssertDelivered(form, (await DequeueAsync($"{queueId}-deadletter"))!.Value);
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task ScheduledItem_IsDeliveredInItsForm(Form form)
    {
        var queueId = NewQueueId("sched");
        await EnqueueAsync(queueId, Item(form, DateTimeOffset.UtcNow.AddSeconds(2)));

        AssertDelivered(form, await DequeueEventuallyAsync(queueId, TimeSpan.FromSeconds(20)));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Publish_ReachesTheSubscriberInItsForm(Form form)
    {
        var topicId = $"{fixture.QueueId}-typed-topic-{Guid.NewGuid():N}";
        var sub = await fixture.ApiClient.PostAsync($"/topic/{topicId}/subscribers/sub-a", null);
        Assert.Equal(HttpStatusCode.Created, sub.StatusCode);

        var publish = await fixture.ApiClient.PostAsJsonAsync($"/topic/{topicId}/publish", Request(Item(form)));
        Assert.True(publish.IsSuccessStatusCode, await publish.Content.ReadAsStringAsync());

        AssertDelivered(form, await DequeueEventuallyAsync($"{topicId}-sub-sub-a", TimeSpan.FromSeconds(20)));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task DequeueStream_ReturnsTheRawBytesWithTheContentType(Form form)
    {
        var queueId = NewQueueId("dq-stream");
        await EnqueueAsync(queueId, Item(form));

        using var response = await fixture.ApiClient.SendAsync(
            new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue-stream"), HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(form.ExpectedContentType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(form.Bytes, await response.Content.ReadAsByteArrayAsync());
    }
}
