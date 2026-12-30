using System.Text.Json;
using DaprMQ.ApiServer.Grpc;
using DaprMQ.Client.Exceptions;
using Grpc.Core;
using Moq;

namespace DaprMQ.Client.Tests;

public class DaprMQClientConsumeTests
{
    private static (DaprMQClient client, FakeClientStreamWriter<ConsumeRequest> requests, FakeAsyncStreamReader<ConsumeResponse> responses)
        CreateClientWithFakeStream()
    {
        var requests = new FakeClientStreamWriter<ConsumeRequest>();
        var responses = new FakeAsyncStreamReader<ConsumeResponse>();
        var call = new AsyncDuplexStreamingCall<ConsumeRequest, ConsumeResponse>(
            requests, responses, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
        return (ClientFor(call), requests, responses);
    }

    private static DaprMQClient ClientFor(AsyncDuplexStreamingCall<ConsumeRequest, ConsumeResponse> call)
    {
        var mockInvoker = new Mock<CallInvoker>();
        mockInvoker
            .Setup(i => i.AsyncDuplexStreamingCall(
                It.IsAny<Method<ConsumeRequest, ConsumeResponse>>(),
                It.IsAny<string>(),
                It.IsAny<CallOptions>()))
            .Returns(call);
        return new DaprMQClient(new HttpClient(), new global::DaprMQ.ApiServer.Grpc.DaprMQ.DaprMQClient(mockInvoker.Object));
    }

    private static ConsumeResponse Delivered(string lockId, int deliveryCount = 1) => new()
    {
        Delivered = new ConsumeDelivered
        {
            LockId = lockId, Payload = "{\"task\":\"x\"}", Priority = 1, LockExpiresAt = 123.0, DeliveryCount = deliveryCount
        }
    };

    [Fact]
    public async Task ConsumeAsync_YieldsDeliveredItem_AndAckWritesAckFrame()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Add(Delivered("L1", deliveryCount: 2));
        responses.Complete();

        var deliveries = new List<QueueDelivery>();
        await foreach (var delivery in client.ConsumeAsync("q"))
        {
            deliveries.Add(delivery);
            await delivery.AckAsync(CancellationToken.None);
        }

        var d = Assert.Single(deliveries);
        Assert.Equal("L1", d.LockId);
        Assert.Equal("x", d.DecodeJson<JsonElement>().GetProperty("task").GetString());
        Assert.Equal(1, d.Priority);
        Assert.Equal(123.0, d.LockExpiresAt);
        Assert.Equal(2, d.DeliveryCount);

        var written = requests.WrittenSoFar;
        Assert.Equal(2, written.Count); // Start, then Ack
        Assert.Equal("L1", written[1].Ack.LockId);
    }

    [Fact]
    public async Task ConsumeAsync_DeliveriesCarryTheirExpiry()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        var withExpiry = Delivered("L1");
        withExpiry.Delivered.ExpiryAt = 1_800_003_600;
        withExpiry.Delivered.ExpiryTtlSeconds = 3600;
        withExpiry.Delivered.OriginalExpiryTtlSeconds = 600;
        responses.Add(withExpiry);
        responses.Add(Delivered("L2"));
        responses.Complete();

        var deliveries = new List<QueueDelivery>();
        await foreach (var delivery in client.ConsumeAsync("q"))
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
    public async Task ConsumeAsync_StartFrame_UsesDefaults()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Complete();

        await foreach (var _ in client.ConsumeAsync("orders")) { }

        var start = requests.WrittenSoFar[0].Start;
        Assert.Equal("orders", start.QueueId);
        Assert.Equal(1, start.PrefetchCount);
        Assert.Equal(30, start.LockTtlSeconds);
        Assert.False(start.AllowCompetingConsumers);
    }

    [Fact]
    public async Task ConsumeAsync_StartFrame_CarriesOptions_WithLockTtlRoundedUpToWholeSeconds()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Complete();

        var options = new ConsumeOptions
        {
            PrefetchCount = 50, LockTtl = TimeSpan.FromMilliseconds(10_200), AllowCompetingConsumers = true
        };
        await foreach (var _ in client.ConsumeAsync("orders", options)) { }

        var start = requests.WrittenSoFar[0].Start;
        Assert.Equal(50, start.PrefetchCount);
        Assert.Equal(11, start.LockTtlSeconds);
        Assert.True(start.AllowCompetingConsumers);
    }

    [Fact]
    public async Task ConsumeAsync_RenewOnlyStarted_GoesInTheStartFrame_AndStartedWritesItsFrame()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Add(Delivered("L1"));
        responses.Complete();

        var options = new ConsumeOptions { RenewOnlyStarted = true, MaxAutoLockRenewalDuration = TimeSpan.FromMinutes(5) };
        await foreach (var delivery in client.ConsumeAsync("q", options))
        {
            await delivery.StartedAsync(CancellationToken.None);
        }

        var written = requests.WrittenSoFar;
        Assert.Equal(ConsumeLockRenewal.RenewStarted, written[0].Start.LockRenewal);
        Assert.Equal(300, written[0].Start.MaxRenewalSeconds);
        Assert.Equal(new[] { "L1" }, written[1].Started.LockIds);
    }

    [Fact]
    public async Task ConsumeAsync_StartFrame_RenewsEveryDeliveredLockByDefault()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Complete();

        await foreach (var _ in client.ConsumeAsync("orders")) { }

        var start = requests.WrittenSoFar[0].Start;
        Assert.Equal(ConsumeLockRenewal.RenewDelivered, start.LockRenewal);
        Assert.Equal(0, start.MaxRenewalSeconds);
    }

    [Fact]
    public async Task ConsumeAsync_NackAndDeadLetter_WriteTheirFrames()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Add(Delivered("L1"));
        responses.Add(Delivered("L2"));
        responses.Complete();

        await foreach (var delivery in client.ConsumeAsync("q", new ConsumeOptions { PrefetchCount = 2 }))
        {
            if (delivery.LockId == "L1")
            {
                await delivery.NackAsync(CancellationToken.None);
            }
            else
            {
                await delivery.DeadLetterAsync(CancellationToken.None);
            }
        }

        var written = requests.WrittenSoFar;
        Assert.Equal("L1", written[1].Nack.LockId);
        Assert.Equal("L2", written[2].DeadLetter.LockId);
    }

    [Fact]
    public async Task ConsumeAsync_SettleFailedFrame_GoesToCallback_AndTheStreamCarriesOn()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        responses.Add(new ConsumeResponse
        {
            SettleFailed = new ConsumeSettleFailed { LockId = "L0", ErrorCode = "LOCK_NOT_FOUND", Message = "gone" }
        });
        responses.Add(Delivered("L1"));
        responses.Complete();

        var failures = new List<(string LockId, DaprMQException Error)>();
        var options = new ConsumeOptions { OnSettleFailed = (lockId, error) => failures.Add((lockId, error)) };
        var seen = new List<string>();
        await foreach (var delivery in client.ConsumeAsync("q", options))
        {
            seen.Add(delivery.LockId);
        }

        var (lockId, error) = Assert.Single(failures);
        Assert.Equal("L0", lockId);
        Assert.IsType<LockNotFoundException>(error);
        Assert.Equal(["L1"], seen);
    }

    [Fact]
    public async Task ConsumeAsync_LockLostFrame_GoesToCallback_AndTheStreamCarriesOn()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        responses.Add(new ConsumeResponse { LockLost = new ConsumeLockLost { LockId = "L0", Reason = "RENEWAL_LIMIT" } });
        responses.Add(Delivered("L1"));
        responses.Complete();

        var lost = new List<(string LockId, string Reason)>();
        var options = new ConsumeOptions { OnLockLost = (lockId, reason) => lost.Add((lockId, reason)) };
        var seen = new List<string>();
        await foreach (var delivery in client.ConsumeAsync("q", options))
        {
            seen.Add(delivery.LockId);
        }

        Assert.Equal([("L0", "RENEWAL_LIMIT")], lost);
        Assert.Equal(["L1"], seen);
    }

    [Fact]
    public async Task ConsumeAsync_SettleFailedFrame_WithoutCallback_IsIgnored()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        responses.Add(new ConsumeResponse { SettleFailed = new ConsumeSettleFailed { LockId = "L0", ErrorCode = "LOCK_NOT_FOUND" } });
        responses.Add(Delivered("L1"));
        responses.Complete();

        var seen = new List<string>();
        await foreach (var delivery in client.ConsumeAsync("q"))
        {
            seen.Add(delivery.LockId);
        }

        Assert.Equal(["L1"], seen);
    }

    [Fact]
    public async Task ConsumeAsync_ErrorFrame_ThrowsMappedException()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        responses.Add(new ConsumeResponse { Error = new ConsumeError { ErrorCode = "VALIDATION_ERROR", Message = "bad prefetch" } });
        responses.Complete();

        var ex = await Assert.ThrowsAsync<ValidationException>(async () =>
        {
            await foreach (var _ in client.ConsumeAsync("q")) { }
        });
        Assert.Equal("bad prefetch", ex.Message);
    }

    [Fact]
    public async Task ConsumeAsync_SettlingAfterTheStreamEnded_ThrowsStreamClosed()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        responses.Add(Delivered("L1"));
        responses.Complete();

        QueueDelivery? kept = null;
        await foreach (var delivery in client.ConsumeAsync("q"))
        {
            kept = delivery;
        }

        await Assert.ThrowsAsync<StreamClosedException>(() => kept!.AckAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ConsumeAsync_ConsumerStopsAfterAcking_HalfClosesAndWaitsForServerBeforeCancelling()
    {
        var requests = new HalfCloseAwareWriter();
        var responses = new FakeAsyncStreamReader<ConsumeResponse>();
        var serverFinished = false;
        var cancelledEarly = false;
        _ = requests.HalfClosed.ContinueWith(async _ =>
        {
            await Task.Delay(100);
            serverFinished = true;
            responses.Complete();
        });
        var call = new AsyncDuplexStreamingCall<ConsumeRequest, ConsumeResponse>(
            requests, responses, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(),
            () => cancelledEarly |= !serverFinished);
        var client = ClientFor(call);
        responses.Add(Delivered("L1"));

        await foreach (var delivery in client.ConsumeAsync("q"))
        {
            await delivery.AckAsync(CancellationToken.None);
            break;
        }

        Assert.True(requests.HalfClosed.IsCompleted);
        Assert.False(cancelledEarly, "The SDK cancelled the call before the server finished, so settlements could be lost");
    }

    [Fact]
    public async Task ConsumeAsync_TokenCancelled_DeliveriesAfterTheHalfCloseAreNotHandedOut_ThenThrowsCancelled()
    {
        var requests = new HalfCloseAwareWriter();
        var responses = new FakeAsyncStreamReader<ConsumeResponse>();
        var call = new AsyncDuplexStreamingCall<ConsumeRequest, ConsumeResponse>(
            requests, responses, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(), () => { });
        var client = ClientFor(call);
        responses.Add(Delivered("L1"));
        _ = requests.HalfClosed.ContinueWith(_ =>
        {
            responses.Add(Delivered("L2"));
            responses.Complete();
        });
        using var stop = new CancellationTokenSource();
        var seen = new List<string>();

        var consuming = Task.Run(async () =>
        {
            await foreach (var delivery in client.ConsumeAsync("q", null, stop.Token))
            {
                seen.Add(delivery.LockId);
                stop.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consuming.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["L1"], seen);
    }

    [Fact]
    public async Task ConsumeAsync_ServerNeverEndsAfterHalfClose_CancelsTheCallOnceTheDrainRunsOut()
    {
        var requests = new HalfCloseAwareWriter();
        var responses = new FakeAsyncStreamReader<ConsumeResponse>(); // never completed
        var cancelled = false;
        var call = new AsyncDuplexStreamingCall<ConsumeRequest, ConsumeResponse>(
            requests, responses, Task.FromResult(new Metadata()), () => Status.DefaultSuccess, () => new Metadata(),
            () => cancelled = true);
        var client = ClientFor(call);
        responses.Add(Delivered("L1"));

        var original = DaprMQClient.SessionDrainTimeout;
        DaprMQClient.SessionDrainTimeout = TimeSpan.FromMilliseconds(200);
        try
        {
            await Task.Run(async () =>
            {
                await foreach (var _ in client.ConsumeAsync("q"))
                {
                    break;
                }
            }).WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            DaprMQClient.SessionDrainTimeout = original;
        }

        Assert.True(cancelled, "the call must be cancelled once the drain runs out");
    }

    private sealed class HalfCloseAwareWriter : IClientStreamWriter<ConsumeRequest>
    {
        private readonly TaskCompletionSource _halfClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task HalfClosed => _halfClosed.Task;

        public WriteOptions? WriteOptions { get; set; }

        public Task WriteAsync(ConsumeRequest message) => Task.CompletedTask;

        public Task CompleteAsync()
        {
            _halfClosed.TrySetResult();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task ConsumeAsync_DeliveriesCarryTheirApplicationProperties()
    {
        var (client, _, responses) = CreateClientWithFakeStream();
        var withProps = Delivered("L1");
        withProps.Delivered.ApplicationProperties.Add("tenant", "acme");
        responses.Add(withProps);
        responses.Add(Delivered("L2"));
        responses.Complete();

        var deliveries = new List<QueueDelivery>();
        await foreach (var delivery in client.ConsumeAsync("q"))
        {
            deliveries.Add(delivery);
        }

        Assert.Equal(new Dictionary<string, string> { ["tenant"] = "acme" }, deliveries[0].ApplicationProperties);
        Assert.Empty(deliveries[1].ApplicationProperties);
    }

    [Fact]
    public async Task ConsumeAsync_HeldLocks_AreReclaimedInTheStartFrame_AndYieldedAgainToSettleOnThisStream()
    {
        var (first, firstRequests, firstResponses) = CreateClientWithFakeStream();
        firstResponses.Add(Delivered("L1", deliveryCount: 2));
        firstResponses.Add(Delivered("L2"));
        firstResponses.Complete();
        var held = new List<QueueDelivery>();
        await foreach (var delivery in first.ConsumeAsync("q", new ConsumeOptions { PrefetchCount = 2, KeepLocksOnBreak = true }))
        {
            held.Add(delivery);
        }
        Assert.True(firstRequests.WrittenSoFar[0].Start.KeepLocksOnBreak);

        var (second, requests, responses) = CreateClientWithFakeStream();
        responses.Add(Delivered("L3"));
        responses.Complete();
        var options = new ConsumeOptions
        {
            PrefetchCount = 3,
            HeldLocks = [new HeldLock(held[0], TimeSpan.FromSeconds(7.9)), new HeldLock(held[1])]
        };
        var yielded = new List<QueueDelivery>();
        await foreach (var delivery in second.ConsumeAsync("q", options))
        {
            yielded.Add(delivery);
            await delivery.AckAsync(CancellationToken.None);
        }

        var written = requests.WrittenSoFar;
        Assert.False(written[0].Start.KeepLocksOnBreak);
        Assert.Equal(["L1", "L2"], written[0].Start.HeldLocks.Select(l => l.LockId));
        Assert.Equal(7, written[0].Start.HeldLocks[0].StartedSecondsAgo);
        Assert.False(written[0].Start.HeldLocks[1].HasStartedSecondsAgo);
        Assert.Equal(["L1", "L2", "L3"], yielded.Select(d => d.LockId));
        Assert.Equal(2, yielded[0].DeliveryCount);
        Assert.Equal(held[0].Text, yielded[0].Text);
        Assert.Equal(["L1", "L2", "L3"], written.Skip(1).Select(r => r.Ack.LockId));
    }

    [Fact(Timeout = 5000)]
    public async Task ConsumeAsync_Stopping_TellsTheServerWhatIsStillRunning_AndKeepsTheStreamOpen()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Add(Delivered("L1"));
        using var stop = new CancellationTokenSource();
        var options = new ConsumeOptions { Stopping = new ConsumeStop(stop.Token, () => ["L1"]) };

        await foreach (var delivery in client.ConsumeAsync("q", options))
        {
            stop.Cancel();
            await delivery.AckAsync(CancellationToken.None);
            responses.Complete();
        }

        var written = requests.WrittenSoFar;
        Assert.Equal(["L1"], written[1].Stopping.RunningLockIds);
        Assert.Equal("L1", written[2].Ack.LockId);
    }

    [Fact]
    public async Task ConsumeAsync_AlreadyStopping_SaysSoRightAfterStart()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Complete();
        var options = new ConsumeOptions { Stopping = new ConsumeStop(new CancellationToken(true), () => []) };

        await foreach (var _ in client.ConsumeAsync("q", options)) { }

        Assert.Equal([ConsumeRequest.PayloadOneofCase.Start, ConsumeRequest.PayloadOneofCase.Stopping],
            requests.WrittenSoFar.Select(r => r.PayloadCase));
    }

    [Fact(Timeout = 5000)]
    public async Task ConsumeAsync_ServerDraining_ClosesAndEndsTheStream()
    {
        var (client, requests, responses) = CreateClientWithFakeStream();
        responses.Add(Delivered("L1"));
        responses.Add(new ConsumeResponse { Draining = new ConsumeDraining() });
        var closing = Task.Run(async () =>
        {
            while (!requests.Completed)
            {
                await Task.Delay(5);
            }
            responses.Complete(); // the server ends the stream only once the client has closed it
        });

        var deliveries = 0;
        await foreach (var _ in client.ConsumeAsync("q", new ConsumeOptions { KeepLocksOnBreak = true }))
        {
            deliveries++;
        }
        await closing.WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(1, deliveries);
    }
}
