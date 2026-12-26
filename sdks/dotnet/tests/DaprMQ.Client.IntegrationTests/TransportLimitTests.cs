using System.Text.Json;
using DaprMQ.Client.IntegrationTests.Infrastructure;
using DaprMQ.IntegrationTests.Fixtures;

namespace DaprMQ.Client.IntegrationTests;

/// <summary>
/// The SDK must receive a Consume delivery larger than gRPC's default 4 MB message limit. The largest
/// payload delivered inline is 4 MiB (DAPRMQ_INLINE_DELIVERY_MAX_BYTES); with its frame around it, the
/// message passes 4 MB.
/// </summary>
[Collection(DaprMQClientCollection.Name)]
public class TransportLimitTests(DaprTestFixture fixture) : IntegrationTestBase(fixture)
{
    private const int FourMiB = 4 * 1024 * 1024;

    // {"data":"..."} adds 11 bytes, so the payload is exactly the delivery cap.
    private const int DataLength = FourMiB - 11;

    [Fact]
    public async Task Consume_DeliversAnItemAtTheDeliveryCap()
    {
        // The SDK's own constructor, so the test covers the channel the SDK builds, not the harness's.
        // The test stack speaks h2c (no TLS), as SharedGrpcChannel notes.
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        await using var client = new DaprMQClient(new DaprMQClientOptions
        {
            HttpBaseAddress = Fixture.ApiClient.BaseAddress!,
            GrpcAddress = Fixture.GrpcUrl
        });
        var queueId = NewQueueId();
        var result = await client.EnqueueAsync(queueId, [EnqueueItemDto.Json(new { data = new string('a', DataLength) })]);
        Assert.True(result.Success);

        var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions(), (ctx, _) =>
        {
            received.TrySetResult(ctx.DecodeJson<JsonElement>().GetProperty("data").GetString()!.Length);
            return Task.CompletedTask;
        });
        await consumer.StartAsync();

        var length = await received.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(DataLength, length);
    }
}
