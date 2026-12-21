using DaprMQ.Interfaces;

namespace DaprMQ.ApiServer.Services;

/// <summary>
/// An enqueue (or schedule) with large payloads offloaded first: uploads them, makes the actor call with
/// the blob references, then deletes every blob the queue did not keep. Shared by REST and gRPC.
/// </summary>
public static class OffloadedEnqueue
{
    /// <summary>
    /// Runs <paramref name="call"/> with the offloaded items. Blobs are deleted when the call certainly
    /// enqueued nothing (a NotDelivered failure, or a result <paramref name="unkept"/> says kept nothing)
    /// and for the items <paramref name="unkept"/> names. After a call whose outcome is unknown they are
    /// kept, for the reaper to delete at their expiry. A failure to store a payload is thrown as
    /// ObjectTooLargeException, ObjectStoreFullException, or a NotDelivered ActorCallException, and
    /// items too large to save together as RequestTooLargeException.
    /// With <paramref name="shared"/>, for a topic publish, the blobs are offloaded as Shared under
    /// <paramref name="queueId"/>, the topic's owner id.
    /// </summary>
    public static async Task<TResult> RunAsync<TResult>(
        IPayloadStore payloads,
        string queueId,
        List<EnqueueItem> items,
        Func<List<EnqueueItem>, Task<TResult>> call,
        Func<TResult, IEnumerable<int>> unkept,
        bool shared = false)
    {
        List<EnqueueItem> stored;
        try
        {
            stored = shared
                ? await payloads.OffloadSharedAsync(queueId, items)
                : await payloads.OffloadAsync(queueId, items);
        }
        catch (Exception ex) when (ex is not ObjectTooLargeException and not ObjectStoreFullException)
        {
            throw new ActorCallException(DeliveryOutcome.NotDelivered, ex);
        }

        if (payloads.CheckRequestSize(stored) is { } tooLarge)
        {
            await payloads.DeleteAsync(stored.Select(i => i.Blob));
            throw new RequestTooLargeException(tooLarge);
        }

        TResult result;
        try
        {
            result = await call(stored);
        }
        catch (ActorCallException ex) when (ex.Outcome == DeliveryOutcome.NotDelivered)
        {
            await payloads.DeleteAsync(stored.Select(i => i.Blob));
            throw;
        }

        await payloads.DeleteAsync(unkept(result).Select(i => stored[i].Blob));
        return result;
    }

    /// <summary>A failed enqueue kept nothing; a successful one kept all but its duplicates.</summary>
    public static IEnumerable<int> Unkept(EnqueueResponse result, int count) =>
        result.Success ? result.DeduplicatedIndexes : Enumerable.Range(0, count);

    /// <summary>A rejected publish kept nothing.</summary>
    public static IEnumerable<int> Unkept(PublishResponse result, int count) =>
        result.Accepted ? [] : Enumerable.Range(0, count);

    /// <summary>A failed schedule kept nothing.</summary>
    public static IEnumerable<int> Unkept(ScheduleResponse result, int count) =>
        result.Success ? [] : Enumerable.Range(0, count);
}
