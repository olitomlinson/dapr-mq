using System.Text.Json.Serialization;
using System.Text.Json;
using Dapr.Actors;
using Dapr.Actors.Runtime;
using Microsoft.Extensions.Logging;
using DaprMQ.Interfaces;
using System.Net.Http.Json;

namespace DaprMQ;

/// <summary>
/// HTTP sink actor state containing HTTP endpoint configuration and polling parameters.
/// </summary>
public record HttpSinkActorState
{
    public required string Url { get; init; }
    public required string QueueActorId { get; init; }
    public required int MaxConcurrency { get; init; }
    public required int LockTtlSeconds { get; init; }
    public int CurrentIntervalSeconds { get; init; } = 1;
}

/// <summary>
/// HttpSinkActor - Delivers messages to external HTTP endpoints using pull-based polling.
/// </summary>
public class HttpSinkActor : DaprMQActor, IHttpSinkActor, IRemindable
{
    private readonly IQueueActorInvoker _queueActorInvoker;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ICatalogRegistrar _catalogRegistrar;
    internal const string StateKey = "sink-state";
    private const string ReminderName = "sink-poll";

    private readonly IPayloadStore _payloads;

    public HttpSinkActor(ActorHost host, IQueueActorInvoker actorInvoker, IHttpClientFactory httpClientFactory, ICatalogRegistrar catalogRegistrar,
        IPayloadStore? payloads = null, SidecarRestarts? restarts = null) : base(host, restarts)
    {
        _payloads = payloads ?? PassThroughPayloadStore.Instance;
        _queueActorInvoker = actorInvoker ?? throw new ArgumentNullException(nameof(actorInvoker));
        _httpClientFactory = httpClientFactory ?? throw new ArgumentNullException(nameof(httpClientFactory));
        _catalogRegistrar = catalogRegistrar ?? throw new ArgumentNullException(nameof(catalogRegistrar));
    }

    /// <summary>
    /// Initialize the HTTP sink with configuration and register polling reminder.
    /// </summary>
    public async Task InitializeHttpSink(InitializeHttpSinkRequest request)
    {
        if (request == null)
        {
            throw new ArgumentNullException(nameof(request));
        }

        if (string.IsNullOrWhiteSpace(request.Url))
        {
            throw new ArgumentException("URL cannot be empty", nameof(request));
        }

        var state = new HttpSinkActorState
        {
            Url = request.Url,
            QueueActorId = request.QueueActorId,
            MaxConcurrency = request.MaxConcurrency,
            LockTtlSeconds = request.LockTtlSeconds,
            CurrentIntervalSeconds = 1  // Start with fast polling
        };

        await StateManager.SetStateAsync(StateKey, state);
        await StateManager.SaveStateAsync();

        _catalogRegistrar.Register(new CatalogEntry
        {
            Id = Id.GetId(),
            Kind = CatalogEntryKind.Sink,
            ParentId = request.QueueActorId,
            RegisteredAt = DateTimeOffset.UtcNow
        });

        // Register reminder for periodic polling (starting at 1s for dynamic polling)
        await RegisterReminderAsync(
            ReminderName,
            null,
            TimeSpan.Zero,  // Start immediately
            TimeSpan.FromSeconds(1));

        Logger.LogInformation(
            "HttpSinkActor {ActorId} initialized with URL: {Url}, dynamic polling starting at 1s",
            Id.GetId(), request.Url);
    }

    /// <summary>
    /// Uninitialize the HTTP sink, unregister reminder, and clear state.
    /// </summary>
    public async Task UninitializeHttpSink()
    {
        try
        {
            await UnregisterReminderAsync(ReminderName);
        }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "HttpSinkActor {ActorId} failed to unregister reminder (may not exist)", Id.GetId());
        }

        await StateManager.RemoveStateAsync(StateKey);
        await StateManager.SaveStateAsync();

        Logger.LogInformation("HttpSinkActor {ActorId} uninitialized", Id.GetId());
    }

    /// <summary>
    /// Reminder callback - triggers polling and delivery.
    /// </summary>
    public async Task ReceiveReminderAsync(string reminderName, byte[] state, TimeSpan dueTime, TimeSpan period)
    {
        if (reminderName == ReminderName)
        {
            await PollAndDeliver();
        }
    }

    /// <summary>
    /// Poll the queue and deliver items to the configured HTTP endpoint.
    /// </summary>
    private async Task PollAndDeliver()
    {
        try
        {
            var state = await StateManager.GetStateAsync<HttpSinkActorState>(StateKey);

            // Call DequeueLocked on QueueActor
            var dequeueRequest = new DequeueLockedRequest
            {
                Count = 100,  // Request up to 100 items per poll
                MaxConcurrency = state.MaxConcurrency,  // But respect total lock limit
                TtlSeconds = state.LockTtlSeconds,
                AllowCompetingConsumers = true
            };

            // ExpiredMore: that turn only removed expired items, so call again now rather than wait
            // for the next poll. Each call is its own atomic turn on the queue.
            DequeueLockedResponse dequeueResult;
            do
            {
                dequeueResult = await _queueActorInvoker.InvokeMethodAsync<DequeueLockedRequest, DequeueLockedResponse>(
                    new ActorId(state.QueueActorId),
                    "DequeueLocked",
                    dequeueRequest);
            } while (dequeueResult.ExpiredMore);

            int nextInterval;

            if (dequeueResult.Items.Count == 0)
            {
                if (dequeueResult.MaxConcurrencyReached)
                {
                    Logger.LogDebug("HttpSinkActor {ActorId} poll: max concurrency reached", Id.GetId());
                    // MaxConcurrency reached: increase interval but cap at 4s
                    nextInterval = Math.Min(state.CurrentIntervalSeconds * 2, 4);
                }
                else
                {
                    Logger.LogDebug("HttpSinkActor {ActorId} poll: no items available", Id.GetId());
                    // Empty queue: increase interval, cap at 60s
                    nextInterval = Math.Min(state.CurrentIntervalSeconds * 2, 60);
                }

                await UpdatePollingInterval(state, nextInterval);
                return;
            }

            Logger.LogInformation("HttpSinkActor {ActorId} polled {Count} items", Id.GetId(), dequeueResult.Items.Count);

            // Items found: reset to fast polling (1s)
            nextInterval = 1;
            await UpdatePollingInterval(state, nextInterval);

            // HTTP POST to configured URL
            var httpClient = _httpClientFactory.CreateClient();
            httpClient.Timeout = TimeSpan.FromSeconds(30);

            // Each item goes in the form it was sent (payload or payloadBase64), with its content type and metadata. A payload over the delivery
            // cap goes as a claim token instead, which the endpoint redeems via GET /object/{token}:
            // sending it here would put every large payload in a batch into one POST. A missing blob
            // fails the poll, and the items come back when their locks expire.
            var result = new List<SinkItem>(dequeueResult.Items.Count);
            foreach (var item in dequeueResult.Items)
            {
                var payload = await _payloads.DeliverAsync(state.QueueActorId, item);
                result.Add(new SinkItem(
                    payload.Payload,
                    payload.PayloadBase64,
                    item.Priority,
                    item.LockId,
                    item.LockExpiresAt,
                    item.ExpiryAt,
                    item.ExpiryTtlSeconds,
                    item.OriginalExpiryTtlSeconds,
                    payload.ObjectClaimToken,
                    payload.PayloadSize,
                    payload.ContentType,
                    item.ApplicationProperties,
                    payload.PayloadIsText));
            }

            var response = await httpClient.PostAsync(state.Url, JsonContent.Create(result));

            if (response.StatusCode == System.Net.HttpStatusCode.OK)
            {
                // 200 OK confirms the endpoint received the delivery payload, so every item in
                // the batch is acknowledged immediately - including blob-reference items. The
                // blob itself is not at risk: the backstop reap TTL (scheduled on Acknowledge)
                // gives the endpoint a window to fetch the object via GET /object/{token} before
                // the reaper deletes it, and a successful download extends that window further.
                Logger.LogInformation(
                    "HttpSinkActor {ActorId} received 200 OK, acknowledging {Count} locks",
                    Id.GetId(), dequeueResult.Items.Count);

                foreach (var item in dequeueResult.Items)
                {
                    try
                    {
                        var ackRequest = new AcknowledgeRequest { LockId = item.LockId };
                        await _queueActorInvoker.InvokeMethodAsync<AcknowledgeRequest, AcknowledgeResponse>(
                            new ActorId(state.QueueActorId),
                            "Acknowledge",
                            ackRequest);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning(ex, "HttpSinkActor {ActorId} failed to acknowledge lock {LockId}",
                            Id.GetId(), item.LockId);
                    }
                }
            }
            else if (response.StatusCode == System.Net.HttpStatusCode.Accepted)
            {
                // 202 Accepted - Endpoint will handle acknowledgement
                Logger.LogInformation("HttpSinkActor {ActorId} received 202 Accepted, endpoint will handle acks",
                    Id.GetId());
            }
            else
            {
                // Other status codes - failure, locks will expire and requeue
                Logger.LogError("HttpSinkActor {ActorId} HTTP delivery failed with status {StatusCode}",
                    Id.GetId(), response.StatusCode);
            }
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "HttpSinkActor {ActorId} error during poll and deliver", Id.GetId());
        }
    }

    /// <summary>
    /// Update polling interval if changed, re-registering the reminder with new period.
    /// </summary>
    private async Task UpdatePollingInterval(HttpSinkActorState currentState, int nextInterval)
    {
        if (nextInterval != currentState.CurrentIntervalSeconds)
        {
            var updatedState = currentState with { CurrentIntervalSeconds = nextInterval };
            await StateManager.SetStateAsync(StateKey, updatedState);
            await StateManager.SaveStateAsync();

            // Re-register reminder with new interval (overwrites existing)
            await RegisterReminderAsync(
                ReminderName,
                null,
                TimeSpan.FromSeconds(nextInterval),
                TimeSpan.FromSeconds(nextInterval));

            Logger.LogDebug("HttpSinkActor {ActorId} updated polling interval: {OldInterval}s → {NewInterval}s",
                Id.GetId(), currentState.CurrentIntervalSeconds, nextInterval);
        }
    }
}

/// <summary>One item of an HTTP sink's POST body, in the same shape as an HTTP dequeue's item.</summary>
internal sealed record SinkItem(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Payload,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? PayloadBase64,
    int Priority,
    string LockId,
    double LockExpiresAt,
    double? ExpiryAt,
    int? ExpiryTtlSeconds,
    int? OriginalExpiryTtlSeconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObjectClaimToken,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? PayloadSize,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ContentType,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<string, string>? ApplicationProperties,
    // With a claim token: whether the payload was sent as text (payload) rather than bytes.
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? PayloadIsText = null);
