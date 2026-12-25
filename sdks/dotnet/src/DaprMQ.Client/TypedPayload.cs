using System.Text;
using System.Text.Json;

namespace DaprMQ.Client;

/// <summary>
/// A delivered payload, in the form it was sent: Text for a payload sent as text, Bytes for one sent
/// as bytes. Neither is set for a payload delivered as a claim token (ObjectClaimToken on the item).
/// ContentType is the producer's media type, application/json by default.
/// </summary>
public interface IDeliveredPayload
{
    string? Text { get; }
    byte[]? Bytes { get; }
    string? ContentType { get; }
}

public static class DeliveredPayloadExtensions
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The payload's bytes, whichever form it was sent in: text as UTF-8. Empty for a claim token.</summary>
    public static byte[] Payload(this IDeliveredPayload delivered) =>
        delivered.Bytes ?? (delivered.Text is { } text ? Encoding.UTF8.GetBytes(text) : []);

    /// <summary>The payload read as JSON into <typeparamref name="T"/>, from either form.</summary>
    public static T? DecodeJson<T>(this IDeliveredPayload delivered, JsonSerializerOptions? options = null) =>
        delivered.Text is { } text
            ? JsonSerializer.Deserialize<T>(text, options ?? JsonOptions)
            : JsonSerializer.Deserialize<T>(delivered.Payload(), options ?? JsonOptions);

    /// <summary>An inline payload as a stream, with its content type.</summary>
    internal static PayloadStream OpenInline(this IDeliveredPayload delivered) => new()
    {
        Content = new MemoryStream(delivered.Payload(), writable: false),
        ContentType = delivered.ContentType ?? "application/json"
    };
}
