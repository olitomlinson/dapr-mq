using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>The storage and delivery rules apply to every format, and the item's shape is validated.</summary>
public partial class TypedItemsTests
{
    [Fact]
    public async Task Binary_UnderTheDeliveryCap_IsDeliveredInlineInABufferedCall()
    {
        var form = Png(2 * OneMiB);
        var queueId = NewQueueId("png-2mib");
        await EnqueueAsync(queueId, Item(form));

        AssertDelivered(form, (await DequeueAsync(queueId))!.Value);
    }

    [Fact]
    public async Task Binary_OverTheDeliveryCap_IsAClaimTokenThatFetchesTheRawBytes()
    {
        var form = Png(5 * OneMiB);
        var queueId = NewQueueId("png-5mib");
        await EnqueueAsync(queueId, Item(form));

        var delivered = (await DequeueAsync(queueId))!.Value;
        Assert.False(delivered.TryGetProperty("payloadBase64", out _));
        Assert.Equal(form.Bytes.Length, delivered.GetProperty("payloadSize").GetInt64());
        Assert.Equal("image/png", delivered.GetProperty("contentType").GetString());

        var token = delivered.GetProperty("objectClaimToken").GetString()!;
        var fetched = await fixture.ApiClient.GetAsync($"/object/{Uri.EscapeDataString(token)}");
        Assert.Equal(HttpStatusCode.OK, fetched.StatusCode);
        Assert.Equal("image/png", fetched.Content.Headers.ContentType?.MediaType);
        Assert.Equal(form.Bytes, await fetched.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task ContentType_KeepsItsParameters()
    {
        var form = Text(200) with { ContentType = "text/plain; charset=utf-8" };
        var queueId = NewQueueId("ct-params");
        await EnqueueAsync(queueId, Item(form));

        AssertDelivered(form, (await DequeueAsync(queueId))!.Value);
    }

    private static ByteArrayContent Body(byte[] bytes, string contentType)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return content;
    }

    [Fact]
    public async Task EnqueueStream_ASmallBody_IsDeliveredInlineAsBase64()
    {
        // Within the inline limit, so it's stored inline rather than uploaded, and a buffered call returns
        // it inline. The server can't know stream bytes are text, so it comes back as payloadBase64.
        var bytes = Encoding.UTF8.GetBytes("Order 42 shipped");
        var queueId = NewQueueId("enq-stream");
        var enqueue = await fixture.ApiClient.PostAsync($"/queue/{queueId}/enqueue-stream", Body(bytes, "text/plain"));
        Assert.True(enqueue.StatusCode == HttpStatusCode.OK, await enqueue.Content.ReadAsStringAsync());

        AssertDelivered(new Form("stream", "payloadBase64", Convert.ToBase64String(bytes), "text/plain", bytes),
            (await DequeueAsync(queueId))!.Value);
    }

    [Fact]
    public async Task PublishStream_ASmallBody_ReachesTheSubscriberInlineAsBase64()
    {
        var bytes = Encoding.UTF8.GetBytes("Order 42 shipped");
        var topicId = $"{fixture.QueueId}-typed-pstream-{Guid.NewGuid():N}";
        var sub = await fixture.ApiClient.PostAsync($"/topic/{topicId}/subscribers/sub-a", null);
        Assert.Equal(HttpStatusCode.Created, sub.StatusCode);

        var publish = await fixture.ApiClient.PostAsync($"/topic/{topicId}/publish-stream", Body(bytes, "text/plain"));
        Assert.True(publish.IsSuccessStatusCode, await publish.Content.ReadAsStringAsync());

        AssertDelivered(new Form("stream", "payloadBase64", Convert.ToBase64String(bytes), "text/plain", bytes),
            await DequeueEventuallyAsync($"{topicId}-sub-sub-a", TimeSpan.FromSeconds(20)));
    }

    public static TheoryData<string, JsonObject> InvalidItems() => new()
    {
        { "neither payload field", new JsonObject { ["priority"] = 1 } },
        { "both payload fields", new JsonObject { ["payload"] = "a", ["payloadBase64"] = "YQ==" } },
        { "invalid base64", new JsonObject { ["payloadBase64"] = "not base64!" } },
        { "payload not a string", new JsonObject { ["payload"] = new JsonObject { ["orderId"] = 42 } } },
        { "content type too long", new JsonObject { ["payload"] = "a", ["contentType"] = "text/" + new string('x', 251) } },
    };

    [Theory]
    [MemberData(nameof(InvalidItems))]
    public async Task Enqueue_AnInvalidItem_Returns400(string _, JsonObject item)
    {
        var response = await PostEnqueueAsync(NewQueueId("invalid"), item);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [MemberData(nameof(InvalidItems))]
    public async Task Publish_AnInvalidItem_Returns400(string _, JsonObject item)
    {
        var topicId = $"{fixture.QueueId}-typed-invalid-{Guid.NewGuid():N}";
        var response = await fixture.ApiClient.PostAsJsonAsync($"/topic/{topicId}/publish", Request(item));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
