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

    /// <summary>
    /// Backoff between failed attempts to connect, doubling to the max (at most 5 seconds while the consumer
    /// holds messages). A stream that was working and breaks is reopened at once.
    /// </summary>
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
    /// RENEWAL_LIMIT means the handler ran past <see cref="QueueConsumerOptions.MaxAutoLockRenewalDuration"/>,
    /// and STREAM_LOST that the consumer couldn't reconnect within <see cref="QueueConsumerOptions.LockTtl"/>.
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
/// success acks the message, and an error nacks or dead-letters it. If the stream breaks, handlers carry
/// on: the consumer reopens it, reclaims their locks, and settles their messages there.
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
    // Cancelled when stopping is over: closes the stream.
    private readonly CancellationTokenSource _doneCts = new();
    private readonly object _stopGate = new();
    private readonly object _paceGate = new();
    private readonly long _epoch = Stopwatch.GetTimestamp();
    private TimeSpan _nextNackSlot = TimeSpan.Zero;

    // How long a dead connection can go unnoticed, with margin: two 10-second keepalive waits. Anything
    // written before that was received.
    private static readonly TimeSpan BreakNoticedWithin = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StreamWorkedAfter = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MaxReconnectJitter = TimeSpan.FromMilliseconds(500);
    // Held locks are running out, with as little as 10 seconds left when the stream breaks.
    private static readonly TimeSpan MaxBackoffHoldingLocks = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxLockTtl = TimeSpan.FromSeconds(300); // the server's limit

    // Guards everything below, which outlives any one stream.
    private readonly object _gate = new();
    // Delivered and not yet settled, by lock id: running, or in _waiting for a handler, in order.
    private readonly Dictionary<string, Message> _held = new();
    private readonly LinkedList<Message> _waiting = new();
    // Settled, oldest first, until the server must have received it.
    private readonly List<Message> _settled = new();
    private int _running;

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
    /// Stops handing out messages, and has the server return those no handler has started straight away, without
    /// counting it as a delivery. Lets running handlers finish and settle for up to DrainTimeout (then
    /// cancels their token), and closes the stream. Cancelling <paramref name="ct"/> cancels the handlers and stops waiting.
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
        var streamOptions = new ConsumeOptions
        {
            PrefetchCount = Window,
            LockTtl = _options.LockTtl,
            AllowCompetingConsumers = !_options.StrictOrder && _options.AllowCompetingConsumers,
            // As Service Bus's processor: only messages in a handler are renewed; one still waiting
            // for a handler runs out its lock and goes back to the queue.
            RenewOnlyStarted = true,
            MaxAutoLockRenewalDuration = _options.MaxAutoLockRenewalDuration,
            KeepLocksOnBreak = true,
            Stopping = new ConsumeStop(_stopCts.Token, StillToSettle),
            OnLockLost = OnLockLost
        };
        var backoffSeconds = _options.MinBackoffSeconds;

        // On stop the stream stays open until running handlers have settled on it, then closes:
        // closing it under a handler would lose that message's ack.
        using var stopping = _stopCts.Token.Register(FinishIfIdle);
        using var drainTimedOut = _handlerCts.Token.Register(FinishIfIdle);

        while (!_doneCts.IsCancellationRequested)
        {
            var worked = false;
            var openedAt = Stopwatch.GetTimestamp();
            var reclaiming = TakeReclaimable();
            try
            {
                // The stream is always read, even with every handler busy, so a lost lock is seen at once.
                var held = reclaiming.Values.Select(m => new HeldLock(m.Delivery, m.StartedAgo)).ToList();
                await foreach (var delivery in _client.ConsumeAsync(_queueId, streamOptions with { HeldLocks = held }, _doneCts.Token))
                {
                    if (reclaiming.Remove(delivery.LockId, out var message))
                    {
                        await ReclaimedAsync(message, delivery);
                        continue;
                    }

                    worked = true;
                    lock (_gate)
                    {
                        // Once stopping, it's never started: the server returns it.
                        message = new Message(delivery);
                        _held.Add(delivery.LockId, message);
                        _waiting.AddLast(message);
                        StartWaiting();
                    }
                }
                worked = true; // the server ended it: it's shutting down
            }
            catch (Exception)
            {
                // Stopping, or the stream broke: either way, reopen (or stop) below.
            }

            var holding = OnStreamEnded();
            if (_doneCts.IsCancellationRequested)
            {
                break;
            }

            // A stream that worked is reopened at once, but for a short random delay, so that a gateway's
            // consumers don't all reconnect together when it goes away.
            worked |= Stopwatch.GetElapsedTime(openedAt) >= StreamWorkedAfter;
            var wait = worked ? Random.Shared.NextDouble() * MaxReconnectJitter : TimeSpan.FromSeconds(backoffSeconds);
            backoffSeconds = worked ? _options.MinBackoffSeconds : Math.Min(backoffSeconds * 2, _options.MaxBackoffSeconds);
            if (holding && wait > MaxBackoffHoldingLocks)
            {
                wait = MaxBackoffHoldingLocks;
            }

            try
            {
                await DelayAsync(wait, _doneCts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>The stream's prefetch window, which bounds what this consumer holds.</summary>
    private int Window => _options.StrictOrder
        ? 1
        : Math.Max(_options.MaxActiveMessages ?? (_options.MaxConcurrentHandlers > 0 ? _options.MaxConcurrentHandlers : 100), 1);

    /// <summary>
    /// One message, from its delivery until it's settled or its lock is lost. It outlives the stream that
    /// delivered it. Everything mutable is guarded by the consumer's gate.
    /// </summary>
    private sealed class Message(QueueDelivery delivery)
    {
        /// <summary>Settles on the latest stream the message was held on, which is open only while <see cref="Connected"/>.</summary>
        public QueueDelivery Delivery { get; set; } = delivery;
        public bool Connected { get; set; } = true;
        public long DisconnectedAt { get; set; }
        public bool Lost { get; set; }

        /// <summary>Set, with <see cref="StartedAt"/>, when its handler starts.</summary>
        public LockLossToken? Lock { get; set; }
        public long? StartedAt { get; set; }
        public TimeSpan? StartedAgo => StartedAt is { } at ? Stopwatch.GetElapsedTime(at) : null;

        /// <summary>How the message was settled, and whether that has been written to a stream.</summary>
        public Func<QueueDelivery, Task>? Settlement { get; set; }
        public bool Sent { get; set; }
        public long SettledAt { get; set; }
    }

    /// <summary>
    /// What the next stream reclaims, by lock id: every message still held, every settlement not sent yet, and
    /// the last ones sent, which the server may not have received. It never delivers past the window, so
    /// each delivery shows that earlier settlements arrived: at most a window of messages is in doubt.
    /// </summary>
    private Dictionary<string, Message> TakeReclaimable()
    {
        lock (_gate)
        {
            var inDoubt = Math.Max(Window - _held.Count - _settled.Count(m => !m.Sent), 0);
            var sent = _settled.Where(m => m.Sent).TakeLast(inDoubt).ToHashSet();
            _settled.RemoveAll(m => m.Sent && !sent.Contains(m));
            return _settled.Concat(_held.Values).ToDictionary(m => m.Delivery.LockId);
        }
    }

    /// <summary>
    /// What the server mustn't return when this consumer stops: messages with a running handler, and ones whose
    /// settlement it may not have received.
    /// </summary>
    private List<string> StillToSettle()
    {
        lock (_gate)
        {
            return _held.Values.Where(m => m.StartedAt != null).Concat(_settled).Select(m => m.Delivery.LockId).ToList();
        }
    }

    /// <summary>A message from an earlier stream is on this one: carry on from wherever it had got to.</summary>
    private async Task ReclaimedAsync(Message message, QueueDelivery delivery)
    {
        bool lost, settled, started;
        lock (_gate)
        {
            message.Delivery = delivery;
            message.Connected = true;
            message.Sent = false;
            lost = message.Lost;
            settled = message.Settlement != null;
            started = message.StartedAt != null;
            if (!lost)
            {
                StartWaiting();
            }
        }

        if (settled)
        {
            await SendSettlementAsync(message);
            FinishIfIdle();
        }
        else if (lost)
        {
            await TrySendAsync(() => delivery.NackAsync(CancellationToken.None)); // given up on while reconnecting
        }
        else if (started)
        {
            // The handler may have started after the locks to reclaim were listed.
            await TrySendAsync(() => delivery.StartedAsync(CancellationToken.None));
        }
    }

    /// <summary>
    /// Leaves everything held for the next stream to reclaim, and gives up on it once its locks must
    /// have expired. Returns whether there's anything to reclaim.
    /// </summary>
    private bool OnStreamEnded()
    {
        lock (_gate)
        {
            var now = Stopwatch.GetTimestamp();
            _settled.RemoveAll(m => m.Connected && m.Sent && Stopwatch.GetElapsedTime(m.SettledAt, now) > BreakNoticedWithin);
            var disconnected = _held.Values.Where(m => m.Connected).ToList();
            foreach (var message in disconnected.Concat(_settled.Where(m => m.Connected)))
            {
                message.Connected = false;
                message.DisconnectedAt = now;
            }

            if (disconnected.Count > 0)
            {
                _ = LoseUnlessReconnectedAsync(disconnected, now);
            }
            return _held.Count > 0 || _settled.Count > 0;
        }
    }

    private async Task LoseUnlessReconnectedAsync(List<Message> messages, long disconnectedAt)
    {
        try
        {
            await Task.Delay(_options.LockTtl < MaxLockTtl ? _options.LockTtl : MaxLockTtl, _doneCts.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        lock (_gate)
        {
            foreach (var message in messages.Where(m => !m.Connected && m.DisconnectedAt == disconnectedAt))
            {
                OnLockLost(message.Delivery.LockId, "STREAM_LOST");
            }
        }
    }

    /// <summary>A waiting message is dropped; a running one has its handler cancelled. A settled one is past caring.</summary>
    private void OnLockLost(string lockId, string reason)
    {
        lock (_gate)
        {
            if (_held.Remove(lockId, out var message))
            {
                message.Lost = true;
                _waiting.Remove(message);
                message.Lock?.Lose(reason);
            }
        }
    }

    /// <summary>
    /// Starts waiting messages, in order, while there are handlers free. One whose stream broke waits to be
    /// reclaimed first, as its lock may be gone. Call it holding the gate.
    /// </summary>
    private void StartWaiting()
    {
        var handlerLimit = _options.StrictOrder ? 1 : _options.MaxConcurrentHandlers;
        while (_waiting.First is { Value: { Connected: true } message } && !_stopCts.IsCancellationRequested
            && (handlerLimit <= 0 || _running < handlerLimit))
        {
            _waiting.RemoveFirst();
            message.Lock = new LockLossToken(_handlerCts.Token);
            message.StartedAt = Stopwatch.GetTimestamp();
            _running++;
            _ = RunHandlerAsync(message, message.Delivery, message.Lock);
        }
    }

    private async Task RunHandlerAsync(Message message, QueueDelivery delivery, LockLossToken heldLock)
    {
        await Task.Yield(); // run off the stream's reader
        await HandleAsync(message, delivery, heldLock);
        lock (_gate)
        {
            _running--;
            StartWaiting();
        }
        FinishIfIdle();
        await heldLock.DisposeAsync();
    }

    /// <summary>
    /// Once stopping, closes the stream when no handler is running and every settlement has been sent.
    /// Past the drain timeout it no longer waits for a stream to send them on.
    /// </summary>
    private void FinishIfIdle()
    {
        lock (_gate)
        {
            if (_stopCts.IsCancellationRequested && _running == 0
                && (_handlerCts.IsCancellationRequested || _settled.TrueForAll(m => m.Sent)))
            {
                _ = _doneCts.CancelAsync();
            }
        }
    }

    /// <summary>
    /// Runs the handler and settles the message, unless its lock was lost: the message is then no longer
    /// this consumer's to settle, and nacking it would only pace the others. Never throws.
    /// </summary>
    private async Task HandleAsync(Message message, QueueDelivery delivery, LockLossToken heldLock)
    {
        var ct = heldLock.Token;
        // If the stream breaks here, the next one says the handler has started.
        await TrySendAsync(() => delivery.StartedAsync(ct));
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
                await SettleAsync(message, d => d.DeadLetterAsync(CancellationToken.None));
                return;
            }

            try
            {
                await PaceNackAsync(ct);
            }
            catch (OperationCanceledException)
            {
                return; // as above
            }
            await SettleAsync(message, d => d.NackAsync(CancellationToken.None));
            return;
        }

        await SettleAsync(message, d => d.AckAsync(CancellationToken.None));
    }

    /// <summary>Settles the message on its stream, or on the next one if that has broken. Does nothing if its lock was lost.</summary>
    private async Task SettleAsync(Message message, Func<QueueDelivery, Task> settlement)
    {
        lock (_gate)
        {
            if (!_held.Remove(message.Delivery.LockId))
            {
                return;
            }

            // It may be kept to send again, which doesn't need the payload.
            message.Delivery = message.Delivery with
            {
                Text = null,
                Bytes = null,
                ApplicationProperties = ApplicationPropertyMaps.Empty,
                OpenPayloadAsync = _ => throw new NotSupportedException()
            };
            message.Settlement = settlement;
            message.SettledAt = Stopwatch.GetTimestamp();
            _settled.Add(message);
            if (_settled.Count > 2 * Window)
            {
                // Halved now and then rather than trimmed each time, which would shift the list per message.
                _settled.RemoveRange(0, _settled.Take(_settled.Count - Window).TakeWhile(m => m.Sent).Count());
            }

            if (!message.Connected)
            {
                return; // the next stream sends it
            }
        }

        await SendSettlementAsync(message);
    }

    private async Task SendSettlementAsync(Message message)
    {
        QueueDelivery delivery;
        lock (_gate)
        {
            delivery = message.Delivery;
        }

        if (await TrySendAsync(() => message.Settlement!(delivery)))
        {
            lock (_gate)
            {
                message.Sent = true;
            }
        }
    }

    /// <summary>Writes to the stream. False if it has broken: whatever still matters is sent on the next one.</summary>
    private static async Task<bool> TrySendAsync(Func<Task> send)
    {
        try
        {
            await send();
            return true;
        }
        catch (Exception)
        {
            return false;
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
