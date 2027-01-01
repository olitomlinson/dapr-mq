using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DaprMQ.Client.Exceptions;
using Moq;

namespace DaprMQ.Client.Tests;

public class SessionQueueConsumerTests
{
    private sealed class RecordingDelivery
    {
        public bool Acked;
        public bool DeadLettered;
        public bool Nacked;
        public SessionDelivery Delivery { get; }

        public RecordingDelivery(string sessionId, string lockId, double? expiryAt = null, int? expiryTtlSeconds = null, int? originalExpiryTtlSeconds = null)
        {
            Delivery = new SessionDelivery
            {
                SessionId = sessionId,
                LockId = lockId,
                Text = "{}",
                Priority = 0,
                LockExpiresAt = 0,
                ExpiryAt = expiryAt,
                ExpiryTtlSeconds = expiryTtlSeconds,
                OriginalExpiryTtlSeconds = originalExpiryTtlSeconds,
                AckAsync = _ => { Acked = true; return Task.CompletedTask; },
                DeadLetterAsync = _ => { DeadLettered = true; return Task.CompletedTask; },
                NackAsync = _ => { Nacked = true; return Task.CompletedTask; }
            };
        }
    }

    private static async IAsyncEnumerable<SessionDelivery> SingleItemThenComplete(SessionDelivery item)
    {
        yield return item;
        await Task.CompletedTask;
    }

    private static async IAsyncEnumerable<SessionDelivery> ThrowingSequence(Exception ex)
    {
        await Task.Yield();
        throw ex;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var sw = Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < timeout)
        {
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task HappyPath_ClaimDeliverHandleAck()
    {
        var recording = new RecordingDelivery("s1", "L1");
        var handlerCalled = new TaskCompletionSource();

        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns(SingleItemThenComplete(recording.Delivery));

        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q", new SessionQueueConsumerOptions { MaxConcurrentSessions = 1 },
            (ctx, _) =>
            {
                Assert.Equal("s1", ctx.SessionId);
                Assert.Equal("L1", ctx.LockId);
                handlerCalled.TrySetResult();
                return Task.CompletedTask;
            });

        await consumer.StartAsync();
        await handlerCalled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await consumer.StopAsync();

        Assert.True(recording.Acked);
        Assert.False(recording.DeadLettered);
    }

    [Fact]
    public async Task TheContextCarriesTheMessagesExpiry()
    {
        var recording = new RecordingDelivery("s1", "L1", expiryAt: 1_800_003_600, expiryTtlSeconds: 3600, originalExpiryTtlSeconds: 600);
        var seen = new TaskCompletionSource<SessionMessageContext>();

        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns(SingleItemThenComplete(recording.Delivery));

        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q", new SessionQueueConsumerOptions { MaxConcurrentSessions = 1 },
            (ctx, _) => { seen.TrySetResult(ctx); return Task.CompletedTask; });

        await consumer.StartAsync();
        var ctx = await seen.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await consumer.StopAsync();

        Assert.Equal(1_800_003_600, ctx.ExpiryAt);
        Assert.Equal(3600, ctx.ExpiryTtlSeconds);
        Assert.Equal(600, ctx.OriginalExpiryTtlSeconds);
    }

    [Fact]
    public async Task NoSessionsAvailable_BacksOffDoublingThenResetsOnClaim()
    {
        var callCount = 0;
        var delays = new List<TimeSpan>();

        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns(() =>
            {
                callCount++;
                return callCount <= 3
                    ? ThrowingSequence(new NoSessionsAvailableException("none"))
                    : SingleItemThenComplete(new RecordingDelivery("s1", "L1").Delivery);
            });

        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q",
            new SessionQueueConsumerOptions { MaxConcurrentSessions = 1, MinBackoffSeconds = 1, MaxBackoffSeconds = 60 },
            (_, _) => Task.CompletedTask)
        {
            DelayAsync = (delay, _) => { delays.Add(delay); return Task.CompletedTask; }
        };

        await consumer.StartAsync();
        await WaitUntilAsync(() => delays.Count >= 3, TimeSpan.FromSeconds(2));
        await consumer.StopAsync();

        Assert.True(delays.Count >= 3, $"expected at least 3 backoff delays, got {delays.Count}");
        Assert.Equal(1, delays[0].TotalSeconds);
        Assert.Equal(2, delays[1].TotalSeconds);
        Assert.Equal(4, delays[2].TotalSeconds);
    }

    [Fact]
    public async Task Backoff_CapsAtMaxBackoffSeconds()
    {
        var delays = new List<TimeSpan>();

        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns(() => ThrowingSequence(new NoSessionsAvailableException("none")));

        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q",
            new SessionQueueConsumerOptions { MaxConcurrentSessions = 1, MinBackoffSeconds = 1, MaxBackoffSeconds = 4 },
            (_, _) => Task.CompletedTask)
        {
            DelayAsync = (delay, _) => { delays.Add(delay); return Task.CompletedTask; }
        };

        await consumer.StartAsync();
        await WaitUntilAsync(() => delays.Count >= 5, TimeSpan.FromSeconds(2));
        await consumer.StopAsync();

        Assert.True(delays.Count >= 5);
        Assert.Equal(1, delays[0].TotalSeconds);
        Assert.Equal(2, delays[1].TotalSeconds);
        Assert.Equal(4, delays[2].TotalSeconds);
        Assert.Equal(4, delays[3].TotalSeconds); // capped
        Assert.Equal(4, delays[4].TotalSeconds);
    }

    [Fact]
    public async Task HandlerException_DefaultAction_DeadLettersMessage()
    {
        var recording = new RecordingDelivery("s1", "L1");
        var deadLettered = new TaskCompletionSource();

        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns(SingleItemThenComplete(recording.Delivery));

        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q",
            new SessionQueueConsumerOptions { MaxConcurrentSessions = 1, OnHandlerException = SessionHandlerFailureAction.DeadLetterMessage },
            (_, _) =>
            {
                deadLettered.TrySetResult();
                throw new InvalidOperationException("handler blew up");
            });

        await consumer.StartAsync();
        await deadLettered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(50); // let the DeadLetterAsync call inside HandleDeliveryAsync land
        await consumer.StopAsync();

        Assert.True(recording.DeadLettered);
        Assert.False(recording.Acked);
    }

    [Fact]
    public async Task HandlerException_NackMessage_NacksInsteadOfDeadLettering()
    {
        var recording = new RecordingDelivery("s1", "L1");
        var handled = new TaskCompletionSource();

        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns(SingleItemThenComplete(recording.Delivery));

        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q",
            new SessionQueueConsumerOptions { MaxConcurrentSessions = 1, OnHandlerException = SessionHandlerFailureAction.NackMessage },
            (_, _) =>
            {
                handled.TrySetResult();
                throw new InvalidOperationException("handler blew up");
            });

        await consumer.StartAsync();
        await handled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(50); // let the NackAsync call inside HandleDeliveryAsync land
        await consumer.StopAsync();

        Assert.True(recording.Nacked);
        Assert.False(recording.DeadLettered);
        Assert.False(recording.Acked);
    }

    [Fact]
    public async Task HandlerException_AbandonSession_DoesNotDeadLetter_AndKeepsSlotAlive()
    {
        var recording = new RecordingDelivery("s1", "L1");
        var handlerRan = new TaskCompletionSource();

        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns(SingleItemThenComplete(recording.Delivery));

        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q",
            new SessionQueueConsumerOptions { MaxConcurrentSessions = 1, OnHandlerException = SessionHandlerFailureAction.AbandonSession },
            (_, _) =>
            {
                handlerRan.TrySetResult();
                throw new InvalidOperationException("handler blew up");
            });

        await consumer.StartAsync();
        await handlerRan.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(50);
        await consumer.StopAsync();

        Assert.False(recording.DeadLettered);
        Assert.False(recording.Acked);
        // The slot must still be alive (not crashed) - re-invoking ConsumeSessionAsync at least
        // once more after the abandoned attempt proves the loop kept going.
        mockClient.Verify(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()),
            Times.AtLeast(2));
    }

    /// <summary>
    /// Like the real stream: hands out the given deliveries, then waits for more; stopping (the
    /// token) hands out nothing further and ends with cancellation.
    /// </summary>
    private static async IAsyncEnumerable<SessionDelivery> DeliverThenWait(
        IEnumerable<SessionDelivery> items, [EnumeratorCancellation] CancellationToken ct)
    {
        foreach (var item in items)
        {
            ct.ThrowIfCancellationRequested();
            yield return item;
        }
        await Task.Delay(Timeout.Infinite, ct);
    }

    private static Mock<IDaprMQClient> ClientStreaming(params SessionDelivery[] items)
    {
        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns((string _, string? _, int _, int _, CancellationToken ct, int _, ConsumeSessionOptions? _) => DeliverThenWait(items, ct));
        return mockClient;
    }

    [Fact]
    public async Task StopAsync_DuringAHandler_LetsItFinishAndAck_BeforeClosingTheStream()
    {
        var recording = new RecordingDelivery("s1", "L1");
        var entered = new TaskCompletionSource();
        var streamClosed = false; // stopped by its token, or by the consumer leaving the loop
        async IAsyncEnumerable<SessionDelivery> Stream([EnumeratorCancellation] CancellationToken ct = default)
        {
            try
            {
                await foreach (var d in DeliverThenWait([recording.Delivery], ct))
                {
                    yield return d;
                }
            }
            finally
            {
                streamClosed = true;
            }
        }
        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns((string _, string? _, int _, int _, CancellationToken ct, int _, ConsumeSessionOptions? _) => Stream(ct));
        bool handlerCancelled = false, streamClosedUnderHandler = false;

        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q", new SessionQueueConsumerOptions { MaxConcurrentSessions = 1 },
            async (_, ct) =>
            {
                entered.TrySetResult();
                await Task.Delay(200);
                handlerCancelled = ct.IsCancellationRequested;
                streamClosedUnderHandler = streamClosed;
            });

        await consumer.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await consumer.StopAsync();

        Assert.False(handlerCancelled);
        Assert.False(streamClosedUnderHandler);
        Assert.True(recording.Acked, "StopAsync returned before the in-flight message was acked");
        Assert.True(streamClosed, "StopAsync returned before the stream closed");
    }

    [Theory]
    [InlineData(SessionHandlerFailureAction.DeadLetterMessage)]
    [InlineData(SessionHandlerFailureAction.NackMessage)]
    public async Task SessionLost_DuringAHandler_CancelsIt_SaysWhy_AndClaimsAgain(SessionHandlerFailureAction onError)
    {
        var first = new RecordingDelivery("s1", "L1");
        var prefetched = new RecordingDelivery("s1", "L2");
        var next = new RecordingDelivery("s2", "L3");
        var handling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lost = new TaskCompletionSource<SessionMessageContext>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handled = new System.Collections.Concurrent.ConcurrentQueue<string>();

        async IAsyncEnumerable<SessionDelivery> LosesItsSession()
        {
            yield return first.Delivery;
            yield return prefetched.Delivery;
            await handling.Task;
            throw new SessionLostException("lease lost");
        }

        async IAsyncEnumerable<SessionDelivery> StaysOpen([EnumeratorCancellation] CancellationToken ct = default)
        {
            yield return next.Delivery;
            await Task.Delay(Timeout.Infinite, ct);
        }

        var claims = 0;
        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 2, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns((string _, string? _, int _, int _, CancellationToken ct, int _, ConsumeSessionOptions? _) =>
                Interlocked.Increment(ref claims) == 1 ? LosesItsSession() : StaysOpen(ct));

        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q",
            new SessionQueueConsumerOptions { MaxConcurrentSessions = 1, PrefetchCount = 2, OnHandlerException = onError },
            async (ctx, ct) =>
            {
                handled.Enqueue(ctx.LockId);
                if (ctx.LockId != "L1")
                {
                    return;
                }
                Assert.Null(ctx.LockLostReason);
                handling.SetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException)
                {
                    lost.SetResult(ctx);
                    throw;
                }
            });

        await consumer.StartAsync();
        try
        {
            var context = await lost.Task.WaitAsync(TimeSpan.FromSeconds(2));
            await WaitUntilAsync(() => next.Acked, TimeSpan.FromSeconds(2));

            Assert.Equal("SESSION_LOST", context.LockLostReason);
            Assert.Equal(["L1", "L3"], handled); // the prefetched message went with its session
            Assert.True(next.Acked);
            Assert.False(first.Acked || first.Nacked || first.DeadLettered);
        }
        finally
        {
            await consumer.StopAsync(new CancellationToken(true));
        }
    }

    [Fact]
    public async Task StopAsync_PastTheDrainTimeout_CancelsTheHandler()
    {
        var recording = new RecordingDelivery("s1", "L1");
        var entered = new TaskCompletionSource();
        var handlerCancelled = false;
        var consumer = new SessionQueueConsumer(
            ClientStreaming(recording.Delivery).Object, "q",
            new SessionQueueConsumerOptions { MaxConcurrentSessions = 1, DrainTimeout = TimeSpan.FromMilliseconds(100) },
            async (_, ct) =>
            {
                entered.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                finally
                {
                    handlerCancelled = ct.IsCancellationRequested;
                }
            });

        await consumer.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var sw = Stopwatch.StartNew();
        await consumer.StopAsync();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"StopAsync took {sw.Elapsed}");
        Assert.True(handlerCancelled);
        Assert.False(recording.Acked);
        Assert.False(recording.DeadLettered);
    }

    [Fact]
    public async Task StopAsync_WhileIdle_ClosesTheStreamPromptly()
    {
        var opened = new TaskCompletionSource<CancellationToken>();
        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns((string _, string? _, int _, int _, CancellationToken ct, int _, ConsumeSessionOptions? _) =>
            {
                opened.TrySetResult(ct);
                return DeliverThenWait([], ct);
            });
        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q", new SessionQueueConsumerOptions { MaxConcurrentSessions = 1 }, (_, _) => Task.CompletedTask);

        await consumer.StartAsync();
        var streamToken = await opened.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var sw = Stopwatch.StartNew();
        await consumer.StopAsync();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1), $"StopAsync took {sw.Elapsed}");
        Assert.True(streamToken.IsCancellationRequested);
    }

    [Fact]
    public async Task StopAsync_DuringAHandler_DoesNotStartAPrefetchedMessage()
    {
        var first = new RecordingDelivery("s1", "L1");
        var second = new RecordingDelivery("s1", "L2");
        var entered = new TaskCompletionSource();
        var handled = new List<string>();
        var consumer = new SessionQueueConsumer(
            ClientStreaming(first.Delivery, second.Delivery).Object, "q",
            new SessionQueueConsumerOptions { MaxConcurrentSessions = 1, PrefetchCount = 2 },
            async (ctx, _) =>
            {
                handled.Add(ctx.LockId);
                entered.TrySetResult();
                await Task.Delay(100);
            });

        await consumer.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await consumer.StopAsync();

        Assert.Equal(["L1"], handled);
        Assert.True(first.Acked);
        Assert.False(second.Acked);
    }

    [Fact]
    public async Task StopAsync_DrainsGracefully_NoException()
    {
        var mockClient = new Mock<IDaprMQClient>();
        mockClient
            .Setup(c => c.ConsumeSessionAsync("q", null, 30, 1, It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns(() => ThrowingSequence(new NoSessionsAvailableException("none")));

        var consumer = new SessionQueueConsumer(
            mockClient.Object, "q", new SessionQueueConsumerOptions { MaxConcurrentSessions = 2 },
            (_, _) => Task.CompletedTask)
        {
            DelayAsync = (_, _) => Task.CompletedTask
        };

        await consumer.StartAsync();
        await Task.Delay(20);
        await consumer.StopAsync();
        await consumer.DisposeAsync();
    }

    [Fact]
    public void Constructor_TargetSessionIdWithoutSingleSlot_Throws()
    {
        var mockClient = new Mock<IDaprMQClient>();

        Assert.Throws<ArgumentException>(() => new SessionQueueConsumer(
            mockClient.Object, "q",
            new SessionQueueConsumerOptions { TargetSessionId = "s1", MaxConcurrentSessions = 2 },
            (_, _) => Task.CompletedTask));
    }

    // --- Resuming a session on another stream ---

    /// <summary>
    /// A client whose nth ConsumeSession stream runs <paramref name="streams"/>[n], assigned session s1 with token T.
    /// Resumed deliveries are yielded again first, as the real client does, and settles are recorded by stream.
    /// </summary>
    private sealed class ScriptedClient
    {
        public delegate IAsyncEnumerable<SessionDelivery> Script(ConsumeSessionOptions options, CancellationToken ct);

        private readonly ConcurrentQueue<Script> _streams = new();
        public readonly ConcurrentQueue<(string? SessionId, ConsumeSessionOptions Options)> Opened = new();
        public readonly ConcurrentQueue<string> Settles = new();
        public Mock<IDaprMQClient> Mock { get; } = new();

        public ScriptedClient(params Script[] streams)
        {
            foreach (var stream in streams)
            {
                _streams.Enqueue(stream);
            }
            Mock.Setup(c => c.ConsumeSessionAsync("q", It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
                .Returns((string _, string? sessionId, int _, int _, CancellationToken ct, int _, ConsumeSessionOptions? options) => RunAsync(sessionId, options!, ct));
        }

        private async IAsyncEnumerable<SessionDelivery> RunAsync(string? sessionId, ConsumeSessionOptions options, [EnumeratorCancellation] CancellationToken ct)
        {
            Opened.Enqueue((sessionId, options));
            var n = Opened.Count;
            if (!_streams.TryDequeue(out var script))
            {
                throw new NoSessionsAvailableException("none");
            }
            options.OnAssigned!("s1", "T");
            foreach (var held in options.Resume?.Held ?? [])
            {
                yield return Delivery(held.LockId, n);
            }
            await foreach (var delivery in script(options, ct))
            {
                yield return Delivery(delivery.LockId, n);
            }
        }

        private SessionDelivery Delivery(string lockId, int stream)
        {
            Task Record(string how)
            {
                Settles.Enqueue($"{how} {lockId} on {stream}");
                return Task.CompletedTask;
            }
            return new SessionDelivery
            {
                SessionId = "s1", LockId = lockId, Text = "{}", Priority = 0, LockExpiresAt = 0,
                AckAsync = _ => Record("ack"), NackAsync = _ => Record("nack"), DeadLetterAsync = _ => Record("dead-letter")
            };
        }
    }

    private static SessionDelivery Item(string lockId) => new RecordingDelivery("s1", lockId).Delivery;

    /// <summary>Delivers the items, then breaks (or, for a server shutting down, just ends) once told.</summary>
    private static ScriptedClient.Script DeliverThenEnd(Task when, Exception? error, params string[] lockIds)
    {
        return Run;
        async IAsyncEnumerable<SessionDelivery> Run(ConsumeSessionOptions options, [EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var lockId in lockIds)
            {
                yield return Item(lockId);
            }
            await when.WaitAsync(ct);
            if (error != null)
            {
                throw error;
            }
        }
    }

    private static ScriptedClient.Script StaysOpen(params string[] lockIds) => (_, ct) => DeliverThenWait(lockIds.Select(Item), ct);

    private static SessionQueueConsumer ConsumerOf(ScriptedClient client, Func<SessionMessageContext, CancellationToken, Task> handler,
        int prefetchCount = 2, int leaseSeconds = 30) =>
        new(client.Mock.Object, "q", new SessionQueueConsumerOptions { MaxConcurrentSessions = 1, PrefetchCount = prefetchCount, LeaseSeconds = leaseSeconds }, handler)
        {
            DelayAsync = (_, ct) => Task.Delay(10, ct)
        };

    [Theory]
    [InlineData(true)] // the connection broke
    [InlineData(false)] // the server is shutting down
    public async Task StreamEndsUnderAHandler_ItCarriesOn_AndSettlesOnTheStreamThatResumedTheSession(bool broke)
    {
        var end = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        var client = new ScriptedClient(DeliverThenEnd(end.Task, broke ? new IOException("reset") : null, "L1", "L2"), StaysOpen("L3"));
        var contexts = new ConcurrentQueue<SessionMessageContext>();
        await using var consumer = ConsumerOf(client, async (ctx, ct) =>
        {
            contexts.Enqueue(ctx);
            if (ctx.LockId == "L1")
            {
                await finish.Task.WaitAsync(ct);
            }
        });
        await consumer.StartAsync();
        await WaitUntilAsync(() => contexts.Count == 1, TimeSpan.FromSeconds(2));

        end.SetResult();
        await WaitUntilAsync(() => client.Opened.Count == 2, TimeSpan.FromSeconds(2));
        finish.SetResult();
        await WaitUntilAsync(() => client.Settles.Count == 3, TimeSpan.FromSeconds(2));
        await consumer.StopAsync();

        Assert.Equal(["ack L1 on 2", "ack L2 on 2", "ack L3 on 2"], client.Settles);
        Assert.Null(client.Opened.First().Options.Resume);
        var (sessionId, resumed) = client.Opened.ElementAt(1);
        Assert.Equal(("s1", "T"), (sessionId, resumed.Resume!.Token));
        Assert.Equal(["L1", "L2"], resumed.Resume.Held.Select(d => d.LockId));
        Assert.Equal(["L1", "L2", "L3"], contexts.Select(c => c.LockId)); // in order, once each
        Assert.All(contexts, c => Assert.Null(c.LockLostReason));
    }

    [Fact]
    public async Task HandlerFinishesWhileDisconnected_ItsAckIsSentOnTheNextStream_AndNothingElseStartsUntilThen()
    {
        var end = new TaskCompletionSource();
        var reconnect = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        var client = new ScriptedClient(DeliverThenEnd(end.Task, new IOException("reset"), "L1", "L2"), StaysOpen());
        var handled = new ConcurrentQueue<string>();
        await using var consumer = new SessionQueueConsumer(client.Mock.Object, "q",
            new SessionQueueConsumerOptions { MaxConcurrentSessions = 1, PrefetchCount = 2 },
            async (ctx, _) =>
            {
                handled.Enqueue(ctx.LockId);
                await finish.Task;
            })
        {
            DelayAsync = (_, _) => reconnect.Task
        };
        await consumer.StartAsync();
        await WaitUntilAsync(() => handled.Count == 1, TimeSpan.FromSeconds(2));
        end.SetResult();
        await Task.Delay(50);

        finish.SetResult();
        await Task.Delay(100);
        Assert.Equal(["L1"], handled);
        Assert.Empty(client.Settles);

        reconnect.SetResult();
        await WaitUntilAsync(() => client.Settles.Count == 2, TimeSpan.FromSeconds(2));
        await consumer.StopAsync();
        Assert.Equal(["ack L1 on 2", "ack L2 on 2"], client.Settles);
    }

    [Fact]
    public async Task AckSentJustBeforeTheBreak_IsSentAgain_AsItMayNotHaveArrived()
    {
        var end = new TaskCompletionSource();
        var client = new ScriptedClient(DeliverThenEnd(end.Task, new IOException("reset"), "L1"), StaysOpen());
        await using var consumer = ConsumerOf(client, (_, _) => Task.CompletedTask);
        await consumer.StartAsync();
        await WaitUntilAsync(() => client.Settles.Count == 1, TimeSpan.FromSeconds(2));

        end.SetResult();
        await WaitUntilAsync(() => client.Settles.Count == 2, TimeSpan.FromSeconds(2));

        Assert.Equal(["ack L1 on 1", "ack L1 on 2"], client.Settles);
        // The server says it was settled already; that's no reason to let go of the session.
        client.Opened.Last().Options.OnSettleFailed!("L1", new LockNotFoundException("gone"));
        await Task.Delay(50);
        Assert.Equal(2, client.Opened.Count);
    }

    [Fact]
    public async Task NotReconnectedWithinTheLease_CancelsTheHandler_AndClaimsAnew()
    {
        var client = new ScriptedClient(DeliverThenEnd(Task.CompletedTask, new IOException("reset"), "L1"));
        var lost = new TaskCompletionSource<string?>();
        var opened = 0;
        client.Mock.Setup(c => c.ConsumeSessionAsync("q", "s1", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>(), It.IsAny<int>(), It.IsAny<ConsumeSessionOptions?>()))
            .Returns(() =>
            {
                Interlocked.Increment(ref opened);
                return ThrowingSequence(new IOException("refused"));
            });
        await using var consumer = ConsumerOf(client, async (ctx, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                lost.TrySetResult(ctx.LockLostReason);
            }
        }, leaseSeconds: 1);

        await consumer.StartAsync();

        Assert.Equal("STREAM_LOST", await lost.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(opened > 1, "it should have kept trying to resume until then");
        await WaitUntilAsync(() => client.Opened.Count > 1, TimeSpan.FromSeconds(2));
        var next = client.Opened.ElementAt(1);
        Assert.Null(next.SessionId); // any session
        Assert.Null(next.Options.Resume);
    }

    [Fact]
    public async Task SessionLostWhileResuming_TellsTheHandler_AndClaimsAnew()
    {
        static async IAsyncEnumerable<SessionDelivery> Lost(ConsumeSessionOptions _, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            foreach (var none in Array.Empty<SessionDelivery>())
            {
                yield return none;
            }
            throw new SessionLostException("lease ran out");
        }
        var client = new ScriptedClient(DeliverThenEnd(Task.CompletedTask, new IOException("reset"), "L1"), Lost);
        var lost = new TaskCompletionSource<string?>();
        await using var consumer = ConsumerOf(client, async (ctx, ct) =>
        {
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally
            {
                lost.TrySetResult(ctx.LockLostReason);
            }
        });

        await consumer.StartAsync();

        Assert.Equal("SESSION_LOST", await lost.Task.WaitAsync(TimeSpan.FromSeconds(2)));
        await WaitUntilAsync(() => client.Opened.Count > 2, TimeSpan.FromSeconds(2));
        Assert.Null(client.Opened.ElementAt(2).SessionId);
        Assert.Empty(client.Settles);
    }

    [Fact]
    public async Task StopAsync_WhileDisconnected_StillAcksThroughTheNextStream()
    {
        var end = new TaskCompletionSource();
        var finish = new TaskCompletionSource();
        var started = new TaskCompletionSource();
        var client = new ScriptedClient(DeliverThenEnd(end.Task, new IOException("reset"), "L1", "L2"), StaysOpen());
        await using var consumer = ConsumerOf(client, async (_, ct) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(ct);
        });
        await consumer.StartAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(2));

        var stopping = consumer.StopAsync();
        end.SetResult();
        await WaitUntilAsync(() => client.Opened.Count == 2, TimeSpan.FromSeconds(2));
        var stop = client.Opened.Last().Options.Stopping!;
        Assert.True(stop.Token.IsCancellationRequested);
        Assert.Equal(["L1"], stop.RunningLockIds()); // L2 is the server's to return
        finish.SetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(["ack L1 on 2"], client.Settles);
    }

    [Fact]
    public async Task SettleRejected_LetsTheSessionGo_SoTheItemIsDeliveredAgainInOrder()
    {
        var client = new ScriptedClient(StaysOpen("L1"));
        await using var consumer = ConsumerOf(client, (_, _) => Task.CompletedTask);
        await consumer.StartAsync();
        await WaitUntilAsync(() => client.Settles.Count == 1, TimeSpan.FromSeconds(2));

        client.Opened.First().Options.OnSettleFailed!("L1", new DaprMQException("dead-letter queue unreachable", "DLQ_ENQUEUE_FAILED"));

        await WaitUntilAsync(() => client.Opened.Count > 1, TimeSpan.FromSeconds(2));
        Assert.Null(client.Opened.ElementAt(1).Options.Resume);
    }
}
