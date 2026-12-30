namespace DaprMQ.Client;

/// <summary>
/// A handler's cancellation: its token is cancelled when the consumer's shutdown token is, or when the
/// lock behind its message is lost, which <see cref="LostReason"/> then explains.
/// </summary>
internal sealed class LockLossToken(CancellationToken shutdown) : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
    private readonly object _gate = new();
    private volatile string? _lostReason;
    private Task _cancelling = Task.CompletedTask;
    private bool _disposed;

    public string? LostReason => _lostReason;
    public CancellationToken Token => _cts.Token;

    /// <summary>
    /// Records the reason and cancels the token. The token's callbacks are user code, so they run on the
    /// thread pool rather than on the caller, which is the stream's reader.
    /// </summary>
    public void Lose(string reason)
    {
        lock (_gate)
        {
            if (_disposed || _lostReason != null)
            {
                return;
            }
            _lostReason = reason;
            _cancelling = _cts.CancelAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        Task cancelling;
        lock (_gate)
        {
            _disposed = true;
            cancelling = _cancelling;
        }

        try
        {
            await cancelling;
        }
        catch (Exception)
        {
            // A callback the handler registered on its token threw.
        }
        _cts.Dispose();
    }
}
