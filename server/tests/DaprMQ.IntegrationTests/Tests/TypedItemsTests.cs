using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// Typed items (proposals/done/typed-items.md): a payload is sent as text in `payload` or as base64 in
/// `payloadBase64`, with a `contentType`, and is delivered in the form it was sent through every move.
/// Sent as raw JSON so the HTTP contract is what is tested.
/// </summary>
[Collection("Dapr Collection")]
public partial class TypedItemsTests(DaprTestFixture fixture)
{
    private const int OneKiB = 1024;
    private const int OneMiB = 1024 * 1024;

    /// <summary>
    /// A payload as the producer sends it: Field is `payload` or `payloadBase64`, Value is what goes in
    /// it, ContentType is null to take the default, and Bytes is what the payload is.
    /// </summary>
    public record Form(string Name, string Field, string Value, string? ContentType, byte[] Bytes)
    {
        public string ExpectedContentType => ContentType ?? "application/json";
        public override string ToString() => Name;
    }

    private static Form Json(int size)
    {
        var json = $"{{\"orderId\":42,\"pad\":\"{new string('a', Math.Max(0, size - 25))}\"}}";
        return new($"json-{size}", "payload", json, null, Encoding.UTF8.GetBytes(json));
    }

    private static Form Text(int size)
    {
        var text = "Order 42 shipped " + new string('t', Math.Max(0, size - 17));
        return new($"text-{size}", "payload", text, "text/plain", Encoding.UTF8.GetBytes(text));
    }

    private static Form Png(int size)
    {
        var bytes = new byte[size];
        new Random(size).NextBytes(bytes);
        return new($"png-{size}", "payloadBase64", Convert.ToBase64String(bytes), "image/png", bytes);
    }

    private static Form TextAsBase64(int size)
    {
        var bytes = Encoding.UTF8.GetBytes("hello " + new string('h', Math.Max(0, size - 6)));
        return new($"text-as-base64-{size}", "payloadBase64", Convert.ToBase64String(bytes), "text/plain", bytes);
    }

    /// <summary>Each form small enough to stay inline in actor state, and large enough to be offloaded.</summary>
    public static TheoryData<Form> Forms()
    {
        var data = new TheoryData<Form>();
        foreach (var size in new[] { 200, 200 * OneKiB })
        {
            data.Add(Json(size));
            data.Add(Text(size));
            data.Add(Png(size));
            data.Add(TextAsBase64(size));
        }
        return data;
    }

    private string NewQueueId(string name) => $"{fixture.QueueId}-typed-{name}-{Guid.NewGuid():N}";

    private static JsonObject Item(Form form, DateTimeOffset? deliverAt = null)
    {
        var item = new JsonObject { [form.Field] = form.Value, ["priority"] = 1 };
        if (form.ContentType != null) item["contentType"] = form.ContentType;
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

    private async Task<JsonElement?> DequeueAsync(string queueId, bool locked = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue");
        if (locked) request.Headers.Add("daprmq-require-ack", "true");
        var response = await fixture.ApiClient.SendAsync(request);
        if (response.StatusCode == HttpStatusCode.NoContent) return null;
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Dequeue failed: {response.StatusCode} - {content}");
        var items = JsonDocument.Parse(content).RootElement.GetProperty("items");
        return items.GetArrayLength() == 0 ? null : items[0].Clone();
    }

    private async Task<JsonElement> DequeueEventuallyAsync(string queueId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var item = await DequeueAsync(queueId);
            if (item != null) return item.Value;
            await Task.Delay(500);
        }
        Assert.Fail($"Nothing delivered on {queueId} within {timeout}");
        return default;
    }

    /// <summary>The item came back inline, in the field it was sent in, with its content type.</summary>
    private static void AssertDelivered(Form form, JsonElement delivered)
    {
        var other = form.Field == "payload" ? "payloadBase64" : "payload";
        Assert.True(delivered.TryGetProperty(form.Field, out var value), $"no {form.Field} in {delivered}");
        Assert.Equal(form.Value, value.GetString());
        Assert.False(delivered.TryGetProperty(other, out _), $"{other} set as well");
        Assert.False(delivered.TryGetProperty("item", out _), "the old item field is still returned");
        Assert.Equal(form.ExpectedContentType, delivered.GetProperty("contentType").GetString());
    }
}
