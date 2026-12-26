using Dapr.Actors;
using Microsoft.AspNetCore.Mvc;
using DaprMQ.Interfaces;
using DaprMQ.ApiServer.Constants;
using DaprMQ.ApiServer.Models;
using DaprMQ.ApiServer.Services;

namespace DaprMQ.ApiServer.Controllers;

[ApiController]
[Route("topic")]
public partial class TopicController : ControllerBase
{
    private readonly ILogger<TopicController> _logger;
    private readonly ITopicActorInvoker _actorInvoker;
    private readonly MessageExpiryStamper _expiryStamper;
    private readonly IScheduleActorInvoker _scheduleActorInvoker;
    private readonly IPayloadStore _payloads;
    private readonly ApplicationPropertiesConfig _propertiesConfig;

    public TopicController(ILogger<TopicController> logger, ITopicActorInvoker actorInvoker, MessageExpiryStamper expiryStamper, IScheduleActorInvoker scheduleActorInvoker, IPayloadStore payloads,
        ApplicationPropertiesConfig? propertiesConfig = null)
    {
        _propertiesConfig = propertiesConfig ?? new ApplicationPropertiesConfig();
        _logger = logger;
        _actorInvoker = actorInvoker;
        _expiryStamper = expiryStamper;
        _scheduleActorInvoker = scheduleActorInvoker;
        _payloads = payloads;
    }

    /// <summary>
    /// Publish items to a topic. Async accept - relay to subscribers happens out of band.
    /// </summary>
    [HttpPost("{topicId}/publish")]
    public async Task<IActionResult> Publish(string topicId, [FromBody] ApiPublishRequest request)
    {
        try
        {
            if (request.Items == null || request.Items.Count == 0)
            {
                return BadRequest(new ApiErrorResponse("Items array cannot be empty"));
            }

            foreach (var item in request.Items)
            {
                if (_expiryStamper.Validate(item.ExpiryTtlSeconds) is string expiryError)
                {
                    return BadRequest(new ApiErrorResponse(expiryError));
                }

                if (ApplicationPropertiesValidator.Validate(item.ApplicationProperties, _propertiesConfig) is string propertiesError)
                {
                    return BadRequest(new ApiErrorResponse(propertiesError));
                }

                if (TypedPayloadValidator.Validate(item.Payload, item.PayloadBase64, item.ContentType) is string payloadError)
                {
                    return BadRequest(new ApiErrorResponse(payloadError, ErrorCode: "VALIDATION_ERROR"));
                }
            }

            // Stamped once, here: TopicActor passes it to every subscriber unchanged, so every copy
            // expires at the same moment however late a subscriber is reached.
            var actorItems = request.Items.Select(apiItem => _expiryStamper.Stamp(new EnqueueItem
            {
                Payload = apiItem.Payload,
                PayloadBase64 = apiItem.PayloadBase64,
                ContentType = TypedPayload.Normalize(apiItem.ContentType),
                Priority = apiItem.Priority,
                IdempotencyKey = apiItem.IdempotencyKey,
                ApplicationProperties = apiItem.ApplicationProperties is { Count: > 0 } props ? props : null
            }, apiItem.ExpiryTtlSeconds, apiItem.DeliverAt)).ToList();

            return await PublishItemsAsync(topicId, actorItems, request.Items.Select(i => i.DeliverAt).ToList());
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error publishing to topic {topicId}");
            return new DeliveryFailureResult(ex);
        }
        catch (RequestTooLargeException ex)
        {
            _logger.LogWarning("Refused a publish to topic {TopicId}: {Reason}", topicId, ex.Message);
            return StatusCode(413, new ApiErrorResponse(ex.Message, ErrorCode: SaveLimit.ErrorCode));
        }
        catch (ObjectTooLargeException ex)
        {
            _logger.LogWarning(ex, "A payload for topic {TopicId} is larger than the object store accepts", topicId);
            return StatusCode(413, new ApiErrorResponse("A payload is larger than the object store accepts"));
        }
        catch (ObjectStoreFullException ex)
        {
            _logger.LogWarning(ex, "Object store full while publishing to topic {TopicId}", topicId);
            return StatusCode(507, new ApiErrorResponse("The object store is full"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error publishing to topic {topicId}");
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }

    /// <summary>
    /// Publishes the items, or schedules them all when any has a future deliverAt. Large payloads are
    /// uploaded once, as Shared blobs: every subscriber's copy references the same blob, so settling one
    /// copy leaves it and only its deletion at expiry removes it. Items already stored pass through.
    /// </summary>
    private async Task<IActionResult> PublishItemsAsync(string topicId, List<EnqueueItem> actorItems, List<DateTimeOffset?> deliverAts)
    {
        var ownerId = OwnerId(topicId);
        if (deliverAts.Any(_expiryStamper.IsFuture))
        {
            var scheduled = await OffloadedEnqueue.RunAsync(_payloads, ownerId, actorItems,
                stored => _scheduleActorInvoker.InvokeMethodAsync<ScheduleRequest, ScheduleResponse>(
                    new ActorId(ScheduleActorIds.ForTopic(topicId)),
                    ActorMethodNames.Schedule,
                    new ScheduleRequest
                    {
                        Items = stored.Select((item, i) => new ScheduleItem { Item = item, DeliverAt = QueueController.ToUnixSeconds(deliverAts[i]) }).ToList()
                    }),
                r => OffloadedEnqueue.Unkept(r, actorItems.Count),
                shared: true);

            if (!scheduled.Success)
            {
                DeliveryFailures.ThrowIfNotPerformed(scheduled.ErrorCode, scheduled.ErrorMessage);
                return BadRequest(new ApiErrorResponse(scheduled.ErrorMessage ?? "Failed to schedule"));
            }

            // The topic hasn't received the items yet, so there is no publish id or sequence.
            return StatusCode(202, new ApiScheduledPublishResponse(true, scheduled.ScheduleIds));
        }

        var result = await OffloadedEnqueue.RunAsync(_payloads, ownerId, actorItems,
            stored => _actorInvoker.InvokeMethodAsync<PublishRequest, PublishResponse>(
                new ActorId(topicId),
                ActorMethodNames.Publish,
                new PublishRequest { Items = stored }),
            r => OffloadedEnqueue.Unkept(r, actorItems.Count),
            shared: true);

        if (!result.Accepted)
        {
            return BadRequest(new ApiErrorResponse(result.ErrorMessage ?? "Failed to publish"));
        }

        return StatusCode(202, new ApiPublishResponse(result.Accepted, result.PublishId, result.Sequence));
    }

    /// <summary>The owner a topic's shared blobs are stored under.</summary>
    private static string OwnerId(string topicId) => $"topic:{topicId}";

    /// <summary>Cancel a scheduled publish before it is delivered.</summary>
    [HttpDelete("{topicId}/scheduled/{scheduleId}")]
    public async Task<IActionResult> CancelScheduled(string topicId, string scheduleId)
    {
        try
        {
            // Topic schedule ids never carry a session.
            if (!ScheduleId.TryParse(scheduleId, out var parsed) || parsed.SessionId != null)
            {
                return BadRequest(new ApiErrorResponse("Malformed scheduleId"));
            }

            var result = await _scheduleActorInvoker.InvokeMethodAsync<CancelScheduledRequest, CancelScheduledResponse>(
                new ActorId(ScheduleActorIds.ForTopic(topicId)),
                ActorMethodNames.CancelScheduled,
                new CancelScheduledRequest { ScheduleId = scheduleId });

            return QueueController.ToCancelResult(result);
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, "Error cancelling scheduled publish {ScheduleId} on topic {TopicId}", scheduleId, topicId);
            return new DeliveryFailureResult(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error cancelling scheduled publish {ScheduleId} on topic {TopicId}", scheduleId, topicId);
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }

    /// <summary>
    /// Register a subscriber on a topic. The subscriber is provisioned its own QueueActor,
    /// reachable via the returned QueueActorId using the existing queue Dequeue/DequeueLocked API.
    /// </summary>
    [HttpPost("{topicId}/subscribers/{subscriberId}")]
    public async Task<IActionResult> Subscribe(string topicId, string subscriberId, [FromBody] ApiSubscribeRequest? request)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(subscriberId))
            {
                return BadRequest(new ApiErrorResponse("subscriberId cannot be empty"));
            }

            TopicHttpSinkConfig? httpSinkConfig = null;
            if (request?.HttpSink != null)
            {
                var httpSink = request.HttpSink;

                if (string.IsNullOrWhiteSpace(httpSink.Url) || !Uri.TryCreate(httpSink.Url, UriKind.Absolute, out _))
                {
                    return BadRequest(new ApiErrorResponse("httpSink.url must be a valid absolute URI"));
                }

                if (httpSink.MaxConcurrency < 1 || httpSink.MaxConcurrency > 100)
                {
                    return BadRequest(new ApiErrorResponse("httpSink.maxConcurrency must be between 1 and 100"));
                }

                if (httpSink.LockTtlSeconds < 1 || httpSink.LockTtlSeconds > 300)
                {
                    return BadRequest(new ApiErrorResponse("httpSink.lockTtlSeconds must be between 1 and 300"));
                }

                httpSinkConfig = new TopicHttpSinkConfig
                {
                    Url = httpSink.Url,
                    MaxConcurrency = httpSink.MaxConcurrency,
                    LockTtlSeconds = httpSink.LockTtlSeconds
                };
            }

            var result = await _actorInvoker.InvokeMethodAsync<SubscribeRequest, SubscribeResponse>(
                new ActorId(topicId),
                ActorMethodNames.Subscribe,
                new SubscribeRequest { SubscriberId = subscriberId, HttpSink = httpSinkConfig, DedupEnabled = request?.DedupEnabled });

            if (!result.Success)
            {
                if (result.ErrorCode == "SUBSCRIBER_EXISTS")
                {
                    return Conflict(new ApiErrorResponse(result.ErrorMessage ?? "Subscriber already exists"));
                }

                return BadRequest(new ApiErrorResponse(result.ErrorMessage ?? "Failed to subscribe"));
            }

            return StatusCode(201, new ApiSubscribeResponse(result.Success, result.QueueActorId));
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error subscribing {subscriberId} to topic {topicId}");
            return new DeliveryFailureResult(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error subscribing {subscriberId} to topic {topicId}");
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }

    /// <summary>
    /// Unsubscribe from a topic. Does not delete the subscriber's provisioned QueueActor state.
    /// </summary>
    [HttpDelete("{topicId}/subscribers/{subscriberId}")]
    public async Task<IActionResult> Unsubscribe(string topicId, string subscriberId)
    {
        try
        {
            var result = await _actorInvoker.InvokeMethodAsync<UnsubscribeRequest, UnsubscribeResponse>(
                new ActorId(topicId),
                ActorMethodNames.Unsubscribe,
                new UnsubscribeRequest { SubscriberId = subscriberId });

            if (!result.Success)
            {
                if (result.ErrorCode == "SUBSCRIBER_NOT_FOUND")
                {
                    return NotFound(new ApiErrorResponse(result.ErrorMessage ?? "Subscriber not found"));
                }

                return BadRequest(new ApiErrorResponse(result.ErrorMessage ?? "Failed to unsubscribe"));
            }

            return Ok(new ApiUnsubscribeResponse(result.Success));
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error unsubscribing {subscriberId} from topic {topicId}");
            return new DeliveryFailureResult(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error unsubscribing {subscriberId} from topic {topicId}");
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }

    /// <summary>
    /// List a topic's current subscribers.
    /// </summary>
    [HttpGet("{topicId}/subscribers")]
    public async Task<IActionResult> ListSubscribers(string topicId)
    {
        try
        {
            var result = await _actorInvoker.InvokeMethodAsync<ListSubscribersResponse>(
                new ActorId(topicId),
                ActorMethodNames.ListSubscribers);

            return Ok(new ApiListSubscribersResponse(result.SubscriberIds));
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error listing subscribers for topic {topicId}");
            return new DeliveryFailureResult(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error listing subscribers for topic {topicId}");
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }

    /// <summary>
    /// Read a publish's relay status - an observability aid for in-flight relay, not a
    /// permanent audit log. 404 once the publish's items have been fully delivered and reaped.
    /// </summary>
    [HttpGet("{topicId}/publish/{publishId}")]
    public async Task<IActionResult> GetPublishStatus(string topicId, string publishId)
    {
        try
        {
            var result = await _actorInvoker.InvokeMethodAsync<GetPublishStatusRequest, PublishStatusResponse>(
                new ActorId(topicId),
                ActorMethodNames.GetPublishStatus,
                new GetPublishStatusRequest { PublishId = publishId });

            if (!result.Found)
            {
                return NotFound(new ApiErrorResponse("Publish not found"));
            }

            return Ok(new ApiPublishStatusResponse(result.Complete, result.TargetSubscriberIds, result.DeliveredSubscriberIds));
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error reading publish status for topic {topicId}");
            return new DeliveryFailureResult(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error reading publish status for topic {topicId}");
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }

    /// <summary>
    /// Manually reset a subscriber's circuit breaker - the only way out of a blacklist.
    /// </summary>
    [HttpPost("{topicId}/subscribers/{subscriberId}/reset-circuit-breaker")]
    public async Task<IActionResult> ResetCircuitBreaker(string topicId, string subscriberId)
    {
        try
        {
            var result = await _actorInvoker.InvokeMethodAsync<ResetCircuitBreakerRequest, ResetCircuitBreakerResponse>(
                new ActorId(topicId),
                ActorMethodNames.ResetCircuitBreaker,
                new ResetCircuitBreakerRequest { SubscriberId = subscriberId });

            if (!result.Success)
            {
                if (result.ErrorCode == "SUBSCRIBER_NOT_FOUND")
                {
                    return NotFound(new ApiErrorResponse(result.ErrorMessage ?? "Subscriber not found"));
                }

                return BadRequest(new ApiErrorResponse(result.ErrorMessage ?? "Failed to reset circuit breaker"));
            }

            return Ok(new ApiResetCircuitBreakerResponse(result.Success));
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error resetting circuit breaker for {subscriberId} on topic {topicId}");
            return new DeliveryFailureResult(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error resetting circuit breaker for {subscriberId} on topic {topicId}");
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }

    /// <summary>
    /// Read a subscriber's circuit breaker status. 404 when the subscriber is healthy (no
    /// breaker state currently recorded).
    /// </summary>
    [HttpGet("{topicId}/subscribers/{subscriberId}/circuit-breaker")]
    public async Task<IActionResult> GetCircuitBreakerStatus(string topicId, string subscriberId)
    {
        try
        {
            var result = await _actorInvoker.InvokeMethodAsync<GetCircuitBreakerStatusRequest, CircuitBreakerStatusResponse>(
                new ActorId(topicId),
                ActorMethodNames.GetCircuitBreakerStatus,
                new GetCircuitBreakerStatusRequest { SubscriberId = subscriberId });

            if (!result.Found)
            {
                return NotFound(new ApiErrorResponse("No circuit breaker state for this subscriber"));
            }

            return Ok(new ApiCircuitBreakerStatusResponse(result.ConsecutiveFailures, result.FirstFailureAt, result.NextRetryAt, result.Blacklisted));
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error reading circuit breaker status for {subscriberId} on topic {topicId}");
            return new DeliveryFailureResult(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error reading circuit breaker status for {subscriberId} on topic {topicId}");
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }
}
