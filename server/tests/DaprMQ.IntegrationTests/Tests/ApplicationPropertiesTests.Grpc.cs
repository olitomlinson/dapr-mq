using DaprMQ.ApiServer.Grpc;
using Grpc.Core;
using Grpc.Net.Client;
using GrpcService = DaprMQ.ApiServer.Grpc.DaprMQ;

namespace DaprMQ.IntegrationTests.Tests;

public partial class ApplicationPropertiesTests
{
    private GrpcService.DaprMQClient CreateGrpcClient()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        var channel = GrpcChannel.ForAddress(fixture.GrpcUrl, new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler() });
        return new GrpcService.DaprMQClient(channel);
    }

    private static global::DaprMQ.ApiServer.Grpc.EnqueueItem GrpcItem(IDictionary<string, string>? props = null)
    {
        var item = new global::DaprMQ.ApiServer.Grpc.EnqueueItem { ItemJson = "{\"id\":1}", Priority = 1 };
        if (props != null) item.ApplicationProperties.Add(props);
        return item;
    }

    private static async Task GrpcEnqueueAsync(GrpcService.DaprMQClient client, string queueId, string? sessionId = null, IDictionary<string, string>? props = null)
    {
        var item = GrpcItem(props ?? Props);
        if (sessionId != null) item.SessionId = sessionId;
        var response = await client.EnqueueAsync(new EnqueueRequest { QueueId = queueId, Items = { item } });
        Assert.True(response.Success, response.Message);
    }

    [Fact]
    public async Task Grpc_Dequeue_ReturnsTheProperties()
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-dequeue");
        await GrpcEnqueueAsync(client, queueId);

        var response = await client.DequeueAsync(new DequeueRequest { QueueId = queueId, Count = 1 });

        Assert.Equal(Props, Assert.Single(response.Success.ApplicationProperties).Values);
    }

    [Fact]
    public async Task Grpc_DequeueLocked_ReturnsTheProperties_AndAnEmptyEntryForAnItemWithout()
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-locked");
        await GrpcEnqueueAsync(client, queueId);
        await client.EnqueueAsync(new EnqueueRequest { QueueId = queueId, Items = { GrpcItem() } });

        var response = await client.DequeueLockedAsync(new DequeueLockedRequest
        {
            QueueId = queueId, Count = 2, TtlSeconds = 30, AllowCompetingConsumers = true
        });

        Assert.Equal(2, response.Success.ApplicationProperties.Count);
        Assert.Equal(Props, response.Success.ApplicationProperties[0].Values);
        Assert.Empty(response.Success.ApplicationProperties[1].Values);
    }

    [Fact]
    public async Task Grpc_Enqueue_ThenHttpDequeue_ReturnsTheProperties()
    {
        var queueId = NewQueueId("grpc-http");
        await GrpcEnqueueAsync(CreateGrpcClient(), queueId);

        AssertProps((await DequeueAsync(queueId))!.Value);
    }

    [Fact]
    public async Task Grpc_Enqueue_InvalidProperties_IsInvalidArgument()
    {
        var ex = await Assert.ThrowsAsync<RpcException>(async () => await CreateGrpcClient().EnqueueAsync(new EnqueueRequest
        {
            QueueId = NewQueueId("grpc-invalid"),
            Items = { GrpcItem(new Dictionary<string, string> { ["has space"] = "v" }) }
        }));
        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
    }

    [Fact]
    public async Task Grpc_Consume_DeliversTheProperties()
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-consume");
        await GrpcEnqueueAsync(client, queueId);

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var call = client.Consume(cancellationToken: cts.Token);
        await call.RequestStream.WriteAsync(new ConsumeRequest
        {
            Start = new ConsumeStart { QueueId = queueId, PrefetchCount = 1, LockTtlSeconds = 30, AllowCompetingConsumers = true }
        });
        ConsumeDelivered? delivered = null;
        while (delivered == null && await call.ResponseStream.MoveNext(cts.Token))
        {
            if (call.ResponseStream.Current.PayloadCase == ConsumeResponse.PayloadOneofCase.Delivered)
                delivered = call.ResponseStream.Current.Delivered;
        }
        await call.RequestStream.WriteAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = delivered!.LockId } });
        await call.RequestStream.CompleteAsync();

        Assert.Equal(Props, delivered.ApplicationProperties);
    }

    [Fact]
    public async Task Grpc_ConsumeSession_DeliversTheProperties()
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-session");
        await GrpcEnqueueAsync(client, queueId, sessionId: "s1");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var call = client.ConsumeSession(cancellationToken: cts.Token);
        await call.RequestStream.WriteAsync(new ConsumeSessionRequest
        {
            Start = new ConsumeSessionStart { QueueId = queueId, SessionId = "s1", LeaseSeconds = 30, PrefetchCount = 1 }
        });
        SessionDelivered? delivered = null;
        while (delivered == null && await call.ResponseStream.MoveNext(cts.Token))
        {
            if (call.ResponseStream.Current.PayloadCase == ConsumeSessionResponse.PayloadOneofCase.Delivered)
                delivered = call.ResponseStream.Current.Delivered;
        }
        await call.RequestStream.CompleteAsync();

        Assert.Equal(Props, delivered!.ApplicationProperties);
    }
}
