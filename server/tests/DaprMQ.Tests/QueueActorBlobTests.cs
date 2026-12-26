using Dapr.Actors;
using Dapr.Actors.Runtime;
using Moq;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>
/// An offloaded item's Blob travels with it through every move, and its deletion is scheduled when the
/// item is finished with (large-payload-offload.md, phase 2a). A producer controls Payload, so an item
/// that only looks like a blob reference is ordinary payload (phase 1).
/// </summary>
public class QueueActorBlobTests
{
    private static readonly BlobRef Blob = new("q/blob-1", 100_000, IsText: true);
    private readonly BlobReapConfig _reapConfig = new() { BackstopSeconds = 30, PostDownloadSeconds = 30 };
    private readonly Mock<IBlobReaperActorInvoker> _reaper = new();
    private readonly Mock<IQueueActorInvoker> _invoker = new();
    private readonly List<EnqueueRequest> _forwarded = new();
    private readonly PayloadStoreConfig _payloadConfig = new() { InlineMaxBytes = 100, InlineDeliveryMaxBytes = 1000, BatchBudgetBytes = 3000, TurnInlineMaxBytes = 2000 };

    private readonly IdempotencyConfig _idempotencyConfig = new() { TtlSeconds = 86400 };
    private readonly LockConfig _lockConfig = new() { MaxDeliveryCount = 10, SweepBatchSize = 200 };

    private Mock<IActorStateManager> CreateMockStateManager()
    {
        var mock = new Mock<IActorStateManager>();
        var stateData = new Dictionary<string, object>();

        mock.Setup(m => m.TryGetStateAsync<ActorMetadata>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
                stateData.ContainsKey(key) && stateData[key] is ActorMetadata metadata
                    ? new ConditionalValue<ActorMetadata>(true, metadata)
                    : new ConditionalValue<ActorMetadata>(false, null));

        mock.Setup(m => m.TryGetStateAsync<LockState>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
                stateData.ContainsKey(key) && stateData[key] is LockState lockState
                    ? new ConditionalValue<LockState>(true, lockState)
                    : new ConditionalValue<LockState>(false, null));

        mock.Setup(m => m.TryGetStateAsync<Queue<QueueSegmentItem>>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
                stateData.ContainsKey(key) && stateData[key] is Queue<QueueSegmentItem> queue
                    ? new ConditionalValue<Queue<QueueSegmentItem>>(true, queue)
                    : new ConditionalValue<Queue<QueueSegmentItem>>(false, null));

        mock.Setup(m => m.TryGetStateAsync<IdempotencyMarker>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken ct) =>
                stateData.ContainsKey(key) && stateData[key] is IdempotencyMarker marker
                    ? new ConditionalValue<IdempotencyMarker>(true, marker)
                    : new ConditionalValue<IdempotencyMarker>(false, null));

        mock.Setup(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<IdempotencyMarker>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Returns((string key, IdempotencyMarker value, TimeSpan ttl, CancellationToken ct) => { stateData[key] = value; return Task.CompletedTask; });

        mock.Setup(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((string key, object value, CancellationToken ct) => { stateData[key] = value; return Task.CompletedTask; });

        mock.Setup(m => m.RemoveStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string key, CancellationToken ct) => { stateData.Remove(key); return Task.CompletedTask; });

        mock.Setup(m => m.SaveStateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        return mock;
    }

    private async Task<QueueActor> CreateActorAsync(Mock<IActorStateManager> mockStateManager)
    {
        var mockTimerManager = new Mock<ActorTimerManager>();
        mockTimerManager.Setup(m => m.RegisterTimerAsync(It.IsAny<ActorTimer>())).Returns(Task.CompletedTask);
        mockTimerManager.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>())).Returns(Task.CompletedTask);
        mockTimerManager.Setup(m => m.UnregisterReminderAsync(It.IsAny<ActorReminderToken>())).Returns(Task.CompletedTask);

        var testOptions = new ActorTestOptions { TimerManager = mockTimerManager.Object };

        _invoker.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, EnqueueRequest, CancellationToken>((_, _, r, _) => _forwarded.Add(r))
            .ReturnsAsync(new EnqueueResponse { Success = true });

        var actorHost = ActorHost.CreateForTest<QueueActor>(testOptions);
        var actor = new QueueActor(actorHost, _invoker.Object, _reaper.Object, _reapConfig, _idempotencyConfig, _lockConfig, Mock.Of<ICatalogRegistrar>(), Mock.Of<ISessionActivityReporter>(), new SessionDirectoryConfig(), new ExpiryConfig(), _payloadConfig);

        typeof(Actor).GetProperty("StateManager")?.SetValue(actor, mockStateManager.Object);

        var onActivateMethod = typeof(QueueActor).GetMethod("OnActivateAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        if (onActivateMethod != null)
        {
            await (Task)onActivateMethod.Invoke(actor, null)!;
        }

        return actor;
    }

    private static string Forged(string reference) => $"{{\"__daprmq_blob_ref__\":\"{reference}\"}}";

    [Fact]
    public async Task Dequeue_ForgedReference_IsDeliveredAsPlainJsonWithoutToken()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());

        await actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new() { Payload = Forged("victim/blob-1"), Priority = 0 } } });
        var result = await actor.Dequeue(new DequeueRequest());

        Assert.Equal(Forged("victim/blob-1"), result.Items[0].Payload);
        Assert.Null(result.Items[0].Blob);
    }

    [Fact]
    public async Task DequeueLocked_ForgedReference_GetsNoToken()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());

        await actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new() { Payload = Forged("victim/blob-2"), Priority = 0 } } });
        var result = await actor.DequeueLocked(new DequeueLockedRequest());

        Assert.Equal(Forged("victim/blob-2"), result.Items[0].Payload);
        Assert.Null(result.Items[0].Blob);
    }

    private static EnqueueItem BlobItem(double? expiryAt = null, string? idempotencyKey = null) =>
        new() { Payload = string.Empty, Blob = Blob, Priority = 1, ExpiryAt = expiryAt, ExpiryTtlSeconds = 3600, IdempotencyKey = idempotencyKey };

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private async Task EnqueueAsync(QueueActor actor, params EnqueueItem[] items) =>
        Assert.True((await actor.Enqueue(new EnqueueRequest { Items = items.ToList() })).Success);

    private void VerifyScheduled(int delaySeconds, Times times) =>
        _reaper.Verify(r => r.InvokeMethodAsync(BlobReaping.ReaperId(Blob.Key), BlobReaping.ScheduleDeletionMethod,
            It.Is<ScheduleDeletionRequest>(q => q.BlobReference == Blob.Key && q.DelaySeconds == delaySeconds),
            It.IsAny<CancellationToken>()), times);

    private void VerifyNoReaping() => _reaper.VerifyNoOtherCalls();

    [Fact]
    public async Task Enqueue_EmptyJsonWithoutBlob_IsRejected()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());

        var result = await actor.Enqueue(new EnqueueRequest { Items = [new() { Payload = string.Empty }] });

        Assert.False(result.Success);
    }

    [Fact]
    public async Task Dequeue_BlobItem_DeliversTheBlobAndSchedulesItsDeletion()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, BlobItem());

        var result = await actor.Dequeue(new DequeueRequest());

        Assert.Equal(Blob, result.Items[0].Blob);
        VerifyScheduled(_reapConfig.BackstopSeconds, Times.Once());
    }

    [Fact]
    public async Task Dequeue_InlineItem_SchedulesNothing()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, new EnqueueItem { Payload = "{}" });

        await actor.Dequeue(new DequeueRequest());

        VerifyNoReaping();
    }

    [Fact]
    public async Task DequeueLocked_BlobItem_IsReapedOnlyOnceAcknowledged()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, BlobItem());

        var locked = await actor.DequeueLocked(new DequeueLockedRequest());
        Assert.Equal(Blob, locked.Items[0].Blob);
        VerifyNoReaping();

        await actor.Acknowledge(new AcknowledgeRequest { LockId = locked.Items[0].LockId });

        VerifyScheduled(_reapConfig.BackstopSeconds, Times.Once());
    }

    [Fact]
    public async Task Nack_BlobItem_KeepsItsBlob()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, BlobItem());
        var locked = await actor.DequeueLocked(new DequeueLockedRequest());

        await actor.Nack(new NackRequest { LockId = locked.Items[0].LockId });
        var again = await actor.DequeueLocked(new DequeueLockedRequest());

        Assert.Equal(Blob, again.Items[0].Blob);
        VerifyNoReaping();
    }

    [Fact]
    public async Task DeadLetter_BlobItem_ForwardsTheBlobAndPostponesItsDeletionToTheNewExpiry()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, BlobItem(expiryAt: Now() + 3600));
        var locked = await actor.DequeueLocked(new DequeueLockedRequest());

        Assert.Null((await actor.DeadLetter(new DeadLetterRequest { LockId = locked.Items[0].LockId })).ErrorCode);

        var forwarded = Assert.Single(Assert.Single(_forwarded).Items);
        Assert.Equal(Blob, forwarded.Blob);
        Assert.Equal(string.Empty, forwarded.Payload);
        var expected = forwarded.ExpiryAt!.Value - Now() + BlobReaping.ExpiryGraceSeconds;
        _reaper.Verify(r => r.InvokeMethodAsync(BlobReaping.ReaperId(Blob.Key), BlobReaping.PostponeDeletionMethod,
            It.Is<PostponeDeletionRequest>(q => q.BlobReference == Blob.Key && Math.Abs(q.NewDelaySeconds - expected) <= 2),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Dequeue_ExpiredBlobItem_IsDroppedAndItsDeletionScheduled()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, BlobItem(expiryAt: Now() - 10));

        var result = await actor.Dequeue(new DequeueRequest());

        Assert.Empty(result.Items ?? []);
        VerifyScheduled(_reapConfig.BackstopSeconds, Times.Once());
    }

    // A topic's blob is shared by every subscriber's copy: settling one copy must leave it for the others,
    // so only the deletion the API server scheduled at expiry removes it.
    private static EnqueueItem SharedBlobItem(double? expiryAt = null) =>
        BlobItem(expiryAt) with { Blob = Blob with { Shared = true } };

    [Fact]
    public async Task Dequeue_SharedBlobItem_SchedulesNothing()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, SharedBlobItem());

        var result = await actor.Dequeue(new DequeueRequest());

        Assert.True(Assert.Single(result.Items).Blob!.Shared);
        VerifyNoReaping();
    }

    [Fact]
    public async Task Acknowledge_SharedBlobItem_SchedulesNothing()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, SharedBlobItem());

        var locked = await actor.DequeueLocked(new DequeueLockedRequest());
        await actor.Acknowledge(new AcknowledgeRequest { LockId = locked.Items[0].LockId });

        VerifyNoReaping();
    }

    [Fact]
    public async Task Dequeue_ExpiredSharedBlobItem_IsDroppedWithoutSchedulingDeletion()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, SharedBlobItem(expiryAt: Now() - 10));

        var result = await actor.Dequeue(new DequeueRequest());

        Assert.Empty(result.Items ?? []);
        VerifyNoReaping();
    }

    [Fact]
    public async Task Enqueue_ReportsTheRequestIndexesOfDeduplicatedItems()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());

        var result = await actor.Enqueue(new EnqueueRequest
        {
            Items =
            [
                new() { Payload = "{}", Priority = 1, IdempotencyKey = "a" },
                new() { Payload = "{}", Priority = 0, IdempotencyKey = "b" },
                new() { Payload = "{}", Priority = 1, IdempotencyKey = "a" },
                new() { Payload = "{}", Priority = 0, IdempotencyKey = "b" },
            ]
        });

        Assert.Equal(2, result.ItemsDeduplicated);
        Assert.Equal([2, 3], result.DeduplicatedIndexes.Order());
    }

    private static EnqueueItem Inline(int bytes) => new() { Payload = $"\"{new string('a', bytes - 2)}\"", Priority = 1 };

    private static EnqueueItem Offloaded(long size, string contentType = "application/json") =>
        new() { ContentType = TypedPayload.Normalize(contentType), Blob = new BlobRef($"q/{Guid.NewGuid():N}", size, IsText: contentType == "application/json"), Priority = 1 };

    [Fact]
    public async Task Dequeue_StopsBeforeTheBatchPassesTheBudget()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, Offloaded(900), Offloaded(900), Offloaded(900), Offloaded(900));

        var first = await actor.Dequeue(new DequeueRequest { Count = 4 });
        var rest = await actor.Dequeue(new DequeueRequest { Count = 4 });

        Assert.Equal(3, first.Items.Count);
        Assert.False(first.IsEmpty);
        Assert.Single(rest.Items);
    }

    [Fact]
    public async Task DequeueLocked_StopsBeforeTheBatchPassesTheBudget()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, Offloaded(900), Offloaded(900), Offloaded(900), Offloaded(900));

        var first = await actor.DequeueLocked(new DequeueLockedRequest { Count = 4, AllowCompetingConsumers = true });

        Assert.Equal(3, first.Items.Count);
    }

    [Fact]
    public async Task Dequeue_AlwaysReturnsAtLeastOneItem()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, Inline(5000), Inline(10));

        var result = await actor.Dequeue(new DequeueRequest { Count = 2 });

        Assert.Single(result.Items);
    }

    [Fact]
    public async Task Dequeue_ItemsReturnedAsClaimTokens_CountOnlyAnAllowance()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        // Over the delivery cap, or not JSON: each comes back as a token, not its bytes.
        await EnqueueAsync(actor, Offloaded(1_000_000), Offloaded(1_000_000), Offloaded(500, "application/pdf"));

        var result = await actor.Dequeue(new DequeueRequest { Count = 3 });

        Assert.Equal(3, result.Items.Count);
    }

    [Fact]
    public async Task Dequeue_StopsBeforeInlineItemsPassTheTurnLimit()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, Inline(900), Inline(900), Inline(900));

        Assert.Equal(2, (await actor.Dequeue(new DequeueRequest { Count = 3 })).Items.Count);
        Assert.Single((await actor.Dequeue(new DequeueRequest { Count = 3 })).Items);
    }

    [Fact]
    public async Task DequeueLocked_StopsBeforeInlineItemsPassTheTurnLimit()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        await EnqueueAsync(actor, Inline(900), Inline(900), Inline(900));

        Assert.Equal(2, (await actor.DequeueLocked(new DequeueLockedRequest { Count = 3 })).Items.Count);
    }

    [Fact]
    public async Task ExpiredInlineItems_AreRemovedOnlyUpToTheTurnLimit()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());
        var expired = Inline(900) with { ExpiryAt = Now() - 10, ExpiryTtlSeconds = 3600 };
        await EnqueueAsync(actor, expired, expired, expired, expired, expired, Inline(10));

        // Two at a time: they could all be going to the dead-letter queue in one call.
        Assert.True((await actor.Dequeue(new DequeueRequest())).ExpiredMore);
        Assert.True((await actor.Dequeue(new DequeueRequest())).ExpiredMore);
        Assert.Single((await actor.Dequeue(new DequeueRequest())).Items);
    }

    [Fact]
    public async Task Enqueue_AfterALargeItem_IsAccepted()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());

        await EnqueueAsync(actor, Inline(12 * 1024 * 1024));
        var result = await actor.Enqueue(new EnqueueRequest { Items = [Inline(12 * 1024 * 1024)] });

        Assert.True(result.Success, result.ErrorMessage);
    }

    [Fact]
    public async Task Enqueue_ItemOverTheLimit_IsRefusedAndStagesNothing()
    {
        var state = CreateMockStateManager();
        var actor = await CreateActorAsync(state);
        state.Invocations.Clear();

        var result = await actor.Enqueue(new EnqueueRequest { Items = [Inline(15 * 1024 * 1024)] });

        Assert.False(result.Success);
        Assert.Equal("PAYLOAD_TOO_LARGE", result.ErrorCode);
        Assert.Contains("dapr.maxBodySize", result.ErrorMessage);
        Assert.DoesNotContain("consumers", result.ErrorMessage);
        state.Verify(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
        state.Verify(m => m.SaveStateAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>The second goes behind the first, so the first moves: in a save of its own, both at once being too large.</summary>
    [Fact]
    public async Task Nack_OfTwoLargeItemsInOrder_TakesAnExtraSave_AndKeepsTheirOrder()
    {
        var state = CreateMockStateManager();
        var actor = await CreateActorAsync(state);
        EnqueueItem Large(char c) => new() { Payload = $"\"{new string(c, 12 * 1024 * 1024)}\"", Priority = 1 };
        foreach (var c in "abc")
        {
            await EnqueueAsync(actor, Large(c));
        }
        var locks = new List<string>();
        for (int i = 0; i < 2; i++)
        {
            locks.Add((await actor.DequeueLocked(new DequeueLockedRequest { AllowCompetingConsumers = true })).Items[0].LockId);
        }

        await actor.Nack(new NackRequest { LockId = locks[0] });
        state.Invocations.Clear();
        await actor.Nack(new NackRequest { LockId = locks[1] });

        state.Verify(m => m.SaveStateAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        var order = new List<char>();
        for (int i = 0; i < 3; i++)
        {
            order.Add((await actor.Dequeue(new DequeueRequest())).Items[0].Payload[1]);
        }
        Assert.Equal(['a', 'b', 'c'], order);
    }
}
