using System.Text;
using DaprMQ.ApiServer.Grpc;
using Grpc.Core;
using Grpc.Net.Client;
using GrpcService = DaprMQ.ApiServer.Grpc.DaprMQ;

namespace DaprMQ.IntegrationTests.Tests;

public partial class ClaimTokenDeliveryTests
{
    private GrpcService.DaprMQClient CreateGrpcClient()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        var channel = GrpcChannel.ForAddress(fixture.GrpcUrl, new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler() });
        return new GrpcService.DaprMQClient(channel);
    }

    /// <summary>Downloads with GetObject, checking every chunk is at most 64 KiB.</summary>
    private static async Task<(string Payload, string ContentType, long Size)> GetObjectAsync(GrpcService.DaprMQClient client, string token)
    {
        using var call = client.GetObject(new GetObjectRequest { ObjectClaimToken = token });
        var bytes = new List<byte>();
        string? contentType = null;
        long size = 0;
        await foreach (var chunk in call.ResponseStream.ReadAllAsync())
        {
            Assert.True(chunk.Data.Length <= 64 * 1024, $"chunk of {chunk.Data.Length} bytes");
            if (contentType == null)
            {
                contentType = chunk.ContentType;
                size = chunk.Size;
            }
            bytes.AddRange(chunk.Data);
        }
        return (Encoding.UTF8.GetString(bytes.ToArray()), contentType!, size);
    }

    [Fact]
    public async Task Grpc_Dequeue_OverTheCap_ReturnsAClaimTokenThatGetObjectFetches()
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-plain");
        var json = JsonOfSize(DeliveryCap + 1024);
        await EnqueueAsync(queueId, json);

        var response = await client.DequeueAsync(new DequeueRequest { QueueId = queueId, Count = 1 });

        Assert.Equal(DequeueResponse.ResultOneofCase.Success, response.ResultCase);
        Assert.Equal(ItemPayload.BodyOneofCase.None, Assert.Single(response.Success.Payload).BodyCase);
        Assert.Equal(json.Length, Assert.Single(response.Success.PayloadSize));
        Assert.Equal("application/json", Assert.Single(response.Success.ContentType));
        var (payload, contentType, size) = await GetObjectAsync(client, Assert.Single(response.Success.ObjectClaimToken));
        Assert.Equal(json, payload);
        Assert.Equal("application/json", contentType);
        Assert.Equal(json.Length, size);
    }

    [Fact]
    public async Task Grpc_DequeueLocked_OverTheCap_ReturnsAClaimToken()
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("grpc-locked");
        var json = JsonOfSize(DeliveryCap + 1024);
        await EnqueueAsync(queueId, json);

        var response = await client.DequeueLockedAsync(new DequeueLockedRequest { QueueId = queueId, TtlSeconds = 30, Count = 1 });

        Assert.Equal(DequeueLockedResponse.ResultOneofCase.Success, response.ResultCase);
        Assert.Equal(ItemPayload.BodyOneofCase.None, Assert.Single(response.Success.Payload).BodyCase);
        var (payload, _, _) = await GetObjectAsync(client, Assert.Single(response.Success.ObjectClaimToken));
        Assert.Equal(json, payload);
    }

    [Fact]
    public async Task Grpc_Consume_OverTheCap_DeliversAClaimToken()
    {
        var client = CreateGrpcClient();
        var queueId = NewQueueId("consume");
        var json = JsonOfSize(DeliveryCap + 1024);
        await EnqueueAsync(queueId, json);

        using var call = client.Consume();
        await call.RequestStream.WriteAsync(new ConsumeRequest
        {
            Start = new ConsumeStart { QueueId = queueId, PrefetchCount = 1, LockTtlSeconds = 30, AllowCompetingConsumers = true }
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.True(await call.ResponseStream.MoveNext(cts.Token), "Consume stream ended unexpectedly");
        var delivered = call.ResponseStream.Current.Delivered;

        Assert.Equal(string.Empty, delivered.Payload);
        Assert.Equal(json.Length, delivered.PayloadSize);
        Assert.Equal("application/json", delivered.ContentType);
        var (payload, _, _) = await GetObjectAsync(client, delivered.ObjectClaimToken);
        Assert.Equal(json, payload);

        await call.RequestStream.WriteAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = delivered.LockId } });
        await call.RequestStream.CompleteAsync();
    }

    [Fact]
    public async Task Grpc_GetObject_InvalidToken_IsInvalidArgument()
    {
        using var call = CreateGrpcClient().GetObject(new GetObjectRequest { ObjectClaimToken = "not-a-token" });

        var ex = await Assert.ThrowsAsync<RpcException>(() => call.ResponseStream.MoveNext());

        Assert.Equal(StatusCode.InvalidArgument, ex.StatusCode);
    }
}
