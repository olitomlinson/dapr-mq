using Dapr.Actors.Runtime;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace DaprMQ.Tests;

/// <summary>
/// The byte limit on a segment (size-based-segments.md). An item here is order * 1000 + size, and a
/// segment takes 100 items or 100 bytes.
/// </summary>
public class SegmentedQueueBytesTests
{
    private readonly Dictionary<string, object> _data = new();
    private readonly HashSet<string> _written = [];
    private readonly Mock<IActorStateManager> _state = new();
    private readonly SegmentedQueue<long> _queue;

    public SegmentedQueueBytesTests()
    {
        _state.Setup(m => m.TryGetStateAsync<Queue<long>>(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string key, CancellationToken _) =>
                _data.TryGetValue(key, out var v) ? new ConditionalValue<Queue<long>>(true, (Queue<long>)v) : new ConditionalValue<Queue<long>>(false, null!));
        _state.Setup(m => m.SetStateAsync(It.IsAny<string>(), It.IsAny<Queue<long>>(), It.IsAny<CancellationToken>()))
            .Callback((string key, Queue<long> value, CancellationToken _) => { _data[key] = value; _written.Add(key); })
            .Returns(Task.CompletedTask);
        _state.Setup(m => m.RemoveStateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((string key, CancellationToken _) => _data.Remove(key))
            .Returns(Task.CompletedTask);
        _queue = new SegmentedQueue<long>(_state.Object, "q", 100, NullLogger.Instance, 100, i => (int)(i % 1000));
    }

    private static long Item(int order, int size) => order * 1000L + size;

    private long[] Segment(int n) => _data.TryGetValue($"q_seg_{n}", out var v) ? ((Queue<long>)v).ToArray() : [];

    private async Task<QueueMetadata> AppendAsync(params long[] items)
    {
        QueueMetadata? range = null;
        foreach (var item in items)
        {
            range = await _queue.AppendAsync(range, item);
        }
        return range!;
    }

    private long[] All(QueueMetadata range) =>
        Enumerable.Range(range.HeadSegment, range.TailSegment - range.HeadSegment + 1).SelectMany(Segment).ToArray();

    [Fact]
    public async Task Append_ThatWouldPassTheLimit_StartsTheNextSegment()
    {
        var range = await AppendAsync(Item(1, 60), Item(2, 40), Item(3, 1));

        Assert.Equal([Item(1, 60), Item(2, 40)], Segment(0));
        Assert.Equal([Item(3, 1)], Segment(1));
        Assert.Equal((1, 3, 1), (range.TailSegment, range.Count, range.TailBytes));
    }

    [Fact]
    public async Task Append_AnItemOverTheLimit_GetsASegmentToItself()
    {
        await AppendAsync(Item(1, 900), Item(2, 900), Item(3, 1));

        Assert.Equal([Item(1, 900)], Segment(0));
        Assert.Equal([Item(2, 900)], Segment(1));
        Assert.Equal([Item(3, 1)], Segment(2));
    }

    [Fact]
    public async Task Append_WithTheTailSizeUnknown_MeasuresIt()
    {
        var range = await AppendAsync(Item(1, 60));

        range = await _queue.AppendAsync(range with { TailBytes = null }, Item(2, 50));

        Assert.Equal((1, 50), (range.TailSegment, range.TailBytes));
    }

    [Fact]
    public async Task PopHead_FromTheTailSegment_ForgetsItsSize()
    {
        var range = await AppendAsync(Item(1, 60), Item(2, 30));

        (_, var popped, _) = await _queue.PopHeadAsync(range);
        range = await _queue.AppendAsync(popped, Item(3, 60));

        Assert.Equal([Item(2, 30), Item(3, 60)], Segment(0));
    }

    [Theory]
    [InlineData(99, 1, 0)]
    [InlineData(99, 2, 1)]
    public async Task NextSegment_IsTheOneAppendUses(int tail, int next, int expected)
    {
        var range = await AppendAsync(Item(1, tail));

        Assert.Equal(expected, await _queue.NextSegmentAsync(range, Item(2, next)));
        Assert.Equal(expected, (await _queue.AppendAsync(range, Item(2, next))).TailSegment);
    }

    [Fact]
    public async Task Offload_UnloadsSegmentsClosedByTheirSize()
    {
        var range = await AppendAsync(Item(1, 90), Item(2, 90), Item(3, 90), Item(4, 90));

        range = await _queue.OffloadAsync(range, bufferSegments: 1);

        Assert.Equal((2, 2), (range.HeadOffloadedSegment, range.TailOffloadedSegment));
    }

    [Fact]
    public async Task MergeAtHead_ThatStillFits_JoinsTheHeadSegment()
    {
        var range = await AppendAsync(Item(5, 50));

        range = await Merge(range, Item(1, 20), Item(2, 20));

        Assert.Equal(0, range.HeadSegment);
        Assert.Equal([Item(1, 20), Item(2, 20), Item(5, 50)], Segment(0));
    }

    [Fact]
    public async Task MergeAtHead_InFrontOfALargeHead_LeavesItUnwritten()
    {
        var range = await AppendAsync(Item(5, 900));
        _written.Clear();

        range = await Merge(range, Item(1, 60), Item(2, 60));

        Assert.Equal([Item(1, 60), Item(2, 60), Item(5, 900)], All(range));
        Assert.Equal((-2, 0, 3), (range.HeadSegment, range.TailSegment, range.Count));
        Assert.DoesNotContain("q_seg_0", _written);
        Assert.Equal(0, _commits);
    }

    [Fact]
    public async Task MergeAtHead_BetweenHeadItems_SplitsByBytes_AndKeepsOrder()
    {
        var range = await AppendAsync(Item(2, 40), Item(6, 40), Item(9, 90));

        range = await Merge(range, Item(1, 50), Item(4, 50), Item(7, 5));

        Assert.Equal([Item(1, 50), Item(2, 40), Item(4, 50), Item(6, 40), Item(7, 5), Item(9, 90)], All(range));
        Assert.All(Enumerable.Range(range.HeadSegment, 1 - range.HeadSegment + 1), n => Assert.InRange(Segment(n).Sum(i => i % 1000), 1, 100));
        Assert.Equal(0, _commits);
    }

    /// <summary>Both can't be in one save, so the large head is copied to its new slot first.</summary>
    [Fact]
    public async Task MergeAtHead_BehindALargeHead_CommitsItsCopyBeforeAnythingElse()
    {
        var range = await AppendAsync(Item(2, 900), Item(9, 90));
        _written.Clear();
        string[] atCommit = [];
        _onCommit = () => { atCommit = [.. _written]; Assert.Equal([Item(2, 900)], Segment(0)); };

        range = await Merge(range, Item(1, 10), Item(3, 800));

        Assert.Equal([Item(1, 10), Item(2, 900), Item(3, 800), Item(9, 90)], All(range));
        Assert.Equal((-2, 1, 4), (range.HeadSegment, range.TailSegment, range.Count));
        Assert.Equal(["q_seg_-1"], atCommit);
        Assert.Equal(1, _commits);
    }

    private int _commits;
    private Action? _onCommit;

    private Task<QueueMetadata> Merge(QueueMetadata range, params long[] items) =>
        _queue.MergeAtHeadAsync(range, items, i => i, () => { _commits++; _onCommit?.Invoke(); return Task.CompletedTask; });
}
