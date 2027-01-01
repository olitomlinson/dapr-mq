using System.Diagnostics;
using System.Text.Json;
using DaprMQ.Client.Exceptions;

namespace DaprMQ.Client;

public record SessionQueueConsumerOptions
{
    public int MaxConcurrentSessions { get; init; } = 4;

    /// <summary>Sticky routing to one specific session. Must pair with MaxConcurrentSessions == 1.</summary>
    public string? TargetSessionId { get; init; }

    /// <summary>
    /// How long a session stays this consumer's after it was last heard from (1-300). The server renews
    /// it while a stream is open, so this is how long the consumer has to reconnect after losing one,
    /// and how long the session waits for another consumer if this one crashes.
    /// </summary>
    public int LeaseSeconds { get; init; } = 30;

    /// <summary>
    /// Items kept in flight per session. Above 1, a nack can reorder the session: items already
    /// delivered are handled before the nacked one comes back (same as Azure Service Bus prefetch).
    /// </summary>
    public int PrefetchCount { get; init; } = 1;
    public int MinBackoffSeconds { get; init; } = 1;
    public int MaxBackoffSeconds { get; init; } = 60;
    public SessionHandlerFailureAction OnHandlerException { get; init; } = SessionHandlerFailureAction.DeadLetterMessage;
    public TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Max time (seconds) to wait for a message on the currently held session before the server
    /// treats it as drained and this slot moves on to claim another. 0 = server default (currently
    /// LeaseSeconds). See DaprMQGrpcService.ConsumeSession's idle-drain and Azure Service Bus's
    /// ServiceBusSessionProcessorOptions.SessionIdleTimeout, which this mirrors.
    /// </summary>
    public int SessionIdleTimeoutSeconds { get; init; } = 0;
}

public enum SessionHandlerFailureAction
{
    DeadLetterMessage,
    AbandonSession,
    Both,

    /// <summary>Return the message to the front of the session for redelivery.</summary>
    NackMessage
}

/// <summary>
/// No LeaseId here (unlike the low-level unary session API) - the ConsumeSession wire protocol
/// never exposes one to the client, since the server tracks the lease internally. See
/// <see cref="SessionDelivery"/>.
/// </summary>
/// <summary>
/// One message handed to a SessionQueueConsumer handler. ExpiryAt (Unix seconds) and ExpiryTtlSeconds are
/// the message's expiry; OriginalExpiryTtlSeconds is set only on messages from a dead-letter queue.
/// </summary>
public record SessionMessageContext(
    string QueueId, string SessionId, string LockId, string? Text, byte[]? Bytes, int Priority,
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
    /// Why the session was lost, or null while it's held. Once it's set, the handler's token is cancelled
    /// too: another consumer may already hold the session, and this delivery won't be settled.
    /// SESSION_LOST means its lease ran out or was taken, and STREAM_LOST that the consumer couldn't
    /// reconnect within <see cref="SessionQueueConsumerOptions.LeaseSeconds"/>.
    /// </summary>
    public string? LockLostReason => LostReason?.Invoke();

    internal Func<string?>? LostReason { get; init; }

    internal Func<CancellationToken, Task<PayloadStream>>? Opener { get; init; }

    /// <summary>The payload as a stream with its content type: fetched by its claim token, or the inline payload. Dispose it.</summary>
    public Task<PayloadStream> OpenPayloadAsync(CancellationToken ct = default) =>
        Opener?.Invoke(ct) ?? Task.FromResult(this.OpenInline());
}

/// <summary>
/// Manages a pool of `MaxConcurrentSessions` independent slots, each looping over a
/// <see cref="IDaprMQClient.ConsumeSessionAsync"/> stream: claim a session, hand each delivered
/// item to the caller's handler, ack/dead-letter it, and repeat until the session drains - then
/// claim another. If the stream breaks, or its server shuts down, the handler carries on and the
/// consumer resumes the session on another stream. Backoff on a failed claim mirrors HttpSinkActor's empty-queue backoff shape
/// (double on miss, reset on success, capped).
/// </summary>
public sealed class SessionQueueConsumer : IAsyncDisposable
{
    private readonly IDaprMQClient _client;
    private readonly string _queueId;
    private readonly SessionQueueConsumerOptions _options;
    private readonly Func<SessionMessageContext, CancellationToken, Task> _handler;
    // Cancelled when stopping begins: no more sessions or messages are started.
    private readonly CancellationTokenSource _stopCts = new();
    // Handlers' token: cancelled only once DrainTimeout runs out.
    private readonly CancellationTokenSource _handlerCts = new();
    private readonly object _stopGate = new();

    private CancellationTokenRegistration _externalCancellationRegistration;
    private List<Task>? _slotTasks;
    private Task? _drain;

    /// <summary>
    /// Test seam - substituted by tests to assert on requested backoff durations without
    /// actually waiting real seconds. Defaults to a real delay.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; init; } = Task.Delay;

    public SessionQueueConsumer(
        IDaprMQClient client,
        string queueId,
        SessionQueueConsumerOptions options,
        Func<SessionMessageContext, CancellationToken, Task> handler)
    {
        if (options.TargetSessionId != null && options.MaxConcurrentSessions != 1)
        {
            throw new ArgumentException(
                $"{nameof(SessionQueueConsumerOptions.TargetSessionId)} requires {nameof(SessionQueueConsumerOptions.MaxConcurrentSessions)} == 1.",
                nameof(options));
        }

        _client = client;
        _queueId = queueId;
        _options = options;
        _handler = handler;
    }

    /// <summary>Starts consuming. Cancelling <paramref name="ct"/> stops the consumer as StopAsync does.</summary>
    public Task StartAsync(CancellationToken ct = default)
    {
        _slotTasks = Enumerable.Range(0, _options.MaxConcurrentSessions)
            .Select(_ => Task.Run(RunSlotAsync))
            .ToList();

        if (ct.CanBeCanceled)
        {
            _externalCancellationRegistration = ct.Register(() => BeginStop());
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops claiming sessions, lets in-flight handlers finish and settle for up to DrainTimeout
    /// (then cancels their token), and returns once every stream has closed - closing the stream
    /// is itself what releases the session. Prefetched, unhandled messages return to the session at
    /// once, without counting as deliveries. Cancelling <paramref name="ct"/> cancels the handlers and stops waiting.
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
        if (_slotTasks is not { Count: > 0 })
        {
            return;
        }

        var slots = Task.WhenAll(_slotTasks);
        if (await Task.WhenAny(slots, Task.Delay(_options.DrainTimeout)) != slots)
        {
            _handlerCts.Cancel();
        }
        await slots;
    }

    private async Task RunSlotAsync()
    {
        var stopToken = _stopCts.Token;
        var backoffSeconds = _options.MinBackoffSeconds;

        while (!stopToken.IsCancellationRequested)
        {
            if (await new ClaimedSession(this).RunAsync())
            {
                backoffSeconds = _options.MinBackoffSeconds;
                continue;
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

    /// <summary>
    /// One message, from its delivery until it's settled. It outlives the stream that delivered it.
    /// Everything mutable is guarded by its session's gate.
    /// </summary>
    private sealed class Message(SessionDelivery delivery)
    {
        /// <summary>Settles on the latest stream the message was held on, which is open only while <see cref="Connected"/>.</summary>
        public SessionDelivery Delivery { get; set; } = delivery;
        public bool Connected { get; set; } = true;

        /// <summary>How the message was settled, and whether that has been written to a stream.</summary>
        public Func<SessionDelivery, Task>? Settlement { get; set; }
        public bool Sent { get; set; }
        public long SettledAt { get; set; }
    }

    /// <summary>
    /// One session, from its claim until it's drained, lost or given up. It outlives its streams: if one breaks,
    /// or its server shuts down, a running handler carries on while another stream resumes the session.
    /// </summary>
    private sealed class ClaimedSession(SessionQueueConsumer consumer)
    {
        // How long a dead connection can go unnoticed, with margin: two 10-second keepalive waits. Anything
        // written before that was received.
        private static readonly TimeSpan BreakNoticedWithin = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan StreamWorkedAfter = TimeSpan.FromSeconds(10);
        private static readonly TimeSpan MaxReconnectJitter = TimeSpan.FromMilliseconds(500);
        private const int MaxReconnectBackoffSeconds = 5; // the lease is running out
        private const int MaxLeaseSeconds = 300; // the server's limit

        private readonly SessionQueueConsumerOptions _options = consumer._options;
        private readonly LockLossToken _lease = new(consumer._handlerCts.Token);
        // Closes the stream, and ends the session with it.
        private readonly CancellationTokenSource _closeCts = new();

        // Guards everything below.
        private readonly object _gate = new();
        private readonly LinkedList<Message> _waiting = new();
        private Message? _running; // until its settlement is recorded
        private bool _busy; // from a handler's start until its message's settlement is sent
        private Task _handling = Task.CompletedTask;
        // Settled, oldest first, until the server must have received it.
        private readonly List<Message> _settled = new();
        private bool _abandoned;
        private CancellationTokenSource? _reconnecting; // set while there's no stream

        // Written by the stream's reader, which is this object's own loop.
        private string? _sessionId;
        private string? _resumeToken;
        private bool _drained;

        private int Window => Math.Max(_options.PrefetchCount, 1);

        /// <summary>Returns once the session is over and its handler has finished: whether one was claimed at all. Never throws.</summary>
        public async Task<bool> RunAsync()
        {
            // On stop the stream stays open until the running message is settled on it, then closes:
            // closing it under a handler would lose that message's ack.
            using var stopping = consumer._stopCts.Token.Register(CloseIfDone);
            using var drainTimedOut = consumer._handlerCts.Token.Register(CloseIfDone);
            var claimed = false;
            var backoffSeconds = 1;

            while (!_closeCts.IsCancellationRequested)
            {
                var worked = false;
                var openedAt = Stopwatch.GetTimestamp();
                var reclaiming = TakeReclaimable();
                var streamOptions = new ConsumeSessionOptions
                {
                    Resume = _resumeToken == null ? null : new SessionResume(_resumeToken, reclaiming.Values.Select(m => m.Delivery).ToList()),
                    OnAssigned = OnAssigned,
                    OnDrained = () => _drained = true,
                    OnSettleFailed = OnSettleFailed,
                    Stopping = new ConsumeStop(consumer._stopCts.Token, StillToSettle)
                };
                try
                {
                    // Always read, even while a handler runs, so a lost session is seen at once.
                    await foreach (var delivery in consumer._client.ConsumeSessionAsync(
                        consumer._queueId, _sessionId ?? _options.TargetSessionId, _options.LeaseSeconds, _options.PrefetchCount, _closeCts.Token,
                        sessionIdleTimeoutSeconds: _options.SessionIdleTimeoutSeconds, options: streamOptions))
                    {
                        claimed = true;
                        if (reclaiming.Remove(delivery.LockId, out var message))
                        {
                            await ReclaimedAsync(message, delivery);
                            continue;
                        }

                        worked = true;
                        lock (_gate)
                        {
                            // Once stopping, it's never started: the server returns it.
                            _waiting.AddLast(new Message(delivery));
                            StartNext();
                        }
                    }
                    claimed = worked = true; // drained, or the server is shutting down
                }
                catch (SessionLostException)
                {
                    claimed = true;
                    _lease.Lose("SESSION_LOST");
                }
                catch (Exception)
                {
                    // Nothing to claim, stopping, or the stream broke.
                }

                if (_resumeToken == null || _drained || _lease.LostReason != null || _closeCts.IsCancellationRequested)
                {
                    break;
                }
                OnStreamEnded();

                // A stream that worked is reopened at once, but for a short random delay, so that a gateway's
                // consumers don't all reconnect together when it goes away.
                worked |= Stopwatch.GetElapsedTime(openedAt) >= StreamWorkedAfter;
                var wait = worked ? Random.Shared.NextDouble() * MaxReconnectJitter : TimeSpan.FromSeconds(backoffSeconds);
                backoffSeconds = worked ? 1 : Math.Min(backoffSeconds * 2, MaxReconnectBackoffSeconds);
                try
                {
                    await consumer.DelayAsync(wait, _closeCts.Token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            Task handling;
            lock (_gate)
            {
                _abandoned = true; // start nothing more
                _reconnecting?.Cancel();
                handling = _handling;
            }
            await handling;
            await _lease.DisposeAsync();
            return claimed || _resumeToken != null;
        }

        private void OnAssigned(string sessionId, string resumeToken)
        {
            _sessionId = sessionId;
            _resumeToken = resumeToken;
            lock (_gate)
            {
                _reconnecting?.Cancel();
                _reconnecting = null;
            }
        }

        /// <summary>Leaves the session for the next stream to resume, and gives it up once its lease must have run out.</summary>
        private void OnStreamEnded()
        {
            lock (_gate)
            {
                var now = Stopwatch.GetTimestamp();
                _settled.RemoveAll(m => m.Connected && m.Sent && Stopwatch.GetElapsedTime(m.SettledAt, now) > BreakNoticedWithin);
                foreach (var message in _settled.Concat(_waiting))
                {
                    message.Connected = false;
                }
                if (_running != null)
                {
                    _running.Connected = false;
                }

                if (_reconnecting == null)
                {
                    _reconnecting = new CancellationTokenSource();
                    _ = LoseUnlessReconnectedAsync(_reconnecting);
                }
            }
        }

        private async Task LoseUnlessReconnectedAsync(CancellationTokenSource reconnecting)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_options.LeaseSeconds, 1, MaxLeaseSeconds)), reconnecting.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_gate)
            {
                if (_reconnecting == reconnecting)
                {
                    _lease.Lose("STREAM_LOST");
                    _ = _closeCts.CancelAsync();
                }
            }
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
                var held = _running == null ? _waiting : _waiting.Prepend(_running);
                var inDoubt = Math.Max(Window - held.Count() - _settled.Count(m => !m.Sent), 0);
                var sent = _settled.Where(m => m.Sent).TakeLast(inDoubt).ToHashSet();
                _settled.RemoveAll(m => m.Sent && !sent.Contains(m));
                return _settled.Concat(held).ToDictionary(m => m.Delivery.LockId);
            }
        }

        /// <summary>
        /// What the server mustn't return when this consumer stops: the message with a running handler, and ones
        /// whose settlement it may not have received.
        /// </summary>
        private List<string> StillToSettle()
        {
            lock (_gate)
            {
                var ids = _settled.Select(m => m.Delivery.LockId).ToList();
                if (_running != null)
                {
                    ids.Add(_running.Delivery.LockId);
                }
                return ids;
            }
        }

        /// <summary>A message from an earlier stream is on this one: carry on from wherever it had got to.</summary>
        private async Task ReclaimedAsync(Message message, SessionDelivery delivery)
        {
            bool settled;
            lock (_gate)
            {
                message.Delivery = delivery;
                message.Connected = true;
                message.Sent = false;
                settled = message.Settlement != null;
                StartNext();
            }

            if (settled)
            {
                await SendSettlementAsync(message);
                CloseIfDone();
            }
        }

        private void OnSettleFailed(string lockId, DaprMQException error)
        {
            if (error is LockNotFoundException)
            {
                return; // settled already: a settlement is sent again when the first may not have arrived
            }

            // The item stays locked for as long as the session is held, so let the session go: it's then
            // delivered again, in order.
            lock (_gate)
            {
                _abandoned = true;
            }
            CloseIfDone();
        }

        /// <summary>
        /// Starts the next message if no handler is running. One whose stream broke waits to be reclaimed
        /// first, as the session may be gone. Call it holding the gate.
        /// </summary>
        private void StartNext()
        {
            if (_busy || _abandoned || consumer._stopCts.IsCancellationRequested || _lease.LostReason != null
                || _waiting.First is not { Value: { Connected: true } message })
            {
                return;
            }

            _waiting.RemoveFirst();
            _running = message;
            _busy = true;
            _handling = RunHandlerAsync(message, message.Delivery);
        }

        private async Task RunHandlerAsync(Message message, SessionDelivery delivery)
        {
            await Task.Yield(); // run off the stream's reader
            var (settlement, abandon) = await consumer.HandleAsync(delivery, _lease);
            var send = false;
            lock (_gate)
            {
                _running = null;
                _abandoned |= abandon;
                if (settlement != null)
                {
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
                    while (_settled.Count > Window && _settled[0].Sent)
                    {
                        _settled.RemoveAt(0);
                    }
                    send = message.Connected; // otherwise the next stream sends it
                }
            }

            if (send)
            {
                await SendSettlementAsync(message);
            }

            lock (_gate)
            {
                _busy = false;
                StartNext();
            }
            CloseIfDone();
        }

        private async Task SendSettlementAsync(Message message)
        {
            SessionDelivery delivery;
            lock (_gate)
            {
                delivery = message.Delivery;
            }

            try
            {
                await message.Settlement!(delivery);
            }
            catch (Exception)
            {
                return; // the stream broke: the next one sends it
            }

            lock (_gate)
            {
                message.Sent = true;
            }
        }

        /// <summary>
        /// Once stopping, or giving the session up, closes the stream when no handler is running and every
        /// settlement has been sent. Past the drain timeout it no longer waits for a stream to send them on.
        /// </summary>
        private void CloseIfDone()
        {
            lock (_gate)
            {
                if ((_abandoned || consumer._stopCts.IsCancellationRequested) && !_busy
                    && (consumer._handlerCts.IsCancellationRequested || _settled.TrueForAll(m => m.Sent)))
                {
                    _ = _closeCts.CancelAsync();
                }
            }
        }
    }

    /// <summary>
    /// Runs the handler. Returns how to settle the message (null to leave it: it returns, or has returned, with
    /// the session), and whether to give the session up. Never throws.
    /// </summary>
    private async Task<(Func<SessionDelivery, Task>? Settlement, bool Abandon)> HandleAsync(SessionDelivery delivery, LockLossToken lease)
    {
        static Task DeadLetter(SessionDelivery d) => d.DeadLetterAsync(CancellationToken.None);

        var context = new SessionMessageContext(_queueId, delivery.SessionId, delivery.LockId, delivery.Text, delivery.Bytes, delivery.Priority,
            delivery.ExpiryAt, delivery.ExpiryTtlSeconds, delivery.OriginalExpiryTtlSeconds)
        {
            ApplicationProperties = delivery.ApplicationProperties,
            ObjectClaimToken = delivery.ObjectClaimToken,
            PayloadSize = delivery.PayloadSize,
            PayloadIsText = delivery.PayloadIsText,
            ContentType = delivery.ContentType,
            LostReason = () => lease.LostReason,
            Opener = delivery.OpenPayloadAsync
        };
        try
        {
            await _handler(context, lease.Token);
        }
        catch (Exception)
        {
            if (_stopCts.IsCancellationRequested || lease.LostReason != null)
            {
                return (null, true);
            }

            return _options.OnHandlerException switch
            {
                SessionHandlerFailureAction.AbandonSession => (null, true),
                SessionHandlerFailureAction.Both => (DeadLetter, true),
                SessionHandlerFailureAction.NackMessage => (d => d.NackAsync(CancellationToken.None), false),
                _ => (DeadLetter, false)
            };
        }

        return lease.LostReason != null ? (null, true) : (d => d.AckAsync(CancellationToken.None), false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _externalCancellationRegistration.Dispose();
        _stopCts.Dispose();
        _handlerCts.Dispose();
    }
}
