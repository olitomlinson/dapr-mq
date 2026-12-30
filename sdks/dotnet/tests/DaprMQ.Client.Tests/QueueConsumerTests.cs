using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading.Channels;
using DaprMQ.Client.Exceptions;
using Moq;

namespace DaprMQ.Client.Tests;

public class QueueConsumerTests
{
    /// <summary>
    /// Stands in for one ConsumeAsync stream: the test pushes deliveries, and settlements are
    /// recorded. Like the real stream, cancelling the token ends it (OperationCanceledException), and
    /// a delivery settled after that throws StreamClosedException.
    /// </summary>
    private sealed class FakeStream
    {
        private readonly Channel<QueueDelivery> _deliveries = Channel.CreateUnbounded<QueueDelivery>();
        private volatile bool _closed;

        public readonly ConcurrentQueue<(string Action, string LockId)> Settled = new();
        public readonly ConcurrentQueue<string> Started = new();
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Deliver(string lockId, int deliveryCount = 1, double? expiryAt = null, int? expiryTtlSeconds = null, int? originalExpiryTtlSeconds = null) => _deliveries.Writer.TryWrite(new QueueDelivery
        {
            LockId = lockId,
            Text = "{\"n\":1}",
            Priority = 1,
            LockExpiresAt = 0,
            DeliveryCount = deliveryCount,
            ExpiryAt = expiryAt,
            ExpiryTtlSeconds = expiryTtlSeconds,
            OriginalExpiryTtlSeconds = originalExpiryTtlSeconds,
            StartedAsync = _ =>
            {
                Started.Enqueue(lockId);
                return Task.CompletedTask;
            },
            AckAsync = _ => Settle("ack", lockId),
            NackAsync = _ => Settle("nack", lockId),
            DeadLetterAsync = _ => Settle("deadletter", lockId)
        });

        /// <summary>Deliveries the consumer hasn't read off the stream yet.</summary>
        public int Unread => _deliveries.Reader.Count;

        /// <summary>The stream breaks, as when the gateway goes away.</summary>
        public void Break() => _deliveries.Writer.TryComplete(new IOException("stream broke"));

        private Task Settle(string action, string lockId)
        {
            if (_closed)
            {
                throw new StreamClosedException("closed");
            }
            Settled.Enqueue((action, lockId));
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<QueueDelivery> Read([EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                while (true)
                {
                    QueueDelivery delivery;
                    try
                    {
                        if (!await _deliveries.Reader.WaitToReadAsync(ct) || !_deliveries.Reader.TryRead(out delivery!))
                        {
                            yield break;
                        }
                    }
                    catch (ChannelClosedException e) when (e.InnerException != null)
                    {
                        throw e.InnerException;
                    }
                    yield return delivery;
                }
            }
            finally
            {
                _closed = true;
                Closed.TrySetResult();
            }
        }
    }

    private static (Mock<IDaprMQClient> client, List<ConsumeOptions> opened) ClientOver(params FakeStream[] streams)
    {
        var opened = new List<ConsumeOptions>();
        var next = 0;
        var client = new Mock<IDaprMQClient>();
        client
            .Setup(c => c.ConsumeAsync("q", It.IsAny<ConsumeOptions?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ConsumeOptions? options, CancellationToken ct) =>
            {
                lock (opened)
                {
                    opened.Add(options!);
                }
                var stream = streams[Math.Min(Interlocked.Increment(ref next) - 1, streams.Length - 1)];
                return stream.Read(ct);
            });
        return (client, opened);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 2000)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
            {
                throw new TimeoutException("condition not met");
            }
            await Task.Delay(5);
        }
    }

    private static QueueConsumer Consumer(IDaprMQClient client, QueueConsumerOptions options, Func<QueueMessageContext, CancellationToken, Task> handler) =>
        new(client, "q", options, handler) { DelayAsync = (_, _) => Task.CompletedTask };

    [Fact]
    public async Task OpensTheStream_WithDefaultOptions()
    {
        var stream = new FakeStream();
        var (client, opened) = ClientOver(stream);
        var consumer = Consumer(client.Object, new QueueConsumerOptions(), (_, _) => Task.CompletedTask);

        await consumer.StartAsync();
        await WaitUntilAsync(() => opened.Count == 1);
        await consumer.StopAsync();

        // Service Bus's processor defaults: one handler (MaxConcurrentCalls = 1), no prefetch beyond
        // what the handlers hold (PrefetchCount = 0), and a 60s lock.
        Assert.Equal(1, opened[0].PrefetchCount);
        Assert.Equal(TimeSpan.FromSeconds(60), opened[0].LockTtl);
        Assert.True(opened[0].AllowCompetingConsumers);
        // As Service Bus's processor, only messages in a handler are renewed, for up to 5 minutes.
        Assert.True(opened[0].RenewOnlyStarted);
        Assert.Equal(TimeSpan.FromMinutes(5), opened[0].MaxAutoLockRenewalDuration);
    }

    [Fact]
    public async Task Handler_IsReportedStartedBeforeItRuns_ThenAcks()
    {
        var stream = new FakeStream();
        var (client, _) = ClientOver(stream);
        var startedBeforeHandler = new List<string>();
        var consumer = Consumer(client.Object, new QueueConsumerOptions(), (_, _) =>
        {
            startedBeforeHandler.AddRange(stream.Started);
            return Task.CompletedTask;
        });

        await consumer.StartAsync();
        stream.Deliver("L1");
        await WaitUntilAsync(() => stream.Settled.Any(s => s.Action == "ack"));
        await consumer.StopAsync();

        Assert.Equal(new[] { "L1" }, startedBeforeHandler);
        Assert.Equal(new[] { ("ack", "L1") }, stream.Settled);
    }

    [Theory]
    [InlineData(10, null, 10)]   // the window defaults to the handler count: nothing waits locked
    [InlineData(0, null, 100)]   // unlimited handlers keep the old window of 100
    [InlineData(2, 20, 20)]      // an explicit window is honoured: extra messages are prefetched
    public async Task Window_DefaultsToTheHandlerCount(int handlers, int? maxActiveMessages, int expectedPrefetch)
    {
        var stream = new FakeStream();
        var (client, opened) = ClientOver(stream);
        var consumer = Consumer(client.Object,
            new QueueConsumerOptions { MaxConcurrentHandlers = handlers, MaxActiveMessages = maxActiveMessages },
            (_, _) => Task.CompletedTask);

        await consumer.StartAsync();
        await WaitUntilAsync(() => opened.Count == 1);
        await consumer.StopAsync();

        Assert.Equal(expectedPrefetch, opened[0].PrefetchCount);
    }

    [Fact]
    public async Task HandlerSuccess_Acks_AndTheContextCarriesTheDelivery()
    {
        var stream = new FakeStream();
        var (client, _) = ClientOver(stream);
        var contexts = new ConcurrentBag<QueueMessageContext>();
        var consumer = Consumer(client.Object, new QueueConsumerOptions(), (ctx, _) => { contexts.Add(ctx); return Task.CompletedTask; });

        await consumer.StartAsync();
        stream.Deliver("L1", deliveryCount: 3);
        await WaitUntilAsync(() => stream.Settled.Count == 1);
        await consumer.StopAsync();

        Assert.Equal(("ack", "L1"), Assert.Single(stream.Settled));
        var ctx = Assert.Single(contexts);
        Assert.Equal("q", ctx.QueueId);
        Assert.Equal("L1", ctx.LockId);
        Assert.Equal(3, ctx.DeliveryCount);
        Assert.Equal(1, ctx.DecodeJson<JsonElement>().GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task TheContextCarriesTheMessagesExpiry()
    {
        var stream = new FakeStream();
        var (client, _) = ClientOver(stream);
        var contexts = new ConcurrentBag<QueueMessageContext>();
        var consumer = Consumer(client.Object, new QueueConsumerOptions(), (ctx, _) => { contexts.Add(ctx); return Task.CompletedTask; });

        await consumer.StartAsync();
        stream.Deliver("L1", expiryAt: 1_800_003_600, expiryTtlSeconds: 3600, originalExpiryTtlSeconds: 600);
        await WaitUntilAsync(() => stream.Settled.Count == 1);
        await consumer.StopAsync();

        var ctx = Assert.Single(contexts);
        Assert.Equal(1_800_003_600, ctx.ExpiryAt);
        Assert.Equal(3600, ctx.ExpiryTtlSeconds);
        Assert.Equal(600, ctx.OriginalExpiryTtlSeconds);
    }

    [Fact]
    public async Task HandlerError_NacksByDefault()
    {
        var stream = new FakeStream();
        var (client, _) = ClientOver(stream);
        var consumer = Consumer(client.Object, new QueueConsumerOptions(), (_, _) => throw new InvalidOperationException("boom"));

        await consumer.StartAsync();
        stream.Deliver("L1");
        await WaitUntilAsync(() => stream.Settled.Count == 1);
        await consumer.StopAsync();

        Assert.Equal(("nack", "L1"), Assert.Single(stream.Settled));
    }

    [Fact]
    public async Task HandlerError_DeadLettersWhenConfigured()
    {
        var stream = new FakeStream();
        var (client, _) = ClientOver(stream);
        var consumer = Consumer(client.Object, new QueueConsumerOptions { OnHandlerError = QueueHandlerFailureAction.DeadLetter },
            (_, _) => throw new InvalidOperationException("boom"));

        await consumer.StartAsync();
        stream.Deliver("L1");
        await WaitUntilAsync(() => stream.Settled.Count == 1);
        await consumer.StopAsync();

        Assert.Equal(("deadletter", "L1"), Assert.Single(stream.Settled));
    }

    [Fact]
    public async Task HandlerErrors_PaceNacks_AtMaxRetriableErrorsPerSec()
    {
        var stream = new FakeStream();
        var (client, _) = ClientOver(stream);
        var paced = new ConcurrentQueue<TimeSpan>();
        var consumer = new QueueConsumer(client.Object, "q",
            new QueueConsumerOptions { MaxRetriableErrorsPerSec = 10, StrictOrder = true },
            (_, _) => throw new InvalidOperationException("boom"))
        {
            DelayAsync = (delay, _) => { paced.Enqueue(delay); return Task.CompletedTask; }
        };

        await consumer.StartAsync();
        stream.Deliver("L1");
        stream.Deliver("L2");
        stream.Deliver("L3");
        await WaitUntilAsync(() => stream.Settled.Count == 3);
        await consumer.StopAsync();

        // The first nack goes straight away; each later one waits for its own slot, 100 ms after the
        // previous one (the fake delay doesn't pass time, so the slots stack up).
        var waits = paced.ToList();
        Assert.Equal(2, waits.Count);
        Assert.InRange(waits[0].TotalMilliseconds, 50, 100);
        Assert.InRange(waits[1].TotalMilliseconds, 150, 200);
    }

    [Fact]
    public async Task MaxConcurrentHandlers_IsNeverExceeded()
    {
        var stream = new FakeStream();
        var (client, _) = ClientOver(stream);
        var running = 0;
        var peak = 0;
        var consumer = Consumer(client.Object, new QueueConsumerOptions { MaxConcurrentHandlers = 2 }, async (_, _) =>
        {
            var now = Interlocked.Increment(ref running);
            InterlockedMax(ref peak, now);
            await Task.Delay(30);
            Interlocked.Decrement(ref running);
        });

        await consumer.StartAsync();
        for (var i = 0; i < 8; i++)
        {
            stream.Deliver($"L{i}");
        }
        await WaitUntilAsync(() => stream.Settled.Count == 8);
        await consumer.StopAsync();

        Assert.Equal(2, peak);
    }

    [Fact]
    public async Task StrictOrder_OpensAWindowOfOne_WithoutCompetingConsumers_AndHandlesOneAtATime()
    {
        var stream = new FakeStream();
        var (client, opened) = ClientOver(stream);
        var running = 0;
        var peak = 0;
        var consumer = Consumer(client.Object, new QueueConsumerOptions { StrictOrder = true }, async (_, _) =>
        {
            InterlockedMax(ref peak, Interlocked.Increment(ref running));
            await Task.Delay(10);
            Interlocked.Decrement(ref running);
        });

        await consumer.StartAsync();
        for (var i = 0; i < 4; i++)
        {
            stream.Deliver($"L{i}");
        }
        await WaitUntilAsync(() => stream.Settled.Count == 4);
        await consumer.StopAsync();

        Assert.Equal(1, opened[0].PrefetchCount);
        Assert.False(opened[0].AllowCompetingConsumers);
        Assert.Equal(1, peak);
        Assert.Equal(["L0", "L1", "L2", "L3"], stream.Settled.Select(s => s.LockId));
    }

    [Fact]
    public async Task Stop_LetsTheRunningHandlerFinishAndAck_BeforeClosingTheStream_AndStartsNoMore()
    {
        var stream = new FakeStream();
        var (client, _) = ClientOver(stream);
        var started = new ConcurrentQueue<string>();
        var release = new TaskCompletionSource();
        var consumer = Consumer(client.Object, new QueueConsumerOptions { MaxConcurrentHandlers = 1 }, async (ctx, _) =>
        {
            started.Enqueue(ctx.LockId);
            await release.Task;
        });

        await consumer.StartAsync();
        stream.Deliver("L1");
        stream.Deliver("L2"); // prefetched; waits for the one handler slot
        await WaitUntilAsync(() => started.Count == 1);

        var stopping = consumer.StopAsync();
        await Task.Delay(50);
        Assert.False(stream.Closed.Task.IsCompleted, "the stream must stay open while a handler runs");
        release.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(["L1"], started);
        Assert.Equal(("ack", "L1"), Assert.Single(stream.Settled));
        Assert.True(stream.Closed.Task.IsCompleted);
    }

    [Fact]
    public async Task Stop_CancelsHandlersOnceTheDrainTimeoutRunsOut()
    {
        var stream = new FakeStream();
        var (client, _) = ClientOver(stream);
        var cancelled = new TaskCompletionSource();
        var consumer = Consumer(client.Object, new QueueConsumerOptions { DrainTimeout = TimeSpan.FromMilliseconds(100) }, async (_, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                cancelled.TrySetResult();
            }
        });

        await consumer.StartAsync();
        stream.Deliver("L1");
        await Task.Delay(50);
        await consumer.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));

        Assert.True(cancelled.Task.IsCompleted);
        Assert.Empty(stream.Settled); // left unsettled: the server returns it when the stream closes
    }

    [Fact]
    public async Task LockLost_CancelsOnlyThatHandler_SaysWhy_AndLeavesItsMessageUnsettled()
    {
        var stream = new FakeStream();
        var (client, opened) = ClientOver(stream);
        var contexts = new ConcurrentDictionary<string, QueueMessageContext>();
        var cancelled = new ConcurrentQueue<string>();
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumer = Consumer(client.Object, new QueueConsumerOptions { MaxConcurrentHandlers = 2 }, async (ctx, ct) =>
        {
            contexts[ctx.LockId] = ctx;
            try
            {
                await finish.Task.WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                cancelled.Enqueue(ctx.LockId);
                throw;
            }
        });

        await consumer.StartAsync();
        stream.Deliver("L1");
        stream.Deliver("L2");
        await WaitUntilAsync(() => contexts.Count == 2);
        Assert.Null(contexts["L1"].LockLostReason);
        opened[0].OnLockLost!("L1", "RENEWAL_LIMIT");
        await WaitUntilAsync(() => !cancelled.IsEmpty);
        finish.SetResult();
        await WaitUntilAsync(() => !stream.Settled.IsEmpty);
        await consumer.StopAsync();

        Assert.Equal(["L1"], cancelled);
        Assert.Equal("RENEWAL_LIMIT", contexts["L1"].LockLostReason);
        Assert.Null(contexts["L2"].LockLostReason);
        Assert.Equal([("ack", "L2")], stream.Settled); // a cancelled handler's message isn't nacked
    }

    [Fact]
    public async Task LockLost_WhileWaitingForAHandler_IsNeverStarted()
    {
        var stream = new FakeStream();
        var (client, opened) = ClientOver(stream);
        var handled = new ConcurrentQueue<string>();
        var finishFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumer = Consumer(client.Object, new QueueConsumerOptions { MaxConcurrentHandlers = 1, MaxActiveMessages = 3 }, async (ctx, _) =>
        {
            handled.Enqueue(ctx.LockId);
            if (ctx.LockId == "L1")
            {
                await finishFirst.Task;
            }
        });

        await consumer.StartAsync();
        stream.Deliver("L1");
        stream.Deliver("L2");
        stream.Deliver("L3");
        await WaitUntilAsync(() => stream.Unread == 0); // read while the only handler is busy
        await Task.Delay(50);
        opened[0].OnLockLost!("L2", "NOT_STARTED");
        finishFirst.SetResult();
        await WaitUntilAsync(() => stream.Settled.Count == 2);
        await consumer.StopAsync();

        Assert.Equal(["L1", "L3"], handled);
        Assert.Equal(["L1", "L3"], stream.Started);
    }

    [Fact]
    public async Task LockLost_HandlerThatFinishesAnyway_IsNotSettled()
    {
        var stream = new FakeStream();
        var (client, opened) = ClientOver(stream);
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var consumer = Consumer(client.Object, new QueueConsumerOptions(), async (ctx, _) =>
        {
            if (ctx.LockId == "L1")
            {
                running.SetResult();
                await finish.Task; // ignores its token
            }
        });

        await consumer.StartAsync();
        stream.Deliver("L1");
        await running.Task.WaitAsync(TimeSpan.FromSeconds(2));
        opened[0].OnLockLost!("L1", "LOCK_NOT_FOUND");
        finish.SetResult();
        stream.Deliver("L2");
        await WaitUntilAsync(() => stream.Settled.Any(s => s.LockId == "L2"));
        await consumer.StopAsync();

        Assert.Equal([("ack", "L2")], stream.Settled);
    }

    [Fact]
    public async Task BrokenStream_Reopens_BackingOffUntilADeliveryResetsIt()
    {
        var broken1 = new FakeStream();
        var broken2 = new FakeStream();
        var delivering = new FakeStream();
        var broken3 = new FakeStream();
        var last = new FakeStream();
        broken1.Break();
        broken2.Break();
        delivering.Deliver("L1");
        var (client, opened) = ClientOver(broken1, broken2, delivering, broken3, last);
        var delays = new ConcurrentQueue<TimeSpan>();
        var consumer = new QueueConsumer(client.Object, "q",
            new QueueConsumerOptions { MinBackoffSeconds = 1, MaxBackoffSeconds = 60 },
            (_, _) => Task.CompletedTask)
        {
            DelayAsync = (delay, _) => { delays.Enqueue(delay); return Task.CompletedTask; }
        };

        await consumer.StartAsync();
        await WaitUntilAsync(() => delivering.Settled.Count == 1);
        delivering.Break();
        await WaitUntilAsync(() => opened.Count == 4);
        broken3.Break();
        await WaitUntilAsync(() => opened.Count == 5);
        await consumer.StopAsync();

        Assert.Equal([1, 2, 1, 2], delays.Select(d => d.TotalSeconds));
    }

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while ((current = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, current) != current)
        {
        }
    }
}
