namespace DaprMQ.Interfaces;

/// <summary>
/// An item's payload as typed-items.md stores it: text in Payload, or bytes base64-encoded in
/// PayloadBase64, or neither when it is offloaded to Blob. ContentType is null for application/json.
/// Every record that holds an item implements it, so every move can carry the payload as one unit.
/// </summary>
public interface ITypedPayload
{
    string? Payload { get; }
    string? PayloadBase64 { get; }
    string? ContentType { get; }
    BlobRef? Blob { get; }
}

public static class TypedPayload
{
    public const string JsonContentType = "application/json";

    /// <summary>The string the payload is kept as inline, which the size budgets count; empty when offloaded.</summary>
    public static string Stored(this ITypedPayload item) => item.Payload ?? item.PayloadBase64 ?? string.Empty;

    /// <summary>The media type, with application/json for the default.</summary>
    public static string MediaType(this ITypedPayload item) => item.ContentType ?? JsonContentType;

    /// <summary>The content type as stored: null for application/json, so a JSON item stores none.</summary>
    public static string? Normalize(string? contentType) =>
        string.IsNullOrEmpty(contentType) || contentType == JsonContentType ? null : contentType;

    /// <summary>The payload's bytes, from either form. Empty when offloaded.</summary>
    public static byte[] Bytes(this ITypedPayload item) =>
        item.PayloadBase64 != null ? Convert.FromBase64String(item.PayloadBase64)
        : System.Text.Encoding.UTF8.GetBytes(item.Payload ?? string.Empty);

    /// <summary>Whether the payload was sent as text: from the field set, or for a blob, from BlobRef.IsText.</summary>
    public static bool IsText(this ITypedPayload item) =>
        item.Blob != null ? item.Blob.IsText : item.PayloadBase64 == null;
}
