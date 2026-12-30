using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using DaprMQ.IntegrationTests.Infrastructure;
using Grpc.Net.Client;

namespace DaprMQ.Client.IntegrationTests;

/// <summary>Two gateways in front of one worker. The tests stop and restart a gateway, so the stack is their own.</summary>
public class TwoGatewayFixture : IAsyncLifetime
{
    public DaprTestEnvironment Environment { get; } = new();

    public Task InitializeAsync() =>
        Environment.InitializeAsync(null, null, false, new DaprTopology(ApiReplicas: 2, Workers: 1));

    public Task DisposeAsync() => Environment.DisposeAsync();
}

/// <summary>QC-09 and QC-10 from sdks/testing/INTEGRATION_TESTS.md: rollouts of gateways and consumers.</summary>
public class GracefulTerminationTests(TwoGatewayFixture fixture) : IClassFixture<TwoGatewayFixture>
{
    private readonly DaprTestEnvironment _env = fixture.Environment;

    private sealed record Handled(int Seq, int DeliveryCount);

    private static async Task WaitForAsync(Func<bool> condition, string because, int timeoutSeconds = 20)
    {
        var waited = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(waited.Elapsed.TotalSeconds < timeoutSeconds, $"Timed out waiting for {because}");
            await Task.Delay(50);
        }
    }

    /// <summary>A client whose connections go to gateway 0 until the proxy is told otherwise.</summary>
    private (DaprMQClient Client, TcpProxy Proxy, GrpcChannel Channel) ConnectToGateway0()
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        var proxy = new TcpProxy(_env.ApiReplicaGrpcUrl(0));
        var channel = GrpcChannel.ForAddress(proxy.Url, new GrpcChannelOptions { HttpHandler = DaprMQClient.CreateGrpcHandler(), DisposeHttpClient = true });
        return (new DaprMQClient(_env.ApiClient, channel), proxy, channel);
    }

    /// <summary>Terminates gateway 0 while gateway 1 takes new connections. Returns how long it took to exit.</summary>
    private async Task<TimeSpan> RollGateway0Async(TcpProxy proxy)
    {
        proxy.RouteNewConnectionsTo(_env.ApiReplicaGrpcUrl(1));
        var stopping = Stopwatch.StartNew();
        await _env.StopApiReplicaAsync(0);
        return stopping.Elapsed;
    }

    private static Task EnqueueAsync(DaprMQClient client, string queueId, int firstSeq, int count) =>
        client.EnqueueAsync(queueId, Enumerable.Range(firstSeq, count).Select(seq => EnqueueItemDto.Json(new { seq })));

    [Fact]
    public async Task QC09_GatewayRollout_NoHandlerNotices_AndEveryMessageIsHandledOnce()
    {
        var (client, proxy, channel) = ConnectToGateway0();
        await using var _ = proxy;
        using var __ = channel;
        var queueId = $"qc09-{Guid.NewGuid():N}";
        await EnqueueAsync(client, queueId, 1, 60);
        var handled = new ConcurrentQueue<Handled>();
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? lostReason = null;
        TimeSpan exit;
        try
        {
            await using (var consumer = new QueueConsumer(client, queueId,
                new QueueConsumerOptions { MaxConcurrentHandlers = 3, MaxActiveMessages = 6 }, async (ctx, ct) =>
                {
                    var seq = ctx.DecodeJson<JsonElement>().GetProperty("seq").GetInt32();
                    await (seq == 1 ? finishFirst.Task.WaitAsync(ct) : Task.Delay(100, ct));
                    lostReason ??= ctx.LockLostReason;
                    handled.Enqueue(new Handled(seq, ctx.DeliveryCount));
                }))
            {
                await consumer.StartAsync();
                await WaitForAsync(() => handled.Count >= 10, "handling to be under way");
                exit = await RollGateway0Async(proxy);
                await WaitForAsync(() => handled.Count == 59, "the rest to be handled through the other gateway");
                finishFirst.SetResult(); // its handler ran right through the rollout
                await WaitForAsync(() => handled.Count == 60, "the message whose handler spanned the rollout");
            }

            Assert.Null(lostReason);
            Assert.Equal(Enumerable.Range(1, 60), handled.Select(h => h.Seq).Order());
            Assert.All(handled, h => Assert.Equal(1, h.DeliveryCount));
            Assert.Null(await client.DequeueLockedAsync(queueId)); // neither queued nor locked
            Assert.InRange(exit.TotalSeconds, 0, 10); // it didn't wait out its 30 s shutdown timeout
        }
        finally
        {
            await _env.StartApiReplicaAsync(0);
        }
    }

    [Fact]
    public async Task QC10_ConsumerStopsDuringAGatewayRollout_ItsHandlerStillAcks()
    {
        var (client, proxy, channel) = ConnectToGateway0();
        await using var _ = proxy;
        using var __ = channel;
        var queueId = $"qc10-{Guid.NewGuid():N}";
        await EnqueueAsync(client, queueId, 1, 1);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            await using var consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions(), async (_, ct) =>
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(ct);
            });
            await consumer.StartAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(20));

            var stopping = consumer.StopAsync();
            await RollGateway0Async(proxy);
            Assert.False(stopping.IsCompleted, "the handler is still running");
            finish.SetResult();
            await stopping.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Null(await client.DequeueLockedAsync(queueId)); // acked through the other gateway
        }
        finally
        {
            await _env.StartApiReplicaAsync(0);
        }
    }
}
