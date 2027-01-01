using Dapr.Actors;
using Dapr.Actors.Runtime;
using DaprMQ.Interfaces;
using Moq;

namespace DaprMQ.Tests;

/// <summary>An actor still in memory when its worker's sidecar restarts starts again from what's stored.</summary>
public class SidecarRestartTests
{
    public interface ICountingActor : IActor;

    private sealed class CountingActor(ActorHost host, SidecarRestarts? restarts) : DaprMQActor(host, restarts), ICountingActor
    {
        public List<string> Calls { get; } = [];
        public bool FailActivation { get; set; }

        protected override void ForgetMemory() => Calls.Add("forget");

        protected override Task OnActivateAsync()
        {
            Calls.Add("activate");
            return FailActivation ? throw new InvalidOperationException() : Task.CompletedTask;
        }
    }

    private readonly SidecarRestarts _restarts = new();

    private CountingActor Create(SidecarRestarts? restarts)
    {
        var actor = new CountingActor(ActorHost.CreateForTest<CountingActor>(new ActorTestOptions { ActorId = new ActorId("a") }), restarts);
        var state = new Mock<IActorStateManager>();
        state.Setup(s => s.ClearCacheAsync(It.IsAny<CancellationToken>())).Callback(() => actor.Calls.Add("clear")).Returns(Task.CompletedTask);
        state.Setup(s => s.SaveStateAsync(It.IsAny<CancellationToken>())).Callback(() => actor.Calls.Add("save")).Returns(Task.CompletedTask);
        typeof(Actor).GetProperty("StateManager")!.SetValue(actor, state.Object);
        return actor;
    }

    [Fact]
    public async Task NoRestartSinceActivation_KeepsItsCache()
    {
        _restarts.Record(); // the sidecar's first start, before any actor
        var actor = Create(_restarts);

        await actor.StartAgainIfSidecarRestartedAsync();

        Assert.Empty(actor.Calls);
    }

    [Fact]
    public async Task Restarted_StartsAgain_Once()
    {
        var actor = Create(_restarts);
        _restarts.Record();

        await actor.StartAgainIfSidecarRestartedAsync();
        await actor.StartAgainIfSidecarRestartedAsync();

        Assert.Equal(["clear", "forget", "activate", "save"], actor.Calls);
    }

    [Fact]
    public async Task StartingAgainFails_TriesAgainOnTheNextTurn()
    {
        var actor = Create(_restarts);
        _restarts.Record();
        actor.FailActivation = true;
        await Assert.ThrowsAsync<InvalidOperationException>(actor.StartAgainIfSidecarRestartedAsync);
        actor.FailActivation = false;
        actor.Calls.Clear();

        await actor.StartAgainIfSidecarRestartedAsync();

        Assert.Equal(["clear", "forget", "activate", "save"], actor.Calls);
    }

    [Fact]
    public async Task SessionActor_ResendsItsState_AsTheCoordinatorMayHaveHeardFromAnotherWorker()
    {
        var reporter = new Mock<ISessionActivityReporter>();
        var host = ActorHost.CreateForTest<QueueActor>(new ActorTestOptions { ActorId = new ActorId("orders-session-order-42") });
        var actor = new QueueActor(host, Mock.Of<IQueueActorInvoker>(), Mock.Of<IBlobReaperActorInvoker>(),
            new BlobReapConfig { BackstopSeconds = 30, PostDownloadSeconds = 30 }, new IdempotencyConfig { TtlSeconds = 60 },
            new LockConfig { MaxDeliveryCount = 10, SweepBatchSize = 200 }, Mock.Of<ICatalogRegistrar>(), reporter.Object,
            new SessionDirectoryConfig(), new ExpiryConfig(), restarts: _restarts);
        var state = new Mock<IActorStateManager>();
        state.Setup(s => s.TryGetStateAsync<ActorMetadata>("metadata", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConditionalValue<ActorMetadata>(false, null!));
        typeof(Actor).GetProperty("StateManager")!.SetValue(actor, state.Object);
        _restarts.Record();

        await actor.StartAgainIfSidecarRestartedAsync();

        reporter.Verify(r => r.ResetReported("orders", "order-42"), Times.Once);
    }
}
