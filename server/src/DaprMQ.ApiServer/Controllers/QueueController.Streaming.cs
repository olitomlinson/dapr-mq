using System.Globalization;
using Dapr.Actors;
using DaprMQ.ApiServer.Constants;
using DaprMQ.ApiServer.Filters;
using DaprMQ.ApiServer.Models;
using DaprMQ.ApiServer.Services;
using DaprMQ.Interfaces;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace DaprMQ.ApiServer.Controllers;

/// <summary>
/// enqueue-stream and dequeue-stream: one item whose payload is the raw request or response body,
/// of any content type, up to DAPRMQ_OBJECT_MAX_BYTES. The item's other fields travel as headers.
/// </summary>
public partial class QueueController
{
    /// <summary>
    /// Enqueue one item whose payload is the request body. JSON no larger than the inline limit is
    /// stored inline; anything else streams to the Binary Store without being buffered.
    /// </summary>
    [HttpPost("{queueId}/enqueue-stream")]
    [DisableFormValueBinding]
    public async Task<IActionResult> EnqueueStream(
        string queueId,
        [FromHeader(Name = HeaderNames.Priority)] int priority = 1,
        [FromHeader(Name = HeaderNames.IdempotencyKey)] string? idempotency_key = null,
        [FromHeader(Name = HeaderNames.SessionId)] string? session_id = null,
        [FromHeader(Name = HeaderNames.DeliverAt)] DateTimeOffset? deliver_at = null,
        [FromHeader(Name = HeaderNames.ExpiryTtlSeconds)] int? expiry_ttl_seconds = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            // Refused before the body is read, so a client sending Expect: 100-continue sends none of it.
            if (Request.ContentLength > _payloads.ObjectMaxBytes)
            {
                return PayloadTooLarge();
            }
            // Kestrel counts a chunked body's framing against its limit, so a chunked payload just under the
            // cap would be refused. The cap is applied to the payload itself as it is read (CappedStream).
            if (HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            {
                limit.MaxRequestBodySize = null;
            }

            if (priority < 0)
            {
                return BadRequest(new ApiErrorResponse("Priority must be non-negative"));
            }
            if (!IsValidSessionId(session_id, out var sessionError))
            {
                return BadRequest(new ApiErrorResponse(sessionError!));
            }
            if (_expiryStamper.Validate(expiry_ttl_seconds) is string expiryError)
            {
                return BadRequest(new ApiErrorResponse(expiryError));
            }
            var (properties, headerError) = ApplicationPropertyHeaders.Read(Request.Headers);
            if ((headerError ?? ApplicationPropertiesValidator.Validate(properties, _propertiesConfig)) is string propertiesError)
            {
                return BadRequest(new ApiErrorResponse(propertiesError));
            }
            if (Request.ContentType is { Length: > TypedPayloadValidator.MaxContentTypeLength })
            {
                return BadRequest(new ApiErrorResponse($"Content-Type must be at most {TypedPayloadValidator.MaxContentTypeLength} characters", ErrorCode: "VALIDATION_ERROR"));
            }

            var item = _expiryStamper.Stamp(new EnqueueItem
            {
                Priority = priority,
                IdempotencyKey = idempotency_key,
                ApplicationProperties = properties
            }, expiry_ttl_seconds, deliver_at);

            StoredPayload stored;
            try
            {
                stored = await _payloads.StoreStreamAsync(queueId, Request.Body, Request.ContentType, Request.ContentLength, item.ExpiryAt, cancellationToken);
            }
            // A body Kestrel refuses is the client's fault, not DaprMQ unavailable: it keeps its own status.
            catch (Exception ex) when (ex is not ObjectTooLargeException and not ObjectStoreFullException and not BadHttpRequestException)
            {
                throw new ActorCallException(DeliveryOutcome.NotDelivered, ex);
            }

            List<EnqueueItem> items = [item with { PayloadBase64 = stored.PayloadBase64, ContentType = stored.ContentType, Blob = stored.Blob }];
            if (_expiryStamper.IsFuture(deliver_at))
            {
                return await ScheduleItemsAsync(queueId, session_id, items, [deliver_at]);
            }
            return await EnqueueItemsAsync(queueId, TargetActorIds.Resolve(queueId, session_id), items);
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, "Error stream-enqueuing to queue {QueueId}", queueId);
            return new DeliveryFailureResult(ex);
        }
        catch (RequestTooLargeException ex)
        {
            _logger.LogWarning("Refused an enqueue to queue {QueueId}: {Reason}", queueId, ex.Message);
            return StatusCode(413, new ApiErrorResponse(ex.Message, ErrorCode: SaveLimit.ErrorCode));
        }
        catch (ObjectTooLargeException ex)
        {
            _logger.LogWarning(ex, "A streamed payload for queue {QueueId} is too large", queueId);
            return PayloadTooLarge();
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode == 413)
        {
            return PayloadTooLarge();
        }
        catch (BadHttpRequestException ex)
        {
            return StatusCode(ex.StatusCode, new ApiErrorResponse(ex.Message));
        }
        catch (ObjectStoreFullException ex)
        {
            _logger.LogWarning(ex, "Object store full while stream-enqueuing to queue {QueueId}", queueId);
            return StatusCode(507, new ApiErrorResponse("The object store is full"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stream-enqueuing to queue {QueueId}", queueId);
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }

    private ObjectResult PayloadTooLarge() =>
        StatusCode(413, new ApiErrorResponse($"The payload is larger than {_payloads.ObjectMaxBytes} bytes"));

    /// <summary>
    /// Dequeue one item and return its payload as the response body, however large, with its content
    /// type. The item's other fields are response headers: daprmq-priority, and when locked daprmq-lock-id,
    /// daprmq-lock-expires-at and daprmq-delivery-count (1 on a first delivery).
    /// </summary>
    [HttpPost("{queueId}/dequeue-stream")]
    public async Task<IActionResult> DequeueStream(
        string queueId,
        [FromHeader(Name = HeaderNames.RequireAck)] bool require_ack = false,
        [FromHeader(Name = HeaderNames.TtlSeconds)] int ttl_seconds = 30,
        [FromHeader(Name = HeaderNames.AllowCompetingConsumers)] bool allow_competing_consumers = false,
        [FromHeader(Name = HeaderNames.LeaseId)] string? lease_id = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var actorId = new ActorId(queueId);
            ITypedPayload delivered;
            if (require_ack)
            {
                var (refusal, result) = await CallDequeueLockedAsync(actorId, ttl_seconds, 1, allow_competing_consumers, lease_id);
                if (refusal != null)
                {
                    return refusal;
                }
                var item = result.Items[0];
                delivered = item;
                SetItemHeaders(item.Priority, item.ExpiryAt, item.ApplicationProperties);
                Response.Headers[HeaderNames.LockId] = item.LockId;
                Response.Headers[HeaderNames.LockExpiresAt] = item.LockExpiresAt.ToString(CultureInfo.InvariantCulture);
                Response.Headers[HeaderNames.DeliveryCount] = (item.DeliveryCount + 1).ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                var (refusal, result) = await CallDequeueAsync(actorId, 1, lease_id);
                if (refusal != null)
                {
                    return refusal;
                }
                var item = result.Items[0];
                delivered = item;
                SetItemHeaders(item.Priority, item.ExpiryAt, item.ApplicationProperties);
            }

            // The raw bytes, whatever the form: inline text as UTF-8, inline base64 decoded, or the blob.
            if (delivered.Blob is not { } blob)
            {
                return File(delivered.Bytes(), delivered.MediaType());
            }
            var stream = await _payloads.OpenAsync(blob, cancellationToken);
            Response.ContentLength = blob.Size;
            return File(stream, delivered.MediaType());
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, "Error stream-dequeuing from queue {QueueId}", queueId);
            return new DeliveryFailureResult(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stream-dequeuing from queue {QueueId}", queueId);
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }

    private void SetItemHeaders(int priority, double? expiryAt, IReadOnlyDictionary<string, string>? properties)
    {
        ApplicationPropertyHeaders.Write(Response.Headers, properties);
        Response.Headers[HeaderNames.Priority] = priority.ToString(CultureInfo.InvariantCulture);
        if (expiryAt is double at)
        {
            Response.Headers[HeaderNames.ExpiryAt] = at.ToString(CultureInfo.InvariantCulture);
        }
    }
}
