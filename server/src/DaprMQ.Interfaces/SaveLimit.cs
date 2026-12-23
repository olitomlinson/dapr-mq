using System.Globalization;

namespace DaprMQ.Interfaces;

/// <summary>A batch is too large to save in one go. The message is for the caller: why, and what to change.</summary>
public class RequestTooLargeException(string message) : Exception(message);

/// <summary>
/// Refuses a batch the sidecar would refuse to save, before anything is stored. The sidecar's own answer
/// ("stream too large") reaches the caller only as an unknown outcome.
/// </summary>
public static class SaveLimit
{
    public const string ErrorCode = "PAYLOAD_TOO_LARGE";

    /// <summary>Room per item for its other fields and its idempotency marker, besides the key itself.</summary>
    private const int ItemOverheadBytes = 400;

    /// <summary>JSON writes a character as at most six bytes.</summary>
    private const int MaxBytesPerChar = 6;

    private const string RaiseLimit =
        "raise the Dapr sidecar's body limit on every DaprMQ gateway and worker (Helm: dapr.maxBodySize; otherwise the " +
        "dapr.io/max-body-size annotation or daprd's --max-body-size, with DAPRMQ_DAPR_MAX_BODY_SIZE set to the same value)";

    /// <summary>Whether the request's own items fit in one save. Null if so, otherwise the reason and the remedy.</summary>
    public static string? CheckRequest(PayloadStoreConfig config, IReadOnlyList<EnqueueItem> items) =>
        Check(config, items, [], config.RequestMaxBytes);

    /// <summary>
    /// As CheckRequest, for items appended to segments already holding <paramref name="existing"/>. One segment
    /// always fits; only a request spread over many priorities or delivery times rewrites more than one.
    /// </summary>
    public static string? CheckAppend(PayloadStoreConfig config, IReadOnlyList<EnqueueItem> items, IEnumerable<string> existing) =>
        CheckRequest(config, items) ?? Check(config, items, existing, config.DaprMaxBodyBytes);

    private static long PropertyChars(IReadOnlyDictionary<string, string>? properties) =>
        properties?.Sum(p => (long)p.Key.Length + p.Value.Length + PayloadStoreConfig.PropertyOverheadBytes) ?? 0;

    private static string? Check(PayloadStoreConfig config, IReadOnlyList<EnqueueItem> items, IEnumerable<string> existing, long limit)
    {
        var held = existing as IReadOnlyCollection<string> ?? existing.ToList();
        long overhead = (long)ItemOverheadBytes * (items.Count + held.Count) + 2L * items.Sum(i => (long)(i.IdempotencyKey?.Length ?? 0));

        // Most batches are far under the limit: skip measuring them exactly.
        long chars = items.Sum(i => (long)i.ItemJson.Length + PropertyChars(i.ApplicationProperties)) + held.Sum(j => (long)j.Length);
        if (chars * MaxBytesPerChar + overhead <= limit)
        {
            return null;
        }

        long added = items.Sum(i => (long)PayloadStoreConfig.InlineSize(i.ItemJson, i.ApplicationProperties));
        long present = held.Sum(j => (long)PayloadStoreConfig.InlineSize(j));
        if (added + present + overhead <= limit)
        {
            return null;
        }

        var why = present == 0
            ? $"The request's items need {MiB(added + overhead)}"
            : $"The request's items need {MiB(added)}, and are saved together with {MiB(present)} already waiting in the queue";
        var remedies = new List<string>();
        if (items.Count > 1)
        {
            remedies.Add("send fewer items per request");
        }
        if (present > 0)
        {
            remedies.Add("retry once consumers have taken the waiting items");
        }
        remedies.Add(RaiseLimit);
        if (config.InlineMaxBytes <= 0)
        {
            remedies.Add("turn on large payload offload, which needs a Dapr Binary Store (Helm: blobStore.inlineMaxBytes; otherwise DAPRMQ_INLINE_MAX_BYTES)");
        }
        return $"{why}, over the {MiB(limit)} that can be saved at once. Nothing was stored. To fix it: {string.Join("; or ", remedies)}.";
    }

    /// <summary>
    /// The log line for a save the sidecar refused for its size, or null for any other failure. Reached
    /// when a change other than an enqueue is too large, or DAPRMQ_DAPR_MAX_BODY_SIZE is over the real limit.
    /// </summary>
    public static string? DescribeRefusedSave(PayloadStoreConfig config, Exception exception)
    {
        for (Exception? ex = exception; ex != null; ex = ex.InnerException)
        {
            if (ex.Message.Contains("stream too large", StringComparison.OrdinalIgnoreCase))
            {
                return $"The Dapr sidecar refused a save as too large (DAPRMQ_DAPR_MAX_BODY_SIZE is {MiB(config.DaprMaxBodyBytes)}). " +
                    $"Nothing from this operation was saved, and it will keep failing until the limit is raised. To fix it: {RaiseLimit}.";
            }
        }
        return null;
    }

    private static string MiB(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MiB";
}
