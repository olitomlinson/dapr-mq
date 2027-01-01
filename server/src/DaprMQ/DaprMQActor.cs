using Dapr.Actors.Runtime;

namespace DaprMQ;

/// <summary>
/// Counts the sidecar starts this process has seen. A sidecar fetches the app's actor configuration
/// when it starts, before it can send any actor call (see Program.cs).
/// </summary>
public sealed class SidecarRestarts
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Record() => Interlocked.Increment(ref _count);
}

/// <summary>
/// Base of every DaprMQ actor. If a worker's sidecar dies while its app keeps running, the actors move
/// to other workers, but nothing deactivates the ones here: the SDK keeps them, state cache included,
/// and uses them again once placement moves them back. Carrying on from that cache would overwrite
/// whatever the other workers saved. So an actor from before the sidecar started first drops all it
/// remembers and activates again.
/// </summary>
public abstract class DaprMQActor(ActorHost host, SidecarRestarts? restarts) : Actor(host)
{
    private int _startedAt = restarts?.Count ?? 0;

    protected override Task OnPreActorMethodAsync(ActorMethodContext actorMethodContext) => StartAgainIfSidecarRestartedAsync();

    internal async Task StartAgainIfSidecarRestartedAsync()
    {
        int count = restarts?.Count ?? 0;
        if (count == _startedAt)
        {
            return;
        }

        await StateManager.ClearCacheAsync();
        ForgetMemory();
        await OnActivateAsync();
        // Not part of the turn that follows: as the SDK does, an activation saves before the method runs.
        await StateManager.SaveStateAsync();
        _startedAt = count; // last, so a failure above is tried again on the next turn
    }

    /// <summary>
    /// Resets every field that outlives a turn and isn't set by <see cref="Actor.OnActivateAsync"/>, to
    /// what a new instance has.
    /// </summary>
    protected virtual void ForgetMemory()
    {
    }
}
