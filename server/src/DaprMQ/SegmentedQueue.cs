using Dapr.Actors.Runtime;
using Microsoft.Extensions.Logging;

namespace DaprMQ;

/// <summary>
/// Thrown by <see cref="SegmentedQueue{T}.LoadAsync"/> when a segment recorded as offloaded is missing
/// or empty in the store. <see cref="Range"/> is the range as it stood when the load failed, so the
/// owner can record exactly where things went wrong.
/// </summary>
internal sealed class SegmentMissingException(int segment, QueueMetadata range)
    : Exception($"Segment {segment} missing or empty")
{
    public int Segment { get; } = segment;
    public QueueMetadata Range { get; } = range;
}

/// <summary>
/// A FIFO list stored as segments of at most segmentSize items and maxBytes under "{keyPrefix}_seg_{n}", items running from segment
/// HeadSegment to TailSegment. Shared by every actor that keeps a segmented list.
///
/// It stages and never saves (but see <see cref="MergeAtHeadAsync"/>), so the owning actor still commits its whole turn with one
/// SaveStateAsync. It doesn't own a metadata key either: the owner passes in the list's
/// <see cref="QueueMetadata"/> record and stages the one it gets back, which lets QueueActor keep
/// every priority's record inside its single metadata blob.
///
/// The byte limit keeps small what a save adds by rewriting a segment. An item over it gets a segment to itself.
/// Without a <paramref name="sizeOf"/>, only the item count applies.
/// </summary>
internal sealed class SegmentedQueue<T>(IActorStateManager state, string keyPrefix, int segmentSize, ILogger logger,
    long maxBytes = long.MaxValue, Func<T, int>? sizeOf = null)
{
    public string SegmentKey(int segment) => $"{keyPrefix}_seg_{segment}";

    /// <summary>Appends to the tail, or to a new segment when the tail has no room for the item.</summary>
    public async Task<QueueMetadata> AppendAsync(QueueMetadata? range, T item)
    {
        range ??= new QueueMetadata { HeadSegment = 0, TailSegment = 0, Count = 0 };
        var (tail, tailBytes, fits) = await TailForAsync(range, item);
        int tailSegment = range.TailSegment;
        if (!fits)
        {
            tailSegment++;
            tail = new Queue<T>();
            tailBytes = 0;
        }

        tail.Enqueue(item);
        await state.SetStateAsync(SegmentKey(tailSegment), tail);

        return range with
        {
            TailSegment = tailSegment,
            Count = range.Count + 1,
            TailBytes = sizeOf == null ? null : tailBytes + sizeOf(item)
        };
    }

    /// <summary>The segment AppendAsync would write the item to.</summary>
    public async Task<int> NextSegmentAsync(QueueMetadata? range, T item) =>
        range == null ? 0 : (await TailForAsync(range, item)).Fits ? range.TailSegment : range.TailSegment + 1;

    private async Task<(Queue<T> Tail, long Bytes, bool Fits)> TailForAsync(QueueMetadata range, T item)
    {
        var segment = await state.TryGetStateAsync<Queue<T>>(SegmentKey(range.TailSegment));
        var tail = segment.HasValue ? segment.Value : new Queue<T>();
        long bytes = sizeOf == null ? 0 : range.TailBytes ?? BytesOf(tail);
        return (tail, bytes, tail.Count == 0 || (tail.Count < segmentSize && bytes + (sizeOf?.Invoke(item) ?? 0) <= maxBytes));
    }

    private long BytesOf(IEnumerable<T> items) => sizeOf == null ? 0 : items.Sum(i => (long)sizeOf(i));

    /// <summary>
    /// Removes the head item. Range is null once the list is empty (its last segment is removed too),
    /// so the owner drops its record. Desync means the record claimed items the head segment doesn't
    /// have; the owner drops its record then as well.
    /// </summary>
    public async Task<(T? Item, QueueMetadata? Range, bool Desync)> PopHeadAsync(QueueMetadata range)
    {
        string segmentKey = SegmentKey(range.HeadSegment);
        var segment = await state.TryGetStateAsync<Queue<T>>(segmentKey);
        if (!segment.HasValue || segment.Value.Count == 0)
        {
            return (default, null, true);
        }

        var segmentQueue = segment.Value;
        var item = segmentQueue.Dequeue();

        if (segmentQueue.Count > 0)
        {
            await state.SetStateAsync(segmentKey, segmentQueue);
            return (item, range with
            {
                Count = range.Count - 1,
                TailBytes = range.HeadSegment == range.TailSegment ? null : range.TailBytes
            }, false);
        }

        await state.RemoveStateAsync(segmentKey);
        if (range.HeadSegment < range.TailSegment)
        {
            return (item, range with { HeadSegment = range.HeadSegment + 1, Count = range.Count - 1 }, false);
        }

        return (item, null, false);
    }

    /// <summary>Reads up to <paramref name="max"/> items from the head, in order, without removing any.</summary>
    public async Task<IReadOnlyList<T>> PeekHeadAsync(QueueMetadata range, int max)
    {
        var items = new List<T>(Math.Min(max, range.Count));
        for (int segmentNum = range.HeadSegment; segmentNum <= range.TailSegment && items.Count < max; segmentNum++)
        {
            var segment = await state.TryGetStateAsync<Queue<T>>(SegmentKey(segmentNum));
            if (!segment.HasValue)
            {
                break;
            }
            items.AddRange(segment.Value.Take(max - items.Count));
        }
        return items;
    }

    /// <summary>
    /// Replaces the first item in <paramref name="segment"/> that matches, rewriting only that segment.
    /// The number of items never changes. False if the segment or a match isn't there.
    /// </summary>
    public async Task<bool> UpdateInSegmentAsync(int segment, Func<T, bool> match, Func<T, T> update)
    {
        string segmentKey = SegmentKey(segment);
        var stored = await state.TryGetStateAsync<Queue<T>>(segmentKey);
        if (!stored.HasValue)
        {
            return false;
        }

        var items = stored.Value.ToList();
        int index = items.FindIndex(i => match(i));
        if (index < 0)
        {
            return false;
        }

        items[index] = update(items[index]);
        await state.SetStateAsync(segmentKey, new Queue<T>(items));
        return true;
    }

    /// <summary>
    /// Merges items back in at the head, by <paramref name="key"/>. The head segment is already in key
    /// order, so this is a linear merge; the merged run is laid out ending on the original head slot so
    /// anything in later segments still follows it, spilling into HeadSegment-1, -2, ... A null range
    /// (a drained list) restores into segment 0. Items that all precede a head segment they don't fit in go
    /// in front of it, and it isn't rewritten.
    ///
    /// A head item over the byte limit with items to go behind it has to move to a lower segment, and one save might
    /// not hold both. Its copy is then staged alone and <paramref name="commit"/> is called before the rest is
    /// staged. Nothing refers to the copy until the caller saves the returned range, so losing the turn
    /// in between changes nothing. Call this before staging anything else.
    /// </summary>
    public async Task<QueueMetadata> MergeAtHeadAsync(QueueMetadata? range, IReadOnlyList<T> items, Func<T, long> key, Func<Task>? commit = null)
    {
        int headSegment = range?.HeadSegment ?? 0;
        int tailSegment = range?.TailSegment ?? headSegment - 1;
        int count = range?.Count ?? 0;

        var headState = await state.TryGetStateAsync<Queue<T>>(SegmentKey(headSegment));
        var headItems = headState.HasValue ? headState.Value.ToList() : new List<T>();

        var restored = items.OrderBy(key).ToList();
        bool keepHead = headItems.Count > 0 && restored.Count > 0 && key(restored[^1]) <= key(headItems[0])
            && BytesOf(restored) + BytesOf(headItems) > maxBytes;

        var merged = new List<T>(restored.Count + headItems.Count);
        int r = 0, h = keepHead ? headItems.Count : 0;
        while (r < restored.Count || h < headItems.Count)
        {
            merged.Add(h >= headItems.Count || (r < restored.Count && key(restored[r]) <= key(headItems[h]))
                ? restored[r++]
                : headItems[h++]);
        }

        var chunks = Chunk(merged);
        int lastSegment = keepHead ? headSegment - 1 : headSegment;
        int firstSegment = lastSegment - (chunks.Count - 1);

        int moved = -1;
        if (commit != null && headItems.Count == 1 && BytesOf(headItems) > maxBytes)
        {
            moved = chunks.FindIndex(c => c.Count == 1 && key(c.Peek()) == key(headItems[0]));
            if (moved >= 0 && moved < chunks.Count - 1)
            {
                await state.SetStateAsync(SegmentKey(firstSegment + moved), chunks[moved]);
                await commit();
            }
            else
            {
                moved = -1;
            }
        }

        for (int c = 0; c < chunks.Count; c++)
        {
            if (c != moved)
            {
                await state.SetStateAsync(SegmentKey(firstSegment + c), chunks[c]);
            }
        }

        return (range ?? new QueueMetadata()) with
        {
            HeadSegment = firstSegment,
            TailSegment = Math.Max(tailSegment, headSegment),
            Count = count + restored.Count,
            TailBytes = headSegment >= tailSegment && !keepHead ? null : range?.TailBytes
        };
    }

    /// <summary>Splits items, in order, into segments within both limits.</summary>
    private List<Queue<T>> Chunk(List<T> items)
    {
        var chunks = new List<Queue<T>>();
        long bytes = 0;
        foreach (var item in items)
        {
            int size = sizeOf?.Invoke(item) ?? 0;
            if (chunks.Count == 0 || chunks[^1].Count >= segmentSize || bytes + size > maxBytes)
            {
                chunks.Add(new Queue<T>());
                bytes = 0;
            }
            chunks[^1].Enqueue(item);
            bytes += size;
        }
        return chunks;
    }

    /// <summary>
    /// Unloads closed segments more than <paramref name="bufferSegments"/> past the head (never the tail)
    /// from the actor's memory; they stay in the store under the same key and are recorded in the
    /// offloaded range. Best-effort: a segment that can't be unloaded stays loaded, and nothing throws.
    /// </summary>
    public async Task<QueueMetadata> OffloadAsync(QueueMetadata range, int bufferSegments)
    {
        try
        {
            int? offloadedHead = range.HeadOffloadedSegment, offloadedTail = range.TailOffloadedSegment;

            for (int segmentNum = range.HeadSegment + bufferSegments + 1; segmentNum < range.TailSegment; segmentNum++)
            {
                if (offloadedHead != null && offloadedTail != null && segmentNum >= offloadedHead && segmentNum <= offloadedTail)
                {
                    continue;
                }

                string segmentKey = SegmentKey(segmentNum);
                var segment = await state.TryGetStateAsync<Queue<T>>(segmentKey);
                if (!segment.HasValue)
                {
                    continue;
                }

                try
                {
                    var updated = range.HeadOffloadedSegment.HasValue
                        ? range with { TailOffloadedSegment = segmentNum }
                        : range with { HeadOffloadedSegment = segmentNum, TailOffloadedSegment = segmentNum };

                    // Stays in the permanent store at the same key.
                    await state.UnloadStateAsync(segmentKey);
                    range = updated;
                    logger.LogDebug("[OFFLOAD-SUCCESS] {SegmentKey}: unloaded from actor memory", segmentKey);
                }
                catch (Exception ex)
                {
                    logger.LogWarning("[OFFLOAD-FAILED] {SegmentKey}: failed to offload - {Error}", segmentKey, ex.Message);
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Error checking/offloading segments of {KeyPrefix}", keyPrefix);
        }

        return range;
    }

    /// <summary>
    /// Loads back the offloaded segments now within <paramref name="bufferSegments"/> of the head, taking
    /// them off the front of the offloaded range. Throws <see cref="SegmentMissingException"/> if one is
    /// missing or empty: serving past it would lose items, so the owner must stop.
    /// </summary>
    public async Task<QueueMetadata> LoadAsync(QueueMetadata range, int bufferSegments)
    {
        if (range.HeadOffloadedSegment is not { } head || range.TailOffloadedSegment is not { } tail)
        {
            return range;
        }

        int maxOffloaded = range.HeadSegment + bufferSegments;

        for (int segmentNum = head; segmentNum <= tail && segmentNum <= maxOffloaded; segmentNum++)
        {
            // Dapr hydrates the segment from the store on this read.
            var segment = await state.TryGetStateAsync<Queue<T>>(SegmentKey(segmentNum));
            if (!segment.HasValue || segment.Value == null || segment.Value.Count == 0)
            {
                throw new SegmentMissingException(segmentNum, range);
            }

            if (segmentNum == range.HeadOffloadedSegment)
            {
                range = range.HeadOffloadedSegment == range.TailOffloadedSegment
                    ? range with { HeadOffloadedSegment = null, TailOffloadedSegment = null }
                    : range with { HeadOffloadedSegment = segmentNum + 1 };
            }

            logger.LogDebug("[LOAD-SUCCESS] {SegmentKey}: loaded {Count} items from the store", SegmentKey(segmentNum), segment.Value.Count);
        }

        return range;
    }
}
