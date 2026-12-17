using Microsoft.Extensions.Logging;

namespace DaprMQ;

/// <summary>
/// The two-level index: "sched_hours" lists the hours that hold items, in order, and each
/// "sched_hour_{hour}" maps second → that second's list record. Every read stays bounded.
/// </summary>
public partial class ScheduleActor
{
    private void BeginTurn()
    {
        _hourMaps.Clear();
        _dirtyHours.Clear();
        _hours = null;
    }

    private async Task<ScheduleMetadata> GetMetadataAsync()
    {
        var stored = await StateManager.TryGetStateAsync<ScheduleMetadata>(MetadataKey);
        return stored.HasValue ? stored.Value : new ScheduleMetadata();
    }

    private Task SetMetadataAsync(ScheduleMetadata metadata) => StateManager.SetStateAsync(MetadataKey, metadata);

    private async Task<List<long>> HoursAsync()
    {
        if (_hours == null)
        {
            var stored = await StateManager.TryGetStateAsync<List<long>>(HoursKey);
            _hours = stored.HasValue ? new List<long>(stored.Value) : new List<long>();
        }
        return _hours;
    }

    /// <summary>The hour's second → list map; null if the hour holds nothing, unless <paramref name="create"/>.</summary>
    private async Task<Dictionary<long, QueueMetadata>?> HourMapAsync(long hour, bool create = false)
    {
        if (_hourMaps.TryGetValue(hour, out var cached))
        {
            return cached;
        }

        var stored = await StateManager.TryGetStateAsync<Dictionary<long, QueueMetadata>>(HourKey(hour));
        if (!stored.HasValue && !create)
        {
            return null;
        }

        var map = stored.HasValue ? new Dictionary<long, QueueMetadata>(stored.Value) : new Dictionary<long, QueueMetadata>();
        _hourMaps[hour] = map;
        if (!stored.HasValue)
        {
            var hours = await HoursAsync();
            int at = hours.BinarySearch(hour);
            if (at < 0)
            {
                hours.Insert(~at, hour);
            }
        }
        return map;
    }

    private async Task<long?> OldestSecondAsync()
    {
        foreach (var hour in await HoursAsync())
        {
            var map = await HourMapAsync(hour);
            if (map is { Count: > 0 })
            {
                return map.Keys.Min();
            }
        }
        return null;
    }

    /// <summary>The seconds that hold items, oldest first.</summary>
    private async IAsyncEnumerable<(long Second, QueueMetadata Range)> SecondsAsync()
    {
        foreach (var hour in (await HoursAsync()).ToList())
        {
            var map = await HourMapAsync(hour);
            if (map == null)
            {
                continue;
            }
            foreach (var second in map.Keys.Order().ToList())
            {
                yield return (second, map[second]);
            }
        }
    }

    /// <summary>Stages every hour map changed this turn; drained hours lose their key and their index entry.</summary>
    private async Task StageIndexAsync()
    {
        var hours = await HoursAsync();
        foreach (var hour in _dirtyHours)
        {
            var map = _hourMaps[hour];
            if (map.Count == 0)
            {
                await StateManager.TryRemoveStateAsync(HourKey(hour));
                hours.Remove(hour);
            }
            else
            {
                await StateManager.SetStateAsync(HourKey(hour), map);
            }
        }

        if (hours.Count == 0)
        {
            await StateManager.TryRemoveStateAsync(HoursKey);
        }
        else
        {
            await StateManager.SetStateAsync(HoursKey, hours);
        }
    }

    /// <summary>
    /// Removes every key and unregisters the reminder: the actor holds no live item (tombstones count as
    /// nothing). A failed unregister is retried by the next, empty fire.
    /// </summary>
    private async Task ClearAllAsync()
    {
        await foreach (var (second, range) in SecondsAsync())
        {
            var list = List(second);
            for (int segment = range.HeadSegment; segment <= range.TailSegment; segment++)
            {
                await StateManager.TryRemoveStateAsync(list.SegmentKey(segment));
            }
        }
        foreach (var hour in await HoursAsync())
        {
            await StateManager.TryRemoveStateAsync(HourKey(hour));
        }
        await StateManager.TryRemoveStateAsync(HoursKey);
        _hours = new List<long>();
        _hourMaps.Clear();
        _dirtyHours.Clear();

        try
        {
            await UnregisterReminderAsync(ReminderName);
            await StateManager.TryRemoveStateAsync(MetadataKey);
        }
        catch (Exception ex)
        {
            // Keep metadata saying a reminder is armed, so the next (empty) fire retries.
            Logger.LogWarning(ex, "ScheduleActor {ActorId} could not unregister its reminder", Id.GetId());
            var metadata = await GetMetadataAsync();
            await SetMetadataAsync(metadata with { Count = 0, FailureCount = 0 });
        }
    }
}
