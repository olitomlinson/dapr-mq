using System.Net;
using System.Text.Json;
using Grpc.Net.Client;

namespace DaprMQ.Client.Tests;

/// <summary>Application properties on enqueue and on every delivery (pubsub-application-properties.md).</summary>
public class DaprMQClientApplicationPropertiesTests
{
    private static readonly Dictionary<string, string> Props = new() { ["tenant"] = "acme", ["greeting"] = "héllo ✓" };

    private static DaprMQClient CreateClient(FakeHttpMessageHandler handler) =>
        new(new HttpClient(handler) { BaseAddress = new Uri("http://localhost:5000/") }, GrpcChannel.ForAddress("http://localhost:5001"));

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private const string Ok = """{"success":true,"message":"ok","itemsEnqueued":1,"itemsDeduplicated":0}""";

    [Fact]
    public async Task Enqueue_SendsTheProperties()
    {
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(Json(Ok)));

        await CreateClient(handler).EnqueueAsync("q", [EnqueueItemDto.Json(new { a = 1 }, ApplicationProperties: Props)]);

        var item = JsonDocument.Parse(handler.LastRequestBody!).RootElement.GetProperty("items")[0];
        Assert.Equal(Props, item.GetProperty("applicationProperties").Deserialize<Dictionary<string, string>>());
    }

    [Fact]
    public async Task DequeueLocked_ReturnsTheProperties()
    {
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(Json("""
            {"items":[{"payload":"{}","priority":1,"lockId":"l1","lockExpiresAt":1,"applicationProperties":{"tenant":"acme"}},
                      {"payload":"{}","priority":1,"lockId":"l2","lockExpiresAt":1}],"locked":false}
            """)));

        var result = await CreateClient(handler).DequeueLockedAsync("q", count: 2);

        Assert.Equal(new Dictionary<string, string> { ["tenant"] = "acme" }, result!.Items[0].ApplicationProperties);
        Assert.Empty(result.Items[1].ApplicationProperties);
    }

    [Fact]
    public async Task DequeueLocked_ReturnsEachItemsDeliveryCount()
    {
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(Json("""
            {"items":[{"payload":"{}","priority":1,"lockId":"l1","lockExpiresAt":1,"deliveryCount":3}],"locked":false}
            """)));

        var result = await CreateClient(handler).DequeueLockedAsync("q");

        Assert.Equal(3, result!.Items[0].DeliveryCount);
    }

    [Fact]
    public async Task EnqueueStream_SendsAPercentEncodedHeaderPerProperty()
    {
        var handler = new FakeHttpMessageHandler(_ => Task.FromResult(Json(Ok)));

        await CreateClient(handler).EnqueueStreamAsync("q", new MemoryStream([1]), "application/octet-stream",
            new EnqueueStreamOptions(ApplicationProperties: Props));

        var request = handler.LastRequest!;
        Assert.Equal("acme", request.Headers.GetValues("app-property-tenant").Single());
        Assert.Equal("h%C3%A9llo%20%E2%9C%93", request.Headers.GetValues("app-property-greeting").Single());
    }

    [Fact]
    public async Task DequeueStream_ReadsThePropertyHeaders()
    {
        var handler = new FakeHttpMessageHandler(_ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1]) };
            response.Headers.Add("daprmq-lock-id", "l1");
            response.Headers.Add("app-property-tenant", "acme");
            response.Headers.Add("app-property-greeting", "h%C3%A9llo%20%E2%9C%93");
            response.Headers.Add("daprmq-priority", "1");
            return Task.FromResult(response);
        });

        var result = await CreateClient(handler).DequeueStreamAsync("q");

        await using var item = result!.Item!;
        Assert.Equal(Props, item.ApplicationProperties);
    }

    [Fact]
    public void Options_HttpClient_AcceptsResponseHeadersLargeEnoughForPropertiesAtTheLimit() =>
        Assert.True(DaprMQClient.MaxResponseHeadersKiB * 1024 >= 3 * 64 * 1024 + 32 * 1024);
}
