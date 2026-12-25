using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DaprMQ.Client.Exceptions;
using DaprMQ.Client.IntegrationTests.Infrastructure;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.Client.IntegrationTests;

/// <summary>
/// Phase 5 of large-payload-offload.md for the .NET SDK: streaming enqueue and dequeue over the HTTP
/// endpoints, and claim-token payloads on buffered dequeue and Consume.
/// </summary>
[Collection(DaprMQClientCollection.Name)]
public class LargePayloadTests(DaprTestFixture fixture) : IntegrationTestBase(fixture)
{
    private const int FiveMiB = 5 * 1024 * 1024;

    private static EnqueueItemDto BigJson() => EnqueueItemDto.Json(new { data = new string('a', FiveMiB) });

    private static async Task<byte[]> ReadAllAsync(PayloadStream payload)
    {
        await using (payload)
        {
            using var copy = new MemoryStream();
            await payload.Content.CopyToAsync(copy);
            return copy.ToArray();
        }
    }

    [Fact]
    public async Task EnqueueStream_ThenDequeueStream_RoundTripsBinary()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        var bytes = RandomNumberGenerator.GetBytes(FiveMiB);

        var enqueued = await client.EnqueueStreamAsync(queueId, new MemoryStream(bytes), "image/png", new EnqueueStreamOptions(Priority: 2));
        Assert.True(enqueued.Success);

        var result = await client.DequeueStreamAsync(queueId);
        Assert.NotNull(result);
        var item = Assert.IsType<StreamedItem>(result.Item);
        Assert.Equal("image/png", item.ContentType);
        Assert.Equal(FiveMiB, item.Length);
        Assert.Equal(2, item.Priority);
        Assert.Equal(1, item.DeliveryCount);
        var lockId = item.LockId;
        Assert.Equal(bytes, await ReadAllAsync(item));

        await client.AcknowledgeAsync(queueId, lockId);
    }

    [Fact]
    public async Task DequeueStream_EmptyQueue_ReturnsNull()
    {
        Assert.Null(await CreateClient().DequeueStreamAsync(NewQueueId()));
    }

    [Fact]
    public async Task EnqueueStream_SmallJson_IsDeliveredInlineByDequeueLocked()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueStreamAsync(queueId, new MemoryStream("{\"n\":1}"u8.ToArray()), "application/json");

        var result = await client.DequeueLockedAsync(queueId);

        var item = Assert.Single(result!.Items);
        Assert.Equal(1, item.DecodeJson<JsonElement>().GetProperty("n").GetInt32());
        Assert.Null(item.ObjectClaimToken);
    }

    [Fact]
    public async Task DequeueLocked_OverTheDeliveryCap_ReturnsAClaimToken_AndOpenObjectReadsIt()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueAsync(queueId, [BigJson()]);

        var item = Assert.Single((await client.DequeueLockedAsync(queueId))!.Items);

        Assert.NotNull(item.ObjectClaimToken);
        Assert.Equal("application/json", item.ContentType);
        Assert.True(item.PayloadSize > FiveMiB);
        var json = JsonDocument.Parse(await ReadAllAsync(await client.OpenObjectAsync(item.ObjectClaimToken!)));
        Assert.Equal(FiveMiB, json.RootElement.GetProperty("data").GetString()!.Length);
    }

    [Fact]
    public async Task OpenObject_InvalidToken_ThrowsValidationException()
    {
        await Assert.ThrowsAsync<ValidationException>(() => CreateClient().OpenObjectAsync("not-a-token"));
    }

    [Fact]
    public async Task Consume_LargeItemCarriesAToken_AndOpenPayloadReadsEither()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueAsync(queueId, [BigJson(), EnqueueItemDto.Json(new { n = 2 })]);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        var deliveries = new List<QueueDelivery>();
        await foreach (var delivery in client.ConsumeAsync(queueId, new ConsumeOptions { PrefetchCount = 2 }, cts.Token))
        {
            deliveries.Add(delivery);
            if (deliveries.Count == 2)
            {
                break;
            }
        }

        Assert.NotNull(deliveries[0].ObjectClaimToken);
        Assert.Equal("application/json", deliveries[0].ContentType);
        var big = JsonDocument.Parse(await ReadAllAsync(await deliveries[0].OpenPayloadAsync(cts.Token)));
        Assert.Equal(FiveMiB, big.RootElement.GetProperty("data").GetString()!.Length);

        Assert.Null(deliveries[1].ObjectClaimToken);
        Assert.Equal("{\"n\":2}", Encoding.UTF8.GetString(await ReadAllAsync(await deliveries[1].OpenPayloadAsync(cts.Token))));
    }

    [Fact]
    public async Task ConsumeSession_LargeItemCarriesAToken_AndOpenPayloadReadsIt()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueAsync(queueId, [BigJson() with { SessionId = "s1" }]);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await foreach (var delivery in client.ConsumeSessionAsync(queueId, "s1", 30, 1, cts.Token))
        {
            Assert.NotNull(delivery.ObjectClaimToken);
            var big = JsonDocument.Parse(await ReadAllAsync(await delivery.OpenPayloadAsync(cts.Token)));
            Assert.Equal(FiveMiB, big.RootElement.GetProperty("data").GetString()!.Length);
            await delivery.AckAsync(cts.Token);
            break;
        }
    }

    [Fact]
    public async Task QueueConsumer_HandlerOpensALargePayload()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await client.EnqueueAsync(queueId, [BigJson()]);

        var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions(), async (ctx, ct) =>
        {
            var json = JsonDocument.Parse(await ReadAllAsync(await ctx.OpenPayloadAsync(ct)));
            received.TrySetResult(json.RootElement.GetProperty("data").GetString()!.Length);
        });
        await consumer.StartAsync();

        Assert.Equal(FiveMiB, await received.Task.WaitAsync(TimeSpan.FromSeconds(30)));
    }
}
