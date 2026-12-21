using Moq;
using Dapr.Actors;
using Dapr.Actors.Runtime;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

public partial class ScheduleActorTests
{
    [Fact]
    public async Task Delivery_TakesOnlyFullyPassedSeconds_InSecondThenSchedulingOrder()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("b2", T0 + 20.1), Item("a1", T0 + 10.9)));
        await actor.Schedule(Request(Item("a2", T0 + 10.1), Item("c", T0 + 30)));

        AdvanceTo(T0 + 21);
        await Fire(actor);

        Assert.Equal(["a1", "a2", "b2"], Delivered);
        Assert.Single(_enqueued);
        Assert.Equal(1, Metadata!.Count);
    }

    [Fact]
    public async Task Delivery_ForwardsToTheTargetActor_WithTheSynthesizedOrTheCallersKey()
    {
        var actor = await CreateActorAsync("queue:orders-session-s1");
        var response = await actor.Schedule(new ScheduleRequest { SessionId = "s1", Items = [Item("a", T0 + 5), Item("b", T0 + 5, key: "mine")] });

        AdvanceTo(T0 + 6);
        await Fire(actor);

        _queue.Verify(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
            It.Is<ActorId>(a => a.GetId() == "orders-session-s1"), "Enqueue", It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(ScheduleId.TryParse(response.ScheduleIds[0], out var id));
        Assert.Equal([id.DedupKey, "mine"], _enqueued[0].Items.Select(i => i.IdempotencyKey));
    }

    [Fact]
    public async Task Delivery_ForwardsTheItemUnchanged_ExpiryIncluded()
    {
        var actor = await CreateActorAsync();
        var item = Item("a", T0 + 5);
        item = item with { Item = item.Item with { ExpiryAt = T0 + 3605, ExpiryTtlSeconds = 3600, Priority = 0 } };
        await actor.Schedule(Request(item));

        AdvanceTo(T0 + 6);
        await Fire(actor);

        var forwarded = Assert.Single(_enqueued[0].Items);
        Assert.Equal((T0 + 3605.0, 3600, 0), (forwarded.ExpiryAt!.Value, forwarded.ExpiryTtlSeconds!.Value, forwarded.Priority));
    }

    [Fact]
    public async Task Delivery_TopicTarget_Publishes()
    {
        _topic.Setup(i => i.InvokeMethodAsync<PublishRequest, PublishResponse>(
                It.IsAny<ActorId>(), "Publish", It.IsAny<PublishRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PublishResponse { Accepted = true, PublishId = "p", Sequence = 1 });
        var actor = await CreateActorAsync("topic:prices");
        await actor.Schedule(Request(Item("a", T0 + 5)));

        AdvanceTo(T0 + 6);
        await Fire(actor);

        _topic.Verify(i => i.InvokeMethodAsync<PublishRequest, PublishResponse>(
            It.Is<ActorId>(a => a.GetId() == "prices"), "Publish", It.Is<PublishRequest>(r => r.Items.Count == 1), It.IsAny<CancellationToken>()), Times.Once);
        Assert.Null(Metadata);
    }

    [Fact]
    public async Task Delivery_AnEarlyFire_DeliversNothing_AndReArms()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 10)));

        AdvanceTo(T0 + 10.5);
        await Fire(actor);

        Assert.Empty(_enqueued);
        Assert.Equal(TimeSpan.FromSeconds(0.5), _registered[^1].DueTime);
    }

    [Fact]
    public async Task Delivery_CapsATurnAt1000_ThenReArmsIn1s()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request([.. Enumerable.Range(0, 1200).Select(i => Item($"i{i}", T0 + 5))]));

        AdvanceTo(T0 + 6);
        await Fire(actor);

        Assert.Equal(1000, Delivered.Count);
        Assert.Equal(200, Metadata!.Count);
        Assert.Equal(TimeSpan.FromSeconds(1), _registered[^1].DueTime);
        Assert.Equal(TimeSpan.FromSeconds(1), _registered[^1].Period);
    }

    [Fact]
    public async Task Delivery_ReArmsForTheEndOfTheNextSecond_WithDueTimeEqualToPeriod()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 5), Item("b", T0 + 30.5)));

        AdvanceTo(T0 + 6);
        await Fire(actor);

        Assert.Equal(TimeSpan.FromSeconds(25), _registered[^1].DueTime);
        Assert.Equal(TimeSpan.FromSeconds(25), _registered[^1].Period);
        Assert.Equal((T0 + 31.0, 25.0), (Metadata!.ArmedDueAt!.Value, Metadata.ArmedPeriod!.Value));
    }

    [Fact]
    public async Task Delivery_DrainedSecondsAndHoursRemoveTheirKeys_AndAnEmptyActorRemovesEveryKey()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 5), Item("b", T0 + 3605)));

        AdvanceTo(T0 + 6);
        await Fire(actor);
        Assert.DoesNotContain($"sched_{T0 + 5}_seg_0", _state.Keys);
        Assert.DoesNotContain($"sched_hour_{T0 / 3600}", _state.Keys);
        Assert.Equal([(T0 + 3605) / 3600], (List<long>)_state["sched_hours"]);

        AdvanceTo(T0 + 3606);
        await Fire(actor);
        Assert.Empty(_state);
        Assert.Equal(1, _unregistered);
    }

    [Fact]
    public async Task Delivery_AFailedCall_RemovesNothing_AndBacksOff5s10s20sUpTo5Minutes_ThenResets()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 5), Item("b", T0 + 6)));
        _queue.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                It.IsAny<ActorId>(), "Enqueue", It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new ActorCallException(DeliveryOutcome.NotDelivered, new Exception("down")));
        AdvanceTo(T0 + 7);

        var delays = new List<double>();
        for (int i = 0; i < 8; i++)
        {
            await Fire(actor);
            delays.Add(_registered[^1].DueTime.TotalSeconds);
        }

        Assert.Equal([5, 10, 20, 40, 80, 160, 300, 300], delays);
        Assert.Equal(2, Metadata!.Count);
        Assert.Equal(2, Segment(T0 + 5, 0).Count + Segment(T0 + 6, 0).Count);

        _queue.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                It.IsAny<ActorId>(), "Enqueue", It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnqueueResponse { Success = true, ItemsEnqueued = 2 });
        await Fire(actor);
        Assert.Null(Metadata);
    }

    [Fact]
    public async Task Delivery_ATargetThatRejects_CountsAsAFailure()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 5)));
        _queue.Setup(i => i.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                It.IsAny<ActorId>(), "Enqueue", It.IsAny<EnqueueRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EnqueueResponse { Success = false, ErrorCode = "UNAVAILABLE" });

        AdvanceTo(T0 + 6);
        await Fire(actor);

        Assert.Equal(1, Metadata!.Count);
        Assert.Equal(1, Metadata.FailureCount);
    }

    [Fact]
    public async Task Delivery_AReArmThatThrows_StillCommitsTheDelivery()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 5), Item("b", T0 + 30)));
        _timers.Setup(m => m.RegisterReminderAsync(It.IsAny<ActorReminder>())).ThrowsAsync(new Exception("scheduler down"));

        AdvanceTo(T0 + 6);
        await Fire(actor);

        Assert.Equal(["a"], Delivered);
        Assert.Equal(1, Metadata!.Count);
        Assert.Equal(2, _saves);
    }

    [Fact]
    public async Task Delivery_AnUnregisterThatThrows_IsRetriedByTheNextEmptyFire()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 5)));
        _timers.Setup(m => m.UnregisterReminderAsync(It.IsAny<ActorReminderToken>())).ThrowsAsync(new Exception("scheduler down"));
        AdvanceTo(T0 + 6);
        await Fire(actor);

        _timers.Setup(m => m.UnregisterReminderAsync(It.IsAny<ActorReminderToken>())).Callback(() => _unregistered++).Returns(Task.CompletedTask);
        await Fire(actor);

        Assert.Equal(1, _unregistered);
        Assert.Single(_enqueued);
    }

    [Fact]
    public async Task Delivery_SplitsLargeInlineItemsAcrossTurns_InOrder()
    {
        var actor = await CreateActorAsync();
        string Big(int n) => $"\"{n}{new string('a', 3 * 1024 * 1024)}\"";
        for (int n = 0; n < 5; n++)
        {
            Assert.True((await actor.Schedule(Request(Item("", T0 + 5 + n / 4, itemJson: Big(n))))).Success);
        }

        AdvanceTo(T0 + 10);
        await Fire(actor);
        Assert.Equal(3, Metadata!.Count);
        await Fire(actor);
        await Fire(actor);

        // Each call stays within 8 MiB rather than stopping once past it.
        Assert.Equal([2, 2, 1], _enqueued.Select(r => r.Items.Count));
        Assert.Equal(["0", "1", "2", "3", "4"], Delivered.Select(d => d[..1]));
    }

    [Fact]
    public async Task Schedule_AfterALargeItemInTheSameSecond_IsAccepted_AndItsIdNamesTheNewSegment()
    {
        var actor = await CreateActorAsync();
        string Big(int mib) => $"\"{new string('a', mib * 1024 * 1024)}\"";
        Assert.True((await actor.Schedule(Request(Item("", T0 + 5, itemJson: Big(12))))).Success);

        var result = await actor.Schedule(Request(Item("", T0 + 5, itemJson: Big(5))));

        Assert.True(result.Success, result.ErrorMessage);
        Assert.StartsWith($"{(long)T0 + 5}.1.", result.ScheduleIds![0]);
    }

    [Fact]
    public async Task Schedule_ItemOverTheLimit_IsRefusedAndSavesNothing()
    {
        var actor = await CreateActorAsync();
        var saves = _saves;

        var result = await actor.Schedule(Request(Item("", T0 + 5, itemJson: $"\"{new string('a', 15 * 1024 * 1024)}\"")));

        Assert.Equal((false, "PAYLOAD_TOO_LARGE"), (result.Success, result.ErrorCode));
        Assert.Equal(saves, _saves);
    }
}
