using System.Diagnostics;
using Dapr.Actors;
using Dapr.Actors.Runtime;
using Microsoft.Extensions.Time.Testing;
using Moq;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

public class SessionCoordinatorActorTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    private sealed class Harness
    {
        public required SessionCoordinatorActor Actor { get; init; }
        public required Mock<IActorStateManager> State { get; init; }
        public required Dictionary<string, object> Data { get; init; }
        public required Mock<IQueueActorInvoker> Invoker { get; init; }
        public required Mock<IQueueActorStateReader> Reader { get; init; }
        public List<string> RegisteredReminders { get; } = [];
        public List<string> UnregisteredReminders { get; } = [];
        public Dictionary<string, TimeSpan> ReminderDueTimes { get; } = [];

        public DirectorySummary Summary => (DirectorySummary)Data["dir_summary"];

        /// <summary>Every entry, across the buckets.</summary>
        public Dictionary<string, SessionEntry> Directory => Data
            .Where(kv => kv.Key.StartsWith("dir_") && kv.Key != "dir_summary")
            .SelectMany(kv => (Dictionary<string, SessionEntry>)kv.Value)
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        public SessionEntry Entry(string sessionId) => Directory[sessionId];

        /// <summary>The ReadyQueue's live ids, head first (stale items left out).</summary>
        public List<string> ReadyQueue
        {
            get
            {
                var meta = Data.TryGetValue("ready_meta", out var m) ? (ReadyMeta)m : new ReadyMeta();
                var directory = Directory;
                var live = new List<string>();
                for (long k = meta.Head; k <= meta.Tail; k++)
                {
                    if (Data.TryGetValue($"ready_{k}", out var segment))
                    {
                        live.AddRange(((List<ReadyItem>)segment)
                            .Where(i => directory.TryGetValue(i.SessionId, out var e) && e.ReadySeq == i.Seq)
                            .Select(i => i.SessionId));
                    }
                }
                return live;
            }
        }

        /// <summary>Takes the session out of the ReadyQueue the way the coordinator does: its item goes stale.</summary>
        public void Unqueue(string sessionId)
        {
            var key = SessionDirectoryKeys.BucketKeyFor(sessionId);
            var bucket = new Dictionary<string, SessionEntry>((Dictionary<string, SessionEntry>)Data[key]);
            bucket[sessionId] = bucket[sessionId] with { ReadySeq = null };
            Data[key] = bucket;
        }
    }

    private static (Mock<IActorStateManager> mock, Dictionary<string, object> stateData) CreateMockStateManager()
    {
        var mock = new Mock<IActorStateManager>();
        var stateData = new Dictionary<string, object>();

        SetupTryGet<DirectorySummary>(mock, stateData);
        SetupTryGet<Dictionary<string, SessionEntry>>(mock, stateData);
        SetupTryGet<List<ReadyItem>>(mock, stateData);
        SetupTryGet<ReadyMeta>(mock, stateData);
        SetupTryGet<SessionLockState>(mock, stateData);

        mock.Setup(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((string key, object value, CancellationToken ct) =>
            {
                stateData[key] = value;
                return Task.CompletedTask;
            });

        mock.Setup(m => m.RemoveStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string key, CancellationToken ct) =>
            {
                stateData.Remove(key);
                return Task.CompletedTask;
            });

        mock.Setup(m => m.TryRemoveStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) => stateData.Remove(key));

        mock.Setup(m => m.SaveStateAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return (mock, stateData);
    }

    private static void SetupTryGet<T>(Mock<IActorStateManager> mock, Dictionary<string, object> stateData) where T : class =>
        mock.Setup(m => m.TryGetStateAsync<T>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
                stateData.TryGetValue(key, out var v) && v is T value
                    ? new ConditionalValue<T>(true, value)
                    : new ConditionalValue<T>(false, null!));

    /// <summary>
    /// Creates and activates a SessionCoordinatorActor (default id "orders"). SetSessionLease
    /// succeeds and ClearSessionLease reports nothing left unless overridden; every session reads
    /// as empty unless a test sets up its reader. Pass an existing state manager to simulate the
    /// coordinator reactivating over the same state.
    /// </summary>
    private async Task<Harness> CreateAsync(
        (Mock<IActorStateManager> mock, Dictionary<string, object> data)? state = null,
        SessionDirectoryConfig? config = null,
        ICatalogRegistrar? catalogRegistrar = null)
    {
        var (mockStateManager, stateData) = state ?? CreateMockStateManager();
        var registered = new List<string>();
        var unregistered = new List<string>();

        var mockTimerManager = new Mock<ActorTimerManager>();
        mockTimerManager.Setup(m => m.RegisterTimerAsync(It.IsAny<ActorTimer>())).Returns(Task.CompletedTask);
        mockTimerManager.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>()))
            .Callback<ActorReminder>(r => registered.Add(r.Name))
            .Returns(Task.CompletedTask);
        mockTimerManager.Setup(m => m.UnregisterReminderAsync(It.IsAny<ActorReminderToken>()))
            .Callback<ActorReminderToken>(t => unregistered.Add(t.Name))
            .Returns(Task.CompletedTask);

        var mockQueueActorInvoker = new Mock<IQueueActorInvoker>();
        mockQueueActorInvoker.Setup(i => i.InvokeMethodAsync<SetSessionLeaseRequest, SetSessionLeaseResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SetSessionLeaseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SetSessionLeaseResponse { Success = true });
        mockQueueActorInvoker.Setup(i => i.InvokeMethodAsync<ClearSessionLeaseResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClearSessionLeaseResponse { Success = true, Remaining = 0 });

        var mockStateReader = new Mock<IQueueActorStateReader>();
        mockStateReader.Setup(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionActorState(0, 0, null));

        var actorHost = ActorHost.CreateForTest<SessionCoordinatorActor>(new ActorTestOptions
        {
            TimerManager = mockTimerManager.Object,
            ActorId = new ActorId("orders")
        });
        var actor = new SessionCoordinatorActor(actorHost, mockQueueActorInvoker.Object, mockStateReader.Object,
            catalogRegistrar ?? Mock.Of<ICatalogRegistrar>(), config ?? new SessionDirectoryConfig(), _time);

        typeof(Actor).GetProperty("StateManager")?.SetValue(actor, mockStateManager.Object);
        await (Task)typeof(SessionCoordinatorActor)
            .GetMethod("OnActivateAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(actor, null)!;

        var harness = new Harness
        {
            Actor = actor,
            State = mockStateManager,
            Data = stateData,
            Invoker = mockQueueActorInvoker,
            Reader = mockStateReader
        };
        harness.RegisteredReminders.AddRange(registered);
        registered.Clear();
        mockTimerManager.Invocations.Clear();
        mockTimerManager.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>()))
            .Callback<ActorReminder>(r =>
            {
                harness.RegisteredReminders.Add(r.Name);
                harness.ReminderDueTimes[r.Name] = r.DueTime;
            })
            .Returns(Task.CompletedTask);
        mockTimerManager.Setup(m => m.UnregisterReminderAsync(It.IsAny<ActorReminderToken>()))
            .Callback<ActorReminderToken>(t => harness.UnregisteredReminders.Add(t.Name))
            .Returns(Task.CompletedTask);
        return harness;
    }

    /// <summary>Each session reported as having work, one report each, as a worker's reporter would.</summary>
    private static async Task RegisterAsync(Harness h, params string[] sessionIds)
    {
        foreach (var id in sessionIds)
        {
            await h.Actor.ReportSessionChanges(new ReportSessionChangesRequest { Changes = [new SessionChange { SessionId = id, HasWork = true }] });
        }
    }

    private static Task<ReportSessionChangesResponse> ReportAsync(Harness h, string sessionId, bool hasWork) =>
        h.Actor.ReportSessionChanges(new ReportSessionChangesRequest
        {
            Changes = [new SessionChange { SessionId = sessionId, HasWork = hasWork }]
        });

    private static Task PassAsync(Harness h) =>
        h.Actor.ReceiveReminderAsync(SessionCoordinatorActor.EvictionReminderName, [], TimeSpan.Zero, TimeSpan.Zero);

    private static void SessionReads(Harness h, string sessionId, int items, int locks = 0) =>
        h.Reader.Setup(r => r.ReadSessionStateAsync(It.Is<ActorId>(id => id.GetId() == $"orders-session-{sessionId}"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SessionActorState(items, locks, null));

    private void PlantLease(Harness h, string sessionId, double secondsFromNow) =>
        h.Data[$"session-lock_{sessionId}"] = new SessionLockState
        {
            SessionId = sessionId,
            LeaseId = "planted",
            CreatedAt = _time.GetUtcNow().AddSeconds(-60).ToUnixTimeSeconds(),
            ExpiresAt = _time.GetUtcNow().AddSeconds(secondsFromNow).ToUnixTimeSeconds()
        };

    private void PastDeferralWindow() => _time.Advance(TimeSpan.FromSeconds(31));

    // Past the longest lease a claim can take, so a lease-expiry reminder finds its lease lapsed.
    private void PastLease() => _time.Advance(TimeSpan.FromSeconds(301));

    /// <summary>Registers then reports the session empty after the deferral window: an Idle entry.</summary>
    private async Task MakeIdleAsync(Harness h, string sessionId)
    {
        await RegisterAsync(h, sessionId);
        PastDeferralWindow();
        await ReportAsync(h, sessionId, hasWork: false);
    }

    // --- Activation ---

    [Fact]
    public async Task OnActivate_RegistersTheQueueInTheCatalog()
    {
        var registrar = new Mock<ICatalogRegistrar>();

        await CreateAsync(catalogRegistrar: registrar.Object);

        registrar.Verify(r => r.Register(It.Is<CatalogEntry>(e => e.Id == "orders" && e.Kind == CatalogEntryKind.Queue)), Times.Once);
    }

    [Fact]
    public async Task OnActivate_EmptyDirectory_RegistersNoEvictionReminder_AndWritesNothing()
    {
        var h = await CreateAsync();

        Assert.Empty(h.RegisteredReminders);
        Assert.Empty(h.Data);
    }

    [Fact]
    public async Task OnActivate_ReadsOnlyTheSummary_NotTheBuckets()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-1", "order-2");
        h.State.Invocations.Clear();

        var again = await CreateAsync(state: (h.State, h.Data));

        again.State.Verify(m => m.TryGetStateAsync<Dictionary<string, SessionEntry>>(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
        Assert.Contains(SessionCoordinatorActor.EvictionReminderName, again.RegisteredReminders);
    }

    [Fact]
    public async Task Report_ActiveTwice_DoesNotDuplicateOrWriteAgain()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        h.State.Invocations.Clear();

        await RegisterAsync(h, "order-42");

        Assert.Equal(["order-42"], h.ReadyQueue);
        Assert.Equal(new DirectorySummary { TotalCount = 1, ActiveCount = 1 }, h.Summary);
        h.State.Verify(m => m.SaveStateAsync(It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task Report_EmptySessionId_IsIgnored()
    {
        var h = await CreateAsync();

        await RegisterAsync(h, "");

        Assert.Empty(h.Directory);
    }

    [Fact]
    public async Task Report_FirstEntry_RegistersEvictionReminderOnce()
    {
        var h = await CreateAsync();

        await RegisterAsync(h, "order-42");
        await RegisterAsync(h, "order-43");

        Assert.Equal([SessionCoordinatorActor.EvictionReminderName], h.RegisteredReminders);
    }

    [Fact]
    public async Task Report_ActiveForLeasedIdleSession_BecomesActiveButNotQueued()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");
        PlantLease(h, "order-42", secondsFromNow: 60);
        h.Unqueue("order-42");

        await RegisterAsync(h, "order-42");

        Assert.True(h.Entry("order-42").Active);
        Assert.False(h.Entry("order-42").Queued);
        Assert.Empty(h.ReadyQueue);
    }

    // --- ReportSessionChanges ---

    [Fact]
    public async Task Report_EmptyAfterDeferralWindow_MarksIdle()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        PastDeferralWindow();

        var response = await ReportAsync(h, "order-42", hasWork: false);

        Assert.Empty(response.Deferred);
        Assert.False(h.Entry("order-42").Active);
        Assert.NotNull(h.Entry("order-42").IdleSince);
        Assert.Equal(new DirectorySummary { TotalCount = 1, ActiveCount = 0 }, h.Summary);
    }

    [Fact]
    public async Task Report_EmptyWithinDeferralWindow_IsDeferredAndNothingWritten()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        _time.Advance(TimeSpan.FromSeconds(5));
        h.State.Invocations.Clear();

        var response = await ReportAsync(h, "order-42", hasWork: false);

        Assert.Equal(["order-42"], response.Deferred);
        Assert.True(h.Entry("order-42").Active);
        h.State.Verify(m => m.SaveStateAsync(It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task Report_EmptyForUnknownOrIdleSession_IsIgnored()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");
        h.State.Invocations.Clear();

        var response = await h.Actor.ReportSessionChanges(new ReportSessionChangesRequest
        {
            Changes = [new SessionChange { SessionId = "order-42" }, new SessionChange { SessionId = "order-99" }]
        });

        Assert.Empty(response.Deferred);
        Assert.False(h.Directory.ContainsKey("order-99"));
        h.State.Verify(m => m.SaveStateAsync(It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task Report_ActiveForIdleSession_ReactivatesAndRequeuesAtTheTail()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");
        await h.Actor.AcceptSession(new AcceptSessionRequest()); // drops the stale id order-42 left behind
        await RegisterAsync(h, "order-43");

        await ReportAsync(h, "order-42", hasWork: true);

        Assert.True(h.Entry("order-42").Active);
        Assert.Equal(["order-43", "order-42"], h.ReadyQueue);
        Assert.Equal(2, h.Summary.ActiveCount);
    }

    [Fact]
    public async Task Report_ActiveForUnknownSession_AddsIt()
    {
        var h = await CreateAsync();

        await ReportAsync(h, "order-42", hasWork: true);

        Assert.True(h.Entry("order-42").Active);
        Assert.Equal(new DirectorySummary { TotalCount = 1, ActiveCount = 1 }, h.Summary);
    }

    [Fact]
    public async Task Report_ActiveRefreshesTheDeferralWindow()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        PastDeferralWindow();
        await ReportAsync(h, "order-42", hasWork: true);
        _time.Advance(TimeSpan.FromSeconds(5));

        var response = await ReportAsync(h, "order-42", hasWork: false);

        Assert.Equal(["order-42"], response.Deferred);
    }

    [Fact]
    public async Task AfterReactivation_EmptyIsDeferredForOneWindow()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        PastDeferralWindow();

        var reactivated = await CreateAsync(state: (h.State, h.Data));
        var deferred = await ReportAsync(reactivated, "order-42", hasWork: false);
        PastDeferralWindow();
        var applied = await ReportAsync(reactivated, "order-42", hasWork: false);

        Assert.Equal(["order-42"], deferred.Deferred);
        Assert.Empty(applied.Deferred);
        Assert.False(reactivated.Entry("order-42").Active);
    }

    // --- The ReadyQueue's stale items ---

    [Fact]
    public async Task AnyAvailable_StaleItemsAhead_AreDroppedWithoutLeaseReads_AndTheLiveOneIsClaimed()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "gone-1", "gone-2", "live");
        h.Unqueue("gone-1");
        h.Unqueue("gone-2");
        h.State.Invocations.Clear();

        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());

        Assert.Equal("live", claim.SessionId);
        h.State.Verify(m => m.TryGetStateAsync<SessionLockState>("session-lock_gone-1", It.IsAny<CancellationToken>()), Times.Never());
        h.State.Verify(m => m.TryGetStateAsync<SessionLockState>("session-lock_gone-2", It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task AnyAvailable_StaleDropsDontCountTowardTheClaimAttempts()
    {
        // 20 stale items ahead of a live one: more than MaxClaimAttempts (16), still claimed.
        var h = await CreateAsync();
        var gone = Enumerable.Range(0, 20).Select(i => $"gone-{i}").ToArray();
        await RegisterAsync(h, [.. gone, "live"]);
        foreach (var id in gone)
        {
            h.Unqueue(id);
        }

        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());

        Assert.Equal("live", claim.SessionId);
    }

    [Fact]
    public async Task AnyAvailable_StaleDropsStopAtTheirCap_AndTheNextClaimCarriesOn()
    {
        var h = await CreateAsync();
        var gone = Enumerable.Range(0, 600).Select(i => $"gone-{i}").ToArray();
        await RegisterAsync(h, [.. gone, "live"]);
        foreach (var id in gone)
        {
            h.Unqueue(id);
        }

        var first = await h.Actor.AcceptSession(new AcceptSessionRequest());
        var second = await h.Actor.AcceptSession(new AcceptSessionRequest());

        Assert.Equal("NO_SESSIONS_AVAILABLE", first.ErrorCode);
        Assert.Equal("live", second.SessionId);
    }

    [Fact]
    public async Task AnyAvailable_Claim_WritesOnlyItsOwnBucket()
    {
        var h = await CreateAsync();
        var ids = Enumerable.Range(0, 200).Select(i => $"s{i}").ToArray();
        await RegisterAsync(h, ids);
        h.State.Invocations.Clear();

        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());

        var written = h.State.Invocations.Where(i => i.Method.Name == "SetStateAsync").Select(i => (string)i.Arguments[0]).ToList();
        Assert.Equal([SessionDirectoryKeys.BucketKeyFor(claim.SessionId!)], written.Where(k => k.StartsWith("dir_") && k != "dir_summary").Distinct());
        Assert.Contains($"session-lock_{claim.SessionId}", written);
    }

    // --- AcceptSession: targeted ---

    [Fact]
    public async Task AcceptSession_Targeted_UnknownSession_ReturnsSessionNotFound()
    {
        var h = await CreateAsync();

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42" });

        Assert.False(result.Success);
        Assert.Equal("SESSION_NOT_FOUND", result.ErrorCode);
    }

    [Fact]
    public async Task AcceptSession_Targeted_EnqueuedButNotYetRegistered_RegistersAndClaimsInOneTurn()
    {
        // The reporter registers a new session shortly after its enqueue; a targeted accept in
        // between reads the session itself.
        var h = await CreateAsync();
        SessionReads(h, "order-42", items: 3);
        h.State.Invocations.Clear();

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42" });

        Assert.True(result.Success);
        Assert.Equal("order-42", result.SessionId);
        Assert.True(h.Entry("order-42").Active);
        Assert.Equal(1, h.Summary.TotalCount);
        Assert.Equal(1, h.Summary.ActiveCount);
        Assert.True(h.Data.ContainsKey("session-lock_order-42"));
        h.State.Verify(m => m.SaveStateAsync(It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task AcceptSession_Targeted_UnknownSessionReadFails_ReturnsSessionNotFound()
    {
        var h = await CreateAsync();
        h.Reader.Setup(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("sidecar down"));

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42" });

        Assert.Equal("SESSION_NOT_FOUND", result.ErrorCode);
        Assert.False(h.Directory.ContainsKey("order-42"));
    }

    [Fact]
    public async Task ReportSessionChanges_UnknownSessions_MakeNoLeaseReads()
    {
        // A session with no entry has never been claimed, so a batch of new sessions reads no leases.
        var h = await CreateAsync();
        h.State.Invocations.Clear();

        await h.Actor.ReportSessionChanges(new ReportSessionChangesRequest
        {
            Changes = [new SessionChange { SessionId = "a", HasWork = true }, new SessionChange { SessionId = "b", HasWork = true }]
        });

        Assert.Equal(["a", "b"], h.ReadyQueue);
        h.State.Verify(m => m.TryGetStateAsync<SessionLockState>(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task AcceptSession_Targeted_ClaimsAndSyncsLease()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42", LeaseSeconds = 30 });

        Assert.True(result.Success);
        Assert.Equal("order-42", result.SessionId);
        h.Invoker.Verify(i => i.InvokeMethodAsync<SetSessionLeaseRequest, SetSessionLeaseResponse>(
            It.Is<ActorId>(id => id.GetId() == "orders-session-order-42"),
            "SetSessionLease",
            It.Is<SetSessionLeaseRequest>(r => r.LeaseId == result.LeaseId),
            It.IsAny<CancellationToken>()), Times.Once());
        Assert.Equal(result.LeaseId, ((SessionLockState)h.Data["session-lock_order-42"]).LeaseId);
    }

    [Fact]
    public async Task AcceptSession_Targeted_IdleSession_CanStillBeClaimed()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42" });

        Assert.True(result.Success);
    }

    [Fact]
    public async Task AcceptSession_Targeted_AlreadyLeased_ReturnsSessionLocked()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42", LeaseSeconds = 30 });

        var second = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42", LeaseSeconds = 30 });

        Assert.False(second.Success);
        Assert.Equal("SESSION_LOCKED", second.ErrorCode);
    }

    [Fact]
    public async Task AcceptSession_Targeted_ExpiredLease_CanBeReclaimed()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        PlantLease(h, "order-42", secondsFromNow: -10);

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42", LeaseSeconds = 30 });

        Assert.True(result.Success);
        Assert.NotEqual("planted", result.LeaseId);
    }

    [Fact]
    public async Task AcceptSession_Targeted_WhenSyncFails_ReturnsSessionActorUnavailable_AndWritesNoLease()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        h.Invoker.Setup(i => i.InvokeMethodAsync<SetSessionLeaseRequest, SetSessionLeaseResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SetSessionLeaseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SetSessionLeaseResponse { Success = false });

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42" });

        Assert.False(result.Success);
        Assert.Equal("SESSION_ACTOR_UNAVAILABLE", result.ErrorCode);
        Assert.False(h.Data.ContainsKey("session-lock_order-42"));
    }

    // --- AcceptSession: any available ---

    [Fact]
    public async Task AcceptSession_AnyAvailable_EmptyDirectory_ReturnsNoSessionsAvailable()
    {
        var h = await CreateAsync();

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest());

        Assert.False(result.Success);
        Assert.Equal("NO_SESSIONS_AVAILABLE", result.ErrorCode);
    }

    [Fact]
    public async Task AcceptSession_AnyAvailable_ClaimsInFifoOrder_AndPopsTheQueue()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await RegisterAsync(h, "order-43");
        await RegisterAsync(h, "order-44");

        var claimed = new List<string>();
        for (int i = 0; i < 3; i++)
        {
            claimed.Add((await h.Actor.AcceptSession(new AcceptSessionRequest())).SessionId!);
        }

        Assert.Equal(["order-42", "order-43", "order-44"], claimed);
        Assert.Empty(h.ReadyQueue);
        Assert.All(h.Directory.Values, e => Assert.False(e.Queued));
    }

    [Fact]
    public async Task AcceptSession_AnyAvailable_NeverReturnsAnIdleSession()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");
        await MakeIdleAsync(h, "order-43");

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest());

        Assert.Equal("NO_SESSIONS_AVAILABLE", result.ErrorCode);
        Assert.Empty(h.ReadyQueue);
        Assert.False(h.Entry("order-42").Queued);
    }

    [Fact]
    public async Task AcceptSession_AnyAvailable_SkipsStaleIdsToTheNextSessionWithWork()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42"); // stays in the queue as a stale id
        await RegisterAsync(h, "order-43");

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest());

        Assert.Equal("order-43", result.SessionId);
        Assert.Empty(h.ReadyQueue);
    }

    [Fact]
    public async Task AcceptSession_AnyAvailable_SkipsASessionLeasedByATargetedClaim()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await RegisterAsync(h, "order-43");
        await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42" });

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest());

        Assert.Equal("order-43", result.SessionId);
    }

    [Fact]
    public async Task AcceptSession_AnyAvailable_UnreachableSession_MovesToTheTail()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await RegisterAsync(h, "order-43");
        h.Invoker.Setup(i => i.InvokeMethodAsync<SetSessionLeaseRequest, SetSessionLeaseResponse>(
                It.Is<ActorId>(id => id.GetId() == "orders-session-order-42"), It.IsAny<string>(), It.IsAny<SetSessionLeaseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SetSessionLeaseResponse { Success = false });

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest());

        Assert.Equal("order-43", result.SessionId);
        Assert.Equal(["order-42"], h.ReadyQueue);
        Assert.True(h.Entry("order-42").Queued);
    }

    [Fact]
    public async Task AcceptSession_AnyAvailable_OnlySessionUnreachable_ReturnsUnavailableAfterOneTry()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        h.Invoker.Setup(i => i.InvokeMethodAsync<SetSessionLeaseRequest, SetSessionLeaseResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SetSessionLeaseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SetSessionLeaseResponse { Success = false });

        var result = await h.Actor.AcceptSession(new AcceptSessionRequest());

        Assert.Equal("SESSION_ACTOR_UNAVAILABLE", result.ErrorCode);
        h.Invoker.Verify(i => i.InvokeMethodAsync<SetSessionLeaseRequest, SetSessionLeaseResponse>(
            It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SetSessionLeaseRequest>(), It.IsAny<CancellationToken>()), Times.Once());
        Assert.Equal(["order-42"], h.ReadyQueue);
    }

    // --- RenewSessionLease ---

    [Fact]
    public async Task RenewSessionLease_Success_ExtendsFromCurrentExpiresAt_AndSyncs()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42", LeaseSeconds = 30 });

        var result = await h.Actor.RenewSessionLease(new RenewSessionLeaseRequest
        {
            SessionId = "order-42",
            LeaseId = claim.LeaseId!,
            AdditionalSeconds = 30
        });

        Assert.True(result.Success);
        Assert.Equal(claim.LeaseExpiresAt!.Value + 30, result.NewExpiresAt);
        h.Invoker.Verify(i => i.InvokeMethodAsync<SetSessionLeaseRequest, SetSessionLeaseResponse>(
            It.IsAny<ActorId>(), "SetSessionLease", It.Is<SetSessionLeaseRequest>(r => r.ExpiresAt == result.NewExpiresAt), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task RenewSessionLease_Success_LeavesTheLeaseReminderAlone()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42", LeaseSeconds = 30 });
        h.RegisteredReminders.Clear();

        await h.Actor.RenewSessionLease(new RenewSessionLeaseRequest { SessionId = "order-42", LeaseId = claim.LeaseId!, AdditionalSeconds = 30 });

        Assert.DoesNotContain("session-order-42", h.RegisteredReminders);
        Assert.DoesNotContain("session-order-42", h.UnregisteredReminders);
    }

    [Fact]
    public async Task RenewSessionLease_MissingLease_ReturnsSessionLeaseExpired()
    {
        var h = await CreateAsync();

        var result = await h.Actor.RenewSessionLease(new RenewSessionLeaseRequest { SessionId = "order-42", LeaseId = "whatever" });

        Assert.Equal("SESSION_LEASE_EXPIRED", result.ErrorCode);
    }

    [Fact]
    public async Task RenewSessionLease_ExpiredLease_ReturnsSessionLeaseExpired_AndCleansUp()
    {
        var h = await CreateAsync();
        PlantLease(h, "order-42", secondsFromNow: -10);

        var result = await h.Actor.RenewSessionLease(new RenewSessionLeaseRequest { SessionId = "order-42", LeaseId = "planted" });

        Assert.Equal("SESSION_LEASE_EXPIRED", result.ErrorCode);
        Assert.False(h.Data.ContainsKey("session-lock_order-42"));
    }

    [Fact]
    public async Task RenewSessionLease_LeaseIdMismatch_ReturnsInvalidLeaseId()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42" });

        var result = await h.Actor.RenewSessionLease(new RenewSessionLeaseRequest { SessionId = "order-42", LeaseId = "wrong-lease" });

        Assert.Equal("INVALID_LEASE_ID", result.ErrorCode);
    }

    [Fact]
    public async Task RenewSessionLease_WhenSyncFails_ReturnsSessionActorUnavailable_AndKeepsTheOldExpiry()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42", LeaseSeconds = 30 });
        h.Invoker.Setup(i => i.InvokeMethodAsync<SetSessionLeaseRequest, SetSessionLeaseResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SetSessionLeaseRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SetSessionLeaseResponse { Success = false });

        var result = await h.Actor.RenewSessionLease(new RenewSessionLeaseRequest
        {
            SessionId = "order-42",
            LeaseId = claim.LeaseId!,
            AdditionalSeconds = 30
        });

        Assert.Equal("SESSION_ACTOR_UNAVAILABLE", result.ErrorCode);
        Assert.Equal(claim.LeaseExpiresAt!.Value, ((SessionLockState)h.Data["session-lock_order-42"]).ExpiresAt);
    }

    // --- ReleaseSession (lease end) ---

    [Fact]
    public async Task ReleaseSession_MissingLease_ReturnsIdempotentSuccess()
    {
        var h = await CreateAsync();

        var result = await h.Actor.ReleaseSession(new ReleaseSessionRequest { SessionId = "order-42", LeaseId = "whatever" });

        Assert.True(result.Success);
    }

    [Fact]
    public async Task ReleaseSession_LeaseIdMismatch_ReturnsInvalidLeaseId()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42" });

        var result = await h.Actor.ReleaseSession(new ReleaseSessionRequest { SessionId = "order-42", LeaseId = "wrong-lease" });

        Assert.Equal("INVALID_LEASE_ID", result.ErrorCode);
    }

    [Fact]
    public async Task ReleaseSession_NothingLeft_MarksIdle_AndDoesNotRequeue()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());

        var result = await h.Actor.ReleaseSession(new ReleaseSessionRequest { SessionId = "order-42", LeaseId = claim.LeaseId! });

        Assert.True(result.Success);
        Assert.False(h.Data.ContainsKey("session-lock_order-42"));
        h.Invoker.Verify(i => i.InvokeMethodAsync<ClearSessionLeaseResponse>(
            It.Is<ActorId>(id => id.GetId() == "orders-session-order-42"), "ClearSessionLease", It.IsAny<CancellationToken>()), Times.Once());
        Assert.False(h.Entry("order-42").Active);
        Assert.Empty(h.ReadyQueue);
        Assert.Equal(0, h.Summary.ActiveCount);
    }

    [Fact]
    public async Task ReleaseSession_ItemsLeft_RequeuesAtTheTail_AndIsClaimableAgain()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await RegisterAsync(h, "order-43");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());
        h.Invoker.Setup(i => i.InvokeMethodAsync<ClearSessionLeaseResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ClearSessionLeaseResponse { Success = true, Remaining = 3 });

        await h.Actor.ReleaseSession(new ReleaseSessionRequest { SessionId = "order-42", LeaseId = claim.LeaseId! });

        Assert.Equal(["order-43", "order-42"], h.ReadyQueue);
        Assert.True(h.Entry("order-42").Active);
        Assert.Equal(2, h.Summary.ActiveCount);
    }

    [Fact]
    public async Task ReleaseSession_ClearSessionLeaseFails_TreatsTheSessionAsHoldingItems()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());
        h.Invoker.Setup(i => i.InvokeMethodAsync<ClearSessionLeaseResponse>(It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        var result = await h.Actor.ReleaseSession(new ReleaseSessionRequest { SessionId = "order-42", LeaseId = claim.LeaseId! });

        Assert.True(result.Success);
        Assert.Equal(["order-42"], h.ReadyQueue);
        Assert.True(h.Entry("order-42").Active);
    }

    // --- ReleaseAndAcceptSession ---

    [Fact]
    public async Task ReleaseAndAccept_ReleasesTheLease_AndClaimsTheNextReadySession()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-1", "order-2");
        var first = await h.Actor.AcceptSession(new AcceptSessionRequest());

        var result = await h.Actor.ReleaseAndAcceptSession(new ReleaseAndAcceptSessionRequest
        {
            SessionId = "order-1",
            LeaseId = first.LeaseId!,
            LeaseSeconds = 45
        });

        Assert.True(result.Release.Success);
        Assert.False(h.Data.ContainsKey("session-lock_order-1"));
        Assert.False(h.Entry("order-1").Active);
        Assert.True(result.Accept.Success);
        Assert.Equal("order-2", result.Accept.SessionId);
        var lease = (SessionLockState)h.Data["session-lock_order-2"];
        Assert.Equal(45, lease.ExpiresAt - lease.CreatedAt, precision: 3);
    }

    [Fact]
    public async Task ReleaseAndAccept_ReleaseRejected_StillClaims()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-1", "order-2");
        await h.Actor.AcceptSession(new AcceptSessionRequest());

        var result = await h.Actor.ReleaseAndAcceptSession(new ReleaseAndAcceptSessionRequest { SessionId = "order-1", LeaseId = "wrong-lease" });

        Assert.Equal("INVALID_LEASE_ID", result.Release.ErrorCode);
        Assert.True(h.Data.ContainsKey("session-lock_order-1"));
        Assert.Equal("order-2", result.Accept.SessionId);
    }

    [Fact]
    public async Task ReleaseAndAccept_NothingElseReady_ReleasesAndReturnsNoSessionsAvailable()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-1");
        var first = await h.Actor.AcceptSession(new AcceptSessionRequest());

        var result = await h.Actor.ReleaseAndAcceptSession(new ReleaseAndAcceptSessionRequest { SessionId = "order-1", LeaseId = first.LeaseId! });

        Assert.True(result.Release.Success);
        Assert.False(h.Data.ContainsKey("session-lock_order-1"));
        Assert.Equal("NO_SESSIONS_AVAILABLE", result.Accept.ErrorCode);
    }

    // --- One save per turn: each lease end, and a lease end plus a claim, is one transaction ---

    private static void VerifySavedOnce(Harness h) =>
        h.State.Verify(m => m.SaveStateAsync(It.IsAny<CancellationToken>()), Times.Once());

    [Fact]
    public async Task ReleaseSession_SavesOnce()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-1");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());
        h.State.Invocations.Clear();

        await h.Actor.ReleaseSession(new ReleaseSessionRequest { SessionId = "order-1", LeaseId = claim.LeaseId! });

        VerifySavedOnce(h);
    }

    [Fact]
    public async Task ReleaseAndAccept_Claiming_SavesOnce()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-1", "order-2");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());
        h.State.Invocations.Clear();

        var result = await h.Actor.ReleaseAndAcceptSession(new ReleaseAndAcceptSessionRequest { SessionId = "order-1", LeaseId = claim.LeaseId! });

        Assert.True(result.Accept.Success);
        VerifySavedOnce(h);
    }

    [Fact]
    public async Task ReleaseAndAccept_NothingReady_SavesOnce()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-1");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());
        h.State.Invocations.Clear();

        var result = await h.Actor.ReleaseAndAcceptSession(new ReleaseAndAcceptSessionRequest { SessionId = "order-1", LeaseId = claim.LeaseId! });

        Assert.Equal("NO_SESSIONS_AVAILABLE", result.Accept.ErrorCode);
        VerifySavedOnce(h);
    }

    [Fact]
    public async Task LeaseExpiry_SavesOnce()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await h.Actor.AcceptSession(new AcceptSessionRequest());
        PastLease();
        h.State.Invocations.Clear();

        await h.Actor.ReceiveReminderAsync("session-order-42", [], TimeSpan.Zero, TimeSpan.Zero);

        VerifySavedOnce(h);
    }

    // --- Lease-expiry reminder (lease end) ---

    [Fact]
    public async Task LeaseExpiry_ItemsLeft_RemovesTheLease_AndRequeues()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await h.Actor.AcceptSession(new AcceptSessionRequest());
        SessionReads(h, "order-42", items: 0, locks: 2);

        PastLease();
        await h.Actor.ReceiveReminderAsync("session-order-42", [], TimeSpan.Zero, TimeSpan.Zero);

        Assert.False(h.Data.ContainsKey("session-lock_order-42"));
        Assert.Equal(["order-42"], h.ReadyQueue);
    }

    [Fact]
    public async Task LeaseExpiry_NothingLeft_MarksIdle()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await h.Actor.AcceptSession(new AcceptSessionRequest());

        PastLease();
        await h.Actor.ReceiveReminderAsync("session-order-42", [], TimeSpan.Zero, TimeSpan.Zero);

        Assert.False(h.Entry("order-42").Active);
        Assert.Empty(h.ReadyQueue);
    }

    [Fact]
    public async Task LeaseExpiry_ReadFails_TreatsTheSessionAsHoldingItems()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await h.Actor.AcceptSession(new AcceptSessionRequest());
        h.Reader.Setup(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("sidecar down"));

        PastLease();
        await h.Actor.ReceiveReminderAsync("session-order-42", [], TimeSpan.Zero, TimeSpan.Zero);

        Assert.Equal(["order-42"], h.ReadyQueue);
    }

    [Fact]
    public async Task LeaseExpiry_LeaseRenewedSinceTheReminderWasSet_RearmsForTheTimeLeft_AndKeepsTheLease()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42", LeaseSeconds = 30 });
        await h.Actor.RenewSessionLease(new RenewSessionLeaseRequest { SessionId = "order-42", LeaseId = claim.LeaseId!, AdditionalSeconds = 30 });
        _time.Advance(TimeSpan.FromSeconds(30)); // the claim's reminder fires at its original expiry
        h.RegisteredReminders.Clear();

        await h.Actor.ReceiveReminderAsync("session-order-42", [], TimeSpan.Zero, TimeSpan.Zero);

        Assert.True(h.Data.ContainsKey("session-lock_order-42"));
        Assert.Equal(["session-order-42"], h.RegisteredReminders);
        Assert.Equal(TimeSpan.FromSeconds(30), h.ReminderDueTimes["session-order-42"]);
        h.Reader.Verify(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task LeaseExpiry_AlreadyReleased_IsANoOp()
    {
        var h = await CreateAsync();

        await h.Actor.ReceiveReminderAsync("session-order-42", [], TimeSpan.Zero, TimeSpan.Zero);

        h.Reader.Verify(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    // --- Eviction pass ---

    [Fact]
    public async Task Pass_IdleEntryPastGrace_FinalReadEmpty_Evicts()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");
        _time.Advance(TimeSpan.FromMinutes(11));

        await PassAsync(h);

        Assert.False(h.Directory.ContainsKey("order-42"));
        Assert.DoesNotContain("order-42", h.ReadyQueue);
        Assert.Equal(new DirectorySummary(), h.Summary);
        Assert.Contains(SessionCoordinatorActor.EvictionReminderName, h.UnregisteredReminders);
    }

    [Fact]
    public async Task Pass_IdleEntryWithinGrace_IsNotRead()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");
        _time.Advance(TimeSpan.FromMinutes(5));

        await PassAsync(h);

        h.Reader.Verify(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()), Times.Never());
        Assert.True(h.Directory.ContainsKey("order-42"));
    }

    [Fact]
    public async Task Pass_IdleEntryPastGrace_HasItems_PromotesAndQueues()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");
        h.Unqueue("order-42");
        _time.Advance(TimeSpan.FromMinutes(11));
        SessionReads(h, "order-42", items: 4);

        await PassAsync(h);

        Assert.True(h.Entry("order-42").Active);
        Assert.Equal(["order-42"], h.ReadyQueue);
        Assert.Equal(1, h.Summary.ActiveCount);
    }

    [Fact]
    public async Task Pass_LeasedIdleEntry_IsNotRead_AndCheckedAgainLater()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");
        _time.Advance(TimeSpan.FromMinutes(11));
        PlantLease(h, "order-42", secondsFromNow: 60);

        await PassAsync(h);

        h.Reader.Verify(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()), Times.Never());
        Assert.True(h.Entry("order-42").NextCheckAt > _time.GetUtcNow().ToUnixTimeSeconds());
    }

    [Fact]
    public async Task Pass_ActiveEntryBeforeBackstop_IsNotRead()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        _time.Advance(TimeSpan.FromMinutes(30));

        await PassAsync(h);

        h.Reader.Verify(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task Pass_ActiveUnleasedPastBackstop_Empty_Demotes()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        _time.Advance(TimeSpan.FromMinutes(61));

        await PassAsync(h);

        Assert.False(h.Entry("order-42").Active);
        Assert.Equal(0, h.Summary.ActiveCount);
    }

    [Fact]
    public async Task Pass_ActiveUnleasedPastBackstop_HasItems_BacksOffAndStaysActive()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        SessionReads(h, "order-42", items: 2);
        _time.Advance(TimeSpan.FromMinutes(61));

        await PassAsync(h);
        _time.Advance(TimeSpan.FromMinutes(61));
        await PassAsync(h);

        Assert.True(h.Entry("order-42").Active);
        Assert.Equal(TimeSpan.FromHours(2).TotalSeconds, h.Entry("order-42").BackoffSeconds);
        h.Reader.Verify(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()), Times.Once());
    }

    [Fact]
    public async Task Pass_ActiveLeasedPastBackstop_IsNotRead()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42", LeaseSeconds = 300 });
        _time.Advance(TimeSpan.FromMinutes(61));
        PlantLease(h, "order-42", secondsFromNow: 60);

        await PassAsync(h);

        h.Reader.Verify(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task Pass_ActiveSessionWhoseLeaseLapsedUnnoticed_IsRequeuedWithoutARead()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        await h.Actor.AcceptSession(new AcceptSessionRequest()); // popped, leased
        PlantLease(h, "order-42", secondsFromNow: -5);              // lapsed, expiry reminder never fired

        await PassAsync(h);

        Assert.Equal(["order-42"], h.ReadyQueue);
        h.Reader.Verify(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task Pass_ReadFails_LeavesTheEntryUnchanged()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");
        _time.Advance(TimeSpan.FromMinutes(11));
        h.Reader.Setup(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("inconclusive"));
        var before = h.Entry("order-42");

        await PassAsync(h);

        Assert.Equal(before, h.Entry("order-42"));
    }

    [Fact]
    public async Task Pass_MoreDueThanTheReadBudget_ReadsTheBudget_AndSchedulesACatchUp()
    {
        var h = await CreateAsync(config: new SessionDirectoryConfig { MaxReadsPerPass = 2 });
        await MakeIdleAsync(h, "order-41");
        await MakeIdleAsync(h, "order-42");
        await MakeIdleAsync(h, "order-43");
        _time.Advance(TimeSpan.FromMinutes(11));

        await PassAsync(h);

        h.Reader.Verify(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Single(h.Directory);
        Assert.Contains(SessionCoordinatorActor.CatchUpReminderName, h.RegisteredReminders);
    }

    [Fact]
    public async Task Pass_HungReads_ReturnWithinTheTimeCap_ApplyNothing_AndScheduleACatchUp()
    {
        var h = await CreateAsync(config: new SessionDirectoryConfig { MaxPassDuration = TimeSpan.FromMilliseconds(100) });
        await MakeIdleAsync(h, "order-42");
        _time.Advance(TimeSpan.FromMinutes(11));
        h.Reader.Setup(r => r.ReadSessionStateAsync(It.IsAny<ActorId>(), It.IsAny<CancellationToken>()))
            .Returns(async (ActorId _, CancellationToken ct) =>
            {
                await Task.Delay(Timeout.Infinite, ct);
                return new SessionActorState(0, 0, null);
            });
        var before = h.Entry("order-42");

        var stopwatch = Stopwatch.StartNew();
        await PassAsync(h);

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(3), $"pass took {stopwatch.Elapsed}");
        Assert.Equal(before, h.Entry("order-42"));
        Assert.Contains(SessionCoordinatorActor.CatchUpReminderName, h.RegisteredReminders);
    }

    [Fact]
    public async Task Pass_CatchUpReminder_RunsAPass()
    {
        var h = await CreateAsync();
        await MakeIdleAsync(h, "order-42");
        _time.Advance(TimeSpan.FromMinutes(11));

        await h.Actor.ReceiveReminderAsync(SessionCoordinatorActor.CatchUpReminderName, [], TimeSpan.Zero, TimeSpan.Zero);

        Assert.Empty(h.Directory);
    }

    [Fact]
    public async Task Pass_EmptyDirectory_UnregistersTheReminder()
    {
        var h = await CreateAsync();

        await PassAsync(h);

        Assert.Contains(SessionCoordinatorActor.EvictionReminderName, h.UnregisteredReminders);
    }

    // --- ResumeSession ---

    private static Task<AcceptSessionResponse> ResumeAsync(Harness h, string token, params string[] held) =>
        h.Actor.ResumeSession(new ResumeSessionRequest { SessionId = "order-42", ResumeToken = token, LeaseSeconds = 40, HeldLockIds = [.. held] });

    [Fact]
    public async Task Resume_GivesANewLeaseId_AndPassesTheHeldLocksToTheSession()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());
        h.State.Invocations.Clear();

        var resumed = await ResumeAsync(h, claim.LeaseId!, "lock-1");

        Assert.True(resumed.Success);
        Assert.Equal("order-42", resumed.SessionId);
        Assert.NotEqual(claim.LeaseId, resumed.LeaseId);
        Assert.Equal(_time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0 + 40, resumed.LeaseExpiresAt!.Value, precision: 3);
        h.Invoker.Verify(i => i.InvokeMethodAsync<SetSessionLeaseRequest, SetSessionLeaseResponse>(
            It.Is<ActorId>(a => a.GetId() == "orders-session-order-42"), "SetSessionLease",
            It.Is<SetSessionLeaseRequest>(r => r.LeaseId == resumed.LeaseId && r.HeldLockIds != null && r.HeldLockIds.SequenceEqual(new[] { "lock-1" })),
            It.IsAny<CancellationToken>()), Times.Once);
        VerifySavedOnce(h);
    }

    [Fact]
    public async Task Resume_ShutsOutTheStreamItLeft()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());
        var resumed = await ResumeAsync(h, claim.LeaseId!);

        Assert.Equal("INVALID_LEASE_ID", (await h.Actor.RenewSessionLease(new RenewSessionLeaseRequest { SessionId = "order-42", LeaseId = claim.LeaseId! })).ErrorCode);
        Assert.Equal("INVALID_LEASE_ID", (await h.Actor.ReleaseSession(new ReleaseSessionRequest { SessionId = "order-42", LeaseId = claim.LeaseId! })).ErrorCode);
        Assert.True((await h.Actor.RenewSessionLease(new RenewSessionLeaseRequest { SessionId = "order-42", LeaseId = resumed.LeaseId! })).Success);
    }

    [Fact]
    public async Task Resume_AgainWithTheSameToken_Works_AsTheFirstReplyMayNotHaveArrived()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());

        Assert.True((await ResumeAsync(h, claim.LeaseId!)).Success);
        Assert.True((await ResumeAsync(h, claim.LeaseId!)).Success);
    }

    [Fact]
    public async Task Resume_AfterTheLeaseLapsed_OrWithAnotherClaimsToken_Fails()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());
        PastLease();
        Assert.Equal("SESSION_LEASE_EXPIRED", (await ResumeAsync(h, claim.LeaseId!)).ErrorCode);

        await h.Actor.AcceptSession(new AcceptSessionRequest { SessionId = "order-42" });
        Assert.Equal("INVALID_LEASE_ID", (await ResumeAsync(h, claim.LeaseId!)).ErrorCode);
    }

    [Fact]
    public async Task Resume_SessionUnreachable_ChangesNothing()
    {
        var h = await CreateAsync();
        await RegisterAsync(h, "order-42");
        var claim = await h.Actor.AcceptSession(new AcceptSessionRequest());
        h.Invoker.Setup(i => i.InvokeMethodAsync<SetSessionLeaseRequest, SetSessionLeaseResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<SetSessionLeaseRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());

        Assert.Equal("SESSION_ACTOR_UNAVAILABLE", (await ResumeAsync(h, claim.LeaseId!)).ErrorCode);
        Assert.Equal(claim.LeaseId, ((SessionLockState)h.Data["session-lock_order-42"]).LeaseId);
    }
}
