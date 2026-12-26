using System.Text.Json;
using System.Text.Json.Serialization;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>
/// Every record stored once per item is written with the short names in typed-items.md (Short names in
/// state), so renaming a C# property can't change what is stored, and two fields never share a name.
/// </summary>
public class StateNamesTests
{
    // As the actor runtime is configured in Program.cs.
    private static readonly JsonSerializerOptions ActorOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly IReadOnlyDictionary<string, string> Props = new Dictionary<string, string> { ["k"] = "v" };
    private static readonly BlobRef FullBlob = new("q/1", 10, IsText: true, Shared: true);

    private static string[] Names(object value) =>
        JsonSerializer.SerializeToElement(value, value.GetType(), ActorOptions).EnumerateObject().Select(p => p.Name).Order().ToArray();

    private static string[] Sorted(params string[] names) => names.Order().ToArray();

    [Fact]
    public void QueueSegmentItem_UsesTheShortNames()
    {
        var item = new QueueSegmentItem
        {
            Payload = "a", PayloadBase64 = "YQ==", ContentType = "text/plain", Sequence = 1, DeliveryCount = 2,
            ExpiryAt = 3, ExpiryTtlSeconds = 4, OriginalExpiryTtlSeconds = 5, Blob = FullBlob, ApplicationProperties = Props
        };

        Assert.Equal(Sorted("p", "b", "c", "s", "d", "x", "xt", "ox", "bl", "ap"), Names(item));
    }

    [Fact]
    public void LockState_UsesTheShortNames()
    {
        var lockState = new LockState
        {
            LockId = "l1", CreatedAt = 1, ExpiresAt = 2, Priority = 1, CompetingConsumerMode = true,
            Payload = "a", PayloadBase64 = "YQ==", ContentType = "text/plain", Sequence = 1, DeliveryCount = 2,
            ExpiryAt = 3, ExpiryTtlSeconds = 4, OriginalExpiryTtlSeconds = 5, Blob = FullBlob, ApplicationProperties = Props
        };

        Assert.Equal(Sorted("l", "ca", "le", "pr", "cc", "p", "b", "c", "s", "d", "x", "xt", "ox", "bl", "ap"), Names(lockState));
    }

    [Fact]
    public void BlobRef_UsesTheShortNames()
    {
        Assert.Equal(Sorted("k", "z", "t", "sh"), Names(FullBlob));
    }

    [Fact]
    public void ScheduledItem_AndTheItemInside_UseTheShortNames()
    {
        var item = new EnqueueItem
        {
            Payload = "a", PayloadBase64 = "YQ==", ContentType = "text/plain", Priority = 2, IdempotencyKey = "k",
            RelaySequence = 1, ExpiryAt = 3, ExpiryTtlSeconds = 4, OriginalExpiryTtlSeconds = 5, Blob = FullBlob, ApplicationProperties = Props
        };
        var scheduled = new ScheduledItem { ScheduleId = "s1", DueAt = 1, Item = item, Cancelled = true };

        Assert.Equal(Sorted("id", "du", "i", "cx"), Names(scheduled));
        Assert.Equal(Sorted("p", "b", "c", "pr", "ik", "rs", "x", "xt", "ox", "bl", "ap"), Names(item));
    }

    [Fact]
    public void IdempotencyMarker_UsesTheShortName()
    {
        Assert.Equal(["ca"], Names(new IdempotencyMarker { CreatedAt = 1 }));
    }

    [Fact]
    public void AJsonTextItem_StoresOnlyItsPayloadAndSequence()
    {
        // No b or c for a JSON text item, and defaults (DeliveryCount 0, IsText false, Shared false) omitted.
        Assert.Equal(Sorted("p", "s"), Names(new QueueSegmentItem { Payload = "{}", Sequence = 1 }));
        Assert.Equal(Sorted("k", "z"), Names(new BlobRef("q/1", 10, IsText: false)));
    }

    private static T RoundTrip<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, ActorOptions), ActorOptions)!;

    [Fact]
    public void RecordsWithTheirDefaultsOmitted_ReadBack()
    {
        // A field left out when it holds its default must not be required, or the record can't be read back.
        var lockState = new LockState { LockId = "l1", CreatedAt = 1, ExpiresAt = 2, Priority = 1, CompetingConsumerMode = false, Payload = "{}" };
        Assert.Equal(lockState, RoundTrip(lockState) with { ApplicationProperties = null });

        var segmentItem = new QueueSegmentItem { Payload = "{}", Sequence = 1 };
        Assert.Equal(segmentItem, RoundTrip(segmentItem));

        var blob = new BlobRef("q/1", 10, IsText: false);
        Assert.Equal(blob, RoundTrip(blob));

        var scheduled = new ScheduledItem { ScheduleId = "s1", DueAt = 1, Item = new EnqueueItem { Payload = "{}" } };
        Assert.Equal(scheduled.ScheduleId, RoundTrip(scheduled).ScheduleId);
        Assert.False(RoundTrip(scheduled).Cancelled);
    }
}
