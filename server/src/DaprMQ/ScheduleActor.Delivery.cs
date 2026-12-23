using Dapr.Actors;
using DaprMQ.Interfaces;
using Microsoft.Extensions.Logging;

namespace DaprMQ;

public partial class ScheduleActor
{
    private static readonly TimeSpan FirstBackoff = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromMinutes(5);

    public async Task ReceiveReminderAsync(string reminderName, byte[] state, TimeSpan dueTime, TimeSpan period)
    {
        if (reminderName == ReminderName)
        {
            await DeliverDueAsync();
        }
    }

    /// <summary>
    /// Forwards up to 1,000 entries and TurnInlineMaxBytes of inline payloads from fully passed seconds,
    /// oldest first, in one call to the target.
    /// On success they are popped; on failure nothing is removed and the reminder backs off. A reminder
    /// that fires early delivers nothing and just re-arms, which keeps "no sooner than".
    /// </summary>
    private async Task DeliverDueAsync()
    {
        BeginTurn();
        var metadata = await GetMetadataAsync();
        if (metadata.Count == 0)
        {
            await ClearAllAsync();
            await StateManager.SaveStateAsync();
            return;
        }

        double now = Now;
        var read = new List<(long Second, QueueMetadata Range, IReadOnlyList<ScheduledItem> Entries)>();
        int total = 0;
        long inlineBytes = 0;
        bool full = false;
        await foreach (var (second, range) in SecondsAsync())
        {
            if (second + 1 > now || total >= MaxEntriesPerDelivery || full)
            {
                break;
            }
            var entries = (await List(second).PeekHeadAsync(range, MaxEntriesPerDelivery - total))
                .TakeWhile(e =>
                {
                    int size = PayloadStoreConfig.InlineSize(e.Item?.ItemJson ?? string.Empty, e.Item?.ApplicationProperties);
                    full = inlineBytes > 0 && inlineBytes + size > _payloadConfig.TurnInlineMaxBytes;
                    inlineBytes += full ? 0 : size;
                    return !full;
                }).ToList();
            if (entries.Count == 0)
            {
                break;
            }
            read.Add((second, range, entries));
            total += entries.Count;
        }

        var live = read.SelectMany(r => r.Entries).Where(e => !e.Cancelled && e.Item != null).ToList();
        if (read.Count > 0 && (live.Count == 0 || await TryForwardAsync(live)))
        {
            foreach (var (second, range, entries) in read)
            {
                await PopAsync(second, range, entries.Count);
            }
            metadata = metadata with { Count = metadata.Count - live.Count, FailureCount = 0 };
        }
        else if (read.Count > 0)
        {
            metadata = metadata with { FailureCount = metadata.FailureCount + 1 };
            var backoff = Backoff(metadata.FailureCount);
            Logger.LogWarning("ScheduleActor {ActorId} could not deliver {Count} items; retrying in {Backoff}", Id.GetId(), live.Count, backoff);
            await StageIndexAsync();
            await SetMetadataAsync(await TryArmAsync(metadata, backoff.TotalSeconds) ?? metadata);
            await StateManager.SaveStateAsync();
            return;
        }

        if (metadata.Count == 0)
        {
            await ClearAllAsync();
            await StateManager.SaveStateAsync();
            return;
        }

        await StageIndexAsync();
        double next = await OldestSecondAsync() is long oldest ? oldest + 1 - Now : 1;
        // Due entries left past the cap go on the next turn, in a second.
        if (next <= 0)
        {
            next = 1;
        }
        await SetMetadataAsync(await TryArmAsync(metadata, next) ?? metadata);
        await StateManager.SaveStateAsync();
    }

    private static TimeSpan Backoff(int failures) =>
        TimeSpan.FromTicks(Math.Min(MaxBackoff.Ticks, FirstBackoff.Ticks << Math.Min(failures - 1, 20)));

    private async Task PopAsync(long second, QueueMetadata range, int count)
    {
        var list = List(second);
        QueueMetadata? current = range;
        for (int i = 0; i < count && current != null; i++)
        {
            (_, current, _) = await list.PopHeadAsync(current);
        }

        var map = (await HourMapAsync(second / 3600))!;
        if (current == null)
        {
            map.Remove(second);
        }
        else
        {
            map[second] = current;
        }
        _dirtyHours.Add(second / 3600);
    }

    /// <summary>
    /// One call to the target with the live entries in order. Each carries the caller's idempotency key,
    /// or "sched:{scheduleId}", so a re-forward after a crash between the target's commit and ours is
    /// dropped by the target's dedup.
    /// </summary>
    private async Task<bool> TryForwardAsync(List<ScheduledItem> live)
    {
        var items = live.Select(e => e.Item! with
        {
            IdempotencyKey = e.Item!.IdempotencyKey ?? (ScheduleId.TryParse(e.ScheduleId, out var id) ? id.DedupKey : null)
        }).ToList();

        try
        {
            string actorId = Id.GetId();
            if (actorId.StartsWith(ScheduleActorIds.TopicPrefix, StringComparison.Ordinal))
            {
                var published = await _topicInvoker.InvokeMethodAsync<PublishRequest, PublishResponse>(
                    new ActorId(actorId[ScheduleActorIds.TopicPrefix.Length..]), nameof(ITopicActor.Publish), new PublishRequest { Items = items });
                return published.Accepted;
            }

            var enqueued = await _queueInvoker.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
                new ActorId(actorId[ScheduleActorIds.QueuePrefix.Length..]), nameof(IQueueActor.Enqueue), new EnqueueRequest { Items = items });
            if (!enqueued.Success)
            {
                Logger.LogWarning("ScheduleActor {ActorId} delivery was refused: {Error}", Id.GetId(), enqueued.ErrorMessage);
            }
            return enqueued.Success;
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "ScheduleActor {ActorId} delivery call failed", Id.GetId());
            return false;
        }
    }

    // ------------------------------------------------------------------
    // CancelScheduled
    // ------------------------------------------------------------------

    /// <summary>
    /// Marks the entry a tombstone in place (payload cleared), so no segment ever empties or is renumbered
    /// and every issued scheduleId stays valid. Delivery pops the tombstone with its second.
    /// </summary>
    public async Task<CancelScheduledResponse> CancelScheduled(CancelScheduledRequest request)
    {
        BeginTurn();
        var metadata = await RecoverLostReminderAsync(await GetMetadataAsync());
        bool found = false;
        BlobRef? cancelledBlob = null;

        if (ScheduleId.TryParse(request.ScheduleId, out var id)
            && await HourMapAsync(id.Second / 3600) is { } map
            && map.TryGetValue(id.Second, out var range)
            && id.Segment >= range.HeadSegment && id.Segment <= range.TailSegment)
        {
            found = await List(id.Second).UpdateInSegmentAsync(
                id.Segment,
                e => e.ScheduleId == request.ScheduleId && !e.Cancelled,
                e =>
                {
                    cancelledBlob = e.Item?.Blob;
                    return e with { Item = null, Cancelled = true };
                });
        }

        if (!found)
        {
            if (metadata.Count > 0)
            {
                await SetMetadataAsync(metadata);
            }
            await StateManager.SaveStateAsync();
            return new CancelScheduledResponse { Success = false, ErrorCode = "SCHEDULE_NOT_FOUND", ErrorMessage = "Scheduled item not found" };
        }

        metadata = metadata with { Count = metadata.Count - 1 };
        if (metadata.Count == 0)
        {
            await ClearAllAsync();
        }
        else
        {
            await SetMetadataAsync(metadata);
        }
        await StateManager.SaveStateAsync();

        // After the commit, so a failed cancel never loses a blob its item still needs. Best-effort:
        // the deletion the API server scheduled for the item's expiry still stands.
        if (cancelledBlob != null)
        {
            try
            {
                await BlobReaping.ScheduleDeletionAsync(_blobReaper, cancelledBlob.Key, _blobReapConfig.BackstopSeconds);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "Failed to schedule deletion of blob {BlobKey}; it is deleted at its expiry instead", cancelledBlob.Key);
            }
        }
        return new CancelScheduledResponse { Success = true };
    }
}
