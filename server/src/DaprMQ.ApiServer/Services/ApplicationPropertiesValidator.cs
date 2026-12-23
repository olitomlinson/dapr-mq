using System.Text;

namespace DaprMQ.ApiServer.Services;

/// <summary>Limits on an item's ApplicationProperties (pubsub-application-properties.md, Phase 1).</summary>
public sealed record ApplicationPropertiesConfig
{
    public const int MaxKeyLength = 256;

    /// <summary>DAPRMQ_PROPERTIES_MAX_COUNT.</summary>
    public int MaxCount { get; init; } = 64;

    /// <summary>DAPRMQ_PROPERTIES_MAX_BYTES: UTF-8 bytes of every key and value together.</summary>
    public int MaxBytes { get; init; } = 64 * 1024;
}

/// <summary>
/// Checks an item's ApplicationProperties. Keys must be HTTP header names (RFC 9110 token), because dequeue-stream
/// delivers each property as a header, so any item can be delivered by any API. Header names are case-insensitive,
/// so keys are too.
/// </summary>
public static class ApplicationPropertiesValidator
{
    /// <summary>Null if valid, otherwise why not.</summary>
    public static string? Validate(IReadOnlyDictionary<string, string>? properties, ApplicationPropertiesConfig config)
    {
        if (properties == null || properties.Count == 0)
        {
            return null;
        }

        if (properties.Count > config.MaxCount)
        {
            return $"An item can have at most {config.MaxCount} application properties, got {properties.Count}";
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long bytes = 0;
        foreach (var (key, value) in properties)
        {
            if (key.Length == 0 || key.Length > ApplicationPropertiesConfig.MaxKeyLength || !key.All(IsTokenChar))
            {
                return $"Application property key '{key}' must be 1-{ApplicationPropertiesConfig.MaxKeyLength} HTTP header-name characters (letters, digits and !#$%&'*+-.^_`|~)";
            }

            if (!seen.Add(key))
            {
                return $"Application property keys are case-insensitive: '{key}' is given more than once";
            }

            bytes += Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value ?? string.Empty);
        }

        return bytes > config.MaxBytes
            ? $"An item's application properties can be at most {config.MaxBytes} bytes (UTF-8 keys and values), got {bytes}"
            : null;
    }

    private static bool IsTokenChar(char c) =>
        c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
            or '!' or '#' or '$' or '%' or '&' or '\'' or '*' or '+' or '-' or '.' or '^' or '_' or '`' or '|' or '~';
}
