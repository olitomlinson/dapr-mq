using System.Security.Cryptography;
using Dapr.Actors;
using Dapr.Actors.Runtime;
using DaprMQ.Interfaces;
using Microsoft.Extensions.Logging;

namespace DaprMQ;

/// <summary>What a ScheduleActor holds, and what its reminder is registered for.</summary>
public record ScheduleMetadata
{
    /// <summary>Live (not cancelled) items.</summary>
    public int Count { get; init; }

    /// <summary>When the registered reminder is next due (Unix seconds); null when none is registered.</summary>
    public double? ArmedDueAt { get; init; }

    public double? ArmedPeriod { get; init; }

    public int FailureCount { get; init; }
}

/// <summary>
/// Holds scheduled items for one target actor and enqueues them on it when due
/// (proposals/open/scheduled-delivery.md). Items are kept in one segmented FIFO list per second, indexed
/// by hour, so delivery is a plain read from the head and nothing is ever sorted. One periodic reminder
/// drives delivery. Every turn stages its changes and saves once.
/// </summary>
public partial class ScheduleActor : DaprMQActor, IScheduleActor, IRemindable
{
    public const string ReminderName = "schedule-due";
    internal const string MetadataKey = "metadata";
    internal const string HoursKey = "sched_hours";
    private const int SegmentSize = PayloadStoreConfig.SegmentItems;
    private const int MaxItemsPerSchedule = 10_000;
    private const int MaxEntriesPerDelivery = 1_000;
    private static readonly TimeSpan LostReminderGrace = TimeSpan.FromSeconds(30);

    private readonly IQueueActorInvoker _queueInvoker;
    private readonly ITopicActorInvoker _topicInvoker;
    private readonly TimeProvider _time;
    private readonly IBlobReaperActorInvoker _blobReaper;
    private readonly BlobReapConfig _blobReapConfig;
    private readonly PayloadStoreConfig _payloadConfig;

    // Hour maps read or changed this turn; written back by StageIndexAsync.
    private readonly Dictionary<long, Dictionary<long, QueueMetadata>> _hourMaps = new();
    private readonly HashSet<long> _dirtyHours = new();
    private List<long>? _hours;

    public ScheduleActor(
        ActorHost host,
        IQueueActorInvoker queueInvoker,
        ITopicActorInvoker topicInvoker,
        IBlobReaperActorInvoker blobReaper,
        BlobReapConfig blobReapConfig,
        TimeProvider time,
        PayloadStoreConfig? payloadConfig = null,
        SidecarRestarts? restarts = null) : base(host, restarts)
    {
        _payloadConfig = payloadConfig ?? new PayloadStoreConfig();
        _blobReaper = blobReaper ?? throw new ArgumentNullException(nameof(blobReaper));
        _blobReapConfig = blobReapConfig ?? throw new ArgumentNullException(nameof(blobReapConfig));
        _queueInvoker = queueInvoker ?? throw new ArgumentNullException(nameof(queueInvoker));
        _topicInvoker = topicInvoker ?? throw new ArgumentNullException(nameof(topicInvoker));
        _time = time ?? throw new ArgumentNullException(nameof(time));
    }

    private static string HourKey(long hour) => $"sched_hour_{hour}";

    private SegmentedQueue<ScheduledItem> List(long second) => new(StateManager, $"sched_{second}", SegmentSize, Logger,
        _payloadConfig.SegmentMaxBytes, i => PayloadStoreConfig.InlineSize(i.Item?.Stored() ?? string.Empty, i.Item?.ApplicationProperties));

    private double Now => _time.GetUtcNow().ToUnixTimeMilliseconds() / 1000.0;

    protected override void ForgetMemory() => BeginTurn();

    /// <summary>A restart or move to another worker re-registers the reminder for the oldest second.</summary>
    protected override async Task OnActivateAsync()
    {
        var metadata = await GetMetadataAsync();
        if (metadata.Count > 0 && await OldestSecondAsync() is long oldest)
        {
            await SetMetadataAsync(await TryArmAsync(metadata, oldest + 1 - Now) ?? metadata);
        }
    }

    // ------------------------------------------------------------------
    // Schedule
    // ------------------------------------------------------------------

    public async Task<ScheduleResponse> Schedule(ScheduleRequest request)
    {
        BeginTurn();
        if (request.Items == null || request.Items.Count == 0 || request.Items.Count > MaxItemsPerSchedule)
        {
            return ScheduleError("VALIDATION_ERROR", $"Between 1 and {MaxItemsPerSchedule} items are required");
        }
        if (request.Items.Any(i => i.Item.Priority < 0))
        {
            return ScheduleError("VALIDATION_ERROR", "Priority must be non-negative");
        }

        var metadata = await RecoverLostReminderAsync(await GetMetadataAsync());
        double now = Now;

        // The actor's own clock picks the second, so an item held up on its way here lands in the
        // current second rather than one that may already have been delivered.
        var seconds = request.Items.Select(i => (long)Math.Floor(Math.Max(i.DeliverAt ?? now, now))).ToList();

        // The segments this batch is appended to are rewritten with it.
        var rewritten = new List<string>();
        foreach (var group in request.Items.Select((item, i) => (item.Item, Second: seconds[i])).GroupBy(e => e.Second))
        {
            long second = group.Key;
            // The smallest item is the likeliest to be added to the tail rather than to a new segment.
            var smallest = new ScheduledItem { ScheduleId = string.Empty, DueAt = 0, Item = group.MinBy(e => e.Item!.Stored().Length).Item };
            if ((await HourMapAsync(second / 3600))?.GetValueOrDefault(second) is { } range
                && await StateManager.TryGetStateAsync<Queue<ScheduledItem>>(List(second).SegmentKey(range.TailSegment)) is { HasValue: true } tail
                && await List(second).NextSegmentAsync(range, smallest) == range.TailSegment)
            {
                rewritten.AddRange(tail.Value.Where(e => e.Item != null).Select(e => e.Item!.Stored()));
            }
        }
        if (SaveLimit.CheckAppend(_payloadConfig, request.Items.Select(i => i.Item).ToList(), rewritten) is { } tooLarge)
        {
            Logger.LogWarning("Refused to schedule {Count} item(s) on {ActorId}: {Reason}", request.Items.Count, Id.GetId(), tooLarge);
            return ScheduleError(SaveLimit.ErrorCode, tooLarge);
        }

        // Armed before anything is staged (Dapr saves whatever a method staged, even on an error return)
        // and before the save, so every committed item has a durable trigger. A reminder for a commit
        // that then fails just fires and finds nothing.
        long earliest = Math.Min(seconds.Min(), await OldestSecondAsync() ?? long.MaxValue);
        if (metadata.ArmedDueAt is not double armed || earliest + 1 < armed)
        {
            try
            {
                metadata = await ArmAsync(metadata, earliest + 1 - now);
            }
            catch (Exception ex)
            {
                Logger.LogWarning(ex, "ScheduleActor {ActorId} could not arm its reminder; nothing was scheduled", Id.GetId());
                return ScheduleError("UNAVAILABLE", "The scheduler is unavailable; nothing was scheduled");
            }
        }

        var ids = new List<string>(request.Items.Count);
        for (int i = 0; i < request.Items.Count; i++)
        {
            var item = request.Items[i];
            long second = seconds[i];
            var map = (await HourMapAsync(second / 3600, create: true))!;
            map.TryGetValue(second, out var range);

            var entry = new ScheduledItem { ScheduleId = string.Empty, DueAt = item.DeliverAt ?? now, Item = item.Item };
            int segment = await List(second).NextSegmentAsync(range, entry);
            var id = new ScheduleId(second, segment, NewRandom(), request.SessionId);
            map[second] = await List(second).AppendAsync(range, entry with { ScheduleId = id.ToString() });
            _dirtyHours.Add(second / 3600);
            ids.Add(id.ToString());
        }

        metadata = metadata with { Count = metadata.Count + request.Items.Count };
        await StageIndexAsync();
        await SetMetadataAsync(metadata);
        await StateManager.SaveStateAsync();
        return new ScheduleResponse { Success = true, ScheduleIds = ids };
    }

    private static ScheduleResponse ScheduleError(string code, string message) =>
        new() { Success = false, ErrorCode = code, ErrorMessage = message };

    /// <summary>11 characters, as lock ids use.</summary>
    private static string NewRandom() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(8)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // ------------------------------------------------------------------
    // The reminder
    // ------------------------------------------------------------------

    /// <summary>
    /// Registers the periodic reminder with dueTime = period = <paramref name="delaySeconds"/> (never
    /// negative). Periodic so that a failed later re-arm leaves this one in place. Throws if it fails.
    /// </summary>
    private async Task<ScheduleMetadata> ArmAsync(ScheduleMetadata metadata, double delaySeconds)
    {
        var dueTime = TimeSpan.FromSeconds(Math.Max(0, delaySeconds));
        var period = dueTime < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : dueTime;
        await RegisterReminderAsync(ReminderName, null, dueTime, period);
        return metadata with { ArmedDueAt = Now + dueTime.TotalSeconds, ArmedPeriod = period.TotalSeconds };
    }

    /// <summary>As ArmAsync, but a failure is logged and returns null: the previous reminder stays in place.</summary>
    private async Task<ScheduleMetadata?> TryArmAsync(ScheduleMetadata metadata, double delaySeconds)
    {
        try
        {
            return await ArmAsync(metadata, delaySeconds);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "ScheduleActor {ActorId} could not re-register its reminder; the previous one stays", Id.GetId());
            return null;
        }
    }

    /// <summary>
    /// The reminder can vanish from the Dapr Scheduler without the actor knowing. A delivery turn would have
    /// moved ArmedDueAt forward, so one well in the past means the trigger was missed: re-arm for the oldest second.
    /// </summary>
    private async Task<ScheduleMetadata> RecoverLostReminderAsync(ScheduleMetadata metadata)
    {
        if (metadata.Count == 0 || metadata.ArmedDueAt is not double armed || armed >= Now - LostReminderGrace.TotalSeconds)
        {
            return metadata;
        }

        Logger.LogWarning("ScheduleActor {ActorId} missed its reminder (due {ArmedDueAt}); re-arming", Id.GetId(), armed);
        return await OldestSecondAsync() is long oldest
            ? await TryArmAsync(metadata, oldest + 1 - Now) ?? metadata
            : metadata;
    }
}
