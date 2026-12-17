using Moq;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

public partial class ScheduleActorTests
{
    [Fact]
    public async Task Schedule_AppendsToTheItemsSecond_AndIndexesItsHour()
    {
        var actor = await CreateActorAsync();

        var response = await actor.Schedule(Request(Item("a", T0 + 300.2), Item("b", T0 + 300.7), Item("c", T0 + 4800)));

        Assert.True(response.Success);
        Assert.Equal(3, response.ScheduleIds.Count);
        Assert.Equal(["a", "b"], Segment(T0 + 300, 0).Select(i => i.Item!.ItemJson.Trim('"')));
        Assert.Equal([(T0 + 300) / 3600, (T0 + 4800) / 3600], (List<long>)_state["sched_hours"]);
        Assert.Equal(3, Metadata!.Count);
    }

    [Fact]
    public async Task Schedule_KeepsTheRequestedTime_AndRoundsDownToPickTheSecond()
    {
        var actor = await CreateActorAsync();

        var response = await actor.Schedule(Request(Item("a", T0 + 300.7)));

        var entry = Assert.Single(Segment(T0 + 300, 0));
        Assert.Equal(T0 + 300.7, entry.DueAt);
        Assert.True(ScheduleId.TryParse(response.ScheduleIds[0], out var id));
        Assert.Equal((T0 + 300, 0), (id.Second, id.Segment));
        Assert.Equal(response.ScheduleIds[0], entry.ScheduleId);
    }

    [Fact]
    public async Task Schedule_PastASegment_StartsTheNext_AndTheIdNamesIt()
    {
        var actor = await CreateActorAsync();

        var response = await actor.Schedule(Request([.. Enumerable.Range(0, 150).Select(i => Item($"i{i}", T0 + 60))]));

        Assert.Equal(100, Segment(T0 + 60, 0).Count);
        Assert.Equal(50, Segment(T0 + 60, 1).Count);
        Assert.True(ScheduleId.TryParse(response.ScheduleIds[149], out var last));
        Assert.Equal(1, last.Segment);
    }

    [Fact]
    public async Task Schedule_SessionTarget_PutsTheSessionInEveryId()
    {
        var actor = await CreateActorAsync("queue:orders-session-order-42");

        var response = await actor.Schedule(new ScheduleRequest { SessionId = "order-42", Items = [Item("a", T0 + 60)] });

        Assert.True(ScheduleId.TryParse(response.ScheduleIds[0], out var id));
        Assert.Equal("order-42", id.SessionId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(T0 - 50.0)]
    public async Task Schedule_NoOrPastDeliverAt_LandsInTheCurrentSecondOfTheActorsClock(double? deliverAt)
    {
        AdvanceTo(T0 + 0.4);
        var actor = await CreateActorAsync();

        await actor.Schedule(Request(Item("a", deliverAt)));

        Assert.Single(Segment(T0, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10_001)]
    public async Task Schedule_EmptyOrTooMany_IsAValidationError(int count)
    {
        var actor = await CreateActorAsync();

        var response = await actor.Schedule(Request([.. Enumerable.Range(0, count).Select(i => Item("x", T0 + 5))]));

        Assert.False(response.Success);
        Assert.Equal("VALIDATION_ERROR", response.ErrorCode);
        Assert.Equal(0, _saves);
    }

    [Fact]
    public async Task Schedule_NegativePriority_IsAValidationError()
    {
        var actor = await CreateActorAsync();

        var response = await actor.Schedule(Request(Item("x", T0 + 5, priority: -1)));

        Assert.Equal("VALIDATION_ERROR", response.ErrorCode);
    }

    [Fact]
    public async Task Schedule_ArmsTheReminderForTheEndOfTheEarliestSecond_BeforeTheSave()
    {
        var actor = await CreateActorAsync();
        int savesWhenArmed = -1;
        _timers.Setup(m => m.RegisterReminderAsync(It.IsAny<Dapr.Actors.Runtime.ActorReminder>()))
            .Callback((Dapr.Actors.Runtime.ActorReminder r) => { _registered.Add(r); savesWhenArmed = _saves; })
            .Returns(Task.CompletedTask);

        await actor.Schedule(Request(Item("a", T0 + 300.2)));

        var reminder = Assert.Single(_registered);
        Assert.Equal(ScheduleActor.ReminderName, reminder.Name);
        Assert.Equal(TimeSpan.FromSeconds(301), reminder.DueTime);
        Assert.Equal(TimeSpan.FromSeconds(301), reminder.Period);
        Assert.Equal(0, savesWhenArmed);
        Assert.Equal(1, _saves);
        Assert.Equal(T0 + 301, Metadata!.ArmedDueAt);
    }

    [Fact]
    public async Task Schedule_ReArmsOnlyForAnEarlierTime()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 300)));

        await actor.Schedule(Request(Item("later", T0 + 900)));
        Assert.Single(_registered);

        await actor.Schedule(Request(Item("earlier", T0 + 60)));
        Assert.Equal(2, _registered.Count);
        Assert.Equal(TimeSpan.FromSeconds(61), _registered[^1].DueTime);
    }

    [Fact]
    public async Task Schedule_ReminderCannotBeArmed_IsUnavailable_AndSavesNothing()
    {
        var actor = await CreateActorAsync();
        _timers.Setup(m => m.RegisterReminderAsync(It.IsAny<Dapr.Actors.Runtime.ActorReminder>())).ThrowsAsync(new Exception("scheduler down"));

        var response = await actor.Schedule(Request(Item("a", T0 + 300)));

        Assert.False(response.Success);
        Assert.Equal("UNAVAILABLE", response.ErrorCode);
        Assert.Equal(0, _saves);
    }

    [Fact]
    public async Task Schedule_AfterTheActorEmptied_ArmsAgain()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 5)));
        AdvanceTo(T0 + 6);
        await Fire(actor);
        Assert.Null(Metadata);

        await actor.Schedule(Request(Item("b", T0 + 60)));

        Assert.Equal(TimeSpan.FromSeconds(55), _registered[^1].DueTime);
    }

    [Fact]
    public async Task EveryTurn_SavesExactlyOnce()
    {
        var actor = await CreateActorAsync();

        await actor.Schedule(Request(Item("a", T0 + 5), Item("b", T0 + 9)));
        Assert.Equal(1, _saves);

        AdvanceTo(T0 + 6);
        await Fire(actor);
        Assert.Equal(2, _saves);

        await actor.CancelScheduled(new CancelScheduledRequest { ScheduleId = "1.0.nope" });
        Assert.Equal(3, _saves);
    }
}
