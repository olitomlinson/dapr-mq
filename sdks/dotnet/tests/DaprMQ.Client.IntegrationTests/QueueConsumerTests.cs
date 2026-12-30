using System.Text.Json;
using System.Collections.Concurrent;
using DaprMQ.Client.IntegrationTests.Infrastructure;
using DaprMQ.IntegrationTests.Fixtures;
using DaprMQ.IntegrationTests.Infrastructure;
using Grpc.Net.Client;

namespace DaprMQ.Client.IntegrationTests;

/// <summary>QC-01..QC-08 from sdks/testing/INTEGRATION_TESTS.md - the managed QueueConsumer.</summary>
[Collection(DaprMQClientCollection.Name)]
public class QueueConsumerTests(DaprTestFixture fixture) : IntegrationTestBase(fixture)
{
    private static Task WaitForAsync(Func<bool> condition, string because, int timeoutSeconds = 30) =>
        PollUntilTrueAsync(() => Task.FromResult(condition()), because, timeoutSeconds, intervalMs: 50);

    [Fact]
    public async Task QC01_HandlerSuccess_Acks_AndTheQueueEndsEmpty()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await EnqueueSeqAsync(client, queueId, firstSeq: 1, count: 20);
        var handled = new ConcurrentBag<int>();

        await using (var consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions(),
            (ctx, _) => { handled.Add(Seq(ctx.DecodeJson<JsonElement>())); return Task.CompletedTask; }))
        {
            await consumer.StartAsync();
            await WaitForAsync(() => handled.Count == 20, "every message to be handled");
        }

        Assert.Equal(Enumerable.Range(1, 20), handled.Order());
        Assert.Null(await client.DequeueLockedAsync(queueId, allowCompetingConsumers: true));
    }

    [Fact]
    public async Task QC02_HandlerError_NackRedeliversWithDeliveryCount2()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await EnqueueSeqAsync(client, queueId, firstSeq: 1, count: 1);
        var deliveryCounts = new ConcurrentQueue<int>();

        await using (var consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions(), (ctx, _) =>
        {
            deliveryCounts.Enqueue(ctx.DeliveryCount);
            return ctx.DeliveryCount == 1 ? throw new InvalidOperationException("first attempt fails") : Task.CompletedTask;
        }))
        {
            await consumer.StartAsync();
            await WaitForAsync(() => deliveryCounts.Count == 2, "the nacked message to be redelivered");
        }

        Assert.Equal([1, 2], deliveryCounts);
        Assert.Null(await client.DequeueLockedAsync(queueId, allowCompetingConsumers: true));
    }

    [Fact]
    public async Task QC02_HandlerError_DeadLetterMovesItToTheDeadLetterQueue()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await EnqueueSeqAsync(client, queueId, firstSeq: 7, count: 1);
        var attempts = 0;

        await using (var consumer = new QueueConsumer(client, queueId,
            new QueueConsumerOptions { OnHandlerError = QueueHandlerFailureAction.DeadLetter },
            (_, _) => { Interlocked.Increment(ref attempts); throw new InvalidOperationException("poison"); }))
        {
            await consumer.StartAsync();
            var dead = await PollUntilAsync(
                () => client.DequeueLockedAsync(DeadLetterQueueId(queueId)),
                because: "the message to reach the dead-letter queue");
            Assert.Equal(7, Seq(Assert.Single(dead.Items).DecodeJson<JsonElement>()));
        }

        Assert.Equal(1, attempts);
    }

    [Fact]
    public async Task QC03_MaxConcurrentHandlers_IsNeverExceeded()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await EnqueueSeqAsync(client, queueId, firstSeq: 1, count: 10);
        var running = 0;
        var peak = 0;
        var handled = 0;

        await using (var consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions { MaxConcurrentHandlers = 2 }, async (_, ct) =>
        {
            var now = Interlocked.Increment(ref running);
            lock (this)
            {
                peak = Math.Max(peak, now);
            }
            await Task.Delay(100, ct);
            Interlocked.Decrement(ref running);
            Interlocked.Increment(ref handled);
        }))
        {
            await consumer.StartAsync();
            await WaitForAsync(() => Volatile.Read(ref handled) == 10, "every message to be handled");
        }

        Assert.Equal(2, peak);
    }

    [Fact]
    public async Task QC04_StrictOrder_HandlesInQueueOrder_IncludingAfterANack()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await EnqueueSeqAsync(client, queueId, firstSeq: 1, count: 5);
        var succeeded = new ConcurrentQueue<int>();
        var failedOnce = false;

        await using (var consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions { StrictOrder = true }, (ctx, _) =>
        {
            var seq = Seq(ctx.DecodeJson<JsonElement>());
            if (seq == 2 && !failedOnce)
            {
                failedOnce = true;
                throw new InvalidOperationException("nack 2 once");
            }
            succeeded.Enqueue(seq);
            return Task.CompletedTask;
        }))
        {
            await consumer.StartAsync();
            await WaitForAsync(() => succeeded.Count == 5, "every message to be handled");
        }

        Assert.Equal([1, 2, 3, 4, 5], succeeded);
    }

    [Fact]
    public async Task QC05_Stop_DrainsRunningHandlers_AndReturnsUnstartedMessagesStraightAway()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await EnqueueSeqAsync(client, queueId, firstSeq: 1, count: 3);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new ConcurrentQueue<int>();

        await using var consumer = new QueueConsumer(client, queueId,
            new QueueConsumerOptions { MaxConcurrentHandlers = 1, MaxActiveMessages = 10, LockTtl = TimeSpan.FromSeconds(300) },
            async (ctx, ct) =>
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(ct);
                handled.Enqueue(Seq(ctx.DecodeJson<JsonElement>()));
            });
        await consumer.StartAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
        await Task.Delay(500); // for the other two to be delivered, and wait for the handler
        var stopping = consumer.StopAsync();

        // Another consumer gets them while the handler is still running, and they don't count as delivered.
        var back = new List<(int Seq, int DeliveryCount)>();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await foreach (var delivery in client.ConsumeAsync(queueId, new ConsumeOptions { AllowCompetingConsumers = true }, cts.Token))
        {
            back.Add((Seq(delivery.DecodeJson<JsonElement>()), delivery.DeliveryCount));
            await delivery.AckAsync(CancellationToken.None);
            if (back.Count == 2)
            {
                break;
            }
        }
        Assert.Equal([(2, 1), (3, 1)], back);
        Assert.False(stopping.IsCompleted);

        finish.SetResult();
        await stopping;
        Assert.Equal([1], handled);
        Assert.Null(await client.DequeueLockedAsync(queueId));
    }

    [Fact]
    public async Task QC07_HandlerPastTheRenewalLimit_IsCancelled_AndTheMessageIsRedelivered()
    {
        var client = CreateClient();
        var queueId = NewQueueId();
        await EnqueueSeqAsync(client, queueId, firstSeq: 1, count: 1);
        var reasons = new ConcurrentQueue<string?>();
        var deliveryCounts = new ConcurrentQueue<int>();

        await using (var consumer = new QueueConsumer(client, queueId,
            new QueueConsumerOptions { LockTtl = TimeSpan.FromSeconds(2), MaxAutoLockRenewalDuration = TimeSpan.FromSeconds(1) },
            async (ctx, ct) =>
            {
                deliveryCounts.Enqueue(ctx.DeliveryCount);
                if (ctx.DeliveryCount > 1)
                {
                    return;
                }
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally
                {
                    reasons.Enqueue(ctx.LockLostReason);
                }
            }))
        {
            await consumer.StartAsync();
            await WaitForAsync(() => deliveryCounts.Count == 2, "the message to be redelivered once its handler was cancelled");
        }

        Assert.Equal(["RENEWAL_LIMIT"], reasons);
        Assert.Equal([1, 2], deliveryCounts);
        Assert.Null(await client.DequeueLockedAsync(queueId, allowCompetingConsumers: true));
    }

    [Fact]
    public async Task QC06_BrokenStream_Reconnects_AndEveryMessageIsHandledExactlyOnce()
    {
        await using var proxy = new TcpProxy(Fixture.GrpcUrl);
        using var channel = SharedGrpcChannel.Create(proxy.Url);
        var client = new DaprMQClient(Fixture.ApiClient, channel);
        var queueId = NewQueueId();
        await EnqueueSeqAsync(client, queueId, firstSeq: 1, count: 40);
        var handled = new ConcurrentQueue<int>();

        await using (var consumer = new QueueConsumer(client, queueId,
            new QueueConsumerOptions { MaxActiveMessages = 5, MaxConcurrentHandlers = 2, LockTtl = TimeSpan.FromSeconds(20) },
            async (ctx, ct) =>
            {
                await Task.Delay(50, ct);
                handled.Enqueue(Seq(ctx.DecodeJson<JsonElement>()));
            }))
        {
            await consumer.StartAsync();
            foreach (var soFar in new[] { 5, 20 })
            {
                await WaitForAsync(() => handled.Count >= soFar, "some messages to be handled before the break");
                proxy.BreakConnections();
            }
            // A message lost on its way here when the connection broke comes back only when its lock expires.
            await WaitForAsync(() => handled.Count >= 40, "every message to be handled after reconnecting", timeoutSeconds: 60);
        }

        Assert.Equal(Enumerable.Range(1, 40), handled.Order());
        Assert.Null(await client.DequeueLockedAsync(queueId, allowCompetingConsumers: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // nothing is told: only the client's keepalive pings notice
    public async Task QC08_ConnectionLostUnderAHandler_ItCarriesOn_AndItsMessageIsAckedOnce(bool silently)
    {
        await using var proxy = new TcpProxy(Fixture.GrpcUrl);
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        using var channel = GrpcChannel.ForAddress(proxy.Url, new GrpcChannelOptions { HttpHandler = DaprMQClient.CreateGrpcHandler(), DisposeHttpClient = true });
        var client = new DaprMQClient(Fixture.ApiClient, channel);
        var queueId = NewQueueId();
        await EnqueueSeqAsync(client, queueId, firstSeq: 1, count: 1);
        var contexts = new ConcurrentQueue<QueueMessageContext>();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using (var consumer = new QueueConsumer(client, queueId, new QueueConsumerOptions { MaxConcurrentHandlers = 2 },
            async (ctx, ct) =>
            {
                contexts.Enqueue(ctx);
                if (contexts.Count == 1)
                {
                    await finish.Task.WaitAsync(ct);
                }
            }))
        {
            await consumer.StartAsync();
            await WaitForAsync(() => contexts.Count == 1, "the message to be handled");
            if (silently)
            {
                proxy.GoSilent();
            }
            else
            {
                proxy.BreakConnections();
            }

            await WaitForAsync(() => proxy.Accepted == 2, "the consumer to reconnect under the running handler", timeoutSeconds: 25);

            // Another message arrives over the new stream while the first is still being handled.
            await EnqueueSeqAsync(client, queueId, firstSeq: 2, count: 1);
            await WaitForAsync(() => contexts.Count == 2, "the new stream to deliver under the running handler");
            finish.SetResult();
        }

        Assert.Equal([1, 2], contexts.Select(c => Seq(c.DecodeJson<JsonElement>())));
        Assert.Null(contexts.First().LockLostReason);
        // Neither queued nor locked: the ack was applied.
        Assert.Null(await client.DequeueLockedAsync(queueId));
    }
}
