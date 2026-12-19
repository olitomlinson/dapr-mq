using Moq;
using Dapr.Actors;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

public partial class ScheduleActorTests
{
    private static CancelScheduledRequest Cancel(string id) => new() { ScheduleId = id };

    [Fact]
    public async Task Cancel_LeavesATombstoneWithThePayloadCleared_AndDecrementsTheCount()
    {
        var actor = await CreateActorAsync();
        var ids = (await actor.Schedule(Request(Item("a", T0 + 300), Item("b", T0 + 300), Item("c", T0 + 300)))).ScheduleIds;

        var response = await actor.CancelScheduled(Cancel(ids[1]));

        Assert.True(response.Success);
        var segment = Segment(T0 + 300, 0);
        Assert.Equal(3, segment.Count);
        Assert.True(segment[1].Cancelled);
        Assert.Null(segment[1].Item);
        Assert.Equal(ids[1], segment[1].ScheduleId);
        Assert.Equal(2, Metadata!.Count);
    }

    [Fact]
    public async Task Cancel_ATombstone_OrAnUnknownId_IsScheduleNotFound()
    {
        var actor = await CreateActorAsync();
        var ids = (await actor.Schedule(Request(Item("a", T0 + 300), Item("b", T0 + 300)))).ScheduleIds;
        await actor.CancelScheduled(Cancel(ids[0]));

        Assert.Equal("SCHEDULE_NOT_FOUND", (await actor.CancelScheduled(Cancel(ids[0]))).ErrorCode);
        Assert.Equal("SCHEDULE_NOT_FOUND", (await actor.CancelScheduled(Cancel($"{T0 + 300}.0.missing"))).ErrorCode);
        Assert.Equal("SCHEDULE_NOT_FOUND", (await actor.CancelScheduled(Cancel($"{T0 + 999}.0.missing"))).ErrorCode);
        Assert.Equal("SCHEDULE_NOT_FOUND", (await actor.CancelScheduled(Cancel("garbage"))).ErrorCode);
    }

    [Fact]
    public async Task Cancel_ADeliveredItem_IsScheduleNotFound()
    {
        var actor = await CreateActorAsync();
        var ids = (await actor.Schedule(Request(Item("a", T0 + 5), Item("b", T0 + 60)))).ScheduleIds;
        AdvanceTo(T0 + 6);
        await Fire(actor);

        Assert.Equal("SCHEDULE_NOT_FOUND", (await actor.CancelScheduled(Cancel(ids[0]))).ErrorCode);
    }

    [Fact]
    public async Task Cancel_ReadsOnlyTheSegmentNamedInTheId()
    {
        var actor = await CreateActorAsync();
        var ids = (await actor.Schedule(Request([.. Enumerable.Range(0, 250).Select(i => Item($"i{i}", T0 + 60))]))).ScheduleIds;
        _stateManager.Invocations.Clear();

        await actor.CancelScheduled(Cancel(ids[240]));

        var segmentReads = _stateManager.Invocations
            .Where(i => i.Method.Name == "TryGetStateAsync" && ((string)i.Arguments[0]).Contains("_seg_"))
            .Select(i => (string)i.Arguments[0]).ToList();
        Assert.Equal([$"sched_{T0 + 60}_seg_2"], segmentReads);
    }

    [Fact]
    public async Task Delivery_PopsTombstonesWithoutForwardingThem()
    {
        var actor = await CreateActorAsync();
        var ids = (await actor.Schedule(Request(Item("a", T0 + 5), Item("b", T0 + 5), Item("c", T0 + 5)))).ScheduleIds;
        await actor.CancelScheduled(Cancel(ids[1]));

        AdvanceTo(T0 + 6);
        await Fire(actor);

        Assert.Equal(["a", "c"], Delivered);
        Assert.Null(Metadata);
    }

    [Fact]
    public async Task Delivery_CountsTombstonesTowardsTheCap_AndMakesNoCallWhenAllReadAreTombstones()
    {
        var actor = await CreateActorAsync();
        var ids = (await actor.Schedule(Request([.. Enumerable.Range(0, 1000).Select(i => Item($"t{i}", T0 + 5))]))).ScheduleIds;
        await actor.Schedule(Request(Item("live", T0 + 5)));
        for (int i = 0; i < 1000; i++)
        {
            await actor.CancelScheduled(Cancel(ids[i]));
        }

        AdvanceTo(T0 + 6);
        await Fire(actor);

        Assert.Empty(_enqueued);
        Assert.Equal(TimeSpan.FromSeconds(1), _registered[^1].DueTime);
        await Fire(actor);
        Assert.Equal(["live"], Delivered);
    }

    [Fact]
    public async Task Cancel_TheLastLiveItem_RemovesEveryKey_AndUnregisters_EvenWithTombstonesLeft()
    {
        var actor = await CreateActorAsync();
        var ids = (await actor.Schedule(Request(Item("a", T0 + 300), Item("b", T0 + 900)))).ScheduleIds;
        await actor.CancelScheduled(Cancel(ids[0]));

        await actor.CancelScheduled(Cancel(ids[1]));

        Assert.Empty(_state);
        Assert.Equal(1, _unregistered);
    }

    [Fact]
    public async Task Cancel_AnIdIssuedBeforeOthersInItsSecondWereCancelled_StillFindsItsEntry()
    {
        var actor = await CreateActorAsync();
        var ids = (await actor.Schedule(Request([.. Enumerable.Range(0, 150).Select(i => Item($"i{i}", T0 + 60))]))).ScheduleIds;
        for (int i = 0; i < 120; i++)
        {
            await actor.CancelScheduled(Cancel(ids[i]));
        }

        Assert.True((await actor.CancelScheduled(Cancel(ids[149]))).Success);
    }

    // --- Recovering a lost reminder ---

    [Fact]
    public async Task ATurn_WithItemsAndAnArmedDueAtOver30sPast_ReRegistersForTheEndOfTheOldestSecond()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 5)));
        AdvanceTo(T0 + 6 + 31);
        _registered.Clear();

        await actor.Schedule(Request(Item("b", T0 + 900)));

        Assert.Equal(TimeSpan.Zero, _registered[0].DueTime);
        Assert.True(Metadata!.ArmedDueAt >= T0 + 37);
    }

    [Fact]
    public async Task ATurn_OnCancel_AlsoRecoversALostReminder()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 5)));
        AdvanceTo(T0 + 6 + 31);
        _registered.Clear();

        await actor.CancelScheduled(Cancel("garbage"));

        Assert.Single(_registered);
    }

    [Fact]
    public async Task ATurn_WithinTheGracePeriod_ReRegistersNothing()
    {
        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 5)));
        AdvanceTo(T0 + 6 + 29);
        _registered.Clear();

        await actor.CancelScheduled(Cancel("garbage"));

        Assert.Empty(_registered);
    }

    [Fact]
    public async Task Activation_WithItems_ReRegisters_AndWhenEmpty_RegistersNothing()
    {
        await CreateActorAsync();
        Assert.Empty(_registered);

        var actor = await CreateActorAsync();
        await actor.Schedule(Request(Item("a", T0 + 60)));
        _registered.Clear();

        await CreateActorAsync();

        Assert.Equal(TimeSpan.FromSeconds(61), Assert.Single(_registered).DueTime);
    }

    [Fact]
    public async Task Cancel_AnOffloadedItem_SchedulesItsBlobsDeletionAfterTheCommit()
    {
        var blob = new BlobRef("orders/blob-1", 100_000, "application/json");
        var actor = await CreateActorAsync();
        var item = Item("a", T0 + 300) with { Item = new EnqueueItem { ItemJson = string.Empty, Blob = blob } };
        var ids = (await actor.Schedule(Request(item))).ScheduleIds;
        var savesBefore = _saves;
        _reaper.Setup(r => r.InvokeMethodAsync(It.IsAny<ActorId>(), BlobReaping.ScheduleDeletionMethod, It.IsAny<ScheduleDeletionRequest>(), It.IsAny<CancellationToken>()))
            .Callback(() => Assert.True(_saves > savesBefore, "reap scheduled before the cancel committed"))
            .Returns(Task.CompletedTask);

        Assert.True((await actor.CancelScheduled(Cancel(ids[0]))).Success);

        _reaper.Verify(r => r.InvokeMethodAsync(BlobReaping.ReaperId(blob.Key), BlobReaping.ScheduleDeletionMethod,
            It.Is<ScheduleDeletionRequest>(q => q.BlobReference == blob.Key && q.DelaySeconds == ReapConfig.BackstopSeconds),
            It.IsAny<CancellationToken>()), Times.Once);
    }
}
