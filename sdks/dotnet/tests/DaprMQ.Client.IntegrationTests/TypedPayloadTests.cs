using System.Text;
using System.Text.Json;
using DaprMQ.Client.IntegrationTests.Infrastructure;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.Client.IntegrationTests;

/// <summary>
/// Typed items (proposals/open/typed-items.md) through the .NET SDK: a payload is sent as Text or Bytes
/// with a ContentType, and every delivery comes back in the form it was sent.
/// </summary>
[Collection(DaprMQClientCollection.Name)]
public class TypedPayloadTests(DaprTestFixture fixture) : IntegrationTestBase(fixture)
{
    private record Order(int OrderId, string Status);

    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00, 0xFF];

    public static TheoryData<string> Forms() => new() { "json", "text", "bytes" };

    private static EnqueueItemDto Item(string form, string? sessionId = null) => form switch
    {
        "json" => EnqueueItemDto.Json(new Order(42, "shipped"), SessionId: sessionId),
        "text" => new EnqueueItemDto { Text = "Order 42 shipped", ContentType = "text/plain", SessionId = sessionId },
        _ => new EnqueueItemDto { Bytes = Png, ContentType = "image/png", SessionId = sessionId },
    };

    private static void AssertDelivered(string form, IDeliveredPayload delivered)
    {
        switch (form)
        {
            case "json":
                Assert.Null(delivered.Bytes);
                Assert.Equal(new Order(42, "shipped"), delivered.DecodeJson<Order>());
                Assert.Equal("application/json", delivered.ContentType);
                break;
            case "text":
                Assert.Equal("Order 42 shipped", delivered.Text);
                Assert.Null(delivered.Bytes);
                Assert.Equal("text/plain", delivered.ContentType);
                break;
            default:
                Assert.Null(delivered.Text);
                Assert.Equal(Png, delivered.Bytes);
                Assert.Equal("image/png", delivered.ContentType);
                break;
        }
    }

    private static byte[] ExpectedBytes(string form) => form switch
    {
        "json" => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Order(42, "shipped"), new JsonSerializerOptions(JsonSerializerDefaults.Web))),
        "text" => Encoding.UTF8.GetBytes("Order 42 shipped"),
        _ => Png,
    };

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task DequeueLocked_ReturnsThePayloadInTheFormItWasSent(string form)
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueAsync(queueId, [Item(form)]);

        var item = Assert.Single((await client.DequeueLockedAsync(queueId))!.Items);

        AssertDelivered(form, item);
        Assert.Equal(ExpectedBytes(form), item.Payload());
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Consume_DeliversThePayloadInTheFormItWasSent(string form)
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueAsync(queueId, [Item(form)]);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var delivery in client.ConsumeAsync(queueId, new ConsumeOptions(), cts.Token))
        {
            AssertDelivered(form, delivery);
            await using var payload = await delivery.OpenPayloadAsync(cts.Token);
            Assert.Equal(form == "json" ? "application/json" : form == "text" ? "text/plain" : "image/png", payload.ContentType);
            using var copy = new MemoryStream();
            await payload.Content.CopyToAsync(copy, cts.Token);
            Assert.Equal(ExpectedBytes(form), copy.ToArray());
            await delivery.AckAsync(cts.Token);
            break;
        }
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task ConsumeSession_DeliversThePayloadInTheFormItWasSent(string form)
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueAsync(queueId, [Item(form, sessionId: "s1")]);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var delivery in client.ConsumeSessionAsync(queueId, "s1", leaseSeconds: 30, prefetchCount: 1, cts.Token))
        {
            AssertDelivered(form, delivery);
            await delivery.AckAsync(cts.Token);
            break;
        }
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task QueueConsumer_HandsTheHandlerThePayloadInItsForm(string form)
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueAsync(queueId, [Item(form)]);

        var handled = new TaskCompletionSource<QueueMessageContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions(), (ctx, _) => { handled.TrySetResult(ctx); return Task.CompletedTask; });
        await consumer.StartAsync();

        AssertDelivered(form, await handled.Task.WaitAsync(TimeSpan.FromSeconds(20)));
    }

    [Fact]
    public async Task EnqueueStream_ASmallBody_IsDeliveredInlineAsBytes()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueStreamAsync(queueId, new MemoryStream(Png), "image/png");

        var item = Assert.Single((await client.DequeueLockedAsync(queueId))!.Items);

        Assert.Equal(Png, item.Bytes);
        Assert.Equal("image/png", item.ContentType);
        Assert.Null(item.ObjectClaimToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AClaimToken_SaysWhetherItsPayloadWasSentAsText(bool asText)
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        var large = new string('t', 5 * 1024 * 1024);
        var item = asText
            ? new EnqueueItemDto { Text = large, ContentType = "text/plain" }
            : new EnqueueItemDto { Bytes = Encoding.UTF8.GetBytes(large), ContentType = "text/plain" };
        await client.EnqueueAsync(queueId, [item, item]);

        var locked = await client.DequeueLockedAsync(queueId, allowCompetingConsumers: true);
        var viaHttp = Assert.Single(locked!.Items);
        Assert.NotNull(viaHttp.ObjectClaimToken);
        Assert.Equal(asText, viaHttp.PayloadIsText);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await foreach (var delivery in client.ConsumeAsync(queueId, new ConsumeOptions { AllowCompetingConsumers = true }, cts.Token))
        {
            Assert.NotNull(delivery.ObjectClaimToken);
            Assert.Equal(asText, delivery.PayloadIsText);
            await delivery.AckAsync(cts.Token);
            break;
        }
    }
}
