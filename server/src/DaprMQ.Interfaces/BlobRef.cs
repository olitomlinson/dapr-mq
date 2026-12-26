using System.Text.Json.Serialization;

namespace DaprMQ.Interfaces;

/// <summary>
/// A payload held in the Binary Store instead of inline: its key and size in bytes. IsText records that
/// it was sent as text, so a buffered delivery that inlines it again returns `payload` rather than
/// `payloadBase64`. The content type is the item's (ITypedPayload.ContentType).
/// Shared marks a topic's blob, which every subscriber's copy of the item references: settling one copy
/// leaves it, and only the deletion scheduled at upload for the item's expiry removes it.
/// Stored with every offloaded item, so its names are short (typed-items.md, Short names in state).
/// </summary>
public record BlobRef(
    [property: JsonPropertyName("k")] string Key,
    [property: JsonPropertyName("z")] long Size,
    [property: JsonPropertyName("t"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IsText,
    [property: JsonPropertyName("sh"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Shared = false);
