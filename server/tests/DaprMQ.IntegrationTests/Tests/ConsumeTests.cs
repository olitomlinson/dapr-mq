using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using DaprMQ.IntegrationTests.Fixtures;
using DaprMQ.IntegrationTests.Infrastructure;
using DaprMQ.ApiServer.Models;
using DaprMQ.ApiServer.Grpc;
using GrpcService = DaprMQ.ApiServer.Grpc.DaprMQ;

namespace DaprMQ.IntegrationTests.Tests;

/// <summary>
/// gRPC contract tests for Consume - the managed consume stream for plain queues - against a real
/// Dapr sidecar: window refill on settle, delivery counts, server-side lock renewal, and
/// nack-on-disconnect.
/// </summary>
[Collection("Dapr Collection")]
public class ConsumeTests(DaprTestFixture fixture)
{
    private string NewQueueId() => $"{fixture.QueueId}-consume-{Guid.NewGuid():N}";

    private GrpcService.DaprMQClient CreateGrpcClient(string? url = null)
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        var channel = GrpcChannel.ForAddress(url ?? fixture.GrpcUrl, new GrpcChannelOptions
        {
            HttpHandler = new SocketsHttpHandler()
        });
        return new GrpcService.DaprMQClient(channel);
    }

    private async Task EnqueueAsync(string queueId, params object[] payloads)
    {
        var items = payloads.Select(p => new ApiEnqueueItem(JsonSerializer.SerializeToElement(p).GetRawText(), 1)).ToList();
        var response = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue", new ApiEnqueueRequest(items));
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Enqueue failed: {response.StatusCode} - {content}");
    }

    private static ConsumeRequest Start(string queueId, int prefetchCount = 5, int lockTtlSeconds = 30) =>
        new() { Start = new ConsumeStart { QueueId = queueId, PrefetchCount = prefetchCount, LockTtlSeconds = lockTtlSeconds, AllowCompetingConsumers = true } };

    private static async Task<ConsumeResponse> NextAsync(AsyncDuplexStreamingCall<ConsumeRequest, ConsumeResponse> call, int timeoutSeconds = 10)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        Assert.True(await call.ResponseStream.MoveNext(cts.Token), "Consume stream ended unexpectedly");
        return call.ResponseStream.Current;
    }

    [Fact]
    public async Task Consume_DeliversEveryItemInOrderAndRefillsAsTheyAreAcked()
    {
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, new { seq = 1 }, new { seq = 2 }, new { seq = 3 });

        using var call = CreateGrpcClient().Consume();
        await call.RequestStream.WriteAsync(Start(queueId, prefetchCount: 2));

        var delivered = new List<ConsumeDelivered>();
        while (delivered.Count < 3)
        {
            var response = await NextAsync(call);
            Assert.Equal(ConsumeResponse.PayloadOneofCase.Delivered, response.PayloadCase);
            delivered.Add(response.Delivered);
            await call.RequestStream.WriteAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = response.Delivered.LockId } });
        }
        await call.RequestStream.CompleteAsync();

        // The server applies acks after the client stops writing and ends the call only once they're
        // all applied - wait for that, or the dequeue below can race the last ack and see 423.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await call.ResponseStream.MoveNext(cts.Token))
        {
            Assert.NotEqual(ConsumeResponse.PayloadOneofCase.SettleFailed, call.ResponseStream.Current.PayloadCase);
        }

        Assert.Equal(new[] { 1, 2, 3 }, delivered.Select(d => JsonDocument.Parse(d.Payload).RootElement.GetProperty("seq").GetInt32()));
        Assert.All(delivered, d => Assert.Equal(1, d.DeliveryCount));

        var dequeue = await fixture.ApiClient.PostAsync($"/queue/{queueId}/dequeue", null);
        Assert.Equal(HttpStatusCode.NoContent, dequeue.StatusCode);
    }

    [Fact]
    public async Task Consume_NackedItemIsRedeliveredWithItsDeliveryCount()
    {
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, new { seq = 1 });

        using var call = CreateGrpcClient().Consume();
        await call.RequestStream.WriteAsync(Start(queueId, prefetchCount: 1));

        var first = (await NextAsync(call)).Delivered;
        await call.RequestStream.WriteAsync(new ConsumeRequest { Nack = new ConsumeNack { LockId = first.LockId } });
        var second = (await NextAsync(call)).Delivered;
        await call.RequestStream.WriteAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = second.LockId } });
        await call.RequestStream.CompleteAsync();

        Assert.Equal(first.Payload, second.Payload);
        Assert.Equal(1, first.DeliveryCount);
        Assert.Equal(2, second.DeliveryCount);
    }

    [Fact]
    public async Task Consume_KeepsAnUnsettledLockAlivePastItsTtl()
    {
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, new { seq = 1 });

        using var call = CreateGrpcClient().Consume();
        await call.RequestStream.WriteAsync(Start(queueId, prefetchCount: 1, lockTtlSeconds: 2));

        var delivered = (await NextAsync(call)).Delivered;
        await Task.Delay(TimeSpan.FromSeconds(6));

        // Still locked by this stream: no other consumer can take it.
        var competing = await fixture.ApiClient.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue")
        {
            Headers = { { "daprmq-require-ack", "true" }, { "daprmq-allow-competing-consumers", "true" } }
        });
        Assert.Equal(HttpStatusCode.NoContent, competing.StatusCode);

        await call.RequestStream.WriteAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = delivered.LockId } });
        await call.RequestStream.CompleteAsync();

        // The ack was accepted: the stream ends with no SettleFailed frame.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await call.ResponseStream.MoveNext(cts.Token))
        {
            Assert.NotEqual(ConsumeResponse.PayloadOneofCase.SettleFailed, call.ResponseStream.Current.PayloadCase);
        }
    }

    /// <summary>The next lock_lost frame, skipping any other (a lapsed item can be redelivered first).</summary>
    private static async Task<ConsumeLockLost> NextLockLostAsync(AsyncDuplexStreamingCall<ConsumeRequest, ConsumeResponse> call)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (await call.ResponseStream.MoveNext(cts.Token))
        {
            if (call.ResponseStream.Current.PayloadCase == ConsumeResponse.PayloadOneofCase.LockLost)
            {
                return call.ResponseStream.Current.LockLost;
            }
        }
        throw new InvalidOperationException("Consume stream ended without a lock_lost frame");
    }

    [Fact]
    public async Task Consume_HandlerRunsPastTheRenewalLimit_IsToldItsLockIsLost()
    {
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, new { seq = 1 });

        using var call = CreateGrpcClient().Consume();
        var start = Start(queueId, prefetchCount: 1, lockTtlSeconds: 2);
        start.Start.LockRenewal = ConsumeLockRenewal.RenewStarted;
        start.Start.MaxRenewalSeconds = 1;
        await call.RequestStream.WriteAsync(start);

        var delivered = (await NextAsync(call)).Delivered;
        await call.RequestStream.WriteAsync(new ConsumeRequest { Started = new ConsumeStarted { LockIds = { delivered.LockId } } });

        var lost = await NextLockLostAsync(call);

        Assert.Equal(delivered.LockId, lost.LockId);
        Assert.Equal("RENEWAL_LIMIT", lost.Reason);
        await call.RequestStream.CompleteAsync();
    }

    [Fact]
    public async Task Consume_LockRemovedByAnotherClient_IsReportedLostAtTheNextRenewal()
    {
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, new { seq = 1 });

        using var call = CreateGrpcClient().Consume();
        await call.RequestStream.WriteAsync(Start(queueId, prefetchCount: 1, lockTtlSeconds: 4));
        var delivered = (await NextAsync(call)).Delivered;

        var deadLetter = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/deadletter", new ApiDeadLetterRequest(delivered.LockId));
        Assert.Equal(HttpStatusCode.OK, deadLetter.StatusCode);

        var lost = await NextLockLostAsync(call);

        Assert.Equal(delivered.LockId, lost.LockId);
        Assert.Equal("LOCK_NOT_FOUND", lost.Reason);
        await call.RequestStream.CompleteAsync();
    }

    [Fact]
    public async Task Consume_DisconnectReturnsOutstandingItemsStraightAway()
    {
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, new { seq = 1 });

        using (var call = CreateGrpcClient().Consume())
        {
            await call.RequestStream.WriteAsync(Start(queueId, prefetchCount: 1, lockTtlSeconds: 300));
            await NextAsync(call);
            await call.RequestStream.CompleteAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (await call.ResponseStream.MoveNext(cts.Token))
            {
            }
        }

        // Well inside the 300s lock: the item is back because the stream nacked it on the way out.
        var dequeue = await fixture.ApiClient.PostAsync($"/queue/{queueId}/dequeue", null);
        Assert.Equal(HttpStatusCode.OK, dequeue.StatusCode);
    }

    private async Task<HttpResponseMessage> DequeueCompetingAsync(string queueId) =>
        await fixture.ApiClient.SendAsync(new HttpRequestMessage(HttpMethod.Post, $"/queue/{queueId}/dequeue")
        {
            Headers = { { "daprmq-require-ack", "true" }, { "daprmq-allow-competing-consumers", "true" } }
        });

    [Fact]
    public async Task Consume_BrokenConnection_KeepsTheLock_AndANewStreamReclaimsAndAcksIt()
    {
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, new { seq = 1 });
        await using var proxy = new TcpProxy(fixture.GrpcUrl);

        using var broken = CreateGrpcClient(proxy.Url).Consume();
        var start = Start(queueId, prefetchCount: 1);
        start.Start.KeepLocksOnBreak = true;
        await broken.RequestStream.WriteAsync(start);
        var delivered = (await NextAsync(broken)).Delivered;
        proxy.BreakConnections();
        await Task.Delay(TimeSpan.FromSeconds(2)); // long enough for the server to see the break

        using (var other = await DequeueCompetingAsync(queueId))
        {
            Assert.Equal(HttpStatusCode.NoContent, other.StatusCode); // still ours
        }

        using var call = CreateGrpcClient().Consume();
        start.Start.HeldLocks.Add(new ConsumeHeldLock { LockId = delivered.LockId, StartedSecondsAgo = 2 });
        await call.RequestStream.WriteAsync(start);
        await call.RequestStream.WriteAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = delivered.LockId } });
        await call.RequestStream.CompleteAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.False(await call.ResponseStream.MoveNext(cts.Token), "Expected no frames: the ack was accepted and nothing was redelivered");
        using var after = await fixture.ApiClient.PostAsync($"/queue/{queueId}/dequeue", null);
        Assert.Equal(HttpStatusCode.NoContent, after.StatusCode);
    }

    [Fact]
    public async Task Consume_ReclaimingALockThatExpired_ReportsItLost()
    {
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, new { seq = 1 });
        await using var proxy = new TcpProxy(fixture.GrpcUrl);

        using var broken = CreateGrpcClient(proxy.Url).Consume();
        var start = Start(queueId, prefetchCount: 1, lockTtlSeconds: 2);
        start.Start.KeepLocksOnBreak = true;
        await broken.RequestStream.WriteAsync(start);
        var delivered = (await NextAsync(broken)).Delivered;
        proxy.BreakConnections();
        await Task.Delay(TimeSpan.FromSeconds(4));

        using var call = CreateGrpcClient().Consume();
        start.Start.HeldLocks.Add(new ConsumeHeldLock { LockId = delivered.LockId });
        await call.RequestStream.WriteAsync(start);

        Assert.Equal(delivered.LockId, (await NextLockLostAsync(call)).LockId);
        await call.RequestStream.CompleteAsync();
    }

    [Fact]
    public async Task Consume_ConnectionGoesSilent_ServerNoticesAndStopsRenewing()
    {
        // Nothing closes, so only an unanswered ping tells the server: 10s to send it, 10s to give up.
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, new { seq = 1 });
        await using var proxy = new TcpProxy(fixture.GrpcUrl);

        using var silent = CreateGrpcClient(proxy.Url).Consume();
        var start = Start(queueId, prefetchCount: 1, lockTtlSeconds: 2);
        start.Start.KeepLocksOnBreak = true;
        await silent.RequestStream.WriteAsync(start);
        await NextAsync(silent);
        proxy.GoSilent();

        var deadline = DateTime.UtcNow.AddSeconds(35);
        var status = HttpStatusCode.NoContent;
        while (status != HttpStatusCode.OK && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500);
            using var response = await DequeueCompetingAsync(queueId);
            status = response.StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, status);
    }

    [Fact]
    public async Task Consume_FirstMessageNotStart_EndsWithError()
    {
        using var call = CreateGrpcClient().Consume();
        await call.RequestStream.WriteAsync(new ConsumeRequest { Ack = new ConsumeAck { LockId = "nope" } });

        var response = await NextAsync(call);

        Assert.Equal(ConsumeResponse.PayloadOneofCase.Error, response.PayloadCase);
        Assert.Equal("INVALID_ARGUMENT", response.Error.ErrorCode);
    }
}
