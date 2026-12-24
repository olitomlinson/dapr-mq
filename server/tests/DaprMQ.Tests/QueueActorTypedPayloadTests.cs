using Dapr.Actors;
using Dapr.Actors.Runtime;
using Moq;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>
/// A payload's form and content type travel with the item through every move (typed-items.md): text in
/// Payload, bytes in PayloadBase64, a ContentType, and for an offloaded payload BlobRef.IsText.
/// </summary>
public class QueueActorTypedPayloadTests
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

    private static readonly EnqueueItem Png = new() { PayloadBase64 = "iVBORw0K", ContentType = "image/png", Priority = 1 };
    private static readonly EnqueueItem Text = new() { Payload = "Order 42 shipped", ContentType = "text/plain", Priority = 1 };

    private static void AssertSame(ITypedPayload expected, ITypedPayload actual)
    {
        Assert.Equal(expected.Payload, actual.Payload);
        Assert.Equal(expected.PayloadBase64, actual.PayloadBase64);
        Assert.Equal(expected.ContentType, actual.ContentType);
        Assert.Equal(expected.Blob, actual.Blob);
    }

    public static TheoryData<string> Forms() => new() { "png", "text" };

    private static EnqueueItem Form(string name) => name == "png" ? Png : Text;

    private static async Task EnqueueAsync(QueueActor actor, params EnqueueItem[] items) =>
        Assert.True((await actor.Enqueue(new EnqueueRequest { Items = items.ToList() })).Success);

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task Dequeue_ReturnsTheFormAndContentType(string form)
    {
        var actor = await CreateActorAsync();
        await EnqueueAsync(actor, Form(form));

        AssertSame(Form(form), Assert.Single((await actor.Dequeue(new DequeueRequest())).Items));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task DequeueLocked_ThenNack_KeepsTheFormAndContentType(string form)
    {
        var actor = await CreateActorAsync();
        await EnqueueAsync(actor, Form(form));

        var locked = Assert.Single((await actor.DequeueLocked(new DequeueLockedRequest())).Items);
        AssertSame(Form(form), locked);
        await actor.Nack(new NackRequest { LockId = locked.LockId });

        AssertSame(Form(form), Assert.Single((await actor.DequeueLocked(new DequeueLockedRequest())).Items));
    }

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task DeadLetter_ForwardsTheFormAndContentType(string form)
    {
        var actor = await CreateActorAsync();
        await EnqueueAsync(actor, Form(form));
        var locked = await actor.DequeueLocked(new DequeueLockedRequest());

        Assert.Null((await actor.DeadLetter(new DeadLetterRequest { LockId = locked.Items[0].LockId })).ErrorCode);

        AssertSame(Form(form), Assert.Single(Assert.Single(_forwarded).Items));
    }

    [Fact]
    public async Task ExpiredItem_DeadLetteredOnExpiry_ForwardsTheFormAndContentType()
    {
        var actor = await CreateActorAsync(expiryConfig: new ExpiryConfig { DeadLetterOnExpiry = true });
        await EnqueueAsync(actor, Png with { ExpiryAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10, ExpiryTtlSeconds = 3600 });

        await actor.Dequeue(new DequeueRequest());

        AssertSame(Png, Assert.Single(Assert.Single(_forwarded).Items));
    }

    [Fact]
    public async Task OffloadedItem_KeepsItsContentTypeAndIsText_ThroughALock()
    {
        var actor = await CreateActorAsync();
        var offloaded = new EnqueueItem { ContentType = "text/plain", Blob = new BlobRef("q/1", 100_000, IsText: true), Priority = 1 };
        await EnqueueAsync(actor, offloaded);

        var locked = Assert.Single((await actor.DequeueLocked(new DequeueLockedRequest())).Items);
        await actor.Nack(new NackRequest { LockId = locked.LockId });

        AssertSame(offloaded, Assert.Single((await actor.Dequeue(new DequeueRequest())).Items));
    }

    [Fact]
    public async Task Enqueue_WithNoPayloadInEitherForm_Fails()
    {
        var actor = await CreateActorAsync();

        Assert.False((await actor.Enqueue(new EnqueueRequest { Items = [new EnqueueItem { Priority = 1 }] })).Success);
    }
}
