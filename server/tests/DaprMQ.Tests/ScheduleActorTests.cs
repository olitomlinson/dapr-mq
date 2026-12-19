using Dapr.Actors;
using Dapr.Actors.Runtime;
using Microsoft.Extensions.Time.Testing;
using Moq;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

public partial class ScheduleActorTests
{
    // 2026-11-09 10:00:00 UTC, the proposal's example.
    private const long T0 = 1794218400;

    private readonly Dictionary<string, object> _state = new();
    private readonly Mock<IActorStateManager> _stateManager = new();
    private readonly Mock<ActorTimerManager> _timers = new();
    private readonly Mock<IQueueActorInvoker> _queue = new();
    private readonly Mock<ITopicActorInvoker> _topic = new();
    private readonly Mock<IBlobReaperActorInvoker> _reaper = new();
    private static readonly BlobReapConfig ReapConfig = new() { BackstopSeconds = 30, PostDownloadSeconds = 30 };
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.FromUnixTimeSeconds(T0));
    private readonly List<ActorReminder> _registered = new();
    private readonly List<EnqueueRequest> _enqueued = new();
    private int _unregistered;
    private int _saves;

    public ScheduleActorTests()
    {
        SetupType<ScheduleMetadata>();
        SetupType<List<long>>();
        SetupType<Dictionary<long, QueueMetadata>>();
        SetupType<Queue<ScheduledItem>>();
        _stateManager.Setup(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<It.IsAnyType>(), It.IsAny<CancellationToken>()))
            .Callback(new InvocationAction(i => _state[(string)i.Arguments[0]] = i.Arguments[1]))
            .Returns(Task.CompletedTask);
        _stateManager.Setup(m => m.RemoveStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string key, CancellationToken _) => _state.Remove(key))
            .Returns(Task.CompletedTask);
        _stateManager.Setup(m => m.TryRemoveStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns((string key, CancellationToken _) => Task.FromResult(_state.Remove(key)));
        _stateManager.Setup(m => m.SaveStateAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _saves++)
            .Returns(Task.CompletedTask);

        _timers.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>()))
            .Callback((ActorReminder r) => _registered.Add(r))
            .Returns(Task.CompletedTask);
        _timers.Setup(m => m.UnregisterReminderAsync(It.IsAny<ActorReminderToken>()))
            .Callback(() => _unregistered++)
            .Returns(Task.CompletedTask);

        _queue.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                It.IsAny<ActorId>(), "Enqueue", It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .Callback<ActorId, string, EnqueueRequest, CancellationToken>((_, _, req, _) => _enqueued.Add(req))
            .ReturnsAsync((ActorId _, string _, EnqueueRequest req, CancellationToken _) => new EnqueueResponse { Success = true, ItemsEnqueued = req.Items.Count });
    }

    private void SetupType<T>() where T : class =>
        _stateManager.Setup(m => m.TryGetStateAsync<T>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken _) =>
                _state.TryGetValue(key, out var v) && v is T value ? new ConditionalValue<T>(true, value) : new ConditionalValue<T>(false, null!));

    private async Task<ScheduleActor> CreateActorAsync(string actorId = "queue:orders", bool activate = true)
    {
        var host = ActorHost.CreateForTest<ScheduleActor>(new ActorTestOptions { ActorId = new ActorId(actorId), TimerManager = _timers.Object });
        var actor = new ScheduleActor(host, _queue.Object, _topic.Object, _reaper.Object, ReapConfig, _clock);
        typeof(Actor).GetProperty("StateManager")!.SetValue(actor, _stateManager.Object);
        if (activate)
        {
            await (Task)typeof(ScheduleActor).GetMethod("OnActivateAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .Invoke(actor, null)!;
        }
        return actor;
    }

    private static ScheduleItem Item(string json, double? deliverAt, int priority = 1, string? key = null, string? itemJson = null) => new()
    {
        Item = new EnqueueItem { ItemJson = itemJson ?? $"\"{json}\"", Priority = priority, IdempotencyKey = key },
        DeliverAt = deliverAt
    };

    private static ScheduleRequest Request(params ScheduleItem[] items) => new() { Items = [.. items] };

    private void AdvanceTo(double unixSeconds) =>
        _clock.SetUtcNow(DateTimeOffset.FromUnixTimeMilliseconds((long)(unixSeconds * 1000)));

    private static Task Fire(ScheduleActor actor) =>
        actor.ReceiveReminderAsync(ScheduleActor.ReminderName, [], TimeSpan.Zero, TimeSpan.Zero);

    private ScheduleMetadata? Metadata => _state.TryGetValue("metadata", out var m) ? (ScheduleMetadata)m : null;

    private List<ScheduledItem> Segment(long second, int segment) =>
        ((Queue<ScheduledItem>)_state[$"sched_{second}_seg_{segment}"]).ToList();

    private List<string> Delivered => _enqueued.SelectMany(r => r.Items).Select(i => i.ItemJson.Trim('"')).ToList();
}
