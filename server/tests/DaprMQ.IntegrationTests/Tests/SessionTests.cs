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
/// Full HTTP (and, for ConsumeSession, gRPC) contract tests for the sessions feature - exercises
/// the whole stack (QueueController/DaprMQGrpcService -> SessionCoordinatorActor -> per-session
/// QueueActor instances) against a real Dapr sidecar, mirroring LockAndAcknowledgementTests.cs/
/// TopicTests.cs's shape. See the sessions plan, §7 "Testing Strategy" and Acceptance Criteria.
/// </summary>
[Collection("Dapr Collection")]
public class SessionTests(DaprTestFixture fixture)
{
    // Deliberately avoids the literal substring "-session-" in the generated id - QueueActor
    // recognizes a per-session actor purely from its own id containing that marker (accepted,
    // documented risk in QueueActor.cs, same precedent as "-deadletter"/"-sink"), so a base
    // queueId that happens to contain it would itself be misparsed as already session-scoped.
    private string NewQueueId() => $"{fixture.QueueId}-sq-{Guid.NewGuid():N}";

    private async Task EnqueueAsync(string queueId, string? sessionId, object payload, int priority = 1)
    {
        var itemElement = JsonSerializer.SerializeToElement(payload);
        var request = new ApiEnqueueRequest(new List<ApiEnqueueItem> { new ApiEnqueueItem(itemElement.GetRawText(), priority, SessionId: sessionId) });
        var response = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue", request);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"Enqueue failed: {response.StatusCode} - {content}");
    }

    private async Task<HttpResponseMessage> AcceptSessionAsync(string queueId, string? sessionId = null, int leaseSeconds = 30) =>
        await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/sessions/accept", new ApiAcceptSessionRequest(sessionId, leaseSeconds));

    private async Task<ApiAcceptSessionResponse> AcceptSessionSuccessfullyAsync(string queueId, string? sessionId = null, int leaseSeconds = 30)
    {
        var response = await AcceptSessionAsync(queueId, sessionId, leaseSeconds);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"AcceptSession failed: {response.StatusCode} - {content}");
        var result = await response.Content.ReadFromJsonAsync<ApiAcceptSessionResponse>();
        Assert.NotNull(result);
        return result!;
    }

    /// <summary>
    /// An any-available claim. A session is registered by its worker's reporter just after its
    /// first enqueue returns, so the claim is retried until that lands (well within a second).
    /// </summary>
    private async Task<ApiAcceptSessionResponse> ClaimAnyAvailableAsync(string queueId, int leaseSeconds = 30)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        HttpResponseMessage response;
        while ((response = await AcceptSessionAsync(queueId, null, leaseSeconds)).StatusCode == HttpStatusCode.NoContent && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"AcceptSession failed: {response.StatusCode} - {content}");
        return (await response.Content.ReadFromJsonAsync<ApiAcceptSessionResponse>())!;
    }

    private async Task<HttpResponseMessage> RenewAsync(string queueId, string sessionId, string leaseId, int additionalSeconds = 30) =>
        await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/sessions/{sessionId}/renew", new ApiRenewSessionLeaseRequest(leaseId, additionalSeconds));

    private async Task<HttpResponseMessage> ReleaseAsync(string queueId, string sessionId, string leaseId) =>
        await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/sessions/{sessionId}/release", new ApiReleaseSessionRequest(leaseId));

    private async Task<HttpResponseMessage> DequeueAsync(string queueId, string sessionId, string? leaseId, bool requireAck = false, int ttlSeconds = 30)
    {
        var sessionActorId = $"{queueId}-session-{sessionId}";
        var request = new HttpRequestMessage(HttpMethod.Post, $"/queue/{sessionActorId}/dequeue");
        request.Headers.Add("daprmq-require-ack", requireAck ? "true" : "false");
        request.Headers.Add("daprmq-ttl-seconds", ttlSeconds.ToString());
        if (leaseId != null)
        {
            request.Headers.Add("daprmq-lease-id", leaseId);
        }

        return await fixture.ApiClient.SendAsync(request);
    }

    private GrpcService.DaprMQClient CreateGrpcClient(string? url = null)
    {
        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        var channel = GrpcChannel.ForAddress(url ?? fixture.GrpcUrl, new GrpcChannelOptions { HttpHandler = new SocketsHttpHandler() });
        return new GrpcService.DaprMQClient(channel);
    }

    [Fact]
    public async Task Enqueue_WithSessionId_ThenAcceptSessionAndDequeue_ReturnsItemsInFifoOrder()
    {
        var queueId = NewQueueId();
        var sessionId = "order-1";

        await EnqueueAsync(queueId, sessionId, new { seq = 1 });
        await EnqueueAsync(queueId, sessionId, new { seq = 2 });
        await EnqueueAsync(queueId, sessionId, new { seq = 3 });

        var lease = await AcceptSessionSuccessfullyAsync(queueId, sessionId);
        Assert.Equal(sessionId, lease.SessionId);
        Assert.NotEmpty(lease.LeaseId);

        foreach (var expectedSeq in new[] { 1, 2, 3 })
        {
            var dequeueResponse = await DequeueAsync(queueId, sessionId, lease.LeaseId);
            Assert.Equal(HttpStatusCode.OK, dequeueResponse.StatusCode);
            var dequeueResult = await dequeueResponse.Content.ReadFromJsonAsync<ApiDequeueResponse>();
            Assert.NotNull(dequeueResult);
            var item = Assert.Single(dequeueResult!.Items);
            Assert.Equal(expectedSeq, (JsonDocument.Parse(item.Payload!).RootElement).GetProperty("seq").GetInt32());
        }
    }

    [Fact]
    public async Task TwoSessions_IndependentOrderingAndCrossSessionParallelism()
    {
        var queueId = NewQueueId();

        // Interleave enqueues across two sessions to prove they don't share ordering.
        await EnqueueAsync(queueId, "s1", new { session = "s1", seq = 1 });
        await EnqueueAsync(queueId, "s2", new { session = "s2", seq = 1 });
        await EnqueueAsync(queueId, "s1", new { session = "s1", seq = 2 });
        await EnqueueAsync(queueId, "s2", new { session = "s2", seq = 2 });

        var leaseA = await AcceptSessionSuccessfullyAsync(queueId, "s1");
        var leaseB = await AcceptSessionSuccessfullyAsync(queueId, "s2");

        // Dequeue from both sessions concurrently - independent actor instances, no cross-session
        // interference expected (plan §2.1's whole rationale for per-session actors).
        var dequeueTaskA = DequeueAsync(queueId, "s1", leaseA.LeaseId);
        var dequeueTaskB = DequeueAsync(queueId, "s2", leaseB.LeaseId);
        await Task.WhenAll(dequeueTaskA, dequeueTaskB);

        var resultA = await (await dequeueTaskA).Content.ReadFromJsonAsync<ApiDequeueResponse>();
        var resultB = await (await dequeueTaskB).Content.ReadFromJsonAsync<ApiDequeueResponse>();

        Assert.Equal("s1", (JsonDocument.Parse(resultA!.Items[0].Payload!).RootElement).GetProperty("session").GetString());
        Assert.Equal(1, (JsonDocument.Parse(resultA.Items[0].Payload!).RootElement).GetProperty("seq").GetInt32());
        Assert.Equal("s2", (JsonDocument.Parse(resultB!.Items[0].Payload!).RootElement).GetProperty("session").GetString());
        Assert.Equal(1, (JsonDocument.Parse(resultB.Items[0].Payload!).RootElement).GetProperty("seq").GetInt32());

        // Second dequeue on each session continues its own strict FIFO order, unaffected by the other.
        var secondA = await (await DequeueAsync(queueId, "s1", leaseA.LeaseId)).Content.ReadFromJsonAsync<ApiDequeueResponse>();
        var secondB = await (await DequeueAsync(queueId, "s2", leaseB.LeaseId)).Content.ReadFromJsonAsync<ApiDequeueResponse>();
        Assert.Equal(2, (JsonDocument.Parse(secondA!.Items[0].Payload!).RootElement).GetProperty("seq").GetInt32());
        Assert.Equal(2, (JsonDocument.Parse(secondB!.Items[0].Payload!).RootElement).GetProperty("seq").GetInt32());
    }

    [Fact]
    public async Task AcceptSession_TargetedAlreadyLeased_Returns423()
    {
        var queueId = NewQueueId();
        var sessionId = "contended";
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });

        await AcceptSessionSuccessfullyAsync(queueId, sessionId);

        var secondAttempt = await AcceptSessionAsync(queueId, sessionId);
        Assert.Equal(HttpStatusCode.Locked, secondAttempt.StatusCode);
    }

    [Fact]
    public async Task Enqueue_MixedSessionBatch_Returns400AndEnqueuesNothing()
    {
        var queueId = NewQueueId();
        var itemElement = JsonSerializer.SerializeToElement(new { seq = 1 });
        var request = new ApiEnqueueRequest(new List<ApiEnqueueItem>
        {
            new ApiEnqueueItem(itemElement.GetRawText()),
            new ApiEnqueueItem(itemElement.GetRawText(), SessionId: "s1"),
            new ApiEnqueueItem(itemElement.GetRawText(), SessionId: "s2")
        });

        var response = await fixture.ApiClient.PostAsJsonAsync($"/queue/{queueId}/enqueue", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var plainDequeue = await fixture.ApiClient.PostAsync($"/queue/{queueId}/dequeue", null);
        Assert.Equal(HttpStatusCode.NoContent, plainDequeue.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AcceptSessionAsync(queueId, "s1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await AcceptSessionAsync(queueId, "s2")).StatusCode);
    }

    [Fact]
    public async Task AcceptSession_UnknownSessionId_Returns404()
    {
        var queueId = NewQueueId();
        var response = await AcceptSessionAsync(queueId, "never-enqueued-to");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AcceptSession_AnyAvailable_NoSessionsKnown_Returns204()
    {
        var queueId = NewQueueId();
        var response = await AcceptSessionAsync(queueId, sessionId: null);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task AcceptSession_AnyAvailable_ClaimsAKnownSession()
    {
        var queueId = NewQueueId();
        var sessionId = "any-available-target";
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        var lease = await ClaimAnyAvailableAsync(queueId);

        Assert.Equal(sessionId, lease.SessionId);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"claimable after {stopwatch.Elapsed}");
    }

    [Fact]
    public async Task AcceptSession_Targeted_StraightAfterTheFirstEnqueue_Succeeds()
    {
        // Before the reporter's registration lands, the coordinator reads the session itself.
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, "fresh", new { seq = 1 });

        var lease = await AcceptSessionSuccessfullyAsync(queueId, "fresh");

        Assert.Equal("fresh", lease.SessionId);
    }

    [Fact]
    public async Task Enqueue_ToManyNewSessions_RegistersThemAll()
    {
        // Registration is batched by the reporter, so a burst of new sessions all become claimable.
        var queueId = NewQueueId();
        await Task.WhenAll(Enumerable.Range(0, 50).Select(i => EnqueueAsync(queueId, $"s{i}", new { seq = 1 })));

        var claimed = new HashSet<string>();
        for (int i = 0; i < 50; i++)
        {
            claimed.Add((await ClaimAnyAvailableAsync(queueId)).SessionId!);
        }

        Assert.Equal(50, claimed.Count);
    }

    [Fact]
    public async Task AcceptSession_AnyAvailable_SkipsDrainedSessions_AndReturns204WhenNoneHaveWork()
    {
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, "drained", new { seq = 1 });
        var drainLease = await AcceptSessionSuccessfullyAsync(queueId, "drained");
        Assert.Equal(HttpStatusCode.OK, (await DequeueAsync(queueId, "drained", drainLease.LeaseId)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ReleaseAsync(queueId, "drained", drainLease.LeaseId)).StatusCode);
        await EnqueueAsync(queueId, "has-work", new { seq = 1 });

        var lease = await ClaimAnyAvailableAsync(queueId);
        var none = await AcceptSessionAsync(queueId, sessionId: null);

        Assert.Equal("has-work", lease.SessionId);
        Assert.Equal(HttpStatusCode.NoContent, none.StatusCode);
    }

    [Fact]
    public async Task AcceptSession_AnyAvailable_SessionRevivedWhileStillInMemory_BecomesClaimableAgain()
    {
        var queueId = NewQueueId();
        var sessionId = "revived";
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });
        var drainLease = await AcceptSessionSuccessfullyAsync(queueId, sessionId);
        Assert.Equal(HttpStatusCode.OK, (await DequeueAsync(queueId, sessionId, drainLease.LeaseId)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ReleaseAsync(queueId, sessionId, drainLease.LeaseId)).StatusCode);

        // The session actor is still in memory; its worker's reporter sends the revival as soon as it
        // sees the new work.
        await EnqueueAsync(queueId, sessionId, new { seq = 2 });

        var deadline = DateTime.UtcNow.AddSeconds(20);
        HttpResponseMessage claim;
        while ((claim = await AcceptSessionAsync(queueId, sessionId: null)).StatusCode == HttpStatusCode.NoContent && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500);
        }

        Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
        Assert.Equal(sessionId, (await claim.Content.ReadFromJsonAsync<ApiAcceptSessionResponse>())!.SessionId);
    }

    [Fact]
    public async Task Dequeue_OnLeasedSession_WithoutLeaseId_Returns400()
    {
        var queueId = NewQueueId();
        var sessionId = "guard-no-lease";
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });
        await AcceptSessionSuccessfullyAsync(queueId, sessionId);

        var dequeueResponse = await DequeueAsync(queueId, sessionId, leaseId: null);
        Assert.Equal(HttpStatusCode.BadRequest, dequeueResponse.StatusCode);
    }

    [Fact]
    public async Task Dequeue_OnLeasedSession_WithWrongLeaseId_Returns400()
    {
        var queueId = NewQueueId();
        var sessionId = "guard-wrong-lease";
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });
        await AcceptSessionSuccessfullyAsync(queueId, sessionId);

        var dequeueResponse = await DequeueAsync(queueId, sessionId, leaseId: "not-the-real-lease-id");
        Assert.Equal(HttpStatusCode.BadRequest, dequeueResponse.StatusCode);
    }

    [Fact]
    public async Task RenewSessionLease_ExtendsExpiry_KeepsSessionUsablePastOriginalExpiry()
    {
        var queueId = NewQueueId();
        var sessionId = "renew-me";
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });

        // Lease times are kept in whole seconds, so a 3s lease taken late in a second could already
        // count as expired when renewed 2s later; 4s keeps the renewal clear of the boundary.
        var lease = await AcceptSessionSuccessfullyAsync(queueId, sessionId, leaseSeconds: 4);

        await Task.Delay(TimeSpan.FromSeconds(2));

        var renewResponse = await RenewAsync(queueId, sessionId, lease.LeaseId, additionalSeconds: 6);
        Assert.Equal(HttpStatusCode.OK, renewResponse.StatusCode);
        var renewResult = await renewResponse.Content.ReadFromJsonAsync<ApiRenewSessionLeaseResponse>();
        Assert.NotNull(renewResult);

        // The original 4s lease (up to ~5s with whole-second rounding) has expired by now (~2s in +
        // 3s more), but the renewal added 6s on top of the original expiry, so the session is still usable.
        await Task.Delay(TimeSpan.FromSeconds(3));

        var dequeueResponse = await DequeueAsync(queueId, sessionId, lease.LeaseId);
        Assert.Equal(HttpStatusCode.OK, dequeueResponse.StatusCode);
    }

    [Fact]
    public async Task SessionLease_Expires_IsReclaimableByAnotherAcceptSession()
    {
        var queueId = NewQueueId();
        var sessionId = "expires-and-reclaimed";
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });

        var firstLease = await AcceptSessionSuccessfullyAsync(queueId, sessionId, leaseSeconds: 2);

        // Wait past the lease TTL without renewing (2s TTL + buffer, mirroring
        // LockAndAcknowledgementTests.cs's item-lock expiry test timing convention).
        await Task.Delay(TimeSpan.FromSeconds(5));

        var secondLease = await AcceptSessionSuccessfullyAsync(queueId, sessionId);
        Assert.Equal(sessionId, secondLease.SessionId);
        Assert.NotEqual(firstLease.LeaseId, secondLease.LeaseId);

        // The old lease no longer authorizes Dequeue against the session actor.
        var dequeueWithOldLease = await DequeueAsync(queueId, sessionId, firstLease.LeaseId);
        Assert.Equal(HttpStatusCode.BadRequest, dequeueWithOldLease.StatusCode);

        // The new lease does.
        var dequeueWithNewLease = await DequeueAsync(queueId, sessionId, secondLease.LeaseId);
        Assert.Equal(HttpStatusCode.OK, dequeueWithNewLease.StatusCode);
    }

    [Fact]
    public async Task ReleaseSession_FreesImmediately_WithoutWaitingForLeaseExpiry()
    {
        var queueId = NewQueueId();
        var sessionId = "release-me";
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });

        // A long lease that would not naturally expire for the duration of this test.
        var lease = await AcceptSessionSuccessfullyAsync(queueId, sessionId, leaseSeconds: 300);

        var releaseResponse = await ReleaseAsync(queueId, sessionId, lease.LeaseId);
        Assert.Equal(HttpStatusCode.OK, releaseResponse.StatusCode);
        var releaseResult = await releaseResponse.Content.ReadFromJsonAsync<ApiReleaseSessionResponse>();
        Assert.NotNull(releaseResult);
        Assert.True(releaseResult!.Success);

        // Immediately claimable again - proves release doesn't wait out the 300s TTL.
        var reclaimed = await AcceptSessionSuccessfullyAsync(queueId, sessionId);
        Assert.Equal(sessionId, reclaimed.SessionId);
    }

    [Fact]
    public async Task ReleaseSession_CalledTwiceWithSameLeaseId_IsIdempotent()
    {
        var queueId = NewQueueId();
        var sessionId = "release-twice";
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });

        var lease = await AcceptSessionSuccessfullyAsync(queueId, sessionId);

        var firstRelease = await ReleaseAsync(queueId, sessionId, lease.LeaseId);
        Assert.Equal(HttpStatusCode.OK, firstRelease.StatusCode);

        var secondRelease = await ReleaseAsync(queueId, sessionId, lease.LeaseId);
        Assert.Equal(HttpStatusCode.OK, secondRelease.StatusCode);
        var secondResult = await secondRelease.Content.ReadFromJsonAsync<ApiReleaseSessionResponse>();
        Assert.True(secondResult!.Success);
    }

    [Fact]
    public async Task ReleaseSession_WrongLeaseId_Returns400()
    {
        var queueId = NewQueueId();
        var sessionId = "release-wrong-lease";
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });

        await AcceptSessionSuccessfullyAsync(queueId, sessionId);

        var releaseResponse = await ReleaseAsync(queueId, sessionId, "not-the-real-lease-id");
        Assert.Equal(HttpStatusCode.BadRequest, releaseResponse.StatusCode);
    }

    [Fact]
    public async Task ConsumeSession_AssignsDeliversAcksAndReleasesOnDisconnect()
    {
        var queueId = NewQueueId();
        var sessionId = "grpc-consume";

        await EnqueueAsync(queueId, sessionId, new { seq = 1 });
        await EnqueueAsync(queueId, sessionId, new { seq = 2 });

        var client = CreateGrpcClient();
        using var call = client.ConsumeSession();

        await call.RequestStream.WriteAsync(new ConsumeSessionRequest
        {
            Start = new ConsumeSessionStart { QueueId = queueId, SessionId = sessionId, LeaseSeconds = 30, PrefetchCount = 5 }
        });

        var delivered = new List<SessionDelivered>();
        string? assignedSessionId = null;

        var readTask = Task.Run(async () =>
        {
            await foreach (var response in call.ResponseStream.ReadAllAsync())
            {
                if (response.PayloadCase == ConsumeSessionResponse.PayloadOneofCase.SessionAssigned)
                {
                    assignedSessionId = response.SessionAssigned.SessionId;
                }
                else if (response.PayloadCase == ConsumeSessionResponse.PayloadOneofCase.Delivered)
                {
                    delivered.Add(response.Delivered);
                    await call.RequestStream.WriteAsync(new ConsumeSessionRequest
                    {
                        Ack = new ConsumeSessionAck { LockId = response.Delivered.LockId }
                    });

                    if (delivered.Count >= 2)
                    {
                        await call.RequestStream.CompleteAsync();
                    }
                }
            }
        });

        var completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(15))) == readTask;
        Assert.True(completed, "ConsumeSession stream did not deliver and drain both items within timeout");
        await readTask;

        Assert.Equal(sessionId, assignedSessionId);
        Assert.Equal(2, delivered.Count);

        // Disconnect should have released the session immediately (well under the 30s lease) -
        // a fresh targeted AcceptSession should succeed right away.
        var reclaimed = await AcceptSessionSuccessfullyAsync(queueId, sessionId);
        Assert.Equal(sessionId, reclaimed.SessionId);
    }

    [Fact]
    public async Task ConsumeSession_IdleTimeoutElapsed_EndsStreamWithSessionDrained_AndReleasesImmediately()
    {
        var queueId = NewQueueId();
        var sessionId = "idle-drain-me";

        await EnqueueAsync(queueId, sessionId, new { seq = 1 });

        var client = CreateGrpcClient();
        using var call = client.ConsumeSession();

        // Long lease (so renewal never interferes) but a short idle timeout - the item is
        // consumed and acked immediately, then the session sits empty until the idle timeout
        // fires on its own. No explicit disconnect from the client side.
        await call.RequestStream.WriteAsync(new ConsumeSessionRequest
        {
            Start = new ConsumeSessionStart { QueueId = queueId, SessionId = sessionId, LeaseSeconds = 30, PrefetchCount = 5, SessionIdleTimeoutSeconds = 2 }
        });

        SessionDrained? drained = null;
        var delivered = new List<SessionDelivered>();

        var readTask = Task.Run(async () =>
        {
            await foreach (var response in call.ResponseStream.ReadAllAsync())
            {
                if (response.PayloadCase == ConsumeSessionResponse.PayloadOneofCase.Delivered)
                {
                    delivered.Add(response.Delivered);
                    await call.RequestStream.WriteAsync(new ConsumeSessionRequest
                    {
                        Ack = new ConsumeSessionAck { LockId = response.Delivered.LockId }
                    });
                }
                else if (response.PayloadCase == ConsumeSessionResponse.PayloadOneofCase.SessionDrained)
                {
                    drained = response.SessionDrained;
                }
            }
        });

        var completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(15))) == readTask;
        Assert.True(completed, "ConsumeSession stream did not end with SessionDrained within timeout");
        await readTask;

        Assert.Single(delivered);
        Assert.NotNull(drained);
        Assert.Equal(sessionId, drained!.SessionId);

        // Released immediately once drained - no need to wait out the 30s lease.
        var reclaimed = await AcceptSessionSuccessfullyAsync(queueId, sessionId);
        Assert.Equal(sessionId, reclaimed.SessionId);
    }

    /// <summary>Runs one any-available stream until it drains; returns the session it was given.</summary>
    private async Task<string> DrainAnyAvailableStreamAsync(GrpcService.DaprMQClient client, string queueId)
    {
        // Sessions register just after their enqueue returns: retry a stream that found none yet.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            var assigned = await TryDrainAnyAvailableStreamAsync(client, queueId);
            if (assigned != null || DateTime.UtcNow > deadline)
            {
                Assert.NotNull(assigned);
                return assigned!;
            }
            await Task.Delay(50);
        }
    }

    /// <summary>Null when the stream ended with NO_SESSIONS_AVAILABLE.</summary>
    private async Task<string?> TryDrainAnyAvailableStreamAsync(GrpcService.DaprMQClient client, string queueId)
    {
        using var call = client.ConsumeSession();
        await call.RequestStream.WriteAsync(new ConsumeSessionRequest
        {
            Start = new ConsumeSessionStart { QueueId = queueId, LeaseSeconds = 30, PrefetchCount = 1, SessionIdleTimeoutSeconds = 1 }
        });

        string? assigned = null;
        bool noSessions = false;
        var readTask = Task.Run(async () =>
        {
            await foreach (var response in call.ResponseStream.ReadAllAsync())
            {
                if (response.PayloadCase == ConsumeSessionResponse.PayloadOneofCase.SessionAssigned)
                {
                    assigned = response.SessionAssigned.SessionId;
                }
                else if (response.PayloadCase == ConsumeSessionResponse.PayloadOneofCase.Delivered)
                {
                    await call.RequestStream.WriteAsync(new ConsumeSessionRequest { Ack = new ConsumeSessionAck { LockId = response.Delivered.LockId } });
                }
                else if (response.PayloadCase == ConsumeSessionResponse.PayloadOneofCase.Error
                    && response.Error.ErrorCode == "NO_SESSIONS_AVAILABLE")
                {
                    noSessions = true;
                }
                else
                {
                    Assert.Equal(ConsumeSessionResponse.PayloadOneofCase.SessionDrained, response.PayloadCase);
                }
            }
        });

        var completed = await Task.WhenAny(readTask, Task.Delay(TimeSpan.FromSeconds(15))) == readTask;
        Assert.True(completed, "ConsumeSession stream did not drain within timeout");
        await readTask;
        if (noSessions)
        {
            return null;
        }
        Assert.NotNull(assigned);
        return assigned!;
    }

    [Fact]
    public async Task ConsumeSession_AnyAvailableStreamsInTurn_EachGetsTheNextSession_AndDrainedOnesAreReleased()
    {
        var queueId = NewQueueId();
        await EnqueueAsync(queueId, "first", new { seq = 1 });
        await EnqueueAsync(queueId, "second", new { seq = 1 });
        var client = CreateGrpcClient();

        // The second stream starts as the first drains: on one gateway, its claim also ends the
        // first stream's lease (ReleaseAndAcceptSession).
        var claimed = new[] { await DrainAnyAvailableStreamAsync(client, queueId), await DrainAnyAvailableStreamAsync(client, queueId) };

        Assert.Equal(["first", "second"], claimed.Order());
        foreach (var sessionId in claimed)
        {
            // Released within the handoff window (500ms), well before the 30s lease would lapse.
            HttpResponseMessage? response = null;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                response = await AcceptSessionAsync(queueId, sessionId);
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    break;
                }
                await Task.Delay(100);
            }
            Assert.Equal(HttpStatusCode.OK, response!.StatusCode);
        }
    }

    [Fact]
    public async Task SessionLease_ExpiresAfterDirectorySweepSawItAbsent_ExpiryReminderStillReapsLockRecord()
    {
        var queueId = NewQueueId();
        var sessionId = "swept-then-leased";

        // First enqueue activates this queue's SessionCoordinatorActor via its worker's report,
        // which reads session-lock_{sessionId} while it doesn't exist yet, caching "not found".
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });
        await Task.Delay(TimeSpan.FromSeconds(3));

        // AcceptSession (a reentrancy-scoped method call - its own tracker) creates the lock.
        await AcceptSessionSuccessfullyAsync(queueId, sessionId, leaseSeconds: 2);
        Assert.True(await fixture.Environment.ActorStateExistsAsync("SessionCoordinatorActor", queueId, $"session-lock_{sessionId}"));

        // The lease-expiry reminder (default tracker again) must see the lock and reap it. With
        // Dapr.Actors 1.18.9, SyncDefaultTracker skips the cached "not found" entry, so the
        // reminder still believes the lock is absent and leaves the expired record behind.
        await Task.Delay(TimeSpan.FromSeconds(6));
        Assert.False(
            await fixture.Environment.ActorStateExistsAsync("SessionCoordinatorActor", queueId, $"session-lock_{sessionId}"),
            "Expired session-lock record was not reaped by the lease-expiry reminder - the default " +
            "state tracker likely served a stale \"not found\" cached by the directory sweep.");
    }

    // --- Resuming a session on another stream ---

    private static ConsumeSessionRequest ConsumeStart(string queueId, string sessionId, int prefetchCount, int leaseSeconds = 30) => new()
    {
        Start = new ConsumeSessionStart
        {
            QueueId = queueId, SessionId = sessionId, LeaseSeconds = leaseSeconds, PrefetchCount = prefetchCount, SessionIdleTimeoutSeconds = 60
        }
    };

    private static async Task<ConsumeSessionResponse> NextFrameAsync(AsyncDuplexStreamingCall<ConsumeSessionRequest, ConsumeSessionResponse> call)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Assert.True(await call.ResponseStream.MoveNext(cts.Token), "The stream ended");
        return call.ResponseStream.Current;
    }

    /// <summary>Claims the session through a connection that then breaks, with its first items delivered.</summary>
    private async Task<(ConsumeSessionRequest Start, List<string> LockIds)> ClaimThenBreakAsync(
        TcpProxy proxy, string queueId, string sessionId, int prefetchCount, int leaseSeconds = 30)
    {
        using var broken = CreateGrpcClient(proxy.Url).ConsumeSession();
        var start = ConsumeStart(queueId, sessionId, prefetchCount, leaseSeconds);
        await broken.RequestStream.WriteAsync(start);
        start.Start.ResumeToken = (await NextFrameAsync(broken)).SessionAssigned.ResumeToken;
        var lockIds = new List<string>();
        while (lockIds.Count < prefetchCount)
        {
            lockIds.Add((await NextFrameAsync(broken)).Delivered.LockId);
        }
        proxy.BreakConnections();
        await Task.Delay(TimeSpan.FromSeconds(2)); // long enough for the server to see the break
        return (start, lockIds);
    }

    [Fact]
    public async Task ConsumeSession_BrokenConnection_KeepsTheSession_AndANewStreamResumesIt()
    {
        var (queueId, sessionId) = (NewQueueId(), "resumed");
        for (var seq = 1; seq <= 3; seq++)
        {
            await EnqueueAsync(queueId, sessionId, new { seq });
        }
        await using var proxy = new TcpProxy(fixture.GrpcUrl);
        var (start, lockIds) = await ClaimThenBreakAsync(proxy, queueId, sessionId, prefetchCount: 2);

        using (var other = await AcceptSessionAsync(queueId, sessionId))
        {
            Assert.Equal((HttpStatusCode)423, other.StatusCode); // still ours
        }

        // The first item is still in hand; the second never arrived, so it's delivered again, before the third.
        using var call = CreateGrpcClient().ConsumeSession();
        start.Start.HeldLockIds.Add(lockIds[0]);
        await call.RequestStream.WriteAsync(start);
        var assigned = (await NextFrameAsync(call)).SessionAssigned;
        Assert.Equal((sessionId, start.Start.ResumeToken), (assigned.SessionId, assigned.ResumeToken));
        await call.RequestStream.WriteAsync(new ConsumeSessionRequest { Ack = new ConsumeSessionAck { LockId = lockIds[0] } });

        for (var seq = 2; seq <= 3; seq++)
        {
            var delivered = (await NextFrameAsync(call)).Delivered;
            Assert.Contains($"\"seq\":{seq}", delivered.Payload);
            await call.RequestStream.WriteAsync(new ConsumeSessionRequest { Ack = new ConsumeSessionAck { LockId = delivered.LockId } });
        }
        await call.RequestStream.CompleteAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Assert.False(await call.ResponseStream.MoveNext(cts.Token), "Expected no more frames: every ack was accepted");

        using var released = await AcceptSessionAsync(queueId, sessionId);
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
    }

    [Fact]
    public async Task ConsumeSession_ResumedWhileTheOldStreamIsOpen_TheOldStreamLosesTheSession()
    {
        var (queueId, sessionId) = (NewQueueId(), "taken-over");
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });
        using var old = CreateGrpcClient().ConsumeSession();
        var start = ConsumeStart(queueId, sessionId, prefetchCount: 2);
        await old.RequestStream.WriteAsync(start);
        start.Start.ResumeToken = (await NextFrameAsync(old)).SessionAssigned.ResumeToken;
        start.Start.HeldLockIds.Add((await NextFrameAsync(old)).Delivered.LockId);

        using var call = CreateGrpcClient().ConsumeSession();
        await call.RequestStream.WriteAsync(start);
        await NextFrameAsync(call);

        Assert.Equal(ConsumeSessionResponse.PayloadOneofCase.SessionLost, (await NextFrameAsync(old)).PayloadCase);
        await call.RequestStream.WriteAsync(new ConsumeSessionRequest { Ack = new ConsumeSessionAck { LockId = start.Start.HeldLockIds[0] } });
        await EnqueueAsync(queueId, sessionId, new { seq = 2 });
        Assert.Contains("\"seq\":2", (await NextFrameAsync(call)).Delivered.Payload);
        await call.RequestStream.CompleteAsync();
    }

    [Fact]
    public async Task ConsumeSession_ResumedAfterTheLeaseRanOut_IsLost()
    {
        var (queueId, sessionId) = (NewQueueId(), "too-late");
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });
        await using var proxy = new TcpProxy(fixture.GrpcUrl);
        var (start, lockIds) = await ClaimThenBreakAsync(proxy, queueId, sessionId, prefetchCount: 1, leaseSeconds: 2);
        await Task.Delay(TimeSpan.FromSeconds(3));

        using var call = CreateGrpcClient().ConsumeSession();
        start.Start.HeldLockIds.Add(lockIds[0]);
        await call.RequestStream.WriteAsync(start);

        Assert.Equal(ConsumeSessionResponse.PayloadOneofCase.SessionLost, (await NextFrameAsync(call)).PayloadCase);
    }

    [Fact]
    public async Task ConsumeSession_ConsumerCrashes_AfterALongStream_TheSessionIsFreeWithinOneLease()
    {
        var (queueId, sessionId) = (NewQueueId(), "crashed");
        await EnqueueAsync(queueId, sessionId, new { seq = 1 });
        await using var proxy = new TcpProxy(fixture.GrpcUrl);
        using var call = CreateGrpcClient(proxy.Url).ConsumeSession();
        await call.RequestStream.WriteAsync(ConsumeStart(queueId, sessionId, prefetchCount: 1, leaseSeconds: 4));
        await NextFrameAsync(call);
        await Task.Delay(TimeSpan.FromSeconds(13)); // several renewals
        proxy.BreakConnections();

        await Task.Delay(TimeSpan.FromSeconds(6));

        using var claimed = await AcceptSessionAsync(queueId, sessionId);
        Assert.Equal(HttpStatusCode.OK, claimed.StatusCode);
    }
}
