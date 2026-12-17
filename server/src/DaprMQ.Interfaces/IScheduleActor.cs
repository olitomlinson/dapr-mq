using Dapr.Actors;

namespace DaprMQ.Interfaces;

/// <summary>
/// Holds scheduled items for one target actor (the plain queue, one session, or a topic) and enqueues
/// them on it when due. Actor id: "queue:{targetActorId}" or "topic:{topicId}" (see <see cref="ScheduleActorIds"/>).
/// </summary>
public interface IScheduleActor : IActor
{
    Task<ScheduleResponse> Schedule(ScheduleRequest request);

    Task<CancelScheduledResponse> CancelScheduled(CancelScheduledRequest request);
}
