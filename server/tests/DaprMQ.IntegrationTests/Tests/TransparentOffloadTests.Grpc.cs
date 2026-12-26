using System.Text.Json;
using DaprMQ.ApiServer.Grpc;
using Grpc.Net.Client;
using GrpcService = DaprMQ.ApiServer.Grpc.DaprMQ;

namespace DaprMQ.IntegrationTests.Tests;

public partial class TransparentOffloadTests
{
    private GrpcService.DaprMQClient CreateGrpcClient()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        var channel = GrpcChannel.ForAddress(fixture.GrpcUrl, new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler() });
        return new GrpcService.DaprMQClient(channel);
    }

    private static async Task GrpcEnqueueAsync(GrpcService.DaprMQClient client, string queueId, string json)
    {
        var request = new EnqueueRequest { QueueId = queueId };
        request.Items.Add(new EnqueueItem { Payload = json, Priority = 1 });
        var response = await client.EnqueueAsync(request);
        Assert.True(response.Success, response.Message);
    }

    private static void AssertSameJson(string expected, string actual) =>
        Assert.Equal(expected, JsonSerializer.Serialize(JsonDocument.Parse(actual).RootElement));

    [Fact]
    public async Task Grpc_Dequeue_LargeItem_IsOffloadedAndDeliveredIdentical()
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-plain");
        var json = JsonOfSize(Large);
        await GrpcEnqueueAsync(client, queueId, json);

        Assert.Equal(1, await BlobCountAsync(queueId));
        var response = await client.DequeueAsync(new DequeueRequest { QueueId = queueId, Count = 1 });

        Assert.Equal(DequeueResponse.ResultOneofCase.Success, response.ResultCase);
        AssertSameJson(json, Assert.Single(response.Success.Payload).Payload);
    }

    [Fact]
    public async Task Grpc_DequeueLocked_LargeItem_IsDeliveredIdentical()
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-locked");
        var json = JsonOfSize(Large);
        await GrpcEnqueueAsync(client, queueId, json);

        var response = await client.DequeueLockedAsync(new DequeueLockedRequest { QueueId = queueId, TtlSeconds = 30, Count = 1 });

        Assert.Equal(DequeueLockedResponse.ResultOneofCase.Success, response.ResultCase);
        AssertSameJson(json, Assert.Single(response.Success.Payload).Payload);
    }

    [Fact]
    public async Task Grpc_Consume_LargeItem_IsDeliveredIdentical()
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("consume");
        var json = JsonOfSize(Large);
        await GrpcEnqueueAsync(client, queueId, json);

        using var call = client.Consume();
        await call.RequestStream.WriteAsync(new ConsumeRequest
        {
            Start = new ConsumeStart { QueueId = queueId, PrefetchCount = 1, LockTtlSeconds = 30, AllowCompetingConsumers = true }
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.True(await call.ResponseStream.MoveNext(cts.Token), "Consume stream ended unexpectedly");
        var response = call.ResponseStream.Current;

        Assert.Equal(ConsumeResponse.PayloadOneofCase.Delivered, response.PayloadCase);
        AssertSameJson(json, response.Delivered.Payload);
        await call.RequestStream.WriteAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = response.Delivered.LockId } });
        await call.RequestStream.CompleteAsync();
    }
}
