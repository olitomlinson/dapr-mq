using DaprMQ.ApiServer.Constants;
using DaprMQ.ApiServer.Filters;
using DaprMQ.ApiServer.Models;
using DaprMQ.ApiServer.Services;
using DaprMQ.Interfaces;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;

namespace DaprMQ.ApiServer.Controllers;

/// <summary>
/// publish-stream: one item whose payload is the raw request body, of any content type, up to
/// DAPRMQ_OBJECT_MAX_BYTES, fanned out to every subscriber. The item's other fields travel as headers.
/// </summary>
public partial class TopicController
{
    /// <summary>
    /// Publish one item whose payload is the request body. JSON no larger than the inline limit is stored
    /// inline; anything else streams once to the Binary Store as a Shared blob under the topic's prefix.
    /// </summary>
    [HttpPost("{topicId}/publish-stream")]
    [DisableFormValueBinding]
    public async Task<IActionResult> PublishStream(
        string topicId,
        [FromHeader(Name = HeaderNames.Priority)] int priority = 1,
        [FromHeader(Name = HeaderNames.IdempotencyKey)] string? idempotency_key = null,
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

            if (Request.Headers.ContainsKey(HeaderNames.SessionId))
            {
                return BadRequest(new ApiErrorResponse("Topic publish has no sessions"));
            }
            if (priority < 0)
            {
                return BadRequest(new ApiErrorResponse("Priority must be non-negative"));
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

            // Stamped once, here, as on publish: every subscriber's copy expires at the same moment.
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
                stored = await _payloads.StoreSharedStreamAsync(OwnerId(topicId), Request.Body, Request.ContentType, Request.ContentLength, item.ExpiryAt, cancellationToken);
            }
            // A body Kestrel refuses is the client's fault, not DaprMQ unavailable: it keeps its own status.
            catch (Exception ex) when (ex is not ObjectTooLargeException and not ObjectStoreFullException and not BadHttpRequestException)
            {
                throw new ActorCallException(DeliveryOutcome.NotDelivered, ex);
            }

            return await PublishItemsAsync(topicId, [item with { PayloadBase64 = stored.PayloadBase64, ContentType = stored.ContentType, Blob = stored.Blob }], [deliver_at]);
        }
        catch (ActorCallException ex)
        {
            _logger.LogWarning(ex, "Error stream-publishing to topic {TopicId}", topicId);
            return new DeliveryFailureResult(ex);
        }
        catch (RequestTooLargeException ex)
        {
            _logger.LogWarning("Refused a publish to topic {TopicId}: {Reason}", topicId, ex.Message);
            return StatusCode(413, new ApiErrorResponse(ex.Message, ErrorCode: SaveLimit.ErrorCode));
        }
        catch (ObjectTooLargeException ex)
        {
            _logger.LogWarning(ex, "A streamed payload for topic {TopicId} is too large", topicId);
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
            _logger.LogWarning(ex, "Object store full while stream-publishing to topic {TopicId}", topicId);
            return StatusCode(507, new ApiErrorResponse("The object store is full"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error stream-publishing to topic {TopicId}", topicId);
            return StatusCode(500, new ApiErrorResponse($"Internal error: {ex.Message}"));
        }
    }

    private ObjectResult PayloadTooLarge() =>
        StatusCode(413, new ApiErrorResponse($"The payload is larger than {_payloads.ObjectMaxBytes} bytes"));
}
