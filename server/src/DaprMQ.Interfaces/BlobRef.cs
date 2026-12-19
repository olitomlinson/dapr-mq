namespace DaprMQ.Interfaces;

/// <summary>A payload held in the Binary Store instead of inline: its key, size in bytes and content type.</summary>
public record BlobRef(string Key, long Size, string? ContentType);
