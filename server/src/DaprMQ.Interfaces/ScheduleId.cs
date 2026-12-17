using System.Text;

namespace DaprMQ.Interfaces;

/// <summary>Actor id rules shared by the endpoints and the actors.</summary>
public static class TargetActorIds
{
    /// <summary>The plain queue actor, or the queue's dedicated per-session QueueActor instance.</summary>
    public static string Resolve(string queueId, string? sessionId) =>
        string.IsNullOrEmpty(sessionId) ? queueId : $"{queueId}-session-{sessionId}";
}

/// <summary>The id of the ScheduleActor for each target: one per target actor.</summary>
public static class ScheduleActorIds
{
    public const string QueuePrefix = "queue:";
    public const string TopicPrefix = "topic:";

    public static string ForQueue(string queueId, string? sessionId) => QueuePrefix + TargetActorIds.Resolve(queueId, sessionId);

    public static string ForTopic(string topicId) => TopicPrefix + topicId;
}

/// <summary>
/// A scheduled item's id: "{second}.{segment}.{random}", plus ".{base64url(sessionId)}" for a session.
/// It carries everything cancel needs: the second picks the list, the segment the one segment to read,
/// and random the entry. Opaque to callers.
/// </summary>
public readonly record struct ScheduleId(long Second, int Segment, string Random, string? SessionId)
{
    public const int MaxSessionIdLength = 256;

    /// <summary>
    /// The idempotency key a delivery carries when the caller gave none. The session is left out: dedup
    /// is per target actor, and a session has its own, so the key stays within the 128-character limit.
    /// </summary>
    public string DedupKey => $"sched:{Second}.{Segment}.{Random}";

    public override string ToString()
    {
        var id = $"{Second}.{Segment}.{Random}";
        return SessionId == null ? id : $"{id}.{Base64UrlEncode(SessionId)}";
    }

    public static bool TryParse(string? value, out ScheduleId id)
    {
        id = default;
        var parts = value?.Split('.');
        if (parts is not { Length: 3 or 4 }
            || !long.TryParse(parts[0], System.Globalization.NumberStyles.None, null, out long second)
            || !int.TryParse(parts[1], System.Globalization.NumberStyles.None, null, out int segment)
            || parts[2].Length == 0)
        {
            return false;
        }

        string? sessionId = null;
        if (parts.Length == 4)
        {
            sessionId = TryBase64UrlDecode(parts[3]);
            if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Length > MaxSessionIdLength)
            {
                return false;
            }
        }

        id = new ScheduleId(second, segment, parts[2], sessionId);
        return true;
    }

    private static string Base64UrlEncode(string value) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(value)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string? TryBase64UrlDecode(string value)
    {
        if (value.Length == 0 || value.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-' || c == '_')))
        {
            return null;
        }

        string padded = value.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        try
        {
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(Convert.FromBase64String(padded));
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException)
        {
            return null;
        }
    }
}
