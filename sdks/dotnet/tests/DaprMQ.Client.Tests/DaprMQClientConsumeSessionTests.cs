using DaprMQ.ApiServer.Grpc;
using DaprMQ.Client.Exceptions;
using Grpc.Core;
using Moq;

namespace DaprMQ.Client.Tests;

public class DaprMQClientConsumeSessionTests
{
    private static (DaprMQClient client, FakeClientStreamWriter<ConsumeSessionRequest> requests, FakeAsyncStreamReader<ConsumeSessionResponse> responses)
        CreateClientWithFakeStream()
    {
        var requestWriter = new FakeClientStreamWriter<ConsumeSessionRequest>();
        var responseReader = new FakeAsyncStreamReader<ConsumeSessionResponse>();

        var call = new AsyncDuplexStreamingCall<ConsumeSessionRequest, ConsumeSessionResponse>(
            requestWriter,
            responseReader,
            Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess,
            () => new Metadata(),
            () => { });

        var mockInvoker = new Mock<CallInvoker>();
        mockInvoker
            .Setup(i => i.AsyncDuplexStreamingCall(
                It.IsAny<Method<ConsumeSessionRequest, ConsumeSessionResponse>>(),
                It.IsAny<string>(),
                It.IsAny<CallOptions>()))
            .Returns(call);

        var grpcClient = new global::DaprMQ.ApiServer.Grpc.DaprMQ.DaprMQClient(mockInvoker.Object);
        var client = new DaprMQClient(new HttpClient(), grpcClient);

        return (client, requestWriter, responseReader);
    }

    [Fact]
    public async Task ConsumeSessionAsync_DeliveriesCarryTheirExpiry()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        responses.Add(new ConsumeSessionResponse { SessionAssigned = new SessionAssigned { SessionId = "s1", LeaseExpiresAt = 1.0 } });
        responses.Add(new ConsumeSessionResponse
        {
            Delivered = new SessionDelivered
            {
                LockId = "L1", Payload = "{}", Priority = 0, LockExpiresAt = 123.0,
                ExpiryAt = 1_800_003_600, ExpiryTtlSeconds = 3600, OriginalExpiryTtlSeconds = 600
            }
        });
        responses.Add(new ConsumeSessionResponse { Delivered = new SessionDelivered { LockId = "L2", Payload = "{}" } });
        responses.Complete();

        var deliveries = new List<SessionDelivery>();
        await foreach (var delivery in client.ConsumeSessionAsync("q", null, 30, 10))
        {
            deliveries.Add(delivery);
        }

        Assert.Equal(1_800_003_600, deliveries[0].ExpiryAt);
        Assert.Equal(3600, deliveries[0].ExpiryTtlSeconds);
        Assert.Equal(600, deliveries[0].OriginalExpiryTtlSeconds);
        Assert.Null(deliveries[1].ExpiryAt);
        Assert.Null(deliveries[1].ExpiryTtlSeconds);
        Assert.Null(deliveries[1].OriginalExpiryTtlSeconds);
    }

    [Fact]
    public async Task ConsumeSessionAsync_YieldsDeliveredItem_AndAckWritesAckFrame()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();

        responses.Add(new ConsumeSessionResponse
        {
            SessionAssigned = new SessionAssigned { SessionId = "order-42", LeaseExpiresAt = 1780000200.0 }
        });
        responses.Add(new ConsumeSessionResponse
        {
            Delivered = new SessionDelivered { LockId = "L1", Payload = "{\"task\":\"x\"}", Priority = 0, LockExpiresAt = 123.0 }
        });
        responses.Complete();

        var deliveries = new List<SessionDelivery>();
        await foreach (var delivery in client.ConsumeSessionAsync("q", null, 30, 10))
        {
            deliveries.Add(delivery);
            await delivery.AckAsync(CancellationToken.None);
        }

        Assert.Single(deliveries);
        Assert.Equal("order-42", deliveries[0].SessionId);
        Assert.Equal("L1", deliveries[0].LockId);

        var written = requests.WrittenSoFar;
        Assert.Equal(2, written.Count); // Start, then Ack
        Assert.NotNull(written[0].Start);
        Assert.Equal("L1", written[1].Ack.LockId);
    }

    [Fact]
    public async Task ConsumeSessionAsync_ErrorFrame_ThrowsMappedException()
    {
        var (client, _, responses) = CreateClientWithFakeStream();

        responses.Add(new ConsumeSessionResponse
        {
            Error = new SessionError { ErrorCode = "NO_SESSIONS_AVAILABLE", Message = "none free" }
        });
        responses.Complete();

        await Assert.ThrowsAsync<NoSessionsAvailableException>(async () =>
        {
            await foreach (var _ in client.ConsumeSessionAsync("q", null, 30, 10)) { }
        });
    }

    [Fact]
    public async Task ConsumeSessionAsync_SessionLostFrame_ThrowsSessionLostException()
    {
        var (client, _, responses) = CreateClientWithFakeStream();

        responses.Add(new ConsumeSessionResponse
        {
            SessionAssigned = new SessionAssigned { SessionId = "order-42", LeaseExpiresAt = 1780000200.0 }
        });
        responses.Add(new ConsumeSessionResponse
        {
            SessionLost = new SessionLost { Message = "lease lost" }
        });
        responses.Complete();

        await Assert.ThrowsAsync<SessionLostException>(async () =>
        {
            await foreach (var _ in client.ConsumeSessionAsync("q", null, 30, 10)) { }
        });
    }

    [Fact]
    public async Task ConsumeSessionAsync_SessionLostFrame_ThrowsWithoutWaitingForTheServerToFinish()
    {
        // The server releases the session before it ends the call, which can be slow just when leases
        // are lapsing. Nothing sent on a lost session can still be applied, so there's nothing to wait for.
        var responses = new LostThenOpenReader();
        var client = ClientFor(new AsyncDuplexStreamingCall<ConsumeSessionRequest, ConsumeSessionResponse>(
            new FakeClientStreamWriter<ConsumeSessionRequest>(), responses, Task.FromResult(new Metadata()),
            () => Status.DefaultSuccess, () => new Metadata(), () => { }));

        await Assert.ThrowsAsync<SessionLostException>(async () =>
        {
            await foreach (var _ in client.ConsumeSessionAsync("q", null, 30, 10)) { }
        });

        Assert.False(responses.WaitedForTheServer, "The SDK waited for the server to end a lost session's call");
    }

    /// <summary>Reads SessionLost, then nothing: the server hasn't ended the call.</summary>
    private sealed class LostThenOpenReader : IAsyncStreamReader<ConsumeSessionResponse>
    {
        private bool _read;

        public bool WaitedForTheServer { get; private set; }
        public ConsumeSessionResponse Current { get; } = new() { SessionLost = new SessionLost { Message = "lease lost" } };

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (!_read)
            {
                return _read = true;
            }
            WaitedForTheServer |= !cancellationToken.IsCancellationRequested;
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return false;
        }
    }

    [Fact]
    public async Task ConsumeSessionAsync_SessionDrainedFrame_EndsEnumerationWithoutException()
    {
        var (client, _, responses) = CreateClientWithFakeStream();

        responses.Add(new ConsumeSessionResponse
        {
            SessionAssigned = new SessionAssigned { SessionId = "order-42", LeaseExpiresAt = 1780000200.0 }
        });
        responses.Add(new ConsumeSessionResponse
        {
            SessionDrained = new SessionDrained { SessionId = "order-42" }
        });
        responses.Complete();

        var deliveries = new List<SessionDelivery>();
        await foreach (var delivery in client.ConsumeSessionAsync("q", null, 30, 10))
        {
            deliveries.Add(delivery);
        }

        Assert.Empty(deliveries);
    }

    [Fact]
    public async Task ConsumeSessionAsync_ForwardsIdleTimeoutOnStartFrame()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Complete();

        await foreach (var _ in client.ConsumeSessionAsync("q", null, 30, 10, sessionIdleTimeoutSeconds: 5)) { }

        var start = requests.WrittenSoFar[0].Start;
        Assert.Equal(5, start.SessionIdleTimeoutSeconds);
    }

    [Fact]
    public async Task ConsumeSessionAsync_DeadLetterAsync_WritesDeadLetterFrame()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();

        responses.Add(new ConsumeSessionResponse { SessionAssigned = new SessionAssigned { SessionId = "s1", LeaseExpiresAt = 1.0 } });
        responses.Add(new ConsumeSessionResponse
        {
            Delivered = new SessionDelivered { LockId = "L2", Payload = "{}", Priority = 1, LockExpiresAt = 1.0 }
        });
        responses.Complete();

        await foreach (var delivery in client.ConsumeSessionAsync("q", "s1", 30, 10))
        {
            await delivery.DeadLetterAsync(CancellationToken.None);
        }

        var written = requests.WrittenSoFar;
        Assert.Equal("L2", written[1].DeadLetter.LockId);
    }

    [Fact]
    public async Task ConsumeSessionAsync_NackAsync_WritesNackFrame()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();

        responses.Add(new ConsumeSessionResponse { SessionAssigned = new SessionAssigned { SessionId = "s1", LeaseExpiresAt = 1.0 } });
        responses.Add(new ConsumeSessionResponse
        {
            Delivered = new SessionDelivered { LockId = "L3", Payload = "{}", Priority = 1, LockExpiresAt = 1.0 }
        });
        responses.Complete();

        await foreach (var delivery in client.ConsumeSessionAsync("q", "s1", 30, 10))
        {
            await delivery.NackAsync(CancellationToken.None);
        }

        var written = requests.WrittenSoFar;
        Assert.Equal("L3", written[1].Nack.LockId);
    }

    /// <summary>
    /// A fake ConsumeSession call whose server, like the real one, ends its response stream only
    /// after it sees the client half-close - and takes a little while to do it (applying the acks it
    /// was sent, releasing the session). Records whether the SDK disposed (= cancelled) the call
    /// before that.
    /// </summary>
    private sealed class FinishingServerHarness
    {
        public readonly HalfCloseAwareWriter Requests = new();
        public readonly FakeAsyncStreamReader<ConsumeSessionResponse> Responses = new();
        public bool CancelledBeforeServerFinished;
        private bool _serverFinished;

        public DaprMQClient CreateClient()
        {
            _ = Task.Run(async () =>
            {
                await Requests.HalfClosed;
                await Task.Delay(100);
                _serverFinished = true;
                Responses.Complete();
            });

            var call = new AsyncDuplexStreamingCall<ConsumeSessionRequest, ConsumeSessionResponse>(
                Requests,
                Responses,
                Task.FromResult(new Metadata()),
                () => Status.DefaultSuccess,
                () => new Metadata(),
                () => CancelledBeforeServerFinished |= !_serverFinished); // disposing a live call cancels it

            var mockInvoker = new Mock<CallInvoker>();
            mockInvoker
                .Setup(i => i.AsyncDuplexStreamingCall(
                    It.IsAny<Method<ConsumeSessionRequest, ConsumeSessionResponse>>(),
                    It.IsAny<string>(),
                    It.IsAny<CallOptions>()))
                .Returns(call);
            return new DaprMQClient(new HttpClient(), new global::DaprMQ.ApiServer.Grpc.DaprMQ.DaprMQClient(mockInvoker.Object));
        }

        public void Deliver(string lockId) => Responses.Add(new ConsumeSessionResponse
        {
            Delivered = new SessionDelivered { LockId = lockId, Payload = "{}", Priority = 0, LockExpiresAt = 123.0 }
        });
    }

    /// <summary>
    /// docs/issues/resolved/session-stream-acks-lost-on-disconnect.md: when a consumer stops reading, any Ack
    /// frame it already sent must reach the server. Disposing the call cancels it on the server,
    /// which drops acks it hasn't read yet, so the SDK has to let the server finish first.
    /// </summary>
    [Fact]
    public async Task ConsumeSessionAsync_ConsumerStopsAfterAcking_WaitsForServerToFinishBeforeCancellingTheCall()
    {
        var harness = new FinishingServerHarness();
        var client = harness.CreateClient();
        harness.Deliver("L1");

        await foreach (var delivery in client.ConsumeSessionAsync("q", "s1", 30, 10))
        {
            await delivery.AckAsync(CancellationToken.None);
            break; // consumer shutting down
        }

        Assert.False(harness.CancelledBeforeServerFinished,
            "The SDK cancelled the call before the server finished, so acks the server hadn't read yet are lost");
    }

    /// <summary>
    /// The same, stopped the way SessionQueueConsumer.StopAsync stops: by cancelling the token passed
    /// to ConsumeSessionAsync. The caller still sees cancellation, but only after the server finishes.
    /// </summary>
    [Fact]
    public async Task ConsumeSessionAsync_TokenCancelledAfterAcking_WaitsForServerToFinish_ThenThrowsCancelled()
    {
        var harness = new FinishingServerHarness();
        var client = harness.CreateClient();
        harness.Deliver("L1");
        using var stop = new CancellationTokenSource();

        var consuming = Task.Run(async () =>
        {
            await foreach (var delivery in client.ConsumeSessionAsync("q", "s1", 30, 10, stop.Token))
            {
                await delivery.AckAsync(CancellationToken.None);
                stop.Cancel(); // consumer shutting down
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consuming.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(harness.CancelledBeforeServerFinished,
            "The SDK cancelled the call before the server finished, so acks the server hadn't read yet are lost");
    }

    [Fact]
    public async Task ConsumeSessionAsync_ServerNeverEndsAfterHalfClose_CancelsTheCallOnceTheDrainRunsOut()
    {
        var requests = new HalfCloseAwareWriter();
        var responses = new FakeAsyncStreamReader<ConsumeSessionResponse>(); // never completed
        var cancelled = false;
        var call = new AsyncDuplexStreamingCall<ConsumeSessionRequest, ConsumeSessionResponse>(
            requests, responses, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(),
            () => cancelled = true);
        var client = ClientFor(call);
        responses.Add(new ConsumeSessionResponse { Delivered = new SessionDelivered { LockId = "L1", Payload = "{}" } });

        var original = DaprMQClient.SessionDrainTimeout;
        DaprMQClient.SessionDrainTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            var consuming = Task.Run(async () =>
            {
                await foreach (var _ in client.ConsumeSessionAsync("q", "s1", 30, 1))
                {
                    break;
                }
            });

            await consuming.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            DaprMQClient.SessionDrainTimeout = original;
        }

        Assert.True(requests.HalfClosed.IsCompleted, "the stream must half-close first");
        Assert.True(cancelled, "the call must be cancelled once the drain runs out");
    }

    [Fact]
    public async Task ConsumeSessionAsync_DeliveryArrivingAfterTheHalfClose_IsNotHandedOut()
    {
        var requests = new HalfCloseAwareWriter();
        var responses = new FakeAsyncStreamReader<ConsumeSessionResponse>();
        var call = new AsyncDuplexStreamingCall<ConsumeSessionRequest, ConsumeSessionResponse>(
            requests, responses, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
        var client = ClientFor(call);
        responses.Add(new ConsumeSessionResponse { Delivered = new SessionDelivered { LockId = "L1", Payload = "{}" } });
        _ = requests.HalfClosed.ContinueWith(_ =>
        {
            responses.Add(new ConsumeSessionResponse { Delivered = new SessionDelivered { LockId = "L2", Payload = "{}" } });
            responses.Complete();
        });
        using var stop = new CancellationTokenSource();
        var seen = new List<string>();

        var consuming = Task.Run(async () =>
        {
            await foreach (var delivery in client.ConsumeSessionAsync("q", "s1", 30, 1, stop.Token))
            {
                seen.Add(delivery.LockId);
                stop.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consuming.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["L1"], seen);
    }

    private static DaprMQClient ClientFor(AsyncDuplexStreamingCall<ConsumeSessionRequest, ConsumeSessionResponse> call)
    {
        var mockInvoker = new Mock<CallInvoker>();
        mockInvoker
            .Setup(i => i.AsyncDuplexStreamingCall(
                It.IsAny<Method<ConsumeSessionRequest, ConsumeSessionResponse>>(),
                It.IsAny<string>(),
                It.IsAny<CallOptions>()))
            .Returns(call);
        return new DaprMQClient(new HttpClient(), new global::DaprMQ.ApiServer.Grpc.DaprMQ.DaprMQClient(mockInvoker.Object));
    }

    private sealed class HalfCloseAwareWriter : IClientStreamWriter<ConsumeSessionRequest>
    {
        private readonly TaskCompletionSource _halfClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task HalfClosed => _halfClosed.Task;

        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(ConsumeSessionRequest message) => Task.CompletedTask;

        public Task CompleteAsync()
        {
            _halfClosed.TrySetResult();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ConsumeSessionAsync_DeliveriesCarryTheirApplicationProperties()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        responses.Add(new ConsumeSessionResponse { SessionAssigned = new SessionAssigned { SessionId = "s1", LeaseExpiresAt = 1.0 } });
        var delivered = new SessionDelivered { LockId = "L1", Payload = "{}" };
        delivered.ApplicationProperties.Add("tenant", "acme");
        responses.Add(new ConsumeSessionResponse { Delivered = delivered });
        responses.Complete();

        var deliveries = new List<SessionDelivery>();
        await foreach (var delivery in client.ConsumeSessionAsync("q", null, 30, 10))
        {
            deliveries.Add(delivery);
        }

        Assert.Equal(new Dictionary<string, string> { ["tenant"] = "acme" }, Assert.Single(deliveries).ApplicationProperties);
    }

    // --- Resuming a session on another stream ---

    private static ConsumeSessionResponse Assigned(string token) =>
        new() { SessionAssigned = new SessionAssigned { SessionId = "s1", LeaseExpiresAt = 1, ResumeToken = token } };

    private static ConsumeSessionResponse Delivered(string lockId) =>
        new() { Delivered = new SessionDelivered { LockId = lockId, Payload = "{}" } };

    [Fact]
    public async Task ConsumeSessionAsync_Resuming_SendsTheTokenAndHeldLocks_AndRedeliversThemOnThisStream()
    {
        var (first, _, firstResponses) = CreateClientWithFakeStream();
        firstResponses.Add(Assigned("T"));
        firstResponses.Add(Delivered("L1"));
        firstResponses.Complete();
        var held = new List<SessionDelivery>();
        (string, string)? assigned = null;
        await foreach (var delivery in first.ConsumeSessionAsync("q", null, 30, 2, options: new ConsumeSessionOptions { OnAssigned = (id, token) => assigned = (id, token) }))
        {
            held.Add(delivery);
        }
        Assert.Equal(("s1", "T"), assigned);

        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Add(Assigned("T"));
        responses.Add(Delivered("L2"));
        responses.Complete();
        var seen = new List<string>();
        await foreach (var delivery in client.ConsumeSessionAsync("q", "s1", 30, 2, options: new ConsumeSessionOptions { Resume = new SessionResume("T", held) }))
        {
            seen.Add(delivery.LockId);
            await delivery.AckAsync(CancellationToken.None);
        }

        Assert.Equal(["L1", "L2"], seen);
        var written = requests.WrittenSoFar;
        var start = written[0].Start;
        Assert.Equal(("s1", "T"), (start.SessionId, start.ResumeToken));
        Assert.Equal(["L1"], start.HeldLockIds);
        Assert.Equal(["L1", "L2"], written.Skip(1).Select(r => r.Ack.LockId));
    }

    [Fact]
    public async Task ConsumeSessionAsync_ServerDraining_EndsTheStream_WithoutSayingTheSessionIsDrained()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        responses.Add(Assigned("T"));
        responses.Add(new ConsumeSessionResponse { Draining = new ConsumeSessionDraining() });
        responses.Add(Delivered("L1"));
        responses.Complete();
        var drained = false;

        await foreach (var _ in client.ConsumeSessionAsync("q", null, 30, 2, options: new ConsumeSessionOptions { OnDrained = () => drained = true }))
        {
            Assert.Fail("Nothing is delivered after Draining");
        }

        Assert.False(drained);
    }

    [Fact]
    public async Task ConsumeSessionAsync_SettleRejected_IsReported_AndTheStreamCarriesOn()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        responses.Add(Assigned("T"));
        responses.Add(new ConsumeSessionResponse { Error = new SessionError { ErrorCode = "LOCK_NOT_FOUND", Message = "gone", LockId = "L0" } });
        responses.Add(Delivered("L1"));
        responses.Add(new ConsumeSessionResponse { SessionDrained = new SessionDrained { SessionId = "s1" } });
        responses.Complete();
        var (rejected, drained, delivered) = (new List<string>(), false, 0);

        await foreach (var _ in client.ConsumeSessionAsync("q", null, 30, 2, options: new ConsumeSessionOptions
        {
            OnSettleFailed = (lockId, error) => rejected.Add($"{lockId} {error.GetType().Name}"),
            OnDrained = () => drained = true
        }))
        {
            delivered++;
        }

        Assert.Equal(["L0 LockNotFoundException"], rejected);
        Assert.Equal((true, 1), (drained, delivered));
    }

    [Fact]
    public async Task ConsumeSessionAsync_Stopping_TellsTheServerWhatIsStillRunning()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Add(Assigned("T"));
        responses.Add(Delivered("L1"));
        using var stop = new CancellationTokenSource();

        await foreach (var _ in client.ConsumeSessionAsync("q", null, 30, 2, options: new ConsumeSessionOptions { Stopping = new ConsumeStop(stop.Token, () => ["L1"]) }))
        {
            stop.Cancel();
            responses.Complete();
        }

        Assert.Equal(["L1"], requests.WrittenSoFar[1].Stopping.RunningLockIds);
    }
}
