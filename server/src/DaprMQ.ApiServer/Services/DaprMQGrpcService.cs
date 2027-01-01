using System.Diagnostics;
using System.Collections.Concurrent;
using System.Threading.Channels;
using Dapr.Actors;
using Google.Protobuf;
using Grpc.Core;
using DaprMQ.ApiServer.Constants;
using DaprMQ.ApiServer.Grpc;
using ActorModels = DaprMQ.Interfaces;

namespace DaprMQ.ApiServer.Services;

/// <summary>
/// gRPC service implementation for DaprMQ operations.
/// Mirrors the HTTP REST API functionality but uses Protocol Buffers and gRPC status codes.
/// </summary>
public class DaprMQGrpcService : Grpc.DaprMQ.DaprMQBase
{
    private readonly ILogger<DaprMQGrpcService> _logger;
    private readonly ActorModels.IQueueActorInvoker _queueActorInvoker;
    private readonly ActorModels.ISessionCoordinatorActorInvoker _sessionCoordinatorActorInvoker;
    private readonly SessionReleaseHandoff? _releaseHandoff;
    private readonly MessageExpiryStamper _expiryStamper;
    private readonly ActorModels.IScheduleActorInvoker? _scheduleActorInvoker;

    /// <summary>
    /// ConsumeSession's fallback wait between polls, when the window is full or the queue is empty.
    /// Overridable so tests can tell an ack-driven refill apart from a timer tick.
    /// </summary>
    internal TimeSpan PollInterval { get; set; } = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// Cap on a Consume stream's wait while its queue stays empty: the wait doubles from
    /// PollInterval up to this, and resets on a delivery. Each idle stream polls its queue actor,
    /// so without this, N idle consumers cost about 5N actor calls a second.
    /// </summary>
    internal TimeSpan MaxIdlePollInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Upper bound on applying one Ack/DeadLetter/Nack frame on a ConsumeSession stream. Settlement runs
    /// on its own token, not the call's: the client was already told the ack succeeded, so the
    /// client going away mid-ack must not abandon it.
    /// </summary>
    internal TimeSpan SettleTimeout { get; set; } = TimeSpan.FromSeconds(10);

    private readonly ActorModels.IPayloadStore _payloads;
    private readonly ApplicationPropertiesConfig _propertiesConfig;
    private readonly CancellationToken _serverStopping;

    public DaprMQGrpcService(
        ILogger<DaprMQGrpcService> logger,
        ActorModels.IQueueActorInvoker queueActorInvoker,
        ActorModels.ISessionCoordinatorActorInvoker sessionCoordinatorActorInvoker,
        SessionReleaseHandoff? releaseHandoff = null,
        MessageExpiryStamper? expiryStamper = null,
        ActorModels.IScheduleActorInvoker? scheduleActorInvoker = null,
        ActorModels.IPayloadStore? payloads = null,
        ApplicationPropertiesConfig? propertiesConfig = null,
        IHostApplicationLifetime? lifetime = null)
    {
        _serverStopping = lifetime?.ApplicationStopping ?? CancellationToken.None;
        _propertiesConfig = propertiesConfig ?? new ApplicationPropertiesConfig();
        _payloads = payloads ?? ActorModels.PassThroughPayloadStore.Instance;
        _logger = logger;
        _queueActorInvoker = queueActorInvoker;
        _sessionCoordinatorActorInvoker = sessionCoordinatorActorInvoker;
        _releaseHandoff = releaseHandoff;
        _expiryStamper = expiryStamper ?? new MessageExpiryStamper(new ActorModels.ExpiryConfig(), TimeProvider.System);
        _scheduleActorInvoker = scheduleActorInvoker;
    }

    public override async Task<EnqueueResponse> Enqueue(EnqueueRequest request, ServerCallContext context)
    {
        try
        {
            // Validate items array
            if (request.Items == null || request.Items.Count == 0)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Items array cannot be empty"));
            }

            if (request.Items.Count > 10000)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Maximum 10000 items per enqueue"));
            }

            // Validate priorities, and that every item targets the same actor - the plain queue or a
            // single session - so the enqueue commits as one transaction or not at all.
            var targetActorId = ActorModels.TargetActorIds.Resolve(request.QueueId, request.Items[0].HasSessionId ? request.Items[0].SessionId : null);
            foreach (var item in request.Items)
            {
                if (item.Priority < 0)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "Priority must be non-negative"));
                }

                if (ActorModels.TargetActorIds.Resolve(request.QueueId, item.HasSessionId ? item.SessionId : null) != targetActorId)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, "All items in one enqueue must have the same sessionId"));
                }

                if (_expiryStamper.Validate(item.HasExpiryTtlSeconds ? item.ExpiryTtlSeconds : null) is string expiryError)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, expiryError));
                }

                if (ApplicationPropertiesValidator.Validate(item.ApplicationProperties, _propertiesConfig) is string propertiesError)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, propertiesError));
                }

                var (text, base64) = FromGrpcPayload(item);
                if (TypedPayloadValidator.Validate(text, base64, item.ContentType) is string payloadError)
                {
                    throw new RpcException(new Status(StatusCode.InvalidArgument, payloadError));
                }
            }

            _logger.LogDebug($"gRPC Enqueue request for queue {request.QueueId} with {request.Items.Count} items");

            var actorItems = request.Items.Select(grpcItem => _expiryStamper.Stamp(new ActorModels.EnqueueItem
            {
                Payload = FromGrpcPayload(grpcItem).Text,
                PayloadBase64 = FromGrpcPayload(grpcItem).Base64,
                ContentType = ActorModels.TypedPayload.Normalize(grpcItem.ContentType),
                Priority = grpcItem.Priority,
                IdempotencyKey = grpcItem.HasIdempotencyKey ? grpcItem.IdempotencyKey : null,
                ApplicationProperties = ToActorProperties(grpcItem.ApplicationProperties)
            }, grpcItem.HasExpiryTtlSeconds ? grpcItem.ExpiryTtlSeconds : null, grpcItem.DeliverAt?.ToDateTimeOffset())).ToList();

            var deliverAt = request.Items.Select(i => i.DeliverAt?.ToDateTimeOffset()).ToList();
            if (deliverAt.Any(_expiryStamper.IsFuture))
            {
                return await ScheduleAsync(request, targetActorId, actorItems, deliverAt, context);
            }

            var result = await OffloadedEnqueue.RunAsync(_payloads, request.QueueId, actorItems,
                stored => _queueActorInvoker.InvokeMethodAsync<ActorModels.EnqueueRequest, ActorModels.EnqueueResponse>(
                    new ActorId(targetActorId),
                    ActorMethodNames.Enqueue,
                    new ActorModels.EnqueueRequest { Items = stored },
                    context.CancellationToken),
                r => OffloadedEnqueue.Unkept(r, actorItems.Count));

            if (!result.Success)
            {
                DeliveryFailures.ThrowIfNotPerformed(result.ErrorCode, result.ErrorMessage);
                throw new RpcException(new Status(StatusCode.Internal, result.ErrorMessage ?? "Failed to enqueue items"));
            }

            return new EnqueueResponse
            {
                Success = true,
                Message = $"Enqueued {result.ItemsEnqueued} items to queue {request.QueueId}",
                ItemsEnqueued = result.ItemsEnqueued,
                ItemsDeduplicated = result.ItemsDeduplicated
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error enqueuing items to queue {request.QueueId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (ActorModels.RequestTooLargeException ex)
        {
            _logger.LogWarning("Refused an enqueue to queue {QueueId}: {Reason}", request.QueueId, ex.Message);
            throw new RpcException(new Status(StatusCode.ResourceExhausted, ex.Message));
        }
        catch (ActorModels.ObjectTooLargeException ex)
        {
            _logger.LogWarning(ex, "A payload for queue {QueueId} is larger than the object store accepts", request.QueueId);
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "A payload is larger than the object store accepts"));
        }
        catch (ActorModels.ObjectStoreFullException ex)
        {
            _logger.LogWarning(ex, "Object store full while enqueuing to queue {QueueId}", request.QueueId);
            throw new RpcException(new Status(StatusCode.ResourceExhausted, "The object store is full"));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error enqueuing items to queue {request.QueueId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    /// <summary>A scheduled enqueue: the whole batch, in one call, to the target's ScheduleActor.</summary>
    private async Task<EnqueueResponse> ScheduleAsync(EnqueueRequest request, string targetActorId, List<ActorModels.EnqueueItem> items,
        List<DateTimeOffset?> deliverAt, ServerCallContext context)
    {
        var sessionId = request.Items[0].HasSessionId ? request.Items[0].SessionId : null;
        var scheduleInvoker = RequireScheduleInvoker();
        var result = await OffloadedEnqueue.RunAsync(_payloads, request.QueueId, items,
            stored => scheduleInvoker.InvokeMethodAsync<ActorModels.ScheduleRequest, ActorModels.ScheduleResponse>(
                new ActorId(ActorModels.ScheduleActorIds.QueuePrefix + targetActorId),
                ActorMethodNames.Schedule,
                new ActorModels.ScheduleRequest
                {
                    SessionId = string.IsNullOrEmpty(sessionId) ? null : sessionId,
                    Items = stored.Select((item, i) => new ActorModels.ScheduleItem { Item = item, DeliverAt = deliverAt[i]?.ToUnixTimeMilliseconds() / 1000.0 }).ToList()
                },
                context.CancellationToken),
            r => OffloadedEnqueue.Unkept(r, items.Count));

        if (!result.Success)
        {
            DeliveryFailures.ThrowIfNotPerformed(result.ErrorCode, result.ErrorMessage);
            throw new RpcException(new Status(StatusCode.InvalidArgument, result.ErrorMessage ?? "Failed to schedule items"));
        }

        return new EnqueueResponse
        {
            Success = true,
            Message = $"Scheduled {items.Count} items to queue {request.QueueId}",
            ItemsScheduled = items.Count,
            ScheduleIds = { result.ScheduleIds }
        };
    }

    private ActorModels.IScheduleActorInvoker RequireScheduleInvoker() =>
        _scheduleActorInvoker ?? throw new RpcException(new Status(StatusCode.Unimplemented, "Scheduled delivery is not configured"));

    /// <summary>Size of one ObjectChunk's data.</summary>
    internal const int ObjectChunkBytes = 64 * 1024;

    /// <summary>
    /// Downloads a payload by the claim token a delivery returned for it: the gRPC equivalent of
    /// GET /object/{token}. Verifies the token and streams the blob; never calls a queue actor.
    /// </summary>
    public override async Task GetObject(GetObjectRequest request, IServerStreamWriter<ObjectChunk> responseStream, ServerCallContext context)
    {
        var claimed = await _payloads.OpenClaimAsync(request.ObjectClaimToken, context.CancellationToken);
        switch (claimed.Status)
        {
            case ActorModels.ClaimStatus.Invalid:
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Invalid object claim token"));
            case ActorModels.ClaimStatus.Expired:
                throw new RpcException(new Status(StatusCode.FailedPrecondition, "Object claim token has expired"));
            case ActorModels.ClaimStatus.NotFound:
                throw new RpcException(new Status(StatusCode.NotFound, "Object not found"));
        }

        await using var content = claimed.Content!;
        var buffer = new byte[ObjectChunkBytes];
        var first = true;
        int read;
        while ((read = await content.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, context.CancellationToken)) > 0)
        {
            var chunk = new ObjectChunk { Data = Google.Protobuf.ByteString.CopyFrom(buffer, 0, read) };
            if (first)
            {
                chunk.ContentType = claimed.ContentType ?? string.Empty;
                chunk.Size = claimed.Size ?? 0;
                first = false;
            }
            await responseStream.WriteAsync(chunk);
        }
    }

    public override async Task<CancelScheduledResponse> CancelScheduled(CancelScheduledRequest request, ServerCallContext context)
    {
        if (!ActorModels.ScheduleId.TryParse(request.ScheduleId, out var parsed))
        {
            throw new RpcException(new Status(StatusCode.InvalidArgument, "Malformed schedule_id"));
        }

        try
        {
            var result = await RequireScheduleInvoker().InvokeMethodAsync<ActorModels.CancelScheduledRequest, ActorModels.CancelScheduledResponse>(
                new ActorId(ActorModels.ScheduleActorIds.ForQueue(request.QueueId, parsed.SessionId)),
                ActorMethodNames.CancelScheduled,
                new ActorModels.CancelScheduledRequest { ScheduleId = request.ScheduleId },
                context.CancellationToken);

            if (!result.Success)
            {
                DeliveryFailures.ThrowIfNotPerformed(result.ErrorCode, result.ErrorMessage);
                throw new RpcException(new Status(
                    result.ErrorCode == "SCHEDULE_NOT_FOUND" ? StatusCode.NotFound : StatusCode.Internal,
                    result.ErrorMessage ?? "Failed to cancel"));
            }

            return new CancelScheduledResponse { Success = true };
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, "Error cancelling scheduled item {ScheduleId} on queue {QueueId}", request.ScheduleId, request.QueueId);
            throw DeliveryFailures.ToRpcException(ex);
        }
    }

    public override async Task<DequeueResponse> Dequeue(DequeueRequest request, ServerCallContext context)
    {
        try
        {
            // Count=0 means use default (protobuf default value)
            int count = request.Count > 0 ? request.Count : 1;

            // Validate count is not over max (0 is allowed as default)
            if (request.Count > 1000)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Count must be between 1 and 1000"));
            }

            _logger.LogDebug($"gRPC Dequeue request for queue {request.QueueId}, count={count}");

            var actorId = new ActorId(request.QueueId);

            // ExpiredMore: the turn only removed expired items. Each call is its own atomic turn.
            ActorModels.DequeueResponse result;
            do
            {
                result = await _queueActorInvoker.InvokeMethodAsync<ActorModels.DequeueRequest, ActorModels.DequeueResponse>(
                    actorId,
                    ActorMethodNames.Dequeue,
                    new ActorModels.DequeueRequest { Count = count, LeaseId = request.HasLeaseId ? request.LeaseId : null },
                    context.CancellationToken);
            } while (result.ExpiredMore);

            // Expired items it reached couldn't be dead-lettered, so nothing was dequeued.
            DeliveryFailures.ThrowIfNotPerformed(result.ErrorCode, result.Message);

            if (result.ErrorCode != null)
            {
                var leaseStatusCode = result.ErrorCode switch
                {
                    "SESSION_LEASE_EXPIRED" => StatusCode.FailedPrecondition,
                    _ => StatusCode.InvalidArgument
                };

                throw new RpcException(new Status(leaseStatusCode, result.Message ?? "Invalid session lease"));
            }

            if (result.IsEmpty)
            {
                return new DequeueResponse
                {
                    Empty = new DequeueEmpty { Message = result.Message ?? "Queue is empty" }
                };
            }

            if (result.Locked)
            {
                return new DequeueResponse
                {
                    Locked = new DequeueBlocked
                    {
                        Message = result.Message ?? "Item is locked",
                        LockExpiresAt = result.LockExpiresAt ?? 0
                    }
                };
            }

            // Return items array
            if (result.Items.Count > 0)
            {
                var dequeueSuccess = new DequeueSuccess();
                foreach (var item in result.Items)
                {
                    var payload = await _payloads.DeliverAsync(request.QueueId, item, context.CancellationToken);
                    dequeueSuccess.Payload.Add(ToItemPayload(payload));
                    dequeueSuccess.ObjectClaimToken.Add(payload.ObjectClaimToken ?? string.Empty);
                    dequeueSuccess.PayloadSize.Add(payload.PayloadSize ?? 0);
                    dequeueSuccess.PayloadIsText.Add(payload.PayloadIsText ?? false);
                    dequeueSuccess.ContentType.Add(payload.ContentType);
                    dequeueSuccess.ApplicationProperties.Add(ToGrpcProperties(item.ApplicationProperties));
                    dequeueSuccess.Priority.Add(item.Priority);
                    dequeueSuccess.ExpiryAt.Add(item.ExpiryAt ?? 0);
                    dequeueSuccess.ExpiryTtlSeconds.Add(item.ExpiryTtlSeconds ?? 0);
                    dequeueSuccess.OriginalExpiryTtlSeconds.Add(item.OriginalExpiryTtlSeconds ?? 0);
                }

                return new DequeueResponse
                {
                    Success = dequeueSuccess
                };
            }

            // Should not reach here but handle gracefully
            return new DequeueResponse
            {
                Empty = new DequeueEmpty { Message = "No items available" }
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error dequeuing item from queue {request.QueueId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error dequeuing item from queue {request.QueueId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    public override async Task<DequeueLockedResponse> DequeueLocked(DequeueLockedRequest request, ServerCallContext context)
    {
        try
        {
            // Count=0 means use default (protobuf default value)
            int count = request.Count > 0 ? request.Count : 1;

            // Validate count is not over max (0 is allowed as default)
            if (request.Count > 1000)
            {
                throw new RpcException(new Status(StatusCode.InvalidArgument, "Count must be between 1 and 1000"));
            }

            _logger.LogDebug($"gRPC DequeueLocked request for queue {request.QueueId}, ttl={request.TtlSeconds}s, allow_competing_consumers={request.AllowCompetingConsumers}, count={count}");

            var actorId = new ActorId(request.QueueId);

            // ExpiredMore: the turn only removed expired items. Each call is its own atomic turn.
            ActorModels.DequeueLockedResponse result;
            do
            {
                result = await _queueActorInvoker.InvokeMethodAsync<ActorModels.DequeueLockedRequest, ActorModels.DequeueLockedResponse>(
                    actorId,
                    ActorMethodNames.DequeueLocked,
                    new ActorModels.DequeueLockedRequest
                    {
                        TtlSeconds = request.TtlSeconds > 0 ? request.TtlSeconds : 30,
                        Count = count,
                        AllowCompetingConsumers = request.AllowCompetingConsumers,
                        LeaseId = request.HasLeaseId ? request.LeaseId : null
                    },
                    context.CancellationToken);
            } while (result.ExpiredMore);

            // Expired items it reached couldn't be dead-lettered, so nothing was dequeued.
            DeliveryFailures.ThrowIfNotPerformed(result.ErrorCode, result.Message);

            if (result.ErrorCode != null)
            {
                var leaseStatusCode = result.ErrorCode switch
                {
                    "SESSION_LEASE_EXPIRED" => StatusCode.FailedPrecondition,
                    _ => StatusCode.InvalidArgument
                };

                throw new RpcException(new Status(leaseStatusCode, result.Message ?? "Invalid session lease"));
            }

            if (result.IsEmpty)
            {
                return new DequeueLockedResponse
                {
                    Empty = new DequeueEmpty { Message = result.Message ?? "Queue is empty" }
                };
            }

            // Check if already locked (Locked=true but no items means it was already locked by another consumer)
            if (result.Locked && result.Items.Count == 0)
            {
                return new DequeueLockedResponse
                {
                    Locked = new DequeueBlocked
                    {
                        Message = result.Message ?? "Item is locked",
                        LockExpiresAt = result.LockExpiresAt ?? 0
                    }
                };
            }

            // Success - locks created
            if (result.Items.Count > 0)
            {
                var dequeueSuccess = new DequeueLockedSuccess();
                foreach (var item in result.Items)
                {
                    var payload = await _payloads.DeliverAsync(request.QueueId, item, context.CancellationToken);
                    dequeueSuccess.Payload.Add(ToItemPayload(payload));
                    dequeueSuccess.ObjectClaimToken.Add(payload.ObjectClaimToken ?? string.Empty);
                    dequeueSuccess.PayloadSize.Add(payload.PayloadSize ?? 0);
                    dequeueSuccess.PayloadIsText.Add(payload.PayloadIsText ?? false);
                    dequeueSuccess.ContentType.Add(payload.ContentType);
                    dequeueSuccess.ApplicationProperties.Add(ToGrpcProperties(item.ApplicationProperties));
                    dequeueSuccess.Priority.Add(item.Priority);
                    dequeueSuccess.LockId.Add(item.LockId);
                    dequeueSuccess.LockExpiresAt.Add(item.LockExpiresAt);
                    dequeueSuccess.DeliveryCount.Add(item.DeliveryCount + 1);
                    dequeueSuccess.ExpiryAt.Add(item.ExpiryAt ?? 0);
                    dequeueSuccess.ExpiryTtlSeconds.Add(item.ExpiryTtlSeconds ?? 0);
                    dequeueSuccess.OriginalExpiryTtlSeconds.Add(item.OriginalExpiryTtlSeconds ?? 0);
                }

                return new DequeueLockedResponse
                {
                    Success = dequeueSuccess
                };
            }

            // Should not reach here but handle gracefully
            return new DequeueLockedResponse
            {
                Empty = new DequeueEmpty { Message = "No items available" }
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error dequeuing with ack from queue {request.QueueId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error dequeuing with ack from queue {request.QueueId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    public override async Task<AcknowledgeResponse> Acknowledge(AcknowledgeRequest request, ServerCallContext context)
    {
        try
        {
            _logger.LogDebug($"gRPC Acknowledge request for queue {request.QueueId}, lockId={request.LockId}");

            var actorId = new ActorId(request.QueueId);

            var result = await _queueActorInvoker.InvokeMethodAsync<ActorModels.AcknowledgeRequest, ActorModels.AcknowledgeResponse>(
                actorId,
                ActorMethodNames.Acknowledge,
                new ActorModels.AcknowledgeRequest
                {
                    LockId = request.LockId,
                    LeaseId = request.HasLeaseId ? request.LeaseId : null
                },
                context.CancellationToken);

            if (!result.Success)
            {
                var statusCode = result.ErrorCode switch
                {
                    "LOCK_EXPIRED" or "SESSION_LEASE_EXPIRED" => StatusCode.FailedPrecondition,
                    "LOCK_NOT_FOUND" => StatusCode.NotFound,
                    "INVALID_LOCK_ID" or "INVALID_LEASE_ID" => StatusCode.InvalidArgument,
                    _ => StatusCode.Internal
                };

                throw new RpcException(new Status(statusCode, result.Message));
            }

            return new AcknowledgeResponse
            {
                Success = result.Success,
                Message = result.Message,
                ItemsAcknowledged = result.ItemsAcknowledged,
                ErrorCode = result.ErrorCode ?? ""
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error acknowledging item in queue {request.QueueId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error acknowledging item in queue {request.QueueId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    public override async Task<AcknowledgeBatchResponse> AcknowledgeBatch(AcknowledgeBatchRequest request, ServerCallContext context)
    {
        try
        {
            _logger.LogDebug($"gRPC AcknowledgeBatch request for queue {request.QueueId}, {request.LockIds.Count} lock ids");

            var result = await _queueActorInvoker.InvokeMethodAsync<ActorModels.AcknowledgeBatchRequest, ActorModels.AcknowledgeBatchResponse>(
                new ActorId(request.QueueId),
                ActorMethodNames.AcknowledgeBatch,
                new ActorModels.AcknowledgeBatchRequest
                {
                    LockIds = request.LockIds.ToList(),
                    LeaseId = request.HasLeaseId ? request.LeaseId : null
                },
                context.CancellationToken);

            if (!result.Success)
            {
                var statusCode = result.ErrorCode switch
                {
                    "SESSION_LEASE_EXPIRED" => StatusCode.FailedPrecondition,
                    "VALIDATION_ERROR" or "INVALID_LEASE_ID" => StatusCode.InvalidArgument,
                    _ => StatusCode.Internal
                };

                throw new RpcException(new Status(statusCode, result.Message));
            }

            var response = new AcknowledgeBatchResponse
            {
                Success = result.Success,
                Message = result.Message,
                ItemsAcknowledged = result.ItemsAcknowledged,
                ErrorCode = result.ErrorCode ?? ""
            };
            response.Results.Add(result.Results.Select(r => new AcknowledgeResult { LockId = r.LockId, Outcome = r.Outcome }));
            return response;
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error acknowledging batch in queue {request.QueueId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error acknowledging batch in queue {request.QueueId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    public override async Task<NackResponse> Nack(NackRequest request, ServerCallContext context)
    {
        try
        {
            _logger.LogDebug($"gRPC Nack request for queue {request.QueueId}, lockId={request.LockId}");

            var result = await _queueActorInvoker.InvokeMethodAsync<ActorModels.NackRequest, ActorModels.NackResponse>(
                new ActorId(request.QueueId),
                ActorMethodNames.Nack,
                new ActorModels.NackRequest
                {
                    LockId = request.LockId,
                    LeaseId = request.HasLeaseId ? request.LeaseId : null
                },
                context.CancellationToken);

            if (!result.Success)
            {
                var statusCode = result.ErrorCode switch
                {
                    "LOCK_EXPIRED" or "SESSION_LEASE_EXPIRED" => StatusCode.FailedPrecondition,
                    "LOCK_NOT_FOUND" => StatusCode.NotFound,
                    "INVALID_LOCK_ID" or "INVALID_LEASE_ID" => StatusCode.InvalidArgument,
                    _ => StatusCode.Internal
                };

                throw new RpcException(new Status(statusCode, result.Message));
            }

            return new NackResponse
            {
                Success = result.Success,
                Message = result.Message,
                ErrorCode = result.ErrorCode ?? "",
                DeadLettered = result.DeadLettered,
                DeliveryCount = result.DeliveryCount,
                DlqId = result.DlqId ?? ""
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error nacking item in queue {request.QueueId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error nacking item in queue {request.QueueId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    public override async Task<ExtendLockResponse> ExtendLock(ExtendLockRequest request, ServerCallContext context)
    {
        try
        {
            _logger.LogDebug($"gRPC ExtendLock request for queue {request.QueueId}, lockId={request.LockId}");

            var actorId = new ActorId(request.QueueId);

            var result = await _queueActorInvoker.InvokeMethodAsync<ActorModels.ExtendLockRequest, ActorModels.ExtendLockResponse>(
                actorId,
                ActorMethodNames.ExtendLock,
                new ActorModels.ExtendLockRequest
                {
                    LockId = request.LockId,
                    AdditionalTtlSeconds = request.AdditionalTtlSeconds > 0 ? request.AdditionalTtlSeconds : 30,
                    LeaseId = request.HasLeaseId ? request.LeaseId : null
                },
                context.CancellationToken);

            if (!result.Success)
            {
                var statusCode = result.ErrorCode switch
                {
                    "LOCK_EXPIRED" or "SESSION_LEASE_EXPIRED" => StatusCode.FailedPrecondition,
                    "LOCK_NOT_FOUND" => StatusCode.NotFound,
                    "INVALID_LOCK_ID" or "INVALID_TTL" or "INVALID_LEASE_ID" => StatusCode.InvalidArgument,
                    _ => StatusCode.Internal
                };

                throw new RpcException(new Status(statusCode, result.ErrorMessage ?? "Lock extension failed"));
            }

            return new ExtendLockResponse
            {
                Success = result.Success,
                NewExpiresAt = result.NewExpiresAt,
                ErrorCode = result.ErrorCode ?? "",
                ErrorMessage = result.ErrorMessage ?? ""
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error extending lock in queue {request.QueueId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error extending lock in queue {request.QueueId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    public override async Task<DeadLetterResponse> DeadLetter(DeadLetterRequest request, ServerCallContext context)
    {
        try
        {
            _logger.LogDebug($"gRPC DeadLetter request for queue {request.QueueId}, lockId={request.LockId}");

            var actorId = new ActorId(request.QueueId);

            var result = await _queueActorInvoker.InvokeMethodAsync<ActorModels.DeadLetterRequest, ActorModels.DeadLetterResponse>(
                actorId,
                ActorMethodNames.DeadLetter,
                new ActorModels.DeadLetterRequest
                {
                    LockId = request.LockId,
                    LeaseId = request.HasLeaseId ? request.LeaseId : null
                },
                context.CancellationToken);

            if (result.Status == "ERROR")
            {
                var statusCode = result.ErrorCode switch
                {
                    "LOCK_EXPIRED" or "SESSION_LEASE_EXPIRED" or "DEADLETTER_NOT_ALLOWED" => StatusCode.FailedPrecondition,
                    "LOCK_NOT_FOUND" => StatusCode.NotFound,
                    "INVALID_LOCK_ID" or "INVALID_LEASE_ID" => StatusCode.InvalidArgument,
                    _ => StatusCode.Internal
                };

                throw new RpcException(new Status(statusCode, result.Message ?? "Failed to move item to dead letter queue"));
            }

            return new DeadLetterResponse
            {
                Success = new DeadLetterSuccess
                {
                    DlqId = result.DlqId ?? ""
                }
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error moving item to dead letter queue in {request.QueueId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error moving item to dead letter queue in {request.QueueId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    public override async Task<AcceptSessionResponse> AcceptSession(AcceptSessionRequest request, ServerCallContext context)
    {
        try
        {
            var sessionId = request.HasSessionId ? request.SessionId : null;
            _logger.LogDebug($"gRPC AcceptSession request for queue {request.QueueId}, sessionId={sessionId ?? "<any>"}");

            var leaseSeconds = request.LeaseSeconds > 0 ? request.LeaseSeconds : 30;

            var result = await _sessionCoordinatorActorInvoker.InvokeMethodAsync<ActorModels.AcceptSessionRequest, ActorModels.AcceptSessionResponse>(
                new ActorId(request.QueueId),
                ActorMethodNames.AcceptSession,
                new ActorModels.AcceptSessionRequest { SessionId = sessionId, LeaseSeconds = leaseSeconds },
                context.CancellationToken);

            if (!result.Success)
            {
                var statusCode = result.ErrorCode switch
                {
                    "SESSION_NOT_FOUND" or "NO_SESSIONS_AVAILABLE" => StatusCode.NotFound,
                    "SESSION_LOCKED" => StatusCode.FailedPrecondition,
                    "SESSION_ACTOR_UNAVAILABLE" => StatusCode.Unavailable,
                    _ => StatusCode.Internal
                };

                throw new RpcException(new Status(statusCode, result.ErrorMessage ?? "Failed to accept session"));
            }

            return new AcceptSessionResponse
            {
                SessionId = result.SessionId!,
                LeaseId = result.LeaseId!,
                LeaseExpiresAt = result.LeaseExpiresAt!.Value
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error accepting session for queue {request.QueueId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error accepting session for queue {request.QueueId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    public override async Task<RenewSessionLeaseResponse> RenewSessionLease(RenewSessionLeaseRequest request, ServerCallContext context)
    {
        try
        {
            _logger.LogDebug($"gRPC RenewSessionLease request for queue {request.QueueId}, sessionId={request.SessionId}");

            var result = await _sessionCoordinatorActorInvoker.InvokeMethodAsync<ActorModels.RenewSessionLeaseRequest, ActorModels.RenewSessionLeaseResponse>(
                new ActorId(request.QueueId),
                ActorMethodNames.RenewSessionLease,
                new ActorModels.RenewSessionLeaseRequest
                {
                    SessionId = request.SessionId,
                    LeaseId = request.LeaseId,
                    AdditionalSeconds = request.AdditionalSeconds > 0 ? request.AdditionalSeconds : 30
                },
                context.CancellationToken);

            if (!result.Success)
            {
                var statusCode = result.ErrorCode switch
                {
                    "SESSION_LEASE_EXPIRED" => StatusCode.FailedPrecondition,
                    "INVALID_LEASE_ID" => StatusCode.InvalidArgument,
                    "SESSION_ACTOR_UNAVAILABLE" => StatusCode.Unavailable,
                    _ => StatusCode.Internal
                };

                throw new RpcException(new Status(statusCode, result.ErrorMessage ?? "Failed to renew session lease"));
            }

            return new RenewSessionLeaseResponse
            {
                NewExpiresAt = result.NewExpiresAt
            };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error renewing session lease for queue {request.QueueId}, session {request.SessionId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error renewing session lease for queue {request.QueueId}, session {request.SessionId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    public override async Task<ReleaseSessionResponse> ReleaseSession(ReleaseSessionRequest request, ServerCallContext context)
    {
        try
        {
            _logger.LogDebug($"gRPC ReleaseSession request for queue {request.QueueId}, sessionId={request.SessionId}");

            var result = await _sessionCoordinatorActorInvoker.InvokeMethodAsync<ActorModels.ReleaseSessionRequest, ActorModels.ReleaseSessionResponse>(
                new ActorId(request.QueueId),
                ActorMethodNames.ReleaseSession,
                new ActorModels.ReleaseSessionRequest { SessionId = request.SessionId, LeaseId = request.LeaseId },
                context.CancellationToken);

            if (!result.Success)
            {
                var statusCode = result.ErrorCode switch
                {
                    "INVALID_LEASE_ID" => StatusCode.InvalidArgument,
                    _ => StatusCode.Internal
                };

                throw new RpcException(new Status(statusCode, result.ErrorMessage ?? "Failed to release session"));
            }

            return new ReleaseSessionResponse { Success = true };
        }
        catch (RpcException)
        {
            throw;
        }
        catch (ActorModels.ActorCallException ex)
        {
            _logger.LogWarning(ex, $"Error releasing session for queue {request.QueueId}, session {request.SessionId}");
            throw DeliveryFailures.ToRpcException(ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, $"Error releasing session for queue {request.QueueId}, session {request.SessionId}");
            throw new RpcException(new Status(StatusCode.Internal, $"Internal error: {ex.Message}"));
        }
    }

    /// <summary>
    /// Managed consume loop for exactly one session: claims it (any-available or targeted), or resumes it
    /// from an earlier stream, delivers its items, accepts Ack/DeadLetter/Nack frames, and renews the lease
    /// on its own schedule for as long as the stream stays open - no client heartbeat needed. The client
    /// closing the stream releases the session at once. If the stream breaks, or this server is shutting
    /// down, the lease is left to run so that the client can resume the session on another stream. One
    /// stream = one session - see plan §2.4.1 for why multiplexing many sessions over one stream was
    /// rejected in favor of one stream per session over a shared gRPC channel.
    /// </summary>
    public override async Task ConsumeSession(
        IAsyncStreamReader<ConsumeSessionRequest> requestStream,
        IServerStreamWriter<ConsumeSessionResponse> responseStream,
        ServerCallContext context)
    {
        if (_serverStopping.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "This server is shutting down"));
        }

        // The reader and the poll loop both write, and gRPC forbids overlapping writes on one stream.
        using var writeLock = new SemaphoreSlim(1, 1);
        async Task WriteAsync(ConsumeSessionResponse response)
        {
            await writeLock.WaitAsync();
            try
            {
                await responseStream.WriteAsync(response);
            }
            finally
            {
                writeLock.Release();
            }
        }

        static ConsumeSessionResponse Error(string code, string? message, string lockId = "") =>
            new() { Error = new SessionError { ErrorCode = code, Message = message ?? string.Empty, LockId = lockId } };

        static ConsumeSessionResponse Lost(string message) => new() { SessionLost = new SessionLost { Message = message } };

        if (!await requestStream.MoveNext(context.CancellationToken) ||
            requestStream.Current.PayloadCase != ConsumeSessionRequest.PayloadOneofCase.Start)
        {
            await WriteAsync(Error("INVALID_ARGUMENT", "First message on a ConsumeSession stream must be Start"));
            return;
        }

        var start = requestStream.Current.Start;
        var requestedSessionId = start.HasSessionId ? start.SessionId : null;
        var resuming = start.ResumeToken.Length > 0;
        if (resuming && string.IsNullOrEmpty(requestedSessionId))
        {
            await WriteAsync(Error("INVALID_ARGUMENT", "resume_token needs the session_id it was assigned with"));
            return;
        }
        if (start.HeldLockIds.Count > MaxSettleBatchSize || start.HeldLockIds.Any(string.IsNullOrWhiteSpace))
        {
            await WriteAsync(Error("INVALID_ARGUMENT", $"held_lock_ids takes at most {MaxSettleBatchSize} lock ids, none empty"));
            return;
        }

        var leaseSeconds = Math.Clamp(start.LeaseSeconds > 0 ? start.LeaseSeconds : 30, 1, 300);
        var prefetchCount = Math.Clamp(start.PrefetchCount > 0 ? start.PrefetchCount : 1, 1, 1000);
        var sessionIdleTimeoutSeconds = start.SessionIdleTimeoutSeconds > 0 ? start.SessionIdleTimeoutSeconds : leaseSeconds;

        _logger.LogDebug($"gRPC ConsumeSession request for queue {start.QueueId}, sessionId={requestedSessionId ?? "<any>"}, resuming={resuming}");

        ActorModels.AcceptSessionResponse acceptResult;
        if (resuming)
        {
            acceptResult = await ResumeSessionAsync(start, leaseSeconds, context.CancellationToken);
        }
        else
        {
            // A drained stream's lease parked on this gateway is ended by the same turn as this claim.
            var parked = requestedSessionId == null ? _releaseHandoff?.TryTake(start.QueueId) : null;
            acceptResult = parked != null
                ? await ReleaseAndAcceptAsync(parked, leaseSeconds, context.CancellationToken)
                : await _sessionCoordinatorActorInvoker.InvokeMethodAsync<ActorModels.AcceptSessionRequest, ActorModels.AcceptSessionResponse>(
                    new ActorId(start.QueueId),
                    ActorMethodNames.AcceptSession,
                    new ActorModels.AcceptSessionRequest { SessionId = requestedSessionId, LeaseSeconds = leaseSeconds },
                    context.CancellationToken);
        }

        if (!acceptResult.Success)
        {
            await WriteAsync(resuming
                ? Lost(acceptResult.ErrorMessage ?? "Failed to resume session")
                : Error(acceptResult.ErrorCode ?? "UNKNOWN", acceptResult.ErrorMessage ?? "Failed to accept session"));
            return;
        }

        var sessionId = acceptResult.SessionId!;
        var leaseId = acceptResult.LeaseId!;
        var sessionActorId = new ActorId(ActorModels.TargetActorIds.Resolve(start.QueueId, sessionId));

        // Each renewal adds the time that has passed, so the lease always ends one lease length after the
        // last renewal: that's how long the session waits if its consumer has crashed.
        var leaseStart = Stopwatch.GetTimestamp();
        var renewIntervalSeconds = Math.Max(1, leaseSeconds / 2.0);
        var renewAt = renewIntervalSeconds;
        var renewedSeconds = 0;

        // Items dequeued and not yet settled, and whether each was written to the client.
        var outstanding = new ConcurrentDictionary<string, bool>(start.HeldLockIds.Distinct().Select(id => KeyValuePair.Create(id, true)));

        var closedByClient = false;
        var lost = false;
        var drained = false;
        string? settleUnreachable = null;

        // Either side shutting down: nothing more is dequeued, but the lease is renewed and settles applied
        // until the client closes the stream.
        HashSet<string>? runningAtStop = null; // the client is stopping, with handlers running these
        var stopHandled = false;
        var draining = false;

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);

        // Released when acks drain the window to half full, so the poll loop refills while the
        // client still has messages in hand instead of waiting out PollInterval.
        using var refillSignal = new SemaphoreSlim(0, 1);
        var refillThreshold = prefetchCount / 2;
        void Settled(string lockId)
        {
            if (outstanding.TryRemove(lockId, out _) && outstanding.Count == refillThreshold && refillSignal.CurrentCount == 0)
            {
                try
                {
                    refillSignal.Release();
                }
                catch (SemaphoreFullException)
                {
                    // Already signalled - a rare double release is harmless.
                }
            }
        }

        // Reads frames from the client for the life of the stream. Cancels the shared token when the
        // client closes its send side (natural end, no exception) or when the poll loop below cancels
        // first (a lost lease) - either way, the other side unwinds promptly.
        var readerTask = Task.Run(async () =>
        {
            try
            {
                while (await requestStream.MoveNext(cts.Token))
                {
                    var req = requestStream.Current;
                    if (req.PayloadCase == ConsumeSessionRequest.PayloadOneofCase.Stopping)
                    {
                        Volatile.Write(ref runningAtStop, req.Stopping.RunningLockIds.ToHashSet());
                        continue;
                    }

                    var lockId = req.PayloadCase switch
                    {
                        ConsumeSessionRequest.PayloadOneofCase.Ack => req.Ack.LockId,
                        ConsumeSessionRequest.PayloadOneofCase.Nack => req.Nack.LockId,
                        ConsumeSessionRequest.PayloadOneofCase.DeadLetter => req.DeadLetter.LockId,
                        _ => null
                    };
                    if (lockId == null)
                    {
                        continue;
                    }

                    using var settleCts = new CancellationTokenSource(SettleTimeout);
                    string? errorCode;
                    string? message;
                    try
                    {
                        (errorCode, message) = await SettleSessionItemAsync(sessionActorId, leaseId, req, lockId, settleCts.Token);
                    }
                    catch (Exception ex)
                    {
                        // It may or may not have been applied. Ending the stream has the client resume the
                        // session and send it again; the lock would otherwise be held for as long as the lease.
                        settleUnreachable = DescribeSettleFailure(ex, settleCts, $"{req.PayloadCase} of lock {lockId}");
                        _logger.LogWarning(ex, "Settle failed on session {SessionId}: {Reason}", sessionId, settleUnreachable);
                        return;
                    }

                    // Surface a rejected settlement rather than letting it look like success.
                    if (errorCode != null)
                    {
                        _logger.LogWarning("{Operation} rejected for lock {LockId} on session {SessionId}: {ErrorCode} {Message}",
                            req.PayloadCase, lockId, sessionId, errorCode, message);
                        await WriteAsync(Error(errorCode, message, lockId));
                    }

                    // A nacked item is back at the head of the session, so the poll loop redelivers it.
                    Settled(lockId);
                }
                closedByClient = true; // a connection that breaks throws instead
            }
            catch (OperationCanceledException)
            {
                // Expected on cancellation from either side.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error reading ConsumeSession request stream for session {SessionId}", sessionId);
            }
            finally
            {
                cts.Cancel();
            }
        });

        // Returns why the lease is lost, or null. A failure to reach the actors is retried while the lease lasts.
        async Task<string?> RenewIfDueAsync()
        {
            var elapsed = Stopwatch.GetElapsedTime(leaseStart).TotalSeconds;
            if (elapsed < renewAt)
            {
                return null;
            }

            var additionalSeconds = (int)Math.Ceiling(elapsed) - renewedSeconds;
            string? failure;
            try
            {
                var renewResult = await _sessionCoordinatorActorInvoker.InvokeMethodAsync<ActorModels.RenewSessionLeaseRequest, ActorModels.RenewSessionLeaseResponse>(
                    new ActorId(start.QueueId),
                    ActorMethodNames.RenewSessionLease,
                    new ActorModels.RenewSessionLeaseRequest { SessionId = sessionId, LeaseId = leaseId, AdditionalSeconds = additionalSeconds },
                    cts.Token);
                if (renewResult.Success)
                {
                    renewedSeconds += additionalSeconds;
                    renewAt = elapsed + renewIntervalSeconds;
                    return null;
                }

                failure = renewResult.ErrorMessage ?? "Failed to renew session lease";
                if (renewResult.ErrorCode != "SESSION_ACTOR_UNAVAILABLE")
                {
                    return failure;
                }
            }
            catch (Exception ex) when (!cts.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Failed to renew the lease on session {SessionId}", sessionId);
                failure = "Failed to renew session lease";
            }

            return Stopwatch.GetElapsedTime(leaseStart).TotalSeconds >= renewedSeconds + leaseSeconds ? failure : null;
        }

        double? emptySince = null;

        try
        {
            await WriteAsync(new ConsumeSessionResponse
            {
                SessionAssigned = new SessionAssigned
                {
                    SessionId = sessionId,
                    LeaseExpiresAt = acceptResult.LeaseExpiresAt!.Value,
                    ResumeToken = resuming ? start.ResumeToken : leaseId
                }
            });

            while (true)
            {
                cts.Token.ThrowIfCancellationRequested();

                if (await RenewIfDueAsync() is { } lostReason)
                {
                    lost = true;
                    await WriteAsync(Lost(lostReason));
                    break;
                }

                var running = Volatile.Read(ref runningAtStop);
                if (running != null || _serverStopping.IsCancellationRequested)
                {
                    if (running != null && !stopHandled)
                    {
                        stopHandled = true;
                        await ReturnItemsAsync(sessionActorId, leaseId, outstanding.Keys
                            .Where(id => !running.Contains(id) && outstanding.TryRemove(id, out _)).Select(id => (id, true)).ToList());
                    }
                    if (_serverStopping.IsCancellationRequested && !draining)
                    {
                        draining = true;
                        await WriteAsync(new ConsumeSessionResponse { Draining = new ConsumeSessionDraining() });
                    }
                    await Task.Delay(PollInterval, cts.Token);
                    continue;
                }

                var capacity = prefetchCount - outstanding.Count;
                var windowFull = capacity <= 0;
                if (!windowFull)
                {
                    ActorModels.DequeueLockedResponse dequeueResult;
                    try
                    {
                        dequeueResult = await _queueActorInvoker.InvokeMethodAsync<ActorModels.DequeueLockedRequest, ActorModels.DequeueLockedResponse>(
                            sessionActorId,
                            ActorMethodNames.DequeueLocked,
                            new ActorModels.DequeueLockedRequest
                            {
                                Count = capacity,
                                TtlSeconds = leaseSeconds,
                                LeaseId = leaseId,
                                AllowCompetingConsumers = true
                            },
                            cts.Token);
                    }
                    catch (Exception ex) when (!cts.IsCancellationRequested)
                    {
                        // A worker gap: keep the stream and its session, and try again shortly.
                        _logger.LogWarning(ex, "Dequeue failed on ConsumeSession stream for session {SessionId}", sessionId);
                        await Task.Delay(PollInterval, cts.Token);
                        continue;
                    }

                    // Expired items couldn't be dead-lettered; nothing was dequeued. Try again shortly.
                    if (dequeueResult.ErrorCode == DeliveryFailures.UnavailableCode)
                    {
                        await Task.Delay(PollInterval, cts.Token);
                        continue;
                    }

                    if (dequeueResult.ErrorCode != null)
                    {
                        lost = true;
                        await WriteAsync(Lost(dequeueResult.Message ?? "Session lease lost"));
                        break;
                    }

                    // The turn only removed expired items; the session isn't idle, so call again now.
                    if (dequeueResult.ExpiredMore)
                    {
                        continue;
                    }

                    if (dequeueResult.Items.Count > 0)
                    {
                        emptySince = null;
                        // All of them before any is written, so a stream that ends part-way still accounts for the rest.
                        foreach (var item in dequeueResult.Items)
                        {
                            outstanding[item.LockId] = false;
                        }
                        foreach (var item in dequeueResult.Items)
                        {
                            var payload = await _payloads.DeliverAsync(start.QueueId, item, context.CancellationToken);
                            var delivered = new SessionDelivered
                            {
                                LockId = item.LockId,
                                ObjectClaimToken = payload.ObjectClaimToken ?? string.Empty,
                                PayloadSize = payload.PayloadSize ?? 0,
                                PayloadIsText = payload.PayloadIsText ?? false,
                                ContentType = payload.ContentType,
                                Priority = item.Priority,
                                LockExpiresAt = item.LockExpiresAt
                            };
                            if (payload.Payload != null) delivered.Payload = payload.Payload;
                            else if (payload.PayloadBase64 != null) delivered.PayloadRaw = ByteString.FromBase64(payload.PayloadBase64);
                            if (item.ExpiryAt is double expiryAt) delivered.ExpiryAt = expiryAt;
                            if (item.ExpiryTtlSeconds is int expiryTtlSeconds) delivered.ExpiryTtlSeconds = expiryTtlSeconds;
                            if (item.OriginalExpiryTtlSeconds is int originalExpiryTtlSeconds) delivered.OriginalExpiryTtlSeconds = originalExpiryTtlSeconds;
                            CopyProperties(item.ApplicationProperties, delivered.ApplicationProperties);
                            await WriteAsync(new ConsumeSessionResponse { Delivered = delivered });
                            outstanding.TryUpdate(item.LockId, true, false); // unless it's settled already
                        }

                        continue;
                    }
                }

                // Idle-drain: no message and nothing in flight for sessionIdleTimeoutSeconds -
                // release the session and end the stream (not an error) rather than holding it,
                // and its lease, indefinitely. Mirrors Azure Service Bus's
                // ServiceBusSessionProcessorOptions.SessionIdleTimeout.
                if (outstanding.IsEmpty)
                {
                    double now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    emptySince ??= now;
                    if (now - emptySince >= sessionIdleTimeoutSeconds)
                    {
                        drained = true;
                        await WriteAsync(new ConsumeSessionResponse
                        {
                            SessionDrained = new SessionDrained { SessionId = sessionId }
                        });
                        break;
                    }
                }
                else
                {
                    emptySince = null;
                }

                // Window full: wake early once acks half-drain it. Queue empty: an ack isn't a
                // reason to look for new messages, so wait out the poll interval.
                if (windowFull)
                {
                    await refillSignal.WaitAsync(PollInterval, cts.Token);
                }
                else
                {
                    await Task.Delay(PollInterval, cts.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client closed the stream, or the call was cancelled.
        }
        finally
        {
            cts.Cancel();
            try
            {
                await readerTask;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error awaiting ConsumeSession reader task for session {SessionId}", sessionId);
            }

            // Items the client was never sent go back now, uncounted.
            if (!lost)
            {
                await ReturnItemsAsync(sessionActorId, leaseId, outstanding.Where(o => !o.Value).Select(o => (o.Key, true)).ToList());
            }

            if (lost || drained || (closedByClient && !draining))
            {
                // A drained any-available stream's consumer opens its next stream straight away, so its
                // lease waits briefly for that stream's claim (see SessionReleaseHandoff).
                if (!(drained && requestedSessionId == null && _releaseHandoff?.Park(start.QueueId, sessionId, leaseId) == true))
                {
                    await ReleaseQuietlyAsync(start.QueueId, sessionId, leaseId);
                }
            }
            // Otherwise the stream broke, or this server is draining: the client has until the lease runs
            // out to resume the session on another stream.
        }

        if (settleUnreachable != null)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, settleUnreachable));
        }
    }

    /// <summary>
    /// Resumes a session claimed on an earlier stream. A session that can't be reached now may still be
    /// this client's, so that is Unavailable, to be tried again, rather than a lost session.
    /// </summary>
    private async Task<ActorModels.AcceptSessionResponse> ResumeSessionAsync(ConsumeSessionStart start, int leaseSeconds, CancellationToken cancellationToken)
    {
        ActorModels.AcceptSessionResponse result;
        try
        {
            result = await _sessionCoordinatorActorInvoker.InvokeMethodAsync<ActorModels.ResumeSessionRequest, ActorModels.AcceptSessionResponse>(
                new ActorId(start.QueueId),
                ActorMethodNames.ResumeSession,
                new ActorModels.ResumeSessionRequest
                {
                    SessionId = start.SessionId,
                    ResumeToken = start.ResumeToken,
                    LeaseSeconds = leaseSeconds,
                    HeldLockIds = [.. start.HeldLockIds]
                },
                cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Failed to resume session {SessionId}", start.SessionId);
            throw new RpcException(new Status(StatusCode.Unavailable, "Failed to resume session"));
        }

        return result.ErrorCode == "SESSION_ACTOR_UNAVAILABLE"
            ? throw new RpcException(new Status(StatusCode.Unavailable, result.ErrorMessage ?? "Failed to resume session"))
            : result;
    }

    /// <summary>Applies one settle frame. Returns the error code and message when the actor rejects it, or nulls on success.</summary>
    private async Task<(string? ErrorCode, string? Message)> SettleSessionItemAsync(
        ActorId actorId, string leaseId, ConsumeSessionRequest req, string lockId, CancellationToken cancellationToken)
    {
        switch (req.PayloadCase)
        {
            case ConsumeSessionRequest.PayloadOneofCase.Ack:
                var ack = await _queueActorInvoker.InvokeMethodAsync<ActorModels.AcknowledgeRequest, ActorModels.AcknowledgeResponse>(
                    actorId, ActorMethodNames.Acknowledge, new ActorModels.AcknowledgeRequest { LockId = lockId, LeaseId = leaseId }, cancellationToken);
                return ack.Success ? (null, null) : (ack.ErrorCode ?? "ACK_FAILED", ack.Message ?? "Failed to acknowledge message");

            case ConsumeSessionRequest.PayloadOneofCase.Nack:
                var nack = await _queueActorInvoker.InvokeMethodAsync<ActorModels.NackRequest, ActorModels.NackResponse>(
                    actorId, ActorMethodNames.Nack, new ActorModels.NackRequest { LockId = lockId, LeaseId = leaseId }, cancellationToken);
                return nack.Success ? (null, null) : (nack.ErrorCode ?? "NACK_FAILED", nack.Message ?? "Failed to nack message");

            default:
                var dlq = await _queueActorInvoker.InvokeMethodAsync<ActorModels.DeadLetterRequest, ActorModels.DeadLetterResponse>(
                    actorId, ActorMethodNames.DeadLetter, new ActorModels.DeadLetterRequest { LockId = lockId, LeaseId = leaseId }, cancellationToken);
                return dlq.Status == "SUCCESS" ? (null, null) : (dlq.ErrorCode ?? "DEAD_LETTER_FAILED", dlq.Message ?? "Failed to dead-letter message");
        }
    }

    /// <summary>
    /// Nacks items a stream no longer holds, best-effort. Undelivered: no handler had the item, so its return
    /// isn't counted as a delivery. leaseId is null on a plain queue.
    /// </summary>
    private Task ReturnItemsAsync(ActorId actorId, string? leaseId, IEnumerable<(string LockId, bool Undelivered)> locks) =>
        Task.WhenAll(locks.Select(async l =>
        {
            using var settleCts = new CancellationTokenSource(SettleTimeout);
            try
            {
                await _queueActorInvoker.InvokeMethodAsync<ActorModels.NackRequest, ActorModels.NackResponse>(
                    actorId, ActorMethodNames.Nack, new ActorModels.NackRequest { LockId = l.LockId, LeaseId = leaseId, Undelivered = l.Undelivered }, settleCts.Token);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to nack lock {LockId} on {ActorId}: {Reason}",
                    l.LockId, actorId, DescribeSettleFailure(ex, settleCts, $"Nack of lock {l.LockId}"));
            }
        }));

    private async Task<ActorModels.AcceptSessionResponse> ReleaseAndAcceptAsync(
        SessionReleaseHandoff.ParkedRelease parked, int leaseSeconds, CancellationToken cancellationToken)
    {
        ActorModels.ReleaseAndAcceptSessionResponse result;
        try
        {
            result = await _sessionCoordinatorActorInvoker.InvokeMethodAsync<ActorModels.ReleaseAndAcceptSessionRequest, ActorModels.ReleaseAndAcceptSessionResponse>(
                new ActorId(parked.QueueId),
                ActorMethodNames.ReleaseAndAcceptSession,
                new ActorModels.ReleaseAndAcceptSessionRequest { SessionId = parked.SessionId, LeaseId = parked.LeaseId, LeaseSeconds = leaseSeconds },
                cancellationToken);
        }
        catch
        {
            // The release may not have run; a second one is rejected harmlessly if it did.
            await ReleaseQuietlyAsync(parked.QueueId, parked.SessionId, parked.LeaseId);
            throw;
        }

        if (!result.Release.Success)
        {
            _logger.LogWarning("Failed to release drained session {SessionId}: {ErrorCode}", parked.SessionId, result.Release.ErrorCode);
        }
        return result.Accept;
    }

    private async Task ReleaseQuietlyAsync(string queueId, string sessionId, string leaseId)
    {
        try
        {
            await _sessionCoordinatorActorInvoker.InvokeMethodAsync<ActorModels.ReleaseSessionRequest, ActorModels.ReleaseSessionResponse>(
                new ActorId(queueId),
                ActorMethodNames.ReleaseSession,
                new ActorModels.ReleaseSessionRequest { SessionId = sessionId, LeaseId = leaseId },
                CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to release session {SessionId} after ConsumeSession stream ended", sessionId);
        }
    }

    /// <summary>
    /// Managed consume loop for a plain (non-session) queue: keeps up to prefetch_count locked items
    /// delivered, refills as Ack/Nack/DeadLetter frames settle them, and renews the locks of every
    /// delivered-but-unsettled item shortly before each expires (see RenewAt) for as long as the
    /// stream is open, so the client never calls ExtendLock. When the client closes the stream, every item
    /// still outstanding is nacked straight back to its position rather than waiting out its lock. When the
    /// stream breaks, a client that asked to keep its locks reclaims them on its next stream instead.
    /// </summary>
    public override async Task Consume(
        IAsyncStreamReader<ConsumeRequest> requestStream,
        IServerStreamWriter<ConsumeResponse> responseStream,
        ServerCallContext context)
    {
        if (_serverStopping.IsCancellationRequested)
        {
            throw new RpcException(new Status(StatusCode.Unavailable, "This server is shutting down"));
        }

        // The reader and the poll loop both write, and gRPC forbids overlapping writes on one stream.
        using var writeLock = new SemaphoreSlim(1, 1);
        async Task WriteAsync(ConsumeResponse response)
        {
            await writeLock.WaitAsync();
            try
            {
                await responseStream.WriteAsync(response);
            }
            finally
            {
                writeLock.Release();
            }
        }

        static ConsumeResponse Error(string code, string message) =>
            new() { Error = new ConsumeError { ErrorCode = code, Message = message } };

        static ConsumeResponse SettleFailed(string lockId, string code, string? message) =>
            new() { SettleFailed = new ConsumeSettleFailed { LockId = lockId, ErrorCode = code, Message = message ?? string.Empty } };

        if (!await requestStream.MoveNext(context.CancellationToken) ||
            requestStream.Current.PayloadCase != ConsumeRequest.PayloadOneofCase.Start)
        {
            await WriteAsync(Error("INVALID_ARGUMENT", "First message on a Consume stream must be Start"));
            return;
        }

        var start = requestStream.Current.Start;
        if (string.IsNullOrWhiteSpace(start.QueueId))
        {
            await WriteAsync(Error("INVALID_ARGUMENT", "queue_id is required"));
            return;
        }
        if (start.HeldLocks.Count > MaxSettleBatchSize || start.HeldLocks.Any(l => string.IsNullOrWhiteSpace(l.LockId)))
        {
            await WriteAsync(Error("INVALID_ARGUMENT", $"held_locks takes at most {MaxSettleBatchSize} locks, each with a lock_id"));
            return;
        }

        var prefetchCount = Math.Clamp(start.PrefetchCount > 0 ? start.PrefetchCount : 1, 1, 1000);
        var lockTtlSeconds = Math.Clamp(start.LockTtlSeconds > 0 ? start.LockTtlSeconds : 30, 1, 300);
        var renewal = new LockRenewalPolicy(start.LockRenewal == ConsumeLockRenewal.RenewStarted, Math.Max(start.MaxRenewalSeconds, 0));
        var actorId = new ActorId(start.QueueId);

        _logger.LogDebug("gRPC Consume request for queue {QueueId}, prefetch={Prefetch}", start.QueueId, prefetchCount);

        // Locks delivered and not yet settled: renewed while the stream is open (see LockRenewalPolicy).
        // When it ends they're nacked, or left for the client to reclaim. The ones it's reclaiming now
        // from an earlier stream join them, due for renewal at once, which finds any it has lost.
        var outstanding = new ConcurrentDictionary<string, OutstandingLock>();
        foreach (var held in start.HeldLocks)
        {
            outstanding[held.LockId] = OutstandingLock.Reclaimed(held.HasStartedSecondsAgo ? UnixNow() - Math.Max(held.StartedSecondsAgo, 0) : null);
        }
        var closedByClient = false;

        // Either side shutting down: nothing more is dequeued, but locks are renewed and settles applied
        // until the client closes the stream. The poll loop acts on both, so it's done writing deliveries.
        HashSet<string>? runningAtStop = null; // the client is stopping, with handlers running these
        var windingDown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var serverStopping = _serverStopping.Register(() => windingDown.TrySetResult());
        var stopHandled = false;
        var draining = false;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);

        // Released when settles drain the window to half full, so the poll loop refills while the
        // client still has messages in hand (ADR 0001).
        using var refillSignal = new SemaphoreSlim(0, 1);
        var refillThreshold = prefetchCount / 2;
        void SignalRefill()
        {
            if (outstanding.Count <= refillThreshold && refillSignal.CurrentCount == 0)
            {
                try
                {
                    refillSignal.Release();
                }
                catch (SemaphoreFullException)
                {
                    // Already signalled - a rare double release is harmless.
                }
            }
        }

        // Settle frames the reader has accepted, applied by the settler below. Acks that pile up
        // while one batch is in flight go to the actor together in the next AcknowledgeBatch, so a
        // stream isn't capped at one Acknowledge round trip per message.
        var settles = Channel.CreateUnbounded<ConsumeRequest>();

        var readerTask = Task.Run(async () =>
        {
            try
            {
                while (await requestStream.MoveNext(cts.Token))
                {
                    var req = requestStream.Current;
                    if (req.PayloadCase == ConsumeRequest.PayloadOneofCase.Started)
                    {
                        foreach (var startedId in req.Started.LockIds)
                        {
                            if (outstanding.TryGetValue(startedId, out var held))
                            {
                                held.MarkStarted();
                            }
                            else
                            {
                                // It lapsed in the client's buffer, or was never delivered here. As in Service
                                // Bus the handler still runs; settling it will fail.
                                await WriteAsync(SettleFailed(startedId, "LOCK_EXPIRED", "Lock lapsed before its handler started"));
                            }
                        }
                        continue;
                    }

                    if (req.PayloadCase == ConsumeRequest.PayloadOneofCase.Stopping)
                    {
                        Volatile.Write(ref runningAtStop, req.Stopping.RunningLockIds.ToHashSet());
                        windingDown.TrySetResult();
                        continue;
                    }

                    var lockId = req.PayloadCase switch
                    {
                        ConsumeRequest.PayloadOneofCase.Ack => req.Ack.LockId,
                        ConsumeRequest.PayloadOneofCase.Nack => req.Nack.LockId,
                        ConsumeRequest.PayloadOneofCase.DeadLetter => req.DeadLetter.LockId,
                        _ => null
                    };
                    if (lockId == null)
                    {
                        continue;
                    }

                    // Stop renewing before settling, so a renewal can't race the settle. A lock that
                    // isn't outstanding was never delivered here, or its renewal already found it lost.
                    if (!outstanding.TryRemove(lockId, out _))
                    {
                        await WriteAsync(SettleFailed(lockId, "LOCK_NOT_FOUND", "Lock is not outstanding on this stream"));
                        continue;
                    }

                    settles.Writer.TryWrite(req);
                }
                closedByClient = true; // a connection that breaks throws instead
            }
            catch (OperationCanceledException)
            {
                // Expected on cancellation from either side.
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error reading Consume request stream for queue {QueueId}", start.QueueId);
            }
            finally
            {
                settles.Writer.TryComplete();
                cts.Cancel();
            }
        });

        // Runs until the reader completes the channel, not until the call is cancelled: every frame
        // the reader accepted is applied even if the client has gone away.
        var settlerTask = Task.Run(async () =>
        {
            while (await settles.Reader.WaitToReadAsync())
            {
                var batch = new List<ConsumeRequest>();
                while (batch.Count < MaxSettleBatchSize && settles.Reader.TryRead(out var req))
                {
                    batch.Add(req);
                }

                var acks = batch.Where(r => r.PayloadCase == ConsumeRequest.PayloadOneofCase.Ack).Select(r => r.Ack.LockId).ToList();
                if (acks.Count > 0)
                {
                    foreach (var (lockId, errorCode, message) in await AcknowledgeAsync(actorId, acks))
                    {
                        _logger.LogWarning("Ack rejected for lock {LockId} on queue {QueueId}: {ErrorCode} {Message}", lockId, start.QueueId, errorCode, message);
                        await WriteAsync(SettleFailed(lockId, errorCode, message));
                    }
                }

                foreach (var req in batch.Where(r => r.PayloadCase != ConsumeRequest.PayloadOneofCase.Ack))
                {
                    var (errorCode, message) = await SettleAsync(actorId, req);
                    if (errorCode != null)
                    {
                        var lockId = req.PayloadCase == ConsumeRequest.PayloadOneofCase.Nack ? req.Nack.LockId : req.DeadLetter.LockId;
                        _logger.LogWarning("{Operation} rejected for lock {LockId} on queue {QueueId}: {ErrorCode} {Message}",
                            req.PayloadCase, lockId, start.QueueId, errorCode, message);
                        await WriteAsync(SettleFailed(lockId, errorCode, message));
                    }
                }

                SignalRefill();
            }
        });

        var idleWait = PollInterval;
        try
        {
            while (true)
            {
                cts.Token.ThrowIfCancellationRequested();

                foreach (var (lockId, reason) in await RenewDueLocksAsync(actorId, outstanding, renewal, lockTtlSeconds, cts.Token))
                {
                    await WriteAsync(new ConsumeResponse { LockLost = new ConsumeLockLost { LockId = lockId, Reason = reason } });
                }

                if (windingDown.Task.IsCompleted)
                {
                    if (!stopHandled && Volatile.Read(ref runningAtStop) is { } running)
                    {
                        stopHandled = true;
                        await ReturnItemsAsync(actorId, null, outstanding.Keys.Where(id => !running.Contains(id) && outstanding.TryRemove(id, out _))
                            .Select(id => (id, true)).ToList());
                    }
                    if (!draining && _serverStopping.IsCancellationRequested)
                    {
                        draining = true;
                        await WriteAsync(new ConsumeResponse { Draining = new ConsumeDraining() });
                    }
                    await Task.Delay(PollInterval, cts.Token);
                    continue;
                }

                var capacity = prefetchCount - outstanding.Count;
                if (capacity <= 0)
                {
                    await refillSignal.WaitAsync(PollInterval, cts.Token);
                    continue;
                }

                ActorModels.DequeueLockedResponse dequeueResult;
                try
                {
                    dequeueResult = await _queueActorInvoker.InvokeMethodAsync<ActorModels.DequeueLockedRequest, ActorModels.DequeueLockedResponse>(
                        actorId,
                        ActorMethodNames.DequeueLocked,
                        new ActorModels.DequeueLockedRequest
                        {
                            Count = capacity,
                            TtlSeconds = lockTtlSeconds,
                            AllowCompetingConsumers = start.AllowCompetingConsumers
                        },
                        cts.Token);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A worker gap: keep the stream and its locks, and try again shortly.
                    _logger.LogWarning(ex, "Dequeue failed on Consume stream for queue {QueueId}", start.QueueId);
                    await Task.Delay(PollInterval, cts.Token);
                    continue;
                }

                // Expired items couldn't be dead-lettered; nothing was dequeued. Like a worker gap, keep
                // the stream and try again shortly.
                if (dequeueResult.ErrorCode == DeliveryFailures.UnavailableCode)
                {
                    await Task.Delay(PollInterval, cts.Token);
                    continue;
                }

                if (dequeueResult.ErrorCode != null)
                {
                    await WriteAsync(Error(dequeueResult.ErrorCode, dequeueResult.Message ?? "Dequeue failed"));
                    break;
                }

                // The turn only removed expired items; call again now rather than backing off.
                if (dequeueResult.ExpiredMore)
                {
                    continue;
                }

                if (dequeueResult.Items.Count == 0)
                {
                    // Empty, or held by another consumer when competing consumers are off. Back off,
                    // but never past the next renewal of locks already delivered.
                    var wait = outstanding.IsEmpty ? idleWait : TimeSpan.FromTicks(Math.Clamp(idleWait.Ticks, 0, Math.Max(UntilNextRenewal(outstanding, renewal).Ticks, 0)));
                    await Task.WhenAny(Task.Delay(wait, cts.Token), windingDown.Task);
                    idleWait = TimeSpan.FromTicks(Math.Min(idleWait.Ticks * 2, Math.Max(MaxIdlePollInterval.Ticks, PollInterval.Ticks)));
                    continue;
                }

                idleWait = PollInterval;
                // All of them before any is written, so a stream that ends part-way still accounts for the rest.
                foreach (var item in dequeueResult.Items)
                {
                    outstanding[item.LockId] = new OutstandingLock(item.LockExpiresAt);
                }
                foreach (var item in dequeueResult.Items)
                {
                    var payload = await _payloads.DeliverAsync(start.QueueId, item, context.CancellationToken);
                    var delivered = new ConsumeDelivered
                    {
                        LockId = item.LockId,
                        ObjectClaimToken = payload.ObjectClaimToken ?? string.Empty,
                        PayloadSize = payload.PayloadSize ?? 0,
                        PayloadIsText = payload.PayloadIsText ?? false,
                        ContentType = payload.ContentType,
                        Priority = item.Priority,
                        LockExpiresAt = item.LockExpiresAt,
                        DeliveryCount = item.DeliveryCount + 1
                    };
                    if (payload.Payload != null) delivered.Payload = payload.Payload;
                    else if (payload.PayloadBase64 != null) delivered.PayloadRaw = ByteString.FromBase64(payload.PayloadBase64);
                    if (item.ExpiryAt is double expiryAt) delivered.ExpiryAt = expiryAt;
                    if (item.ExpiryTtlSeconds is int expiryTtlSeconds) delivered.ExpiryTtlSeconds = expiryTtlSeconds;
                    if (item.OriginalExpiryTtlSeconds is int originalExpiryTtlSeconds) delivered.OriginalExpiryTtlSeconds = originalExpiryTtlSeconds;
                    CopyProperties(item.ApplicationProperties, delivered.ApplicationProperties);
                    await WriteAsync(new ConsumeResponse { Delivered = delivered });
                    if (outstanding.TryGetValue(item.LockId, out var sent))
                    {
                        sent.Delivered = true;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client closed the stream, or the call was cancelled.
        }
        finally
        {
            cts.Cancel();
            try
            {
                await readerTask;
                await settlerTask;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error awaiting Consume reader or settler for queue {QueueId}", start.QueueId);
            }

            // Return what the client never settled to its position now, not when its lock lapses. After a
            // break, or once told this server is draining, it keeps its locks to reclaim on another stream,
            // except on items it was never sent.
            var keepLocks = !closedByClient || draining;
            await ReturnItemsAsync(actorId, null, outstanding.Where(l => !keepLocks || !l.Value.Delivered)
                .Select(l => (l.Key, !l.Value.Delivered || runningAtStop?.Contains(l.Key) == false)));
        }
    }

    /// <summary>
    /// Acknowledges the locks in one AcknowledgeBatch call, on its own token like SettleAsync.
    /// Returns the locks that weren't acknowledged, with why.
    /// </summary>
    private async Task<List<(string LockId, string ErrorCode, string? Message)>> AcknowledgeAsync(ActorId actorId, List<string> lockIds)
    {
        using var settleCts = new CancellationTokenSource(SettleTimeout);
        try
        {
            var result = await _queueActorInvoker.InvokeMethodAsync<ActorModels.AcknowledgeBatchRequest, ActorModels.AcknowledgeBatchResponse>(
                actorId, ActorMethodNames.AcknowledgeBatch, new ActorModels.AcknowledgeBatchRequest { LockIds = lockIds }, settleCts.Token);
            if (!result.Success)
            {
                return lockIds.Select(id => (id, result.ErrorCode ?? "ACK_FAILED", (string?)result.Message)).ToList();
            }
            return result.Results
                .Where(r => r.Outcome != "ACKNOWLEDGED")
                .Select(r => (r.LockId, r.Outcome, (string?)$"Lock was not acknowledged: {r.Outcome}"))
                .ToList();
        }
        catch (Exception ex)
        {
            // Once per batch, with the exception: the settler then reports each lock in it.
            var reason = DescribeSettleFailure(ex, settleCts, $"AcknowledgeBatch of {lockIds.Count} lock(s)");
            _logger.LogWarning(ex, "Settle failed on Consume stream for queue {QueueId}: {Reason}", actorId, reason);
            return lockIds.Select(id => (id, "SETTLE_FAILED", (string?)reason)).ToList();
        }
    }

    /// <summary>
    /// Applies one Nack/DeadLetter frame (acks go through AcknowledgeAsync). Runs on its own token, not the call's: once the frame
    /// is read, the client going away must not abandon the settle. Returns the error code and
    /// message when the actor rejects it, or nulls on success.
    /// </summary>
    private async Task<(string? ErrorCode, string? Message)> SettleAsync(ActorId actorId, ConsumeRequest req)
    {
        using var settleCts = new CancellationTokenSource(SettleTimeout);
        try
        {
            switch (req.PayloadCase)
            {
                case ConsumeRequest.PayloadOneofCase.Ack:
                    var ack = await _queueActorInvoker.InvokeMethodAsync<ActorModels.AcknowledgeRequest, ActorModels.AcknowledgeResponse>(
                        actorId, ActorMethodNames.Acknowledge, new ActorModels.AcknowledgeRequest { LockId = req.Ack.LockId }, settleCts.Token);
                    return ack.Success ? (null, null) : (ack.ErrorCode ?? "ACK_FAILED", ack.Message);

                case ConsumeRequest.PayloadOneofCase.Nack:
                    var nack = await _queueActorInvoker.InvokeMethodAsync<ActorModels.NackRequest, ActorModels.NackResponse>(
                        actorId, ActorMethodNames.Nack, new ActorModels.NackRequest { LockId = req.Nack.LockId }, settleCts.Token);
                    return nack.Success ? (null, null) : (nack.ErrorCode ?? "NACK_FAILED", nack.Message);

                default:
                    var dlq = await _queueActorInvoker.InvokeMethodAsync<ActorModels.DeadLetterRequest, ActorModels.DeadLetterResponse>(
                        actorId, ActorMethodNames.DeadLetter, new ActorModels.DeadLetterRequest { LockId = req.DeadLetter.LockId }, settleCts.Token);
                    return dlq.Status == "SUCCESS" ? (null, null) : (dlq.ErrorCode ?? "DEAD_LETTER_FAILED", dlq.Message);
            }
        }
        catch (Exception ex)
        {
            var lockId = req.PayloadCase switch
            {
                ConsumeRequest.PayloadOneofCase.Ack => req.Ack.LockId,
                ConsumeRequest.PayloadOneofCase.Nack => req.Nack.LockId,
                _ => req.DeadLetter.LockId
            };
            return ("SETTLE_FAILED", DescribeSettleFailure(ex, settleCts, $"{req.PayloadCase} of lock {lockId}"));
        }
    }

    /// <summary>
    /// Why a settle call to the queue actor failed, for the client's SettleFailed and the log. Our own
    /// SettleTimeout expiring is named as such - its exception alone reads only "A task was canceled." -
    /// and anything else carries its exception type.
    /// </summary>
    private string DescribeSettleFailure(Exception ex, CancellationTokenSource settleCts, string operation) =>
        ex is OperationCanceledException && settleCts.IsCancellationRequested
            ? $"{operation} timed out after {SettleTimeout.TotalSeconds:0.###}s waiting for the queue actor"
            : $"{operation} failed: {ex.GetType().Name}: {ex.Message}";

    // The actor caps AcknowledgeBatch and ExtendLockBatch at 1000 locks a call.
    private const int MaxSettleBatchSize = 1000;

    private static double UnixNow() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>
    /// When a lock expiring at expiresAt (Unix seconds) is next due for renewal: min(remaining / 2, 10s)
    /// before it expires. This is Azure Service Bus's processor rule (ReceiverManager.CalculateRenewDelay)
    /// without its 0-200ms jitter. Service Bus jitters per-message timers so they don't all call the
    /// broker at once; here renewals are batched, and the queue actor runs one turn at a time, so each
    /// renewal's new expiry is already staggered by the turn it ran in. Jitter would only split locks
    /// that come due together into separate ExtendLockBatch calls. Renews each lock about once per TTL.
    /// </summary>
    internal static double RenewAt(double expiresAt)
    {
        var remaining = expiresAt - UnixNow();
        var buffer = Math.Min(remaining / 2, MaxRenewBufferSeconds);
        return expiresAt - Math.Max(buffer, 0);
    }

    private const double MaxRenewBufferSeconds = 10;

    /// <summary>
    /// Which of a Consume stream's locks get renewed. By default every delivered, unsettled one. With
    /// RENEW_STARTED only those a handler has started (a Started frame), and each only until MaxSeconds
    /// after it started (0 = no limit) - Service Bus's renewal of messages in a handler, up to
    /// MaxAutoLockRenewalDuration. A lock that isn't renewed runs out, and the sweep returns its item to
    /// the queue as a delivery attempt.
    /// </summary>
    private sealed record LockRenewalPolicy(bool StartedOnly, int MaxSeconds)
    {
        public bool Renews(OutstandingLock held, double now) =>
            !StartedOnly || held.Reclaiming || (held.StartedAt is { } startedAt && (MaxSeconds == 0 || now - startedAt < MaxSeconds));
    }

    /// <summary>One delivered, unsettled lock: its expiry, its next renewal (see RenewAt), and when a handler started it.</summary>
    private sealed class OutstandingLock(double expiresAt)
    {
        private readonly object _gate = new();

        public double ExpiresAt { get; private set; } = expiresAt;
        public double RenewAt { get; private set; } = DaprMQGrpcService.RenewAt(expiresAt);
        public double? StartedAt { get; private set; }

        /// <summary>Whether the client was sent the item, on this stream or an earlier one.</summary>
        public volatile bool Delivered;

        /// <summary>Held from an earlier stream, and not yet checked with the queue: the next renewal does that.</summary>
        public bool Reclaiming { get; private set; }

        public static OutstandingLock Reclaimed(double? startedAt) =>
            new(UnixNow()) { StartedAt = startedAt, Reclaiming = true, Delivered = true };

        public void MarkStarted()
        {
            lock (_gate)
            {
                StartedAt ??= UnixNow();
            }
        }

        public void Renewed(double expiresAt)
        {
            lock (_gate)
            {
                ExpiresAt = expiresAt;
                RenewAt = DaprMQGrpcService.RenewAt(expiresAt);
                Reclaiming = false;
            }
        }

        public void RetryAt(double at)
        {
            lock (_gate)
            {
                RenewAt = at;
            }
        }
    }

    /// <summary>Time until the next lock is due for renewal, or lapses unrenewed and frees its slot.</summary>
    private static TimeSpan UntilNextRenewal(ConcurrentDictionary<string, OutstandingLock> outstanding, LockRenewalPolicy renewal)
    {
        var now = UnixNow();
        var next = outstanding.Values.Select(l => renewal.Renews(l, now) ? l.RenewAt : l.ExpiresAt).DefaultIfEmpty(double.MaxValue).Min();
        return next == double.MaxValue ? TimeSpan.MaxValue : TimeSpan.FromSeconds(Math.Max(0, next - now));
    }

    /// <summary>
    /// Renews the outstanding locks that are due (see RenewAt) and that the policy renews, to
    /// lockTtlSeconds from now, in batches of up to 1000, and schedules each one's next renewal from its
    /// new expiry. A lock the actor no longer has is dropped from the set, and so is a lock the policy
    /// doesn't renew once it has lapsed (until then its handler can still settle it), which frees its slot
    /// for a refill. Returns the locks dropped, with why, for the client's LockLost frames; a lock that a
    /// settle removed first isn't one of them. A failed call retries those locks a second later.
    /// </summary>
    private async Task<List<(string LockId, string Reason)>> RenewDueLocksAsync(
        ActorId actorId, ConcurrentDictionary<string, OutstandingLock> outstanding, LockRenewalPolicy renewal, int lockTtlSeconds, CancellationToken cancellationToken)
    {
        var now = UnixNow();
        var due = new List<string>();
        var lost = new List<(string LockId, string Reason)>();
        foreach (var (lockId, held) in outstanding)
        {
            if (renewal.Renews(held, now))
            {
                if (held.RenewAt <= now)
                {
                    due.Add(lockId);
                }
            }
            else if (held.ExpiresAt <= now && outstanding.TryRemove(lockId, out _))
            {
                var reason = held.StartedAt == null ? "NOT_STARTED" : "RENEWAL_LIMIT";
                lost.Add((lockId, reason));
                _logger.LogDebug("Lock {LockId} lapsed unrenewed on Consume stream for queue {QueueId}: {Reason}", lockId, actorId, reason);
            }
        }

        foreach (var batch in due.Chunk(MaxSettleBatchSize))
        {
            try
            {
                var result = await _queueActorInvoker.InvokeMethodAsync<ActorModels.ExtendLockBatchRequest, ActorModels.ExtendLockBatchResponse>(
                    actorId,
                    ActorMethodNames.ExtendLockBatch,
                    new ActorModels.ExtendLockBatchRequest { LockIds = batch.ToList(), TtlSeconds = lockTtlSeconds },
                    cancellationToken);

                foreach (var renewed in result.Results)
                {
                    if (renewed.Outcome == "EXTENDED")
                    {
                        // Only if still outstanding: a settle may have removed it while the call ran.
                        if (outstanding.TryGetValue(renewed.LockId, out var held))
                        {
                            held.Renewed(renewed.NewExpiresAt > 0 ? renewed.NewExpiresAt : UnixNow() + lockTtlSeconds);
                        }
                    }
                    else if (outstanding.TryRemove(renewed.LockId, out _))
                    {
                        lost.Add((renewed.LockId, renewed.Outcome));
                        _logger.LogWarning("Lock {LockId} lost on Consume stream for queue {QueueId}: {Outcome}", renewed.LockId, actorId, renewed.Outcome);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Lock renewal failed on Consume stream for queue {QueueId}", actorId);
                var retryAt = UnixNow() + 1;
                foreach (var lockId in batch)
                {
                    if (outstanding.TryGetValue(lockId, out var held))
                    {
                        held.RetryAt(retryAt);
                    }
                }
            }
        }

        return lost;
    }

    /// <summary>A proto map as the actor's ApplicationProperties: null when empty, so an item without any stores nothing.</summary>
    /// <summary>An enqueued item's payload as stored: text as is, bytes base64-encoded, or neither when unset.</summary>
    private static (string? Text, string? Base64) FromGrpcPayload(EnqueueItem item) => item.BodyCase switch
    {
        EnqueueItem.BodyOneofCase.Payload => (item.Payload, null),
        EnqueueItem.BodyOneofCase.PayloadRaw => (null, item.PayloadRaw.ToBase64()),
        _ => (null, null)
    };

    /// <summary>A delivered payload in the form it was sent; neither field for a claim token.</summary>
    private static ItemPayload ToItemPayload(ActorModels.DeliveredPayload payload)
    {
        var result = new ItemPayload();
        if (payload.Payload != null) result.Payload = payload.Payload;
        else if (payload.PayloadBase64 != null) result.PayloadRaw = ByteString.FromBase64(payload.PayloadBase64);
        return result;
    }

    private static IReadOnlyDictionary<string, string>? ToActorProperties(IDictionary<string, string> properties) =>
        properties.Count == 0 ? null : new Dictionary<string, string>(properties);

    /// <summary>One entry of a repeated application_properties field: empty when the item has none.</summary>
    private static ApplicationProperties ToGrpcProperties(IReadOnlyDictionary<string, string>? properties)
    {
        var result = new ApplicationProperties();
        CopyProperties(properties, result.Values);
        return result;
    }

    private static void CopyProperties(IReadOnlyDictionary<string, string>? from, Google.Protobuf.Collections.MapField<string, string> to)
    {
        foreach (var (key, value) in from ?? new Dictionary<string, string>())
        {
            to[key] = value;
        }
    }
}
