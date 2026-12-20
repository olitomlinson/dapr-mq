namespace DaprMQ.Interfaces;

/// <summary>
/// A payload held in the Binary Store instead of inline: its key, size in bytes and content type.
/// Shared marks a topic's blob, which every subscriber's copy of the item references: settling one copy
/// leaves it, and only the deletion scheduled at upload for the item's expiry removes it.
/// </summary>
public record BlobRef(string Key, long Size, string? ContentType, bool Shared = false);
