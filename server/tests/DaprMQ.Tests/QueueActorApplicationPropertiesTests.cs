using Dapr.Actors;
using Dapr.Actors.Runtime;
using Moq;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>
/// ApplicationProperties travel with an item through every move, and count toward the size budgets
/// (pubsub-application-properties.md, Phase 1).
/// </summary>
public class QueueActorApplicationPropertiesTests
{
    private static readonly Dictionary<string, string> Props = new() { ["tenant"] = "acme", ["traceparent"] = "00-abc-def-01" };
    private readonly Mock<IQueueActorInvoker> _invoker = new();
    private readonly List<EnqueueRequest> _forwarded = new();
    private readonly Dictionary<string, object> _state = new();

    private Mock<IActorStateManager> CreateMockStateManager()
    {
        var mock = new Mock<IActorStateManager>();

        void Get<T>() where T : class =>
            mock.Setup(m => m.TryGetStateAsync<T>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string key, CancellationToken _) =>
                    _state.TryGetValue(key, out var v) && v is T t ? new ConditionalValue<T>(true, t) : new ConditionalValue<T>(false, null!));

        Get<ActorMetadata>();
        Get<LockState>();
        Get<Queue<QueueSegmentItem>>();
        Get<IdempotencyMarker>();
        Get<List<string>>();

        mock.Setup(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .Returns((string key, object value, CancellationToken _) => { _state[key] = value; return Task.CompletedTask; });
        mock.Setup(m => m.RemoveStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string key, CancellationToken _) => { _state.Remove(key); return Task.CompletedTask; });
        mock.Setup(m => m.SaveStateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        return mock;
    }

    private async Task<QueueActor> CreateActorAsync(PayloadStoreConfig? payloadConfig = null, ExpiryConfig? expiryConfig = null)
    {
        var timers = new Mock<ActorTimerManager>();
        timers.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>())).Returns(Task.CompletedTask);
        timers.Setup(m => m.UnregisterReminderAsync(It.IsAny<ActorReminderToken>())).Returns(Task.CompletedTask);

        _invoker.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, EnqueueRequest, CancellationToken>((_, _, r, _) => _forwarded.Add(r))
            .ReturnsAsync(new EnqueueResponse { Success = true });

        var host = ActorHost.CreateForTest<QueueActor>(new ActorTestOptions { TimerManager = timers.Object });
        var actor = new QueueActor(host, _invoker.Object, Mock.Of<IBlobReaperActorInvoker>(), new BlobReapConfig { BackstopSeconds = 30, PostDownloadSeconds = 30 },
            new IdempotencyConfig { TtlSeconds = 86400 }, new LockConfig { MaxDeliveryCount = 10, SweepBatchSize = 200 },
            Mock.Of<ICatalogRegistrar>(), Mock.Of<ISessionActivityReporter>(), new SessionDirectoryConfig(),
            expiryConfig ?? new ExpiryConfig(), payloadConfig ?? new PayloadStoreConfig());
        typeof(Actor).GetProperty("StateManager")?.SetValue(actor, CreateMockStateManager().Object);
        var onActivate = typeof(QueueActor).GetMethod("OnActivateAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        await (Task)onActivate!.Invoke(actor, null)!;
        return actor;
    }

    private static EnqueueItem Item(IReadOnlyDictionary<string, string>? props = null, string json = "{}") =>
        new() { ItemJson = json, Priority = 1, ApplicationProperties = props };

    private static async Task EnqueueAsync(QueueActor actor, params EnqueueItem[] items) =>
        Assert.True((await actor.Enqueue(new EnqueueRequest { Items = items.ToList() })).Success);

    [Fact]
    public async Task Dequeue_ReturnsTheProperties()
    {
        var actor = await CreateActorAsync();
        await EnqueueAsync(actor, Item(Props));

        Assert.Equal(Props, (await actor.Dequeue(new DequeueRequest())).Items[0].ApplicationProperties);
    }

    [Fact]
    public async Task Dequeue_ItemWithoutProperties_ReturnsNull()
    {
        var actor = await CreateActorAsync();
        await EnqueueAsync(actor, Item());

        Assert.Null((await actor.Dequeue(new DequeueRequest())).Items[0].ApplicationProperties);
    }

    [Fact]
    public async Task DequeueLocked_ThenNack_KeepsTheProperties()
    {
        var actor = await CreateActorAsync();
        await EnqueueAsync(actor, Item(Props));

        var locked = await actor.DequeueLocked(new DequeueLockedRequest());
        Assert.Equal(Props, locked.Items[0].ApplicationProperties);

        await actor.Nack(new NackRequest { LockId = locked.Items[0].LockId });

        Assert.Equal(Props, (await actor.DequeueLocked(new DequeueLockedRequest())).Items[0].ApplicationProperties);
    }

    [Fact]
    public async Task DeadLetter_ForwardsTheProperties()
    {
        var actor = await CreateActorAsync();
        await EnqueueAsync(actor, Item(Props));
        var locked = await actor.DequeueLocked(new DequeueLockedRequest());

        Assert.Null((await actor.DeadLetter(new DeadLetterRequest { LockId = locked.Items[0].LockId })).ErrorCode);

        Assert.Equal(Props, Assert.Single(Assert.Single(_forwarded).Items).ApplicationProperties);
    }

    [Fact]
    public async Task ExpiredItem_DeadLetteredOnExpiry_ForwardsTheProperties()
    {
        var actor = await CreateActorAsync(expiryConfig: new ExpiryConfig { DeadLetterOnExpiry = true });
        var expired = Item(Props) with { ExpiryAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10, ExpiryTtlSeconds = 3600 };
        await EnqueueAsync(actor, expired);

        await actor.Dequeue(new DequeueRequest());

        Assert.Equal(Props, Assert.Single(Assert.Single(_forwarded).Items).ApplicationProperties);
    }

    private static Dictionary<string, string> PropsOfSize(int valueChars) => new() { ["p"] = new string('v', valueChars) };

    [Fact]
    public async Task Dequeue_CountsPropertiesAgainstTheTurnLimit()
    {
        var actor = await CreateActorAsync(new PayloadStoreConfig { TurnInlineMaxBytes = 2000, BatchBudgetBytes = 100_000 });
        await EnqueueAsync(actor, Item(PropsOfSize(900)), Item(PropsOfSize(900)), Item(PropsOfSize(900)));

        Assert.Equal(2, (await actor.Dequeue(new DequeueRequest { Count = 3 })).Items.Count);
    }

    [Fact]
    public async Task Enqueue_CountsPropertiesAgainstTheSegmentSize()
    {
        var actor = await CreateActorAsync(new PayloadStoreConfig { SegmentMaxBytes = 2000 });
        await EnqueueAsync(actor, Item(PropsOfSize(900)), Item(PropsOfSize(900)), Item(PropsOfSize(900)));

        Assert.True(_state.ContainsKey("queue_1_seg_1"), "a third item with 900 bytes of properties should start a new segment");
    }

    [Fact]
    public void PropertiesSize_IsTheEscapedJsonOfEachKeyAndValue()
    {
        Assert.Equal(0, PayloadStoreConfig.PropertiesSize(null));
        // "k":"v", : two pairs of quotes, a colon and a comma around each entry.
        Assert.Equal(PayloadStoreConfig.InlineSize("k") + PayloadStoreConfig.InlineSize("v") + PayloadStoreConfig.PropertyOverheadBytes,
            PayloadStoreConfig.PropertiesSize(new Dictionary<string, string> { ["k"] = "v" }));
    }
}
