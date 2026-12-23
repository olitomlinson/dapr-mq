using System.Net;
using System.Text;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// enqueue-stream and dequeue-stream carry each property as an app-property-{key} header, its value
/// percent-encoded as UTF-8 (pubsub-application-properties.md, Streaming).
/// </summary>
public partial class ApplicationPropertiesTests
{
    private const string Prefix = "app-property-";

    /// <summary>A client that accepts the largest response headers properties can need: 3 × 64 KiB encoded, plus the rest.</summary>
    private HttpClient LargeHeaderClient() =>
        new(new SocketsHttpHandler { MaxResponseHeadersLength = 1024 }) { BaseAddress = fixture.ApiClient.BaseAddress };

    private async Task<HttpResponseMessage> EnqueueStreamAsync(string queueId, IEnumerable<(string Name, string Value)> headers)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/enqueue-stream")
        {
            Content = new StringContent("{\"id\":1}", Encoding.UTF8, "application/json")
        };
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return await LargeHeaderClient().SendAsync(request);
    }

    private static IEnumerable<(string, string)> AsHeaders(IDictionary<string, string> props) =>
        props.Select(p => (Prefix + p.Key, Uri.EscapeDataString(p.Value)));

    private async Task<HttpResponseMessage> DequeueStreamAsync(string queueId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue-stream");
        return await LargeHeaderClient().SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
    }

    private static Dictionary<string, string> PropertiesFromHeaders(HttpResponseMessage response) =>
        response.Headers
            .Where(h => h.Key.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(h => h.Key[Prefix.Length..], h => Uri.UnescapeDataString(h.Value.Single()));

    [Fact]
    public async Task EnqueueStream_PropertyHeaders_AreStoredAsProperties()
    {
        var queueId = NewQueueId("stream-in");
        var enqueue = await EnqueueStreamAsync(queueId, AsHeaders(Props));
        Assert.True(enqueue.StatusCode == HttpStatusCode.OK, await enqueue.Content.ReadAsStringAsync());

        AssertProps((await DequeueAsync(queueId))!.Value);
    }

    [Fact]
    public async Task DequeueStream_SetsAHeaderPerProperty()
    {
        var queueId = NewQueueId("stream-out");
        await EnqueueAsync(queueId, Item(1, Props));

        using var response = await DequeueStreamAsync(queueId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(Props, PropertiesFromHeaders(response));
    }

    [Fact]
    public async Task EnqueueStream_AnInvalidProperty_Returns400()
    {
        var tooMany = Enumerable.Range(0, 65).Select(i => ($"{Prefix}k{i}", "v"));
        Assert.Equal(HttpStatusCode.BadRequest, (await EnqueueStreamAsync(NewQueueId("stream-invalid"), tooMany)).StatusCode);
    }

    [Fact]
    public async Task EnqueueStream_APropertyHeaderGivenTwice_Returns400()
    {
        var twice = new[] { ($"{Prefix}tenant", "a"), ($"{Prefix}Tenant", "b") };
        Assert.Equal(HttpStatusCode.BadRequest, (await EnqueueStreamAsync(NewQueueId("stream-twice"), twice)).StatusCode);
    }

    [Fact]
    public async Task Streaming_AtTheFullCap_WithValuesThatEncodeToThreeTimesTheirSize_RoundTrips()
    {
        // 64 KiB of UTF-8 as two-byte characters: each percent-encodes to six bytes, so about 192 KiB of headers.
        var props = Enumerable.Range(0, 16).ToDictionary(i => $"k{i:D2}", _ => "");
        var each = (64 * 1024 - props.Keys.Sum(k => k.Length)) / 16 / 2;
        foreach (var k in props.Keys.ToList()) props[k] = new string('é', each);

        var queueId = NewQueueId("stream-cap");
        var enqueue = await EnqueueStreamAsync(queueId, AsHeaders(props));
        Assert.True(enqueue.StatusCode == HttpStatusCode.OK, $"{enqueue.StatusCode}: {await enqueue.Content.ReadAsStringAsync()}");

        using var response = await DequeueStreamAsync(queueId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(props, PropertiesFromHeaders(response));
    }
}
