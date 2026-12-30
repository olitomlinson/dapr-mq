using System.Collections.Concurrent;
using System.Threading.Channels;
using Dapr.Actors;
using Grpc.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Moq;
using DaprMQ.ApiServer.Services;
using DaprMQ.ApiServer.Grpc;
using DaprMQ.Interfaces;
using ActorModels = DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>
/// Unit tests for DaprMQGrpcService.Consume - the managed consume stream for plain queues. Same
/// hand-rolled stream doubles as DaprMQGrpcServiceConsumeSessionTests.
/// </summary>
public class DaprMQGrpcServiceConsumeTests
{
    private sealed class FakeAsyncStreamReader<T> : IAsyncStreamReader<T> where T : class
    {
        private readonly Channel<T> _channel = Channel.CreateUnbounded<T>();

        public T Current { get; private set; } = null!;

        public void Add(T item) => _channel.Writer.TryWrite(item);

        public void Complete() => _channel.Writer.TryComplete();

        /// <summary>The connection drops, rather than the client closing the stream.</summary>
        public void Break() => _channel.Writer.TryComplete(new IOException("connection reset"));

        public async Task<bool> MoveNext(CancellationToken cancellationToken)
        {
            if (await _channel.Reader.WaitToReadAsync(cancellationToken))
            {
                if (_channel.Reader.TryRead(out var item))
                {
                    Current = item;
                    return true;
                }
            }

            return false;
        }
    }

    private sealed class FakeServerStreamWriter<T> : IServerStreamWriter<T>
    {
        private readonly ConcurrentQueue<T> _written = new();
        private int _writing;

        public IReadOnlyCollection<T> Written => _written;

        /// <summary>
        /// Set if two writes ever overlapped - gRPC forbids concurrent writes on one stream.
        /// </summary>
        public bool ConcurrentWriteSeen { get; private set; }

        public WriteOptions? WriteOptions { get; set; }

        /// <summary>Writes after this many fail, as they do once the connection has gone.</summary>
        public int FailAfter { get; init; } = int.MaxValue;

        public async Task WriteAsync(T message)
        {
            if (_written.Count >= FailAfter)
            {
                throw new IOException("connection reset");
            }

            if (Interlocked.Increment(ref _writing) > 1)
            {
                ConcurrentWriteSeen = true;
            }

            await Task.Yield();
            _written.Enqueue(message);
            Interlocked.Decrement(ref _writing);
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition not met within timeout");
            }

            await Task.Delay(10);
        }
    }

    private readonly Mock<ILogger<DaprMQGrpcService>> _mockLogger = new();
    private readonly Mock<ServerCallContext> _mockContext = new();
    private readonly Mock<IQueueActorInvoker> _queue = new();
    private readonly ConcurrentQueue<DateTime> _dequeueTimes = new();

    private readonly CancellationTokenSource _serverStopping = new();

    private DaprMQGrpcService CreateService() =>
        new(_mockLogger.Object, _queue.Object, new Mock<ISessionCoordinatorActorInvoker>().Object,
            lifetime: Mock.Of<IHostApplicationLifetime>(l => l.ApplicationStopping == _serverStopping.Token))
        {
            PollInterval = TimeSpan.FromMilliseconds(20)
        };

    private static ConsumeRequest Start(int prefetchCount = 5, int lockTtlSeconds = 30, bool competing = true,
        ConsumeLockRenewal renewal = ConsumeLockRenewal.RenewDelivered, int maxRenewalSeconds = 0,
        bool keepLocksOnBreak = false, params ConsumeHeldLock[] held) =>
        new()
        {
            Start = new ConsumeStart
            {
                QueueId = "q", PrefetchCount = prefetchCount, LockTtlSeconds = lockTtlSeconds, AllowCompetingConsumers = competing,
                LockRenewal = renewal, MaxRenewalSeconds = maxRenewalSeconds,
                KeepLocksOnBreak = keepLocksOnBreak, HeldLocks = { held }
            }
        };

    private static ConsumeRequest Started(params string[] lockIds) =>
        new() { Started = new ConsumeStarted { LockIds = { lockIds } } };

    private static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>A delivered item whose lock expires <paramref name="expiresIn"/> seconds from now (default 30).</summary>
    private static ActorModels.DequeueLockedItem Item(string lockId, int deliveryCount = 0, double expiresIn = 30) =>
        new() { Payload = $"{{\"id\":\"{lockId}\"}}", Priority = 1, LockId = lockId, LockExpiresAt = UnixNow() + expiresIn, DeliveryCount = deliveryCount };

    /// <summary>
    /// DequeueLocked answers with the given batches in turn, then an empty queue. Records every request.
    /// </summary>
    private ConcurrentQueue<ActorModels.DequeueLockedRequest> SetupDequeue(params ActorModels.DequeueLockedItem[][] batches)
    {
        var requests = new ConcurrentQueue<ActorModels.DequeueLockedRequest>();
        var call = 0;
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueLockedRequest, ActorModels.DequeueLockedResponse>(
                It.IsAny<ActorId>(), "DequeueLocked", It.IsAny<ActorModels.DequeueLockedRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ActorModels.DequeueLockedRequest, CancellationToken>((_, _, req, _) =>
            {
                requests.Enqueue(req);
                _dequeueTimes.Enqueue(DateTime.UtcNow);
            })
            .ReturnsAsync(() =>
            {
                var n = Interlocked.Increment(ref call) - 1;
                return n < batches.Length
                    ? new ActorModels.DequeueLockedResponse { Items = batches[n].ToList() }
                    : new ActorModels.DequeueLockedResponse { IsEmpty = true };
            });
        return requests;
    }

    /// <summary>
    /// Acks reach the actor through AcknowledgeBatch. Records every acked lock id and every batch.
    /// </summary>
    private ConcurrentQueue<string> SetupAck(bool success = true, ConcurrentQueue<List<string>>? batches = null)
    {
        var acked = new ConcurrentQueue<string>();
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.AcknowledgeBatchRequest, ActorModels.AcknowledgeBatchResponse>(
                It.IsAny<ActorId>(), "AcknowledgeBatch", It.IsAny<ActorModels.AcknowledgeBatchRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ActorModels.AcknowledgeBatchRequest, CancellationToken>((_, _, req, _) =>
            {
                batches?.Enqueue(req.LockIds.ToList());
                foreach (var id in req.LockIds)
                {
                    acked.Enqueue(id);
                }
            })
            .ReturnsAsync((ActorId _, string _, ActorModels.AcknowledgeBatchRequest req, CancellationToken _) => new ActorModels.AcknowledgeBatchResponse
            {
                Success = true,
                ItemsAcknowledged = success ? req.LockIds.Count : 0,
                Results = req.LockIds.Select(id => new ActorModels.AcknowledgeResult { LockId = id, Outcome = success ? "ACKNOWLEDGED" : "LOCK_NOT_FOUND" }).ToList()
            });
        return acked;
    }

    private ConcurrentQueue<string> SetupNack()
    {
        var nacked = new ConcurrentQueue<string>();
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.NackRequest, ActorModels.NackResponse>(
                It.IsAny<ActorId>(), "Nack", It.IsAny<ActorModels.NackRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ActorModels.NackRequest, CancellationToken>((_, _, req, _) => nacked.Enqueue(req.LockId))
            .ReturnsAsync(new ActorModels.NackResponse { Success = true, DeliveryCount = 1 });
        return nacked;
    }

    private ConcurrentQueue<ActorModels.NackRequest> SetupNackRequests()
    {
        var nacks = new ConcurrentQueue<ActorModels.NackRequest>();
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.NackRequest, ActorModels.NackResponse>(
                It.IsAny<ActorId>(), "Nack", It.IsAny<ActorModels.NackRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ActorModels.NackRequest, CancellationToken>((_, _, req, _) => nacks.Enqueue(req))
            .ReturnsAsync(new ActorModels.NackResponse { Success = true });
        return nacks;
    }

    private ConcurrentQueue<ActorModels.ExtendLockBatchRequest> SetupExtend(Func<string, string>? outcome = null)
    {
        var extends = new ConcurrentQueue<ActorModels.ExtendLockBatchRequest>();
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.ExtendLockBatchRequest, ActorModels.ExtendLockBatchResponse>(
                It.IsAny<ActorId>(), "ExtendLockBatch", It.IsAny<ActorModels.ExtendLockBatchRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, ActorModels.ExtendLockBatchRequest, CancellationToken>((_, _, req, _) => extends.Enqueue(req))
            .ReturnsAsync((ActorId _, string _, ActorModels.ExtendLockBatchRequest req, CancellationToken _) => new ActorModels.ExtendLockBatchResponse
            {
                Success = true,
                Results = req.LockIds.Select(id => new ActorModels.ExtendLockResult { LockId = id, Outcome = outcome?.Invoke(id) ?? "EXTENDED", NewExpiresAt = UnixNow() + req.TtlSeconds }).ToList()
            });
        return extends;
    }

    private IEnumerable<ConsumeDelivered> Delivered(FakeServerStreamWriter<ConsumeResponse> writer) =>
        writer.Written.Where(r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.Delivered).Select(r => r.Delivered);

    [Fact]
    public async Task Consume_ExpiredMore_DequeuesAgainWithoutWaiting_AndDeliveriesCarryTheirExpiry()
    {
        var call = 0;
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueLockedRequest, ActorModels.DequeueLockedResponse>(
                It.IsAny<ActorId>(), "DequeueLocked", It.IsAny<ActorModels.DequeueLockedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref call) switch
            {
                1 => new ActorModels.DequeueLockedResponse { ExpiredMore = true },
                2 => new ActorModels.DequeueLockedResponse { Items = [Item("lock-1") with { ExpiryAt = 1_800_003_600, ExpiryTtlSeconds = 3600 }] },
                _ => new ActorModels.DequeueLockedResponse { IsEmpty = true }
            });
        SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start());

        // Long enough that only an immediate retry delivers within WaitUntilAsync's timeout.
        var service = CreateService();
        service.PollInterval = TimeSpan.FromSeconds(5);
        var task = service.Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Any());
        reader.Complete();
        await task;

        var delivered = Assert.Single(Delivered(writer));
        Assert.Equal(1_800_003_600, delivered.ExpiryAt);
        Assert.Equal(3600, delivered.ExpiryTtlSeconds);
        Assert.False(delivered.HasOriginalExpiryTtlSeconds);
    }

    [Fact]
    public async Task Consume_Unavailable_KeepsTheStreamAndDequeuesAgain()
    {
        var call = 0;
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.DequeueLockedRequest, ActorModels.DequeueLockedResponse>(
                It.IsAny<ActorId>(), "DequeueLocked", It.IsAny<ActorModels.DequeueLockedRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref call) switch
            {
                1 => new ActorModels.DequeueLockedResponse { ErrorCode = "UNAVAILABLE" },
                2 => new ActorModels.DequeueLockedResponse { Items = [Item("lock-1")] },
                _ => new ActorModels.DequeueLockedResponse { IsEmpty = true }
            });
        SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start());

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Any());
        reader.Complete();
        await task;

        Assert.DoesNotContain(writer.Written, r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.Error);
    }

    [Fact]
    public async Task Consume_FirstMessageNotStart_WritesErrorAndReturns()
    {
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });
        reader.Complete();

        await CreateService().Consume(reader, writer, _mockContext.Object);

        var response = Assert.Single(writer.Written);
        Assert.Equal(ConsumeResponse.PayloadOneofCase.Error, response.PayloadCase);
        Assert.Equal("INVALID_ARGUMENT", response.Error.ErrorCode);
        _queue.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Consume_MissingQueueId_WritesErrorAndReturns()
    {
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(new ConsumeRequest { Start = new ConsumeStart { PrefetchCount = 1 } });
        reader.Complete();

        await CreateService().Consume(reader, writer, _mockContext.Object);

        var response = Assert.Single(writer.Written);
        Assert.Equal("INVALID_ARGUMENT", response.Error.ErrorCode);
    }

    [Fact]
    public async Task Consume_DeliversItemsWithTheStartSettingsAndOneBasedDeliveryCounts()
    {
        var requests = SetupDequeue([Item("lock-1"), Item("lock-2", deliveryCount: 2)]);
        SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 5, lockTtlSeconds: 45, competing: true));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 2);
        reader.Complete();
        await task;

        Assert.True(requests.TryPeek(out var first));
        Assert.Equal(5, first!.Count);
        Assert.Equal(45, first.TtlSeconds);
        Assert.True(first.AllowCompetingConsumers);
        var delivered = Delivered(writer).ToList();
        Assert.Equal(new[] { "lock-1", "lock-2" }, delivered.Select(d => d.LockId));
        Assert.Equal(new[] { 1, 3 }, delivered.Select(d => d.DeliveryCount));
    }

    [Fact]
    public async Task Consume_FullWindowWaitsForSettlesThenAsksOnlyForTheFreeSlots()
    {
        var requests = SetupDequeue([Item("lock-1"), Item("lock-2")], [Item("lock-3")]);
        var acked = SetupAck();
        SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 2));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 2);
        await Task.Delay(100);
        Assert.Single(requests);

        reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });
        await WaitUntilAsync(() => Delivered(writer).Count() == 3);
        reader.Complete();
        await task;

        Assert.Equal(new[] { "lock-1" }, acked);
        Assert.Equal(1, requests.ElementAt(1).Count);
    }

    [Fact]
    public async Task Consume_RejectedSettleWritesSettleFailedAndTheStreamCarriesOn()
    {
        SetupDequeue([Item("lock-1")], [Item("lock-2")]);
        SetupAck(success: false);
        SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 1));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 1);
        reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });
        await WaitUntilAsync(() => Delivered(writer).Count() == 2);
        reader.Complete();
        await task;

        var failed = Assert.Single(writer.Written, r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.SettleFailed).SettleFailed;
        Assert.Equal("lock-1", failed.LockId);
        Assert.Equal("LOCK_NOT_FOUND", failed.ErrorCode);
        Assert.DoesNotContain(writer.Written, r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.Error);
    }

    /// <summary>Runs one settle frame for lock-1 through a stream whose SettleTimeout is 100ms.</summary>
    private async Task<ConsumeSettleFailed> SettleOneAsync(ConsumeRequest settle)
    {
        SetupDequeue([Item("lock-1")]);
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 1));
        var service = CreateService();
        service.SettleTimeout = TimeSpan.FromMilliseconds(100);

        var task = service.Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 1);
        reader.Add(settle);
        await WaitUntilAsync(() => writer.Written.Any(r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.SettleFailed));
        reader.Complete();
        await task;

        return writer.Written.First(r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.SettleFailed).SettleFailed;
    }

    private void SetupAckBatchThatHangs() =>
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.AcknowledgeBatchRequest, ActorModels.AcknowledgeBatchResponse>(
                It.IsAny<ActorId>(), "AcknowledgeBatch", It.IsAny<ActorModels.AcknowledgeBatchRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ActorId _, string _, ActorModels.AcknowledgeBatchRequest _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new ActorModels.AcknowledgeBatchResponse();
            });

    private void VerifyWarning(string fragment, Times times) =>
        _mockLogger.Verify(l => l.Log(LogLevel.Warning, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains(fragment)), It.IsNotNull<Exception>(),
            It.IsAny<Func<It.IsAnyType, Exception?, string>>()), times);

    [Fact]
    public async Task Consume_AckBatchTimesOut_SettleFailedSaysSoAndTheBatchIsLoggedOnce()
    {
        // "The operation was canceled." alone can't tell the settle timeout from anything else that cancels.
        SetupAckBatchThatHangs();
        SetupNack();

        var failed = await SettleOneAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });

        Assert.Equal("SETTLE_FAILED", failed.ErrorCode);
        Assert.Equal("AcknowledgeBatch of 1 lock(s) timed out after 0.1s waiting for the queue actor", failed.Message);
        VerifyWarning("failed on Consume stream", Times.Once());
    }

    [Fact]
    public async Task Consume_AckBatchThrows_SettleFailedCarriesTheExceptionType()
    {
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.AcknowledgeBatchRequest, ActorModels.AcknowledgeBatchResponse>(
                It.IsAny<ActorId>(), "AcknowledgeBatch", It.IsAny<ActorModels.AcknowledgeBatchRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        SetupNack();

        var failed = await SettleOneAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });

        Assert.Equal("SETTLE_FAILED", failed.ErrorCode);
        Assert.Equal("AcknowledgeBatch of 1 lock(s) failed: InvalidOperationException: boom", failed.Message);
        VerifyWarning("failed on Consume stream", Times.Once());
    }

    [Fact]
    public async Task Consume_NackTimesOut_SettleFailedSaysSo()
    {
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.NackRequest, ActorModels.NackResponse>(
                It.IsAny<ActorId>(), "Nack", It.IsAny<ActorModels.NackRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ActorId _, string _, ActorModels.NackRequest _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new ActorModels.NackResponse();
            });

        var failed = await SettleOneAsync(new ConsumeRequest { Nack = new ConsumeNack { LockId = "lock-1" } });

        Assert.Equal("SETTLE_FAILED", failed.ErrorCode);
        Assert.Equal("Nack of lock lock-1 timed out after 0.1s waiting for the queue actor", failed.Message);
    }

    [Fact]
    public async Task Consume_RenewsOutstandingLocksButNotSettledOnes()
    {
        SetupDequeue([Item("lock-1", expiresIn: 2), Item("lock-2", expiresIn: 2)]);
        SetupAck();
        SetupNack();
        var extends = SetupExtend();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 2, lockTtlSeconds: 2));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 2);
        reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });
        await WaitUntilAsync(() => !extends.IsEmpty);
        reader.Complete();
        await task;

        Assert.True(extends.TryPeek(out var renewal));
        Assert.Equal(new[] { "lock-2" }, renewal!.LockIds);
        Assert.Equal(2, renewal.TtlSeconds);
    }

    [Fact]
    public async Task Consume_RenewsALockHalfItsRemainingTimeBeforeExpiry_NotEveryThirdOfTheTtl()
    {
        // Service Bus's rule: renew min(remaining / 2, 10s) before the lock expires. With 3s left that
        // is about 1.5s in; renewing every TTL/3 would renew at 1s.
        SetupDequeue([Item("lock-1", expiresIn: 3)]);
        SetupNack();
        var extends = SetupExtend();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 1, lockTtlSeconds: 3));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Any());
        var delivered = DateTime.UtcNow;
        await WaitUntilAsync(() => !extends.IsEmpty);
        var renewedAfter = DateTime.UtcNow - delivered;
        reader.Complete();
        await task;

        Assert.InRange(renewedAfter.TotalSeconds, 1.3, 1.8);
    }

    [Theory]
    [InlineData(3, 1.5)]    // half the remaining time
    [InlineData(30, 10)]    // capped at 10s
    [InlineData(60, 10)]
    public void RenewAt_IsExactlyTheServiceBusBuffer_BeforeExpiry_WithNoJitter(double remaining, double buffer)
    {
        // No jitter: the actor runs one turn at a time, so renewals are already staggered by the turn
        // each one ran in, and jitter would only split locks that come due together into two batches.
        for (int i = 0; i < 20; i++)
        {
            var expiresAt = UnixNow() + remaining;
            Assert.InRange(expiresAt - DaprMQGrpcService.RenewAt(expiresAt), buffer - 0.01, buffer + 0.01);
        }
    }

    [Fact]
    public async Task Consume_LockWithLongToRun_IsRenewedTenSecondsBeforeExpiry()
    {
        // The buffer is capped at 10s, so a 60s lock is renewed about 50s in, not at 20s.
        SetupDequeue([Item("lock-1", expiresIn: 11), Item("lock-2", expiresIn: 60)]);
        SetupNack();
        var extends = SetupExtend();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 2, lockTtlSeconds: 60));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 2);
        await WaitUntilAsync(() => !extends.IsEmpty, timeoutMs: 8000);
        reader.Complete();
        await task;

        // lock-1 has 11s left, so it's due min(5.5s, 10s) = 5.5s before expiry, 5.5s in. lock-2 has
        // 60s left, so it isn't due until 10s before expiry, 50s in: the first renewal is lock-1 alone.
        Assert.True(extends.TryPeek(out var renewal));
        Assert.Equal(new[] { "lock-1" }, renewal!.LockIds);
    }

    [Fact]
    public async Task Consume_RenewStarted_DoesNotRenewALockNoHandlerStarted_AndFreesItsSlotWhenItLapses()
    {
        // Service Bus doesn't renew prefetched messages: an item no handler started runs out its lock.
        var requests = SetupDequeue([Item("lock-1", expiresIn: 1)], [Item("lock-2", expiresIn: 30)]);
        SetupNack();
        var extends = SetupExtend();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 1, lockTtlSeconds: 1, renewal: ConsumeLockRenewal.RenewStarted));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 2);
        reader.Complete();
        await task;

        Assert.Empty(extends);
        Assert.Equal(1, requests.ElementAt(1).Count); // the lapsed lock's slot was refilled
    }

    [Fact]
    public async Task Consume_RenewStarted_RenewsOnlyLocksAHandlerStarted()
    {
        SetupDequeue([Item("lock-1", expiresIn: 2), Item("lock-2", expiresIn: 2)]);
        SetupNack();
        var extends = SetupExtend();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 2, lockTtlSeconds: 2, renewal: ConsumeLockRenewal.RenewStarted));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 2);
        reader.Add(Started("lock-2"));
        await WaitUntilAsync(() => !extends.IsEmpty);
        reader.Complete();
        await task;

        Assert.True(extends.TryPeek(out var renewal));
        Assert.Equal(new[] { "lock-2" }, renewal!.LockIds);
    }

    [Fact]
    public async Task Consume_RenewStarted_StopsRenewingAfterMaxRenewalSeconds()
    {
        // MaxAutoLockRenewalDuration: a handler still running past it loses its lock.
        SetupDequeue([Item("lock-1", expiresIn: 3)]);
        SetupNack();
        var extends = SetupExtend();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 1, lockTtlSeconds: 3, renewal: ConsumeLockRenewal.RenewStarted, maxRenewalSeconds: 1));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Any());
        reader.Add(Started("lock-1"));
        await Task.Delay(2500); // due for renewal about 1.5s in, by when it has run past 1s
        reader.Complete();
        await task;

        Assert.Empty(extends);
    }

    private static List<ConsumeLockLost> Lost(FakeServerStreamWriter<ConsumeResponse> writer) =>
        writer.Written.Where(r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.LockLost).Select(r => r.LockLost).ToList();

    [Fact]
    public async Task Consume_RenewStarted_LockLapsesWithNoHandlerStarted_ReportsItLostOnceItExpires()
    {
        var item = Item("lock-1", expiresIn: 1);
        SetupDequeue([item]);
        SetupNack();
        SetupExtend();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 1, lockTtlSeconds: 1, renewal: ConsumeLockRenewal.RenewStarted));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Lost(writer).Count > 0);
        var reportedAt = UnixNow();
        reader.Complete();
        await task;

        var lost = Assert.Single(Lost(writer));
        Assert.Equal("lock-1", lost.LockId);
        Assert.Equal("NOT_STARTED", lost.Reason);
        Assert.True(reportedAt >= item.LockExpiresAt, "Reported lost while the lock was still valid");
    }

    [Fact]
    public async Task Consume_RenewStarted_HandlerRunsPastMaxRenewalSeconds_ReportsTheLockLostOnceItExpires()
    {
        // Renewal stops 1s in; the lock runs to 3s, and until then the handler can still settle.
        var item = Item("lock-1", expiresIn: 3);
        SetupDequeue([item]);
        SetupNack();
        SetupExtend();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 1, lockTtlSeconds: 3, renewal: ConsumeLockRenewal.RenewStarted, maxRenewalSeconds: 1));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Any());
        reader.Add(Started("lock-1"));
        await WaitUntilAsync(() => Lost(writer).Count > 0, timeoutMs: 6000);
        var reportedAt = UnixNow();
        reader.Complete();
        await task;

        var lost = Assert.Single(Lost(writer));
        Assert.Equal("lock-1", lost.LockId);
        Assert.Equal("RENEWAL_LIMIT", lost.Reason);
        Assert.True(reportedAt >= item.LockExpiresAt, "Reported lost while the lock was still valid");
    }

    [Theory]
    [InlineData("LOCK_NOT_FOUND")]
    [InlineData("LOCK_EXPIRED")]
    public async Task Consume_RenewalFindsALockGone_ReportsOnlyThatLockLost(string outcome)
    {
        SetupDequeue([Item("lock-1", expiresIn: 2), Item("lock-2", expiresIn: 2)]);
        SetupNack();
        SetupExtend(id => id == "lock-1" ? outcome : "EXTENDED");
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 2, lockTtlSeconds: 2));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Lost(writer).Count > 0);
        reader.Complete();
        await task;

        var lost = Assert.Single(Lost(writer));
        Assert.Equal("lock-1", lost.LockId);
        Assert.Equal(outcome, lost.Reason);
        Assert.False(writer.ConcurrentWriteSeen);
    }

    [Fact]
    public async Task Consume_LockSettledWhileItsRenewalRuns_IsNotReportedLost()
    {
        // The ack beats the renewal to the actor, so the renewal finds no lock: settled, not lost.
        SetupDequeue([Item("lock-1", expiresIn: 1)]);
        var acked = SetupAck();
        SetupNack();
        var renewing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRenewal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.ExtendLockBatchRequest, ActorModels.ExtendLockBatchResponse>(
                It.IsAny<ActorId>(), "ExtendLockBatch", It.IsAny<ActorModels.ExtendLockBatchRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                renewing.TrySetResult();
                await finishRenewal.Task;
                return new ActorModels.ExtendLockBatchResponse
                {
                    Success = true,
                    Results = [new ActorModels.ExtendLockResult { LockId = "lock-1", Outcome = "LOCK_NOT_FOUND" }]
                };
            });
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 1, lockTtlSeconds: 1));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await renewing.Task.WaitAsync(TimeSpan.FromSeconds(3));
        reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });
        await WaitUntilAsync(() => acked.Count == 1);
        var dequeues = _dequeueTimes.Count;
        finishRenewal.SetResult();
        await WaitUntilAsync(() => _dequeueTimes.Count > dequeues); // the loop has moved past the renewal
        reader.Complete();
        await task;

        Assert.Empty(Lost(writer));
    }

    [Fact]
    public async Task Consume_StartedForALockNoLongerHeld_ReportsLockExpired()
    {
        SetupDequeue();
        SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(renewal: ConsumeLockRenewal.RenewStarted));
        reader.Add(Started("lock-gone"));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => writer.Written.Any(r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.SettleFailed));
        reader.Complete();
        await task;

        var failed = writer.Written.Single(r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.SettleFailed).SettleFailed;
        Assert.Equal("lock-gone", failed.LockId);
        Assert.Equal("LOCK_EXPIRED", failed.ErrorCode);
    }

    [Fact]
    public async Task Consume_StreamEnd_NacksEveryOutstandingItem()
    {
        SetupDequeue([Item("lock-1"), Item("lock-2"), Item("lock-3")]);
        var acked = SetupAck();
        var nacked = SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 3));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 3);
        reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-2" } });
        await WaitUntilAsync(() => acked.Count == 1);
        reader.Complete();
        await task;

        Assert.Equal(new[] { "lock-1", "lock-3" }, nacked.OrderBy(id => id));
    }

    [Theory]
    [InlineData(true, true, false)]  // a break leaves the locks to be reclaimed
    [InlineData(true, false, true)]  // closing always returns the items
    [InlineData(false, true, true)]  // a consumer that can't reclaim gets them returned
    public async Task Consume_StreamEnd_ReturnsItemsUnlessItBrokeAndTheConsumerKeepsItsLocks(bool keep, bool breaks, bool returned)
    {
        SetupDequeue([Item("lock-1"), Item("lock-2")]);
        var nacked = SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 2, keepLocksOnBreak: keep));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 2);
        if (breaks) reader.Break(); else reader.Complete();
        await task;

        Assert.Equal(returned ? ["lock-1", "lock-2"] : [], nacked.Order());
    }

    [Fact]
    public async Task Consume_BreaksPartWayThroughABatch_ReturnsTheItemsTheClientNeverSaw()
    {
        // The client can't reclaim what it was never sent, so waiting out those locks would help nobody.
        SetupDequeue([Item("lock-1"), Item("lock-2"), Item("lock-3")]);
        var nacked = SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse> { FailAfter = 1 };
        reader.Add(Start(prefetchCount: 3, keepLocksOnBreak: true));

        await Assert.ThrowsAsync<IOException>(() => CreateService().Consume(reader, writer, _mockContext.Object));

        Assert.Equal(["lock-2", "lock-3"], nacked.Order());
    }

    [Fact]
    public async Task Consume_HeldLocks_AreRenewedFirst_CountAgainstTheWindow_AndSettleHere()
    {
        var requests = SetupDequeue();
        var acked = SetupAck();
        SetupNack();
        var extends = SetupExtend();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 3, renewal: ConsumeLockRenewal.RenewStarted, held:
            [new ConsumeHeldLock { LockId = "lock-1", StartedSecondsAgo = 5 }, new ConsumeHeldLock { LockId = "lock-2" }]));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => !requests.IsEmpty);
        reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });
        await WaitUntilAsync(() => !acked.IsEmpty);
        reader.Complete();
        await task;

        Assert.Equal(["lock-1", "lock-2"], Assert.Single(extends).LockIds.Order()); // one not started is checked too
        Assert.Equal(1, requests.First().Count);
        Assert.Equal(["lock-1"], acked);
        Assert.DoesNotContain(writer.Written, r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.SettleFailed);
        Assert.Empty(Lost(writer));
    }

    [Fact]
    public async Task Consume_HeldLockTheQueueNoLongerHas_IsReportedLost()
    {
        SetupDequeue();
        SetupNack();
        SetupExtend(id => id == "lock-1" ? "LOCK_EXPIRED" : "EXTENDED");
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 2, held: [new ConsumeHeldLock { LockId = "lock-1" }, new ConsumeHeldLock { LockId = "lock-2" }]));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Lost(writer).Count > 0);
        reader.Complete();
        await task;

        var lost = Assert.Single(Lost(writer));
        Assert.Equal(("lock-1", "LOCK_EXPIRED"), (lost.LockId, lost.Reason));
    }

    [Fact]
    public async Task Consume_HeldLock_KeepsItsRenewalLimitFromWhenItsHandlerStarted()
    {
        SetupDequeue();
        SetupNack();
        var extends = SetupExtend();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 1, lockTtlSeconds: 1, renewal: ConsumeLockRenewal.RenewStarted, maxRenewalSeconds: 30,
            held: [new ConsumeHeldLock { LockId = "lock-1", StartedSecondsAgo = 60 }]));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Lost(writer).Count > 0);
        reader.Complete();
        await task;

        Assert.Single(extends); // the reclaim itself, then no more
        Assert.Equal("RENEWAL_LIMIT", Assert.Single(Lost(writer)).Reason);
    }

    [Theory]
    [InlineData(1001, "l")]
    [InlineData(1, "")]
    public async Task Consume_InvalidHeldLocks_EndsWithError(int count, string prefix)
    {
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(held: Enumerable.Range(0, count).Select(i => new ConsumeHeldLock { LockId = prefix == "" ? "" : prefix + i }).ToArray()));

        await CreateService().Consume(reader, writer, _mockContext.Object).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal("INVALID_ARGUMENT", Assert.Single(writer.Written).Error?.ErrorCode);
    }

    private static ConsumeRequest Stopping(params string[] running) =>
        new() { Stopping = new ConsumeStopping { RunningLockIds = { running } } };

    [Fact]
    public async Task Consume_Stopping_ReturnsWhatNoHandlerIsRunningAtOnce_Uncounted_AndDeliversNothingMore()
    {
        var requests = SetupDequeue([Item("lock-1"), Item("lock-2"), Item("lock-3")], [Item("lock-4")]);
        var acked = SetupAck();
        var nacks = SetupNackRequests();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 3));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 3);
        reader.Add(Stopping("lock-1", "lock-3"));
        await WaitUntilAsync(() => !nacks.IsEmpty);
        await Task.Delay(100); // several polls, with a slot free
        Assert.False(task.IsCompleted, "the stream stays open for running handlers to settle on");
        Assert.Equal([("lock-2", true)], nacks.Select(n => (n.LockId, n.Undelivered)));
        Assert.Single(requests);

        reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });
        await WaitUntilAsync(() => !acked.IsEmpty);
        reader.Complete();
        await task;

        // A handler still running at the end did have its item.
        Assert.Equal([("lock-2", true), ("lock-3", false)], nacks.Select(n => (n.LockId, n.Undelivered)));
    }

    [Fact]
    public async Task Consume_Stopping_WakesAnIdleStream()
    {
        SetupDequeue([Item("lock-1")]);
        var nacks = SetupNackRequests();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 3));
        var service = CreateService();
        service.PollInterval = TimeSpan.FromSeconds(30);

        var task = service.Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => _dequeueTimes.Count == 2); // now waiting out the empty queue
        reader.Add(Stopping());
        await WaitUntilAsync(() => !nacks.IsEmpty);
        reader.Complete();
        await task;
    }

    [Fact]
    public async Task Consume_ServerStopping_SendsDraining_KeepsSettling_AndLeavesTheLocksWhenTheClientCloses()
    {
        var requests = SetupDequeue([Item("lock-1"), Item("lock-2")], [Item("lock-3")]);
        var acked = SetupAck();
        var nacked = SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 2, keepLocksOnBreak: true));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 2);
        _serverStopping.Cancel();
        await WaitUntilAsync(() => writer.Written.Any(r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.Draining));
        reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });
        await WaitUntilAsync(() => !acked.IsEmpty);
        await Task.Delay(100);
        Assert.Single(requests);
        reader.Complete(); // it's reclaiming lock-2 through another gateway
        await task;

        Assert.Empty(nacked);
        Assert.Single(writer.Written, r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.Draining);
    }

    [Fact]
    public async Task Consume_ServerStopping_AClientThatCantReclaimIsLeftAlone()
    {
        SetupDequeue([Item("lock-1")]);
        var nacked = SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 1));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Any());
        _serverStopping.Cancel();
        await Task.Delay(100);
        reader.Complete();
        await task;

        Assert.DoesNotContain(writer.Written, r => r.PayloadCase == ConsumeResponse.PayloadOneofCase.Draining);
        Assert.Equal(["lock-1"], nacked);
    }

    [Fact]
    public async Task Consume_OnAStoppingServer_IsRefusedAsUnavailable()
    {
        _serverStopping.Cancel();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        reader.Add(Start());

        var refused = await Assert.ThrowsAsync<RpcException>(() =>
            CreateService().Consume(reader, new FakeServerStreamWriter<ConsumeResponse>(), _mockContext.Object));

        Assert.Equal(StatusCode.Unavailable, refused.StatusCode);
    }

    [Fact]
    public async Task Consume_EmptyQueue_BacksOffThePollUpToTheIdleCap()
    {
        var requests = SetupDequeue();
        SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start());
        var service = CreateService();
        service.MaxIdlePollInterval = TimeSpan.FromMilliseconds(160);

        var task = service.Consume(reader, writer, _mockContext.Object);
        await Task.Delay(1000);
        reader.Complete();
        await task;

        // 20, 40, 80, then 160 ms between polls: about 9 in a second, against about 50 unbacked-off.
        Assert.InRange(requests.Count, 5, 15);
    }

    [Fact]
    public async Task Consume_ADeliveryResetsTheIdleBackoff()
    {
        SetupDequeue([], [], [], [], [], [], [Item("lock-1")]);
        SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start());
        var service = CreateService();
        service.MaxIdlePollInterval = TimeSpan.FromMilliseconds(160);

        var task = service.Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => _dequeueTimes.Count >= 9);
        reader.Complete();
        await task;

        var t = _dequeueTimes.ToArray();
        // Calls 0-5 come back empty, backing off to the cap; call 6 delivers; call 7 asks straight
        // away for the free slots and is empty, so call 8 waits the initial interval again.
        Assert.True(t[6] - t[5] >= TimeSpan.FromMilliseconds(120), $"backed off before the delivery: {(t[6] - t[5]).TotalMilliseconds} ms");
        Assert.True(t[8] - t[7] < TimeSpan.FromMilliseconds(100), $"reset after the delivery: {(t[8] - t[7]).TotalMilliseconds} ms");
    }

    [Fact]
    public async Task Consume_NeverWritesConcurrently()
    {
        SetupDequeue([Item("lock-1"), Item("lock-2"), Item("lock-3"), Item("lock-4")], [Item("lock-5"), Item("lock-6")]);
        SetupAck(success: false);
        SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 4));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 4);
        foreach (var id in new[] { "lock-1", "lock-2", "lock-3", "lock-4" })
        {
            reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = id } });
        }
        await WaitUntilAsync(() => Delivered(writer).Count() == 6);
        reader.Complete();
        await task;

        Assert.False(writer.ConcurrentWriteSeen);
    }

    /// <summary>
    /// Settling one ack per actor call capped a stream at roughly 1 / (one Acknowledge round trip)
    /// messages a second. Acks already waiting are settled together in one AcknowledgeBatch.
    /// </summary>
    [Fact]
    public async Task Consume_AcksWaitingTogetherAreSettledInOneBatch()
    {
        SetupDequeue([Item("lock-1"), Item("lock-2"), Item("lock-3"), Item("lock-4")]);
        var batches = new ConcurrentQueue<List<string>>();
        var gate = new TaskCompletionSource();
        var acked = new ConcurrentQueue<string>();
        _queue.Setup(i => i.InvokeMethodAsync<ActorModels.AcknowledgeBatchRequest, ActorModels.AcknowledgeBatchResponse>(
                It.IsAny<ActorId>(), "AcknowledgeBatch", It.IsAny<ActorModels.AcknowledgeBatchRequest>(), It.IsAny<CancellationToken>()))
            .Returns(async (ActorId _, string _, ActorModels.AcknowledgeBatchRequest req, CancellationToken _) =>
            {
                batches.Enqueue(req.LockIds.ToList());
                // Hold the first batch, so the acks sent meanwhile pile up behind it.
                await gate.Task;
                foreach (var id in req.LockIds)
                {
                    acked.Enqueue(id);
                }
                return new ActorModels.AcknowledgeBatchResponse
                {
                    Success = true,
                    Results = req.LockIds.Select(id => new ActorModels.AcknowledgeResult { LockId = id, Outcome = "ACKNOWLEDGED" }).ToList()
                };
            });
        SetupNack();
        var reader = new FakeAsyncStreamReader<ConsumeRequest>();
        var writer = new FakeServerStreamWriter<ConsumeResponse>();
        reader.Add(Start(prefetchCount: 4));

        var task = CreateService().Consume(reader, writer, _mockContext.Object);
        await WaitUntilAsync(() => Delivered(writer).Count() == 4);
        reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = "lock-1" } });
        await WaitUntilAsync(() => batches.Count == 1);
        foreach (var id in new[] { "lock-2", "lock-3", "lock-4" })
        {
            reader.Add(new ConsumeRequest { Ack = new ConsumeAck { LockId = id } });
        }
        await Task.Delay(100);
        gate.SetResult();
        await WaitUntilAsync(() => acked.Count == 4);
        reader.Complete();
        await task;

        Assert.Equal(new[] { new List<string> { "lock-1" }, new List<string> { "lock-2", "lock-3", "lock-4" } }, batches);
        _queue.Verify(i => i.InvokeMethodAsync<ActorModels.AcknowledgeRequest, ActorModels.AcknowledgeResponse>(
            It.IsAny<ActorId>(), "Acknowledge", It.IsAny<ActorModels.AcknowledgeRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
