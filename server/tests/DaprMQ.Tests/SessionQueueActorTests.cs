using Dapr.Actors;
using Dapr.Actors.Runtime;
using Moq;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

public class SessionQueueActorTests
{
    private (Mock<IActorStateManager> mock, Dictionary<string, object> stateData) CreateMockStateManager()
    {
        var mock = new Mock<IActorStateManager>();
        var stateData = new Dictionary<string, object>();

        mock.Setup(m => m.TryGetStateAsync<ActorMetadata>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
            {
                if (stateData.ContainsKey(key) && stateData[key] is ActorMetadata metadata)
                {
                    return new ConditionalValue<ActorMetadata>(true, metadata);
                }
                return new ConditionalValue<ActorMetadata>(false, null);
            });

        mock.Setup(m => m.TryGetStateAsync<LockState>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
            {
                if (stateData.ContainsKey(key) && stateData[key] is LockState lockState)
                {
                    return new ConditionalValue<LockState>(true, lockState);
                }
                return new ConditionalValue<LockState>(false, null);
            });

        mock.Setup(m => m.TryGetStateAsync<string>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
            {
                if (stateData.ContainsKey(key) && stateData[key] is string stringValue)
                {
                    return new ConditionalValue<string>(true, stringValue);
                }
                return new ConditionalValue<string>(false, null);
            });

        mock.Setup(m => m.TryGetStateAsync<Queue<QueueSegmentItem>>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
            {
                if (stateData.ContainsKey(key) && stateData[key] is Queue<QueueSegmentItem> queue)
                {
                    return new ConditionalValue<Queue<QueueSegmentItem>>(true, queue);
                }
                return new ConditionalValue<Queue<QueueSegmentItem>>(false, null);
            });

        mock.Setup(m => m.TryGetStateAsync<List<string>>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
            {
                if (stateData.ContainsKey(key) && stateData[key] is List<string> list)
                {
                    return new ConditionalValue<List<string>>(true, list);
                }
                return new ConditionalValue<List<string>>(false, null);
            });

        mock.Setup(m => m.TryGetStateAsync<IdempotencyMarker>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
            {
                if (stateData.ContainsKey(key) && stateData[key] is IdempotencyMarker marker)
                {
                    return new ConditionalValue<IdempotencyMarker>(true, marker);
                }
                return new ConditionalValue<IdempotencyMarker>(false, null);
            });

        mock.Setup(m => m.GetStateAsync<ActorMetadata>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
            {
                if (stateData.ContainsKey(key) && stateData[key] is ActorMetadata metadata)
                {
                    return metadata;
                }
                return null!;
            });

        mock.Setup(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((string key, object value, CancellationToken ct) =>
            {
                stateData[key] = value;
                return Task.CompletedTask;
            });

        mock.Setup(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((string key, object value, TimeSpan ttl, CancellationToken ct) =>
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

        mock.Setup(m => m.SaveStateAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return (mock, stateData);
    }

    /// <summary>Creates and activates a QueueActor with the given actor id (default: a plain, non-session id).</summary>
    private async Task<QueueActor> CreateActorAsync(
        Mock<IActorStateManager> mockStateManager,
        string actorId = "test-queue",
        ICatalogRegistrar? catalogRegistrar = null,
        ISessionActivityReporter? reporter = null,
        SessionDirectoryConfig? sessionDirectoryConfig = null,
        Mock<ActorTimerManager>? timerManager = null,
        bool enqueueSucceeds = true)
    {
        var mockTimerManager = timerManager ?? new Mock<ActorTimerManager>();
        mockTimerManager.Setup(m => m.RegisterTimerAsync(It.IsAny<ActorTimer>()))
            .Returns(Task.CompletedTask);

        var testOptions = new ActorTestOptions
        {
            TimerManager = mockTimerManager.Object,
            ActorId = new ActorId(actorId)
        };

        var mockInvoker = new Mock<IQueueActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                It.IsAny<ActorId>(),
                It.IsAny<string>(),
                It.IsAny<EnqueueRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnqueueResponse { Success = enqueueSucceeds });

        var idempotencyConfig = new IdempotencyConfig { TtlSeconds = 86400 };
        var lockConfig = new LockConfig { MaxDeliveryCount = 10, SweepBatchSize = 200 };

        var actorHost = ActorHost.CreateForTest<QueueActor>(testOptions);
        var actor = new QueueActor(
            actorHost,
            mockInvoker.Object,
            Mock.Of<IBlobReaperActorInvoker>(),
            new BlobReapConfig { BackstopSeconds = 30, PostDownloadSeconds = 30 },
            idempotencyConfig,
            lockConfig,
            catalogRegistrar ?? Mock.Of<ICatalogRegistrar>(),
            reporter ?? Mock.Of<ISessionActivityReporter>(),
            sessionDirectoryConfig ?? new SessionDirectoryConfig(),
            new ExpiryConfig(),
            // Room to set up, in one enqueue, more than one save may move.
            new PayloadStoreConfig { DaprMaxBodyBytes = 64 * 1024 * 1024 });

        var stateManagerProperty = typeof(Actor).GetProperty("StateManager");
        stateManagerProperty?.SetValue(actor, mockStateManager.Object);

        var onActivateMethod = typeof(QueueActor).GetMethod("OnActivateAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (onActivateMethod != null)
        {
            await (Task)onActivateMethod.Invoke(actor, null)!;
        }

        return actor;
    }

    // --- After every method: observe; registration is the reporter's, never a call from the turn ---

    private static Task<EnqueueResponse> EnqueueOneAsync(QueueActor actor) =>
        actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new EnqueueItem { ItemJson = "{\"id\":1}", Priority = 1 } } });


    [Fact]
    public async Task NonEmptySave_ObservesWork()
    {
        // The reporter registers the session; the session actor has no way to call the coordinator.
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = new Mock<ISessionActivityReporter>();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42", reporter: reporter.Object);

        await EnqueueOneAsync(actor);
        await actor.AfterActorMethodAsync("Enqueue");
        await EnqueueOneAsync(actor);
        await actor.AfterActorMethodAsync("Enqueue");

        reporter.Verify(r => r.Observe("orders", "order-42", true, false), Times.Exactly(2));
    }

    [Fact]
    public async Task EmptySave_ObservesEmpty()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = new Mock<ISessionActivityReporter>();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42", reporter: reporter.Object);

        await actor.Dequeue(new DequeueRequest { Count = 1 });
        await actor.AfterActorMethodAsync("Dequeue");

        reporter.Verify(r => r.Observe("orders", "order-42", false, false), Times.Once());
    }

    // --- Registration backstop: an enqueue that returns success always leaves its session findable ---

    private static Mock<ActorTimerManager> RecordingTimers(List<string> events, Exception? reminderThrows = null)
    {
        var timers = new Mock<ActorTimerManager>();
        var setup = timers.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>()));
        if (reminderThrows != null)
        {
            setup.ThrowsAsync(reminderThrows);
        }
        else
        {
            setup.Callback<ActorReminder>(r => events.Add($"reminder:{r.Name}:{r.DueTime.TotalSeconds}")).Returns(Task.CompletedTask);
        }
        return timers;
    }

    private static Mock<ISessionActivityReporter> Reporter(bool reportedActive)
    {
        var reporter = new Mock<ISessionActivityReporter>();
        reporter.Setup(r => r.IsReportedActive("orders", "order-42")).Returns(reportedActive);
        return reporter;
    }

    [Fact]
    public async Task Enqueue_CoordinatorNotYetToldActive_ArmsTheBackstopBeforeSaving()
    {
        var events = new List<string>();
        var (mockStateManager, _) = CreateMockStateManager();
        mockStateManager.Setup(m => m.SaveStateAsync(It.IsAny<CancellationToken>())).Callback(() => events.Add("save")).Returns(Task.CompletedTask);
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42",
            reporter: Reporter(reportedActive: false).Object, timerManager: RecordingTimers(events));
        events.Clear();

        var result = await EnqueueOneAsync(actor);

        Assert.True(result.Success);
        Assert.Equal(["reminder:session-registration:30", "save"], events);
    }

    [Fact]
    public async Task Enqueue_CoordinatorAlreadyToldActive_ArmsNothing()
    {
        var events = new List<string>();
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42",
            reporter: Reporter(reportedActive: true).Object, timerManager: RecordingTimers(events));
        events.Clear();

        await EnqueueOneAsync(actor);

        Assert.Empty(events);
    }

    [Fact]
    public async Task Enqueue_WhileABackstopIsPending_ArmsNoSecond()
    {
        // A session flapping between empty and non-empty costs at most one scheduler call per window.
        var events = new List<string>();
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42",
            reporter: Reporter(reportedActive: false).Object, timerManager: RecordingTimers(events));
        events.Clear();

        await EnqueueOneAsync(actor);
        await actor.Dequeue(new DequeueRequest { Count = 1 });
        await EnqueueOneAsync(actor);

        Assert.Single(events);
    }

    [Fact]
    public async Task Enqueue_BackstopCannotBeArmed_FailsAsUnavailable_AndSavesNothing()
    {
        var events = new List<string>();
        var (mockStateManager, stateData) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42",
            reporter: Reporter(reportedActive: false).Object,
            timerManager: RecordingTimers(events, reminderThrows: new HttpRequestException("scheduler unavailable")));
        mockStateManager.Invocations.Clear();

        var result = await EnqueueOneAsync(actor);

        Assert.False(result.Success);
        Assert.Equal("UNAVAILABLE", result.ErrorCode);
        mockStateManager.Verify(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<It.IsAnyType>(), It.IsAny<CancellationToken>()), Times.Never());
        mockStateManager.Verify(m => m.SaveStateAsync(It.IsAny<CancellationToken>()), Times.Never());
    }

    [Fact]
    public async Task PlainQueueEnqueue_ArmsNoBackstop()
    {
        var events = new List<string>();
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders", timerManager: RecordingTimers(events));
        events.Clear();

        await EnqueueOneAsync(actor);

        Assert.Empty(events);
    }

    [Fact]
    public async Task BackstopFires_NotYetConfirmed_ObservesAndRearms()
    {
        // Possibly on a new worker after a crash: its reporter has no record, so Observe sends the
        // session; until the coordinator confirms it, the backstop stays armed.
        var events = new List<string>();
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = Reporter(reportedActive: false);
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42",
            reporter: reporter.Object, timerManager: RecordingTimers(events));
        await EnqueueOneAsync(actor);
        events.Clear();

        await actor.ReceiveReminderAsync("session-registration", [], TimeSpan.Zero, TimeSpan.Zero);

        reporter.Verify(r => r.Observe("orders", "order-42", true, false), Times.AtLeastOnce());
        Assert.Equal(["reminder:session-registration:30"], events);
    }

    [Fact]
    public async Task BackstopFires_Confirmed_DoesNotRearm()
    {
        var events = new List<string>();
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = Reporter(reportedActive: false);
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42",
            reporter: reporter.Object, timerManager: RecordingTimers(events));
        await EnqueueOneAsync(actor);
        reporter.Setup(r => r.IsReportedActive("orders", "order-42")).Returns(true);
        events.Clear();

        await actor.ReceiveReminderAsync("session-registration", [], TimeSpan.Zero, TimeSpan.Zero);

        Assert.Empty(events);
    }

    [Fact]
    public async Task BackstopFires_SessionEmpty_DoesNotRearm()
    {
        var events = new List<string>();
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42",
            reporter: Reporter(reportedActive: false).Object, timerManager: RecordingTimers(events));
        await EnqueueOneAsync(actor);
        await actor.Dequeue(new DequeueRequest { Count = 1 });
        events.Clear();

        await actor.ReceiveReminderAsync("session-registration", [], TimeSpan.Zero, TimeSpan.Zero);

        Assert.Empty(events);
    }

    [Fact]
    public async Task OnlyLockedItems_StillCountsAsWork()
    {
        // A session abandoned mid-consumption holds its items in locks; it has to stay claimable.
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = new Mock<ISessionActivityReporter>();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42", reporter: reporter.Object);
        await EnqueueOneAsync(actor);
        await actor.DequeueLocked(new DequeueLockedRequest());

        await actor.AfterActorMethodAsync("DequeueLocked");

        reporter.Verify(r => r.Observe("orders", "order-42", true, false), Times.Once());
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task ClearSessionLease_RecordsWhatTheCoordinatorNowBelieves(int items, bool hasWork)
    {
        // The coordinator marks the session Idle exactly when nothing is left, so the reporter's
        // view must follow, or a revival before the empty debounce would never be sent.
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = new Mock<ISessionActivityReporter>();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42", reporter: reporter.Object);
        for (int i = 0; i < items; i++)
        {
            await EnqueueOneAsync(actor);
        }

        await actor.ClearSessionLease();
        await actor.AfterActorMethodAsync("ClearSessionLease");

        reporter.Verify(r => r.Observe("orders", "order-42", hasWork, true), Times.Once());
    }

    [Fact]
    public async Task ExpiredLeaseSeen_MarksTheStateUnsent_OncePerLease()
    {
        // A lease expiry is decided by the coordinator without calling the session, so the session
        // can't know what the coordinator now believes: the reporter resends its current state.
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = new Mock<ISessionActivityReporter>();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42", reporter: reporter.Object);
        await SeedActiveLeaseAsync(actor, "lapsed-lease", PastExpiry());

        await EnqueueOneAsync(actor);
        await actor.AfterActorMethodAsync("Enqueue");
        await EnqueueOneAsync(actor);
        await actor.AfterActorMethodAsync("Enqueue");

        reporter.Verify(r => r.ResetReported("orders", "order-42"), Times.Once());
    }

    [Fact]
    public async Task LiveLease_DoesNotMarkTheStateUnsent()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = new Mock<ISessionActivityReporter>();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42", reporter: reporter.Object);
        await SeedActiveLeaseAsync(actor, "live-lease", FutureExpiry());

        await actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new EnqueueItem { ItemJson = "{\"id\":1}", Priority = 1 } } });
        await actor.AfterActorMethodAsync("Enqueue");

        reporter.Verify(r => r.ResetReported(It.IsAny<string>(), It.IsAny<string>()), Times.Never());
    }

    [Theory]
    [InlineData("SetSessionLease")]
    [InlineData("ClearSessionLease")]
    public async Task CoordinatorOriginatedMethods_StillObserve(string methodName)
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = new Mock<ISessionActivityReporter>();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42", reporter: reporter.Object);
        await EnqueueOneAsync(actor);

        await actor.AfterActorMethodAsync(methodName);

        reporter.Verify(r => r.Observe("orders", "order-42", true, It.IsAny<bool>()), Times.Once());
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("orders-session-order-42-deadletter")]
    public async Task PlainQueueOrSessionDeadLetter_NeverObserves(string actorId)
    {
        // A session's DLQ id still contains the session marker; registering it would let an
        // any-available claim hand a consumer its own dead-lettered items as a live session.
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = new Mock<ISessionActivityReporter>();
        var actor = await CreateActorAsync(mockStateManager, actorId: actorId, reporter: reporter.Object);
        await EnqueueOneAsync(actor);

        await actor.AfterActorMethodAsync("Enqueue");

        reporter.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Deactivation_MarksTheSessionDeactivating_WithoutTouchingState()
    {
        // During a placement rebalance daprd halts actors before it acks the update, and a state
        // call made from deactivation waits on that same round: it deadlocks until the HTTP timeout.
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = new Mock<ISessionActivityReporter>();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42", reporter: reporter.Object);
        mockStateManager.Invocations.Clear();

        await DeactivateAsync(actor);

        Assert.Empty(mockStateManager.Invocations);
        reporter.Verify(r => r.MarkDeactivating("orders", "order-42"), Times.Once());
        reporter.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("orders")]
    [InlineData("orders-session-order-42-deadletter")]
    public async Task Deactivation_PlainQueueOrSessionDeadLetter_TellsTheReporterNothing(string actorId)
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var reporter = new Mock<ISessionActivityReporter>();
        var actor = await CreateActorAsync(mockStateManager, actorId: actorId, reporter: reporter.Object);

        await DeactivateAsync(actor);

        reporter.VerifyNoOtherCalls();
    }

    private static Task DeactivateAsync(QueueActor actor) =>
        (Task)typeof(QueueActor)
            .GetMethod("OnDeactivateAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(actor, null)!;

    [Fact]
    public async Task SetSessionLease_StoresLeaseIdAndExpiry()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");

        var result = await actor.SetSessionLease(new SetSessionLeaseRequest { LeaseId = "lease-1", ExpiresAt = 12345 });

        Assert.True(result.Success);
        var metadata = await mockStateManager.Object.GetStateAsync<ActorMetadata>("metadata");
        Assert.Equal("lease-1", metadata.ActiveSessionLeaseId);
        Assert.Equal(12345, metadata.ActiveSessionLeaseExpiresAt);
    }

    [Fact]
    public async Task SetSessionLease_CalledAgain_OverwritesPreviousLease()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");

        await actor.SetSessionLease(new SetSessionLeaseRequest { LeaseId = "lease-1", ExpiresAt = 100 });
        await actor.SetSessionLease(new SetSessionLeaseRequest { LeaseId = "lease-2", ExpiresAt = 200 });

        var metadata = await mockStateManager.Object.GetStateAsync<ActorMetadata>("metadata");
        Assert.Equal("lease-2", metadata.ActiveSessionLeaseId);
        Assert.Equal(200, metadata.ActiveSessionLeaseExpiresAt);
    }

    [Fact]
    public async Task ClearSessionLease_NullsOutActiveLease()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await actor.SetSessionLease(new SetSessionLeaseRequest { LeaseId = "lease-1", ExpiresAt = 12345 });

        var result = await actor.ClearSessionLease();

        Assert.True(result.Success);
        var metadata = await mockStateManager.Object.GetStateAsync<ActorMetadata>("metadata");
        Assert.Null(metadata.ActiveSessionLeaseId);
        Assert.Null(metadata.ActiveSessionLeaseExpiresAt);
    }

    [Fact]
    public async Task ClearSessionLease_ReportsQueuedPlusLockedItemsRemaining()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await EnqueueOneAsync(actor);
        await EnqueueOneAsync(actor);
        await actor.DequeueLocked(new DequeueLockedRequest());

        var result = await actor.ClearSessionLease();

        Assert.Equal(2, result.Remaining);
    }

    [Fact]
    public async Task ClearSessionLease_WhenNoLeaseActive_IsANoOpSuccess()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders");

        var result = await actor.ClearSessionLease();

        Assert.True(result.Success);
        var metadata = await mockStateManager.Object.GetStateAsync<ActorMetadata>("metadata");
        Assert.Null(metadata.ActiveSessionLeaseId);
    }

    // --- Session-lease enforcement guard (Dequeue/DequeueLocked/Acknowledge/ExtendLock/DeadLetter) ---
    //
    // The "no active lease" (ordinary, non-session queue actor) case needs no dedicated tests
    // here - every pre-existing test in QueueActorTests.cs/QueueActorRaceConditionTests.cs/
    // QueueActorBlobOffloadTests.cs already exercises it exhaustively and still passes unmodified,
    // which is exactly what proves the guard is a no-op there.

    private static async Task SeedActiveLeaseAsync(QueueActor actor, string leaseId, double expiresAt)
    {
        await actor.SetSessionLease(new SetSessionLeaseRequest { LeaseId = leaseId, ExpiresAt = expiresAt });
    }

    private static double FutureExpiry(int seconds = 30) => DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeSeconds();
    private static double PastExpiry(int secondsAgo = 10) => DateTimeOffset.UtcNow.AddSeconds(-secondsAgo).ToUnixTimeSeconds();

    [Fact]
    public async Task Dequeue_WithActiveLease_WrongLeaseId_ReturnsInvalidLeaseId()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await SeedActiveLeaseAsync(actor, "correct-lease", FutureExpiry());

        var result = await actor.Dequeue(new DequeueRequest { Count = 1, LeaseId = "wrong-lease" });

        Assert.Equal("INVALID_LEASE_ID", result.ErrorCode);
    }

    [Fact]
    public async Task Dequeue_WithActiveLease_Expired_ReturnsSessionLeaseExpired()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await SeedActiveLeaseAsync(actor, "correct-lease", PastExpiry());

        var result = await actor.Dequeue(new DequeueRequest { Count = 1, LeaseId = "correct-lease" });

        Assert.Equal("SESSION_LEASE_EXPIRED", result.ErrorCode);
    }

    [Fact]
    public async Task Dequeue_WithActiveLease_ValidLeaseId_Succeeds()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new EnqueueItem { ItemJson = "{\"id\":1}", Priority = 1 } } });
        await SeedActiveLeaseAsync(actor, "correct-lease", FutureExpiry());

        var result = await actor.Dequeue(new DequeueRequest { Count = 1, LeaseId = "correct-lease" });

        Assert.Null(result.ErrorCode);
        Assert.False(result.IsEmpty);
        Assert.Equal("{\"id\":1}", result.Items[0].ItemJson);
    }

    [Fact]
    public async Task DequeueLocked_WithActiveLease_WrongLeaseId_ReturnsInvalidLeaseId()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await SeedActiveLeaseAsync(actor, "correct-lease", FutureExpiry());

        var result = await actor.DequeueLocked(new DequeueLockedRequest { LeaseId = "wrong-lease" });

        Assert.Equal("INVALID_LEASE_ID", result.ErrorCode);
    }

    [Fact]
    public async Task DequeueLocked_WithActiveLease_Expired_ReturnsSessionLeaseExpired()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await SeedActiveLeaseAsync(actor, "correct-lease", PastExpiry());

        var result = await actor.DequeueLocked(new DequeueLockedRequest { LeaseId = "correct-lease" });

        Assert.Equal("SESSION_LEASE_EXPIRED", result.ErrorCode);
    }

    [Fact]
    public async Task DequeueLocked_WithActiveLease_ValidLeaseId_Succeeds()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new EnqueueItem { ItemJson = "{\"id\":1}", Priority = 1 } } });
        await SeedActiveLeaseAsync(actor, "correct-lease", FutureExpiry());

        var result = await actor.DequeueLocked(new DequeueLockedRequest { LeaseId = "correct-lease" });

        Assert.Null(result.ErrorCode);
        Assert.False(result.IsEmpty);
        Assert.NotNull(result.Items[0].LockId);
    }

    [Fact]
    public async Task Acknowledge_WithActiveLease_WrongLeaseId_ReturnsInvalidLeaseId()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await SeedActiveLeaseAsync(actor, "correct-lease", FutureExpiry());

        var result = await actor.Acknowledge(new AcknowledgeRequest { LockId = "nonexistent-lock", LeaseId = "wrong-lease" });

        Assert.False(result.Success);
        Assert.Equal("INVALID_LEASE_ID", result.ErrorCode);
    }

    [Fact]
    public async Task Acknowledge_WithActiveLease_Expired_ReturnsSessionLeaseExpired()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await SeedActiveLeaseAsync(actor, "correct-lease", PastExpiry());

        var result = await actor.Acknowledge(new AcknowledgeRequest { LockId = "nonexistent-lock", LeaseId = "correct-lease" });

        Assert.False(result.Success);
        Assert.Equal("SESSION_LEASE_EXPIRED", result.ErrorCode);
    }

    [Fact]
    public async Task Acknowledge_WithActiveLease_ValidLeaseId_Succeeds()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new EnqueueItem { ItemJson = "{\"id\":1}", Priority = 1 } } });
        await SeedActiveLeaseAsync(actor, "correct-lease", FutureExpiry());
        var dequeueResult = await actor.DequeueLocked(new DequeueLockedRequest { LeaseId = "correct-lease" });

        var result = await actor.Acknowledge(new AcknowledgeRequest { LockId = dequeueResult.Items[0].LockId, LeaseId = "correct-lease" });

        Assert.True(result.Success);
    }

    [Fact]
    public async Task ExtendLock_WithActiveLease_WrongLeaseId_ReturnsInvalidLeaseId()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await SeedActiveLeaseAsync(actor, "correct-lease", FutureExpiry());

        var result = await actor.ExtendLock(new ExtendLockRequest { LockId = "nonexistent-lock", LeaseId = "wrong-lease" });

        Assert.False(result.Success);
        Assert.Equal("INVALID_LEASE_ID", result.ErrorCode);
    }

    [Fact]
    public async Task ExtendLock_WithActiveLease_Expired_ReturnsSessionLeaseExpired()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await SeedActiveLeaseAsync(actor, "correct-lease", PastExpiry());

        var result = await actor.ExtendLock(new ExtendLockRequest { LockId = "nonexistent-lock", LeaseId = "correct-lease" });

        Assert.False(result.Success);
        Assert.Equal("SESSION_LEASE_EXPIRED", result.ErrorCode);
    }

    [Fact]
    public async Task ExtendLock_WithActiveLease_ValidLeaseId_Succeeds()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new EnqueueItem { ItemJson = "{\"id\":1}", Priority = 1 } } });
        await SeedActiveLeaseAsync(actor, "correct-lease", FutureExpiry());
        var dequeueResult = await actor.DequeueLocked(new DequeueLockedRequest { LeaseId = "correct-lease" });

        var result = await actor.ExtendLock(new ExtendLockRequest { LockId = dequeueResult.Items[0].LockId, LeaseId = "correct-lease", AdditionalTtlSeconds = 30 });

        Assert.True(result.Success);
    }

    [Fact]
    public async Task DeadLetter_WithActiveLease_WrongLeaseId_ReturnsInvalidLeaseId()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await SeedActiveLeaseAsync(actor, "correct-lease", FutureExpiry());

        var result = await actor.DeadLetter(new DeadLetterRequest { LockId = "nonexistent-lock", LeaseId = "wrong-lease" });

        Assert.Equal("ERROR", result.Status);
        Assert.Equal("INVALID_LEASE_ID", result.ErrorCode);
    }

    [Fact]
    public async Task DeadLetter_WithActiveLease_Expired_ReturnsSessionLeaseExpired()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await SeedActiveLeaseAsync(actor, "correct-lease", PastExpiry());

        var result = await actor.DeadLetter(new DeadLetterRequest { LockId = "nonexistent-lock", LeaseId = "correct-lease" });

        Assert.Equal("ERROR", result.Status);
        Assert.Equal("SESSION_LEASE_EXPIRED", result.ErrorCode);
    }

    [Fact]
    public async Task DeadLetter_WithActiveLease_ValidLeaseId_Succeeds()
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-order-42");
        await actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new EnqueueItem { ItemJson = "{\"id\":1}", Priority = 1 } } });
        await SeedActiveLeaseAsync(actor, "correct-lease", FutureExpiry());
        var dequeueResult = await actor.DequeueLocked(new DequeueLockedRequest { LeaseId = "correct-lease" });

        var result = await actor.DeadLetter(new DeadLetterRequest { LockId = dequeueResult.Items[0].LockId, LeaseId = "correct-lease" });

        Assert.Equal("SUCCESS", result.Status);
    }

    [Theory]
    [InlineData("orders-session-order-42")]
    [InlineData("orders-session-order-42-deadletter")]
    public async Task OnActivate_SessionActor_NotRegisteredInTheCatalog(string actorId)
    {
        var (mockStateManager, _) = CreateMockStateManager();
        var registrar = new Mock<ICatalogRegistrar>();

        await CreateActorAsync(mockStateManager, actorId: actorId, catalogRegistrar: registrar.Object);

        registrar.Verify(r => r.Register(It.IsAny<CatalogEntry>()), Times.Never);
    }

    [Fact]
    public async Task LapsedSession_HoldingMoreThanOneSaveTakes_IsReclaimedInOrderAcrossSaves()
    {
        // Two 3 MiB items fit TurnInlineMaxBytes (8 MiB); a third passes it.
        var (mockStateManager, stateData) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-big");
        await SeedActiveLeaseAsync(actor, "lease-1", FutureExpiry());
        await actor.Enqueue(new EnqueueRequest
        {
            Items = Enumerable.Range(0, 7).Select(n => new EnqueueItem { ItemJson = $"\"{n}{new string('a', 3 * 1024 * 1024)}\"" }).ToList()
        });
        while ((await actor.DequeueLocked(new DequeueLockedRequest { Count = 7, LeaseId = "lease-1", AllowCompetingConsumers = true })).Items.Count > 0)
        {
        }
        Assert.Equal(7, ((ActorMetadata)stateData["metadata"]).LockCount);

        var lockCounts = new List<int>();
        mockStateManager.Setup(m => m.SaveStateAsync(It.IsAny<CancellationToken>()))
            .Callback(() => lockCounts.Add(((ActorMetadata)stateData["metadata"]).LockCount)).Returns(Task.CompletedTask);
        await SeedActiveLeaseAsync(actor, "lease-1", PastExpiry());
        lockCounts.Clear();
        await SeedActiveLeaseAsync(actor, "lease-2", FutureExpiry());

        Assert.Equal([5, 3, 1, 0], lockCounts.Distinct());
        var items = new List<string>();
        for (var i = 0; i < 7; i++)
        {
            items.Add((await actor.Dequeue(new DequeueRequest { Count = 1, LeaseId = "lease-2" })).Items.Single().ItemJson[1..2]);
        }
        Assert.Equal(["0", "1", "2", "3", "4", "5", "6"], items);
    }

    [Fact]
    public async Task LapsedSession_DeadLetterQueueDown_StopsAfterOnePassAndKeepsTheLocks()
    {
        var (mockStateManager, stateData) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: "orders-session-dlq-down", enqueueSucceeds: false);
        await SeedActiveLeaseAsync(actor, "lease-1", FutureExpiry());
        await actor.Enqueue(new EnqueueRequest
        {
            Items = Enumerable.Range(0, 7).Select(n => new EnqueueItem { ItemJson = $"\"{n}{new string('a', 3 * 1024 * 1024)}\"" }).ToList()
        });
        while ((await actor.DequeueLocked(new DequeueLockedRequest { Count = 7, LeaseId = "lease-1", AllowCompetingConsumers = true })).Items.Count > 0)
        {
        }
        // All at the delivery limit, so the lapse dead-letters them, which fails.
        foreach (var (key, value) in stateData.Where(e => e.Value is LockState).ToList())
        {
            stateData[key] = ((LockState)value) with { DeliveryCount = 10 };
        }
        await SeedActiveLeaseAsync(actor, "lease-1", PastExpiry());

        await Task.Run(() => actor.Dequeue(new DequeueRequest { LeaseId = "lease-1" })).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal(7, ((ActorMetadata)stateData["metadata"]).LockCount);
        Assert.Equal(7, stateData.Values.Count(v => v is LockState));
        Assert.Equal(7, ((List<string>)stateData["locks_session"]).Distinct().Count());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LapsedLocks_SpanningSegmentsAndSaves_KeepTheirOrder(bool session)
    {
        var (mockStateManager, stateData) = CreateMockStateManager();
        var actor = await CreateActorAsync(mockStateManager, actorId: session ? "orders-session-many" : "orders");
        string? lease = session ? "lease-1" : null;
        if (session)
        {
            await SeedActiveLeaseAsync(actor, "lease-1", FutureExpiry());
        }
        // 100 KB each, so 250 of them take three saves and three segments; 50 more stay queued behind.
        await actor.Enqueue(new EnqueueRequest
        {
            Items = Enumerable.Range(0, 300).Select(n => new EnqueueItem { ItemJson = $"\"{n:D3}{new string('a', 100_000)}\"" }).ToList()
        });
        for (var locked = 0; locked < (session ? 250 : 200); locked += 50)
        {
            Assert.Equal(50, (await actor.DequeueLocked(new DequeueLockedRequest { Count = 50, LeaseId = lease, TtlSeconds = 1, AllowCompetingConsumers = true })).Items.Count);
        }

        if (session)
        {
            await SeedActiveLeaseAsync(actor, "lease-1", PastExpiry());
            await SeedActiveLeaseAsync(actor, "lease-2", FutureExpiry());
            lease = "lease-2";
        }
        else
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
        }

        var order = new List<int>();
        while (order.Count < 300)
        {
            var batch = await actor.Dequeue(new DequeueRequest { Count = 1000, LeaseId = lease });
            Assert.NotEmpty(batch.Items);
            order.AddRange(batch.Items.Select(i => int.Parse(i.ItemJson[1..4])));
        }
        Assert.Equal(Enumerable.Range(0, 300), order);
        Assert.Equal(0, ((ActorMetadata)stateData["metadata"]).LockCount);
        Assert.DoesNotContain(stateData.Values, v => v is LockState);
    }
}
