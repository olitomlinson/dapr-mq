using System.Buffers.Text;

namespace DaprMQ.ApiServer.Services;

/// <summary>
/// The format checks on an item's payload (typed-items.md): exactly one of payload and payloadBase64,
/// valid base64, and a content type of at most 255 characters. The server never parses the payload.
/// </summary>
public static class TypedPayloadValidator
{
    public const int MaxContentTypeLength = 255;

    /// <summary>Why the payload is invalid, or null if it is valid.</summary>
    public static string? Validate(string? payload, string? payloadBase64, string? contentType)
    {
        if ((payload == null) == (payloadBase64 == null))
        {
            return "An item must have exactly one of payload and payloadBase64";
        }
        if ((payload ?? payloadBase64)!.Length == 0)
        {
            return "An item's payload cannot be empty";
        }
        if (payloadBase64 != null && !Base64.IsValid(payloadBase64))
        {
            return "payloadBase64 is not valid base64";
        }
        if (contentType is { Length: > MaxContentTypeLength })
        {
            return $"contentType must be at most {MaxContentTypeLength} characters";
        }
        return null;
    }
}
