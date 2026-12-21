using System.Text;
using System.Text.Json;
using DaprMQ.Interfaces;

namespace DaprMQ.Tests;

/// <summary>
/// What an actor saves or returns has to fit the sidecar's body limit whatever the payloads contain
/// (large-payload-offload.md, open question 6).
/// </summary>
public class TransportBoundsTests
{
    private static readonly string Escapes = "{\"d\":\"<>&'+é\\n中😀\"}";

    private static EnqueueItem[] ItemWith(string json) => [new() { ItemJson = json }];

    [Fact]
    public void ItemJson_IsWrittenWithMinimalEscaping_EvenWhenTheWriterUsesTheDefaultEncoder()
    {
        // Dapr's state provider writes through its own Utf8JsonWriter, which ignores the options' encoder.
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            JsonSerializer.Serialize(writer, ItemWith("{\"d\":\"<é>\"}"));
        }

        Assert.Contains("\"{\\\"d\\\":\\\"<é>\\\"}\"", Encoding.UTF8.GetString(stream.ToArray()));
    }

    [Fact]
    public void ItemJson_RoundTripsUnchanged_AndReadsTheOldEscaping()
    {
        var written = JsonSerializer.Serialize(ItemWith(Escapes));
        var old = "[{\"ItemJson\":" + JsonSerializer.Serialize(Escapes) + "}]";

        Assert.Equal(Escapes, JsonSerializer.Deserialize<EnqueueItem[]>(written)![0].ItemJson);
        Assert.Equal(Escapes, JsonSerializer.Deserialize<EnqueueItem[]>(old)![0].ItemJson);
    }

    [Theory]
    [InlineData(typeof(EnqueueItem))]
    [InlineData(typeof(DequeueItem))]
    [InlineData(typeof(DequeueLockedItem))]
    [InlineData(typeof(QueueSegmentItem))]
    [InlineData(typeof(LockState))]
    public void EveryTypeCarryingItemJson_UsesTheConverter(Type type)
    {
        var attribute = type.GetProperty("ItemJson")!.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonConverterAttribute), false);
        Assert.Equal(typeof(ItemJsonConverter), ((System.Text.Json.Serialization.JsonConverterAttribute)Assert.Single(attribute)).ConverterType);
    }

    [Theory]
    [InlineData("12345", 5)]
    [InlineData("\"<é>\"", 8)]      // each quote escaped to two bytes
    [InlineData("\"😀\"", 16)]      // always written as a surrogate pair of escapes
    public void StoredSize_IsTheEscapedSize(string json, int expected) =>
        Assert.Equal(expected, ItemJsonConverter.StoredSize(json));

    /// <summary>The gateway receives this through its sidecar, so an item sent twice halves the largest one it can hold.</summary>
    [Fact]
    public void ALockedDequeueResponse_HoldsEachItemOnce()
    {
        var response = new DequeueLockedResponse { Items = [new DequeueLockedItem { ItemJson = "\"needle\"", Priority = 1, LockId = "l", LockExpiresAt = 1 }] };

        var json = System.Text.Json.JsonSerializer.Serialize(response);

        Assert.Equal(2, json.Split("needle").Length);
    }

    [Fact]
    public void Validate_AcceptsTheDefaults() => new PayloadStoreConfig().Validate(16 * 1024 * 1024);

    [Fact]
    public void Validate_OffloadOff_IsAccepted() => new PayloadStoreConfig { InlineMaxBytes = 0 }.Validate(16 * 1024 * 1024);

    [Theory]
    [InlineData(15 * 1024 * 1024, 15 * 1024 * 1024, 16)] // one inline item plus a segment passes 16 MiB
    [InlineData(64 * 1024, 4 * 1024 * 1024, 4)]     // Dapr's own default
    [InlineData(64 * 1024, 16 * 1024 * 1024, 16)]   // one delivery passes the SDKs' receive limit
    [InlineData(64 * 1024, 1024, 16)]               // an inline item is always delivered inline
    public void Validate_RefusesSettingsThatDoNotFit(int inline, int delivery, int bodyMiB) =>
        Assert.Throws<InvalidOperationException>(() =>
            new PayloadStoreConfig { InlineMaxBytes = inline, InlineDeliveryMaxBytes = delivery }.Validate(bodyMiB * 1024L * 1024));

    [Fact]
    public void Validate_LargerInlineItems_FitTheDefaultBodyLimit() =>
        new PayloadStoreConfig { InlineMaxBytes = 1024 * 1024 }.Validate(16 * 1024 * 1024);

    [Theory]
    [InlineData(8 * 1024 * 1024)] // plus the 8 MiB a turn moves, passes 16 MiB
    [InlineData(0)]
    public void Validate_RefusesASegmentSizeThatDoesNotFit(int segment) =>
        Assert.Throws<InvalidOperationException>(() => new PayloadStoreConfig { SegmentMaxBytes = segment }.Validate(16 * 1024 * 1024));

    [Theory]
    [InlineData("16Mi", 16L * 1024 * 1024)]
    [InlineData("512Ki", 512L * 1024)]
    [InlineData("1Gi", 1024L * 1024 * 1024)]
    [InlineData("16M", 16_000_000L)]
    [InlineData("4194304", 4194304L)]
    public void ParseSize_ReadsAKubernetesQuantity(string value, long expected) =>
        Assert.Equal(expected, PayloadStoreConfig.ParseSize(value));

    [Theory]
    [InlineData("")]
    [InlineData("lots")]
    [InlineData("-1Mi")]
    public void ParseSize_RefusesAnythingElse(string value) =>
        Assert.Throws<InvalidOperationException>(() => PayloadStoreConfig.ParseSize(value));
}
