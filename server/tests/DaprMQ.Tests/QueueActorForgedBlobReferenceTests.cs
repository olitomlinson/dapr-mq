using Dapr.Actors;
using Dapr.Actors.Runtime;
using Moq;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>
/// A producer controls ItemJson, so an item that looks like a blob reference is ordinary payload:
/// it must never earn a claim token (large-payload-offload.md, phase 1).
/// </summary>
public class QueueActorForgedBlobReferenceTests
{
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

        var mockInvoker = new Mock<IQueueActorInvoker>();
        mockInvoker.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                It.IsAny<ActorId>(), It.IsAny<string>(), It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnqueueResponse { Success = true });

        var actorHost = ActorHost.CreateForTest<QueueActor>(testOptions);
        var actor = new QueueActor(actorHost, mockInvoker.Object, _idempotencyConfig, _lockConfig, Mock.Of<ICatalogRegistrar>(), Mock.Of<ISessionActivityReporter>(), new SessionDirectoryConfig(), new ExpiryConfig());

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

        await actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new() { ItemJson = Forged("victim/blob-1"), Priority = 0 } } });
        var result = await actor.Dequeue(new DequeueRequest());

        Assert.Equal(Forged("victim/blob-1"), result.Items[0].ItemJson);
        Assert.Null(result.Items[0].ObjectClaimToken);
        Assert.Null(result.Items[0].BlobContentType);
    }

    [Fact]
    public async Task DequeueLocked_ForgedReference_GetsNoToken()
    {
        var actor = await CreateActorAsync(CreateMockStateManager());

        await actor.Enqueue(new EnqueueRequest { Items = new List<EnqueueItem> { new() { ItemJson = Forged("victim/blob-2"), Priority = 0 } } });
        var result = await actor.DequeueLocked(new DequeueLockedRequest());

        Assert.Equal(Forged("victim/blob-2"), result.Items[0].ItemJson);
        Assert.Null(result.Items[0].ObjectClaimToken);
        Assert.Null(result.Items[0].BlobContentType);
    }

}
