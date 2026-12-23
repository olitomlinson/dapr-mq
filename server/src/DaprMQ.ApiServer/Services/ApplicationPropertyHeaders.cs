using Microsoft.AspNetCore.Http;

namespace DaprMQ.ApiServer.Services;

/// <summary>
/// ApplicationProperties as HTTP headers on enqueue-stream and dequeue-stream, whose body is the payload: one
/// app-property-{key} header per property, its value percent-encoded as UTF-8 so any string survives.
/// </summary>
public static class ApplicationPropertyHeaders
{
    public const string Prefix = "app-property-";

    /// <summary>Room for the other headers of a request, beside its properties.</summary>
    private const int OtherHeadersBytes = 32 * 1024;

    /// <summary>
    /// Kestrel's MaxRequestHeadersTotalSize for these limits. Percent-encoding writes a UTF-8 byte as at most three,
    /// and each header adds its name's prefix, a colon, a space and a line break.
    /// </summary>
    public static int MaxHeaderBytes(ApplicationPropertiesConfig config) =>
        3 * config.MaxBytes + config.MaxCount * (Prefix.Length + 4) + OtherHeadersBytes;

    /// <summary>The properties a request's headers carry: null if none. An error if a header is given more than once.</summary>
    public static (Dictionary<string, string>? Properties, string? Error) Read(IHeaderDictionary headers)
    {
        Dictionary<string, string>? properties = null;
        foreach (var (name, values) in headers)
        {
            if (!name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (values.Count != 1)
            {
                return (null, $"Header '{name}' is given more than once: application property keys are case-insensitive");
            }

            // Percent-encoded, a value has no comma or space: one that does is two headers merged into one
            // (keys differing only in case), or a value the client didn't encode.
            var value = values[0] ?? string.Empty;
            if (!value.All(IsEncodedChar))
            {
                return (null, $"Header '{name}' must be percent-encoded UTF-8 and given once: application property keys are case-insensitive");
            }

            properties ??= new Dictionary<string, string>();
            properties[name[Prefix.Length..]] = Uri.UnescapeDataString(value);
        }

        return (properties, null);
    }

    /// <summary>RFC 3986 unreserved characters, and '%' for an escape: everything Uri.EscapeDataString writes.</summary>
    private static bool IsEncodedChar(char c) =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '.' or '_' or '~' or '%';

    public static void Write(IHeaderDictionary headers, IReadOnlyDictionary<string, string>? properties)
    {
        foreach (var (key, value) in properties ?? new Dictionary<string, string>())
        {
            headers[Prefix + key] = Uri.EscapeDataString(value);
        }
    }
}
