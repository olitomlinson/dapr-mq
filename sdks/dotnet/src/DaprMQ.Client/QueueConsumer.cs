using System.Diagnostics;
using System.Text.Json;

namespace DaprMQ.Client;

public record QueueConsumerOptions
{
    /// <summary>
    /// Delivered but unsettled messages the server keeps in flight to this consumer: the stream's
    /// <see cref="ConsumeOptions.PrefetchCount"/> (1-1000). Messages over
    /// <see cref="MaxConcurrentHandlers"/> wait locked, and the server keeps their locks alive.
    /// Unset, it's <see cref="MaxConcurrentHandlers"/>, so nothing waits locked - Service Bus's default
    /// of no prefetch - or 100 when handlers are unlimited. Set it higher to prefetch: keep it under
    /// what the consumer handles within <see cref="LockTtl"/>.
    /// </summary>
    public int? MaxActiveMessages { get; init; }

    /// <summary>
    /// Handlers running at once (default 1, as Service Bus's MaxConcurrentCalls). 0 = unlimited, which
    /// <see cref="MaxActiveMessages"/> bounds.
    /// </summary>
    public int MaxConcurrentHandlers { get; init; } = 1;

    /// <summary>
    /// Passed to the stream; the server renews each lock until its message is settled. 60s by default,
    /// as Service Bus's default lock duration.
    /// </summary>
    public TimeSpan LockTtl { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long the server keeps renewing a message's lock after its handler starts (default 5 minutes,
    /// as Service Bus's MaxAutoLockRenewalDuration). A handler still running past it loses the lock:
    /// its token is cancelled and <see cref="QueueMessageContext.LockLostReason"/> is set. <see cref="TimeSpan.Zero"/> renews for as long as the handler runs.
    /// </summary>
    public TimeSpan MaxAutoLockRenewalDuration { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Lets replicas share the queue, each holding its own locks.</summary>
    public bool AllowCompetingConsumers { get; init; } = true;

    /// <summary>
    /// Handles messages one at a time in queue order, including after a nack: forces a window of 1,
    /// one handler, and no competing consumers.
    /// </summary>
    public bool StrictOrder { get; init; }

    public QueueHandlerFailureAction OnHandlerError { get; init; } = QueueHandlerFailureAction.Nack;

    /// <summary>Paces nacks after handler errors, so a failing handler doesn't spin. 0 = unpaced.</summary>
    public double MaxRetriableErrorsPerSec { get; init; } = 10;

    /// <summary>Reconnect backoff after the stream breaks, doubling to the max; resets after a delivery.</summary>
    public int MinBackoffSeconds { get; init; } = 1;
    public int MaxBackoffSeconds { get; init; } = 60;

    /// <summary>How long <see cref="QueueConsumer.StopAsync"/> waits for running handlers before cancelling them.</summary>
    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(30);
}

public enum QueueHandlerFailureAction
{
    /// <summary>Return the message to its original position for redelivery.</summary>
    Nack,
    DeadLetter
}

/// <summary>
/// One message handed to a QueueConsumer handler. ExpiryAt (Unix seconds) and ExpiryTtlSeconds are the
/// message's expiry; OriginalExpiryTtlSeconds is set only on messages from a dead-letter queue.
/// </summary>
public record QueueMessageContext(
    string QueueId, string LockId, string? Text, byte[]? Bytes, int Priority, int DeliveryCount,
    double? ExpiryAt = null, int? ExpiryTtlSeconds = null, int? OriginalExpiryTtlSeconds = null) : IDeliveredPayload
{
    /// <summary>The producer's application properties: string key/value pairs delivered with the item. Empty if none.</summary>
    public IReadOnlyDictionary<string, string> ApplicationProperties { get; init; } = ApplicationPropertyMaps.Empty;

    /// <summary>Set, with PayloadSize, when the payload is over the inline delivery cap: Text and Bytes are then null.</summary>
    public string? ObjectClaimToken { get; init; }
    public long? PayloadSize { get; init; }
    /// <summary>With ObjectClaimToken: whether the payload was sent as text rather than bytes, so the fetched bytes can be handed on in their form.</summary>
    public bool? PayloadIsText { get; init; }
    public string? ContentType { get; init; }

    /// <summary>
    /// Why the message's lock was lost, or null while it's held. Once it's set, the handler's token is
    /// cancelled too: the message may already be with another consumer, and this delivery won't be settled.
    /// RENEWAL_LIMIT means the handler ran past <see cref="QueueConsumerOptions.MaxAutoLockRenewalDuration"/>.
    /// </summary>
    public string? LockLostReason => LostReason?.Invoke();

    internal Func<string?>? LostReason { get; init; }

    internal Func<CancellationToken, Task<PayloadStream>>? Opener { get; init; }

    /// <summary>The payload as a stream with its content type: fetched by its claim token, or the inline payload. Dispose it.</summary>
    public Task<PayloadStream> OpenPayloadAsync(CancellationToken ct = default) =>
        Opener?.Invoke(ct) ?? Task.FromResult(this.OpenInline());
}

/// <summary>
/// Runs a handler over a plain queue's <see cref="IDaprMQClient.ConsumeAsync"/> stream: the handler's
/// success acks the message, an error nacks or dead-letters it, and a broken stream is reopened with
/// backoff (the server has already returned whatever was unsettled on it).
/// </summary>
public sealed class QueueConsumer : IAsyncDisposable
{
    private readonly IDaprMQClient _client;
    private readonly string _queueId;
    private readonly QueueConsumerOptions _options;
    private readonly Func<QueueMessageContext, CancellationToken, Task> _handler;
    // Cancelled when stopping begins: no more messages are started.
    private readonly CancellationTokenSource _stopCts = new();
    // Handlers' token: cancelled only once DrainTimeout runs out.
    private readonly CancellationTokenSource _handlerCts = new();
    private readonly object _stopGate = new();
    private readonly object _paceGate = new();
    private readonly long _epoch = Stopwatch.GetTimestamp();
    private TimeSpan _nextNackSlot = TimeSpan.Zero;

    private CancellationTokenRegistration _externalCancellationRegistration;
    private Task? _loop;
    private Task? _drain;

    /// <summary>Test seam for backoff and nack pacing waits. Defaults to a real delay.</summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; init; } = Task.Delay;

    public QueueConsumer(
        IDaprMQClient client,
        string queueId,
        QueueConsumerOptions options,
        Func<QueueMessageContext, CancellationToken, Task> handler)
    {
        _client = client;
        _queueId = queueId;
        _options = options;
        _handler = handler;
    }

    /// <summary>Starts consuming. Cancelling <paramref name="ct"/> stops the consumer as StopAsync does.</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        _loop = Task.Run(RunAsync);
        if (ct.CanBeCanceled)
        {
            _externalCancellationRegistration = ct.Register(() => BeginStop());
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops handing out messages, lets running handlers finish and settle for up to DrainTimeout
    /// (then cancels their token), and closes the stream, so the server returns every message not
    /// yet handled straight away. Cancelling <paramref name="ct"/> cancels the handlers and stops waiting.
    /// </summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        try
        {
            await BeginStop().WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            _handlerCts.Cancel();
        }
    }

    private Task BeginStop()
    {
        lock (_stopGate)
        {
            return _drain ??= DrainAsync();
        }
    }

    private async Task DrainAsync()
    {
        _stopCts.Cancel();
        if (_loop == null)
        {
            return;
        }

        if (await Task.WhenAny(_loop, Task.Delay(_options.DrainTimeout)) != _loop)
        {
            _handlerCts.Cancel();
        }
        await _loop;
    }

    private async Task RunAsync()
    {
        var stopToken = _stopCts.Token;
        var strict = _options.StrictOrder;
        var streamOptions = new ConsumeOptions
        {
            PrefetchCount = strict ? 1 : Math.Max(_options.MaxActiveMessages ?? (_options.MaxConcurrentHandlers > 0 ? _options.MaxConcurrentHandlers : 100), 1),
            LockTtl = _options.LockTtl,
            AllowCompetingConsumers = !strict && _options.AllowCompetingConsumers,
            // As Service Bus's processor: only messages in a handler are renewed; one still waiting
            // for a handler runs out its lock and goes back to the queue.
            RenewOnlyStarted = true,
            MaxAutoLockRenewalDuration = _options.MaxAutoLockRenewalDuration
        };
        var handlerLimit = strict ? 1 : _options.MaxConcurrentHandlers;
        var backoffSeconds = _options.MinBackoffSeconds;

        while (!stopToken.IsCancellationRequested)
        {
            var delivered = false;
            // The stream is always read, even with every handler busy, so a lost lock is seen at once:
            // messages wait here for a handler, in order.
            var waiting = new LinkedList<QueueDelivery>();
            var running = new Dictionary<Message, Task>();
            var streamEnded = false;
            var gate = new object();

            // Starts waiting messages while there are handlers free. Call it holding the gate.
            void StartWaiting()
            {
                while (waiting.First is { } next && !streamEnded && !stopToken.IsCancellationRequested
                    && (handlerLimit <= 0 || running.Count < handlerLimit))
                {
                    waiting.RemoveFirst();
                    var message = new Message(next.Value, new LockLossToken(_handlerCts.Token));
                    running.Add(message, RunHandlerAsync(message));
                }
            }

            async Task RunHandlerAsync(Message message)
            {
                await Task.Yield(); // run off the stream's reader, and after running holds this task
                await HandleAsync(message);
                lock (gate)
                {
                    running.Remove(message);
                    StartWaiting();
                }
                await message.Lock.DisposeAsync();
            }

            // A waiting message is dropped; a running one has its handler cancelled.
            void OnLockLost(string lockId, string reason)
            {
                lock (gate)
                {
                    if (waiting.FirstOrDefault(d => d.LockId == lockId) is { } dropped)
                    {
                        waiting.Remove(dropped);
                    }
                    else
                    {
                        running.Keys.FirstOrDefault(m => m.Delivery.LockId == lockId)?.Lock.Lose(reason);
                    }
                }
            }

            // On stop the stream stays open until running handlers have settled on it, then closes:
            // closing it under a handler would lose that message's ack.
            using var streamCts = new CancellationTokenSource();
            using var stopping = stopToken.Register(() =>
            {
                Task[] inFlight;
                lock (gate)
                {
                    inFlight = [.. running.Values];
                }
                _ = Task.WhenAll(inFlight).ContinueWith(_ => streamCts.Cancel(), TaskScheduler.Default);
            });

            try
            {
                await foreach (var delivery in _client.ConsumeAsync(_queueId, streamOptions with { OnLockLost = OnLockLost }, streamCts.Token))
                {
                    delivered = true;
                    lock (gate)
                    {
                        // Once stopping, messages are left unsettled and return when the stream closes.
                        waiting.AddLast(delivery);
                        StartWaiting();
                    }
                }
            }
            catch (Exception)
            {
                // Stopping, or the stream broke: either way, reopen (or stop) below.
            }

            Task[] remaining;
            lock (gate)
            {
                streamEnded = true; // the server has returned what was still waiting
                remaining = [.. running.Values];
            }
            await Task.WhenAll(remaining);

            if (stopToken.IsCancellationRequested)
            {
                break;
            }

            if (delivered)
            {
                backoffSeconds = _options.MinBackoffSeconds;
            }

            try
            {
                await DelayAsync(TimeSpan.FromSeconds(backoffSeconds), stopToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            backoffSeconds = Math.Min(backoffSeconds * 2, _options.MaxBackoffSeconds);
        }
    }

    /// <summary>A delivery and its handler's cancellation.</summary>
    private sealed record Message(QueueDelivery Delivery, LockLossToken Lock);

    /// <summary>
    /// Runs the handler and settles the message, unless its lock was lost: the message is then no longer
    /// this consumer's to settle, and nacking it would only pace the others. Never throws.
    /// </summary>
    private async Task HandleAsync(Message message)
    {
        var (delivery, heldLock) = message;
        var ct = heldLock.Token;
        try
        {
            // Outside the handler's try: a stream that closed under the message isn't a handler error.
            await delivery.StartedAsync(ct);
            if (heldLock.LostReason != null)
            {
                return;
            }

            try
            {
                await _handler(new QueueMessageContext(_queueId, delivery.LockId, delivery.Text, delivery.Bytes, delivery.Priority, delivery.DeliveryCount,
                    delivery.ExpiryAt, delivery.ExpiryTtlSeconds, delivery.OriginalExpiryTtlSeconds)
                {
                    ApplicationProperties = delivery.ApplicationProperties,
                    ObjectClaimToken = delivery.ObjectClaimToken,
                    PayloadSize = delivery.PayloadSize,
                    PayloadIsText = delivery.PayloadIsText,
                    ContentType = delivery.ContentType,
                    LostReason = () => heldLock.LostReason,
                    Opener = delivery.OpenPayloadAsync
                }, ct);
            }
            catch (Exception)
            {
                if (_stopCts.IsCancellationRequested || heldLock.LostReason != null)
                {
                    return; // left unsettled: returned when the stream closes, or already lost
                }

                if (_options.OnHandlerError == QueueHandlerFailureAction.DeadLetter)
                {
                    await delivery.DeadLetterAsync(ct);
                }
                else
                {
                    await PaceNackAsync(ct);
                    await delivery.NackAsync(ct);
                }
                return;
            }

            if (heldLock.LostReason == null)
            {
                await delivery.AckAsync(ct);
            }
        }
        catch (Exception)
        {
            // The stream closed under the message (StreamClosedException) or settling failed: the
            // server returns it to the queue.
        }
    }

    /// <summary>Waits for this nack's slot: at most MaxRetriableErrorsPerSec nacks a second.</summary>
    private Task PaceNackAsync(CancellationToken ct)
    {
        if (_options.MaxRetriableErrorsPerSec <= 0)
        {
            return Task.CompletedTask;
        }

        TimeSpan wait;
        lock (_paceGate)
        {
            var now = Stopwatch.GetElapsedTime(_epoch);
            var slot = _nextNackSlot > now ? _nextNackSlot : now;
            _nextNackSlot = slot + TimeSpan.FromSeconds(1 / _options.MaxRetriableErrorsPerSec);
            wait = slot - now;
        }
        return wait > TimeSpan.Zero ? DelayAsync(wait, ct) : Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _externalCancellationRegistration.Dispose();
        _stopCts.Dispose();
        _handlerCts.Dispose();
    }
}
