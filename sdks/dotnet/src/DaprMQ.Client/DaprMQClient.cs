using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DaprMQ.Client.Exceptions;
using Grpc.Core;
using Grpc.Health.V1;
using Grpc.Net.Client;
using GrpcService = DaprMQ.ApiServer.Grpc.DaprMQ;

namespace DaprMQ.Client;

public class DaprMQClient : IDaprMQClient, IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// How long a stopping ConsumeSession stream waits for the server to finish (apply the acks it
    /// was sent, release the session) before the call is cancelled outright.
    /// </summary>
    internal static TimeSpan SessionDrainTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>The health service <see cref="WaitForReadyAsync"/> watches by default.</summary>
    public const string OperationsHealthService = "daprmq.DaprMQ.operations";

    private const string DeliveryMarkerHeader = "daprmq-delivery";
    private const string RetryTimeoutHeader = "daprmq-retry-timeout";
    private static readonly TimeSpan ReadyBackoffInitial = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan ReadyBackoffMax = TimeSpan.FromSeconds(2);

    private readonly HttpClient _httpClient;
    private readonly GrpcChannel? _grpcChannel;
    private readonly GrpcService.DaprMQClient _grpcClient;
    private readonly Health.HealthClient? _healthClient;
    private readonly DaprMQRetryOptions _retry;
    private readonly bool _ownsHttpClient;
    private readonly bool _ownsGrpcChannel;

    /// <summary>
    /// DI-friendly constructor - both the HttpClient and GrpcChannel are already configured
    /// (base address / target) by the caller and are not disposed by this instance.
    /// </summary>
    public DaprMQClient(HttpClient httpClient, GrpcChannel grpcChannel)
        : this(httpClient, grpcChannel, null)
    {
    }

    /// <inheritdoc cref="DaprMQClient(HttpClient, GrpcChannel)"/>
    public DaprMQClient(HttpClient httpClient, GrpcChannel grpcChannel, DaprMQRetryOptions? retry)
        : this(httpClient, new GrpcService.DaprMQClient(grpcChannel), new Health.HealthClient(grpcChannel), retry)
    {
        _grpcChannel = grpcChannel;
    }

    /// <summary>
    /// Test seam - lets tests substitute a CallInvoker-backed generated client (CallInvoker's
    /// methods are virtual, so it's directly Moq-mockable) without needing a live GrpcChannel.
    /// </summary>
    internal DaprMQClient(HttpClient httpClient, GrpcService.DaprMQClient grpcClient, Health.HealthClient? healthClient = null, DaprMQRetryOptions? retry = null)
    {
        _httpClient = httpClient;
        _grpcChannel = null;
        _grpcClient = grpcClient;
        _healthClient = healthClient;
        _retry = retry ?? new DaprMQRetryOptions();
        _ownsHttpClient = false;
        _ownsGrpcChannel = false;
    }

    /// <summary>
    /// Largest gRPC message the client's own channel accepts, matching the server's Dapr sidecars
    /// (Helm <c>dapr.maxBodySize</c>). gRPC's 4 MB default would reject a larger delivery on a Consume
    /// stream. A caller passing its own GrpcChannel should set <c>MaxReceiveMessageSize</c> to this.
    /// </summary>
    public const int MaxReceiveMessageBytes = 16 * 1024 * 1024;

    /// <summary>
    /// The handler behind the client's own gRPC channel. It pings the server every 10 seconds while a call
    /// is open and drops a connection that doesn't answer within 10 more, so a consumer notices a
    /// connection that died silently and reconnects. A caller passing its own GrpcChannel should use this too.
    /// </summary>
    public static SocketsHttpHandler CreateGrpcHandler() => new()
    {
        EnableMultipleHttp2Connections = true, // as GrpcChannel's own default handler
        KeepAlivePingDelay = TimeSpan.FromSeconds(10),
        KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
        KeepAlivePingPolicy = HttpKeepAlivePingPolicy.WithActiveRequests
    };

    /// <summary>
    /// The response header limit of the HttpClient the options constructor builds, in KiB. dequeue-stream returns
    /// application properties as percent-encoded headers: up to about 200 KiB at the server's limits, past
    /// HttpClient's 64 KiB default. A caller passing its own HttpClient should raise it the same way.
    /// </summary>
    public const int MaxResponseHeadersKiB = 1024;

    private const string ApplicationPropertyHeaderPrefix = "app-property-";

    private static IReadOnlyDictionary<string, string> PropertiesFromHeaders(HttpResponseMessage response)
    {
        var properties = response.Headers
            .Where(h => h.Key.StartsWith(ApplicationPropertyHeaderPrefix, StringComparison.OrdinalIgnoreCase))
            .ToDictionary(h => h.Key[ApplicationPropertyHeaderPrefix.Length..], h => Uri.UnescapeDataString(h.Value.First()));
        return ApplicationPropertyMaps.From(properties);
    }

    /// <summary>
    /// Convenience constructor that builds both the HttpClient and GrpcChannel internally.
    /// Disposed by this instance's DisposeAsync.
    /// </summary>
    public DaprMQClient(DaprMQClientOptions options)
        : this(new HttpClient(new HttpClientHandler { MaxResponseHeadersLength = MaxResponseHeadersKiB }) { BaseAddress = options.HttpBaseAddress },
            GrpcChannel.ForAddress(options.GrpcAddress, new GrpcChannelOptions
            {
                MaxReceiveMessageSize = MaxReceiveMessageBytes,
                HttpHandler = CreateGrpcHandler(),
                DisposeHttpClient = true
            }),
            options.Retry)
    {
        _ownsHttpClient = true;
        _ownsGrpcChannel = true;
    }

    public async Task<EnqueueResult> EnqueueAsync(string queueId, IEnumerable<EnqueueItemDto> items, CancellationToken ct = default)
    {
        // Keys are fixed before the first attempt, so a retry re-sends the same ones.
        var keyed = items
            .Select(i => i.IdempotencyKey == null && _retry.AutoIdempotencyKeys ? i with { IdempotencyKey = Guid.NewGuid().ToString("N") } : i)
            .ToList();
        var body = new
        {
            items = keyed.Select(i => new
            {
                payload = i.Text,
                payloadBase64 = i.Bytes is { } bytes ? Convert.ToBase64String(bytes) : null,
                contentType = i.ContentType,
                priority = i.Priority,
                idempotencyKey = i.IdempotencyKey,
                sessionId = i.SessionId,
                expiryTtlSeconds = i.ExpiryTtlSeconds,
                deliverAt = i.DeliverAt?.ToUniversalTime(),
                applicationProperties = i.ApplicationProperties
            })
        };
        var keys = keyed.Select(i => i.IdempotencyKey).ToList();

        // An unknown outcome is only safe to repeat when the server can de-duplicate every item.
        using var response = await SendAsync("Enqueue", queueId,
            () => BuildJsonRequest(Path(queueId, "enqueue"), body, null),
            unknownIsRetryable: keys.All(k => k != null), keys, ct);
        if (!response.IsSuccessStatusCode)
        {
            throw await MapGenericErrorAsync(response, ct);
        }

        var result = await ReadRequiredAsync<EnqueueResponseWire>(response, ct);
        return new EnqueueResult(result.Success, result.Message, result.ItemsEnqueued, result.ItemsDeduplicated, result.ItemsScheduled, result.ScheduleIds);
    }

    public async Task CancelScheduledAsync(string queueId, string scheduleId, CancellationToken ct = default)
    {
        // Not repeated on an unknown outcome: a second cancel of one that went through says SCHEDULE_NOT_FOUND.
        using var response = await SendAsync("CancelScheduled", queueId,
            () => new HttpRequestMessage(HttpMethod.Delete, Path(queueId, $"scheduled/{Uri.EscapeDataString(scheduleId)}")),
            unknownIsRetryable: false, null, ct);
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new ScheduleNotFoundException(await ReadErrorMessageAsync(response, ct));
        }
        throw await MapGenericErrorAsync(response, ct);
    }

    public async Task<EnqueueResult> EnqueueStreamAsync(string queueId, Stream content, string contentType, EnqueueStreamOptions? options = null, CancellationToken ct = default)
    {
        options ??= new EnqueueStreamOptions();
        var key = options.IdempotencyKey ?? (_retry.AutoIdempotencyKeys ? Guid.NewGuid().ToString("N") : null);
        // A retry re-sends the body, so only a stream that can seek back to where it started is retried.
        var start = content.CanSeek ? content.Position : -1;

        HttpRequestMessage Build()
        {
            if (start >= 0)
            {
                content.Position = start;
            }

            var body = new SourceStreamContent(content, start >= 0 ? content.Length - start : null);
            body.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
            var request = new HttpRequestMessage(HttpMethod.Post, Path(queueId, "enqueue-stream")) { Content = body };
            request.Headers.Add("daprmq-priority", options.Priority.ToString(CultureInfo.InvariantCulture));
            if (key != null)
            {
                request.Headers.Add("daprmq-idempotency-key", key);
            }
            if (options.SessionId != null)
            {
                request.Headers.Add("daprmq-session-id", options.SessionId);
            }
            if (options.ExpiryTtlSeconds is int ttl)
            {
                request.Headers.Add("daprmq-expiry-ttl-seconds", ttl.ToString(CultureInfo.InvariantCulture));
            }
            if (options.DeliverAt is DateTimeOffset at)
            {
                request.Headers.Add("daprmq-deliver-at", at.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            }
            foreach (var (key, value) in options.ApplicationProperties ?? ApplicationPropertyMaps.Empty)
            {
                request.Headers.Add(ApplicationPropertyHeaderPrefix + key, Uri.EscapeDataString(value));
            }
            return request;
        }

        using var response = await SendAsync("EnqueueStream", queueId, Build, unknownIsRetryable: key != null, [key], ct, canRetry: start >= 0);
        if (!response.IsSuccessStatusCode)
        {
            var message = await ReadErrorMessageAsync(response, ct);
            throw response.StatusCode switch
            {
                HttpStatusCode.RequestEntityTooLarge => new PayloadTooLargeException(message),
                HttpStatusCode.InsufficientStorage => new ObjectStoreFullException(message),
                HttpStatusCode.BadRequest => new ValidationException(message),
                _ => new DaprMQException(message)
            };
        }

        var result = await ReadRequiredAsync<EnqueueResponseWire>(response, ct);
        return new EnqueueResult(result.Success, result.Message, result.ItemsEnqueued, result.ItemsDeduplicated, result.ItemsScheduled, result.ScheduleIds);
    }

    public async Task<DequeueStreamResult?> DequeueStreamAsync(string queueId, int lockTtlSeconds = 30, string? leaseId = null, bool allowCompetingConsumers = false, CancellationToken ct = default)
    {
        HttpRequestMessage Build()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Path(queueId, "dequeue-stream"));
            request.Headers.Add("daprmq-require-ack", "true");
            request.Headers.Add("daprmq-ttl-seconds", lockTtlSeconds.ToString(CultureInfo.InvariantCulture));
            if (leaseId != null)
            {
                request.Headers.Add("daprmq-lease-id", leaseId);
            }
            if (allowCompetingConsumers)
            {
                request.Headers.Add("daprmq-allow-competing-consumers", "true");
            }
            return request;
        }

        // Headers only: the body is the payload, read by the caller as it arrives.
        var response = await SendAsync("DequeueStream", queueId, Build, unknownIsRetryable: false, null, ct, HttpCompletionOption.ResponseHeadersRead);
        try
        {
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                response.Dispose();
                return null;
            }

            if (response.StatusCode == HttpStatusCode.Locked)
            {
                var locked = await response.Content.ReadFromJsonAsync<LockedResponseWire>(JsonOptions, ct);
                response.Dispose();
                return new DequeueStreamResult(null, true, locked?.Message);
            }

            if (!response.IsSuccessStatusCode)
            {
                var message = await ReadErrorMessageAsync(response, ct);
                throw response.StatusCode == HttpStatusCode.Gone
                    ? new SessionLeaseExpiredException(message)
                    : new ValidationException(message);
            }

            var item = new StreamedItem
            {
                Content = await response.Content.ReadAsStreamAsync(ct),
                ContentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                Length = response.Content.Headers.ContentLength,
                Priority = int.Parse(Header(response, "daprmq-priority") ?? "1", CultureInfo.InvariantCulture),
                LockId = Header(response, "daprmq-lock-id") ?? throw new DaprMQException("dequeue-stream returned no daprmq-lock-id"),
                LockExpiresAt = double.Parse(Header(response, "daprmq-lock-expires-at") ?? "0", CultureInfo.InvariantCulture),
                DeliveryCount = int.Parse(Header(response, "daprmq-delivery-count") ?? "1", CultureInfo.InvariantCulture),
                ExpiryAt = Header(response, "daprmq-expiry-at") is string at ? double.Parse(at, CultureInfo.InvariantCulture) : null,
                ApplicationProperties = PropertiesFromHeaders(response),
                Owner = response
            };
            return new DequeueStreamResult(item, false, null);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task<PayloadStream> OpenObjectAsync(string objectClaimToken, CancellationToken ct = default)
    {
        // A fetch changes nothing on the server, so an unknown outcome is safe to repeat.
        var response = await SendAsync("OpenObject", string.Empty,
            () => new HttpRequestMessage(HttpMethod.Get, $"object/{Uri.EscapeDataString(objectClaimToken)}"),
            unknownIsRetryable: true, null, ct, HttpCompletionOption.ResponseHeadersRead);
        try
        {
            if (!response.IsSuccessStatusCode)
            {
                var message = await ReadErrorMessageAsync(response, ct);
                throw response.StatusCode switch
                {
                    HttpStatusCode.BadRequest => new ValidationException(message),
                    HttpStatusCode.Gone => new ObjectClaimExpiredException(message),
                    HttpStatusCode.NotFound => new ObjectNotFoundException(message),
                    _ => new DaprMQException(message)
                };
            }

            return new PayloadStream
            {
                Content = await response.Content.ReadAsStreamAsync(ct),
                ContentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream",
                Length = response.Content.Headers.ContentLength,
                Owner = response
            };
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static string? NullIfEmpty(string value) => value.Length == 0 ? null : value;

    /// <summary>Opens a delivery's payload: by its claim token when it has one, else its inline bytes.</summary>
    private Func<CancellationToken, Task<PayloadStream>> OpenPayloadFor(string objectClaimToken, IDeliveredPayload inline) =>
        objectClaimToken.Length > 0
            ? ct => OpenObjectAsync(objectClaimToken, ct)
            : _ => Task.FromResult(inline.OpenInline());

    /// <summary>A gRPC delivery's payload in the form it was sent.</summary>
    private sealed record GrpcPayload(string? Text, byte[]? Bytes, string? ContentType) : IDeliveredPayload;

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    public async Task<DequeueLockedResult?> DequeueLockedAsync(string queueId, int count = 1, int lockTtlSeconds = 30, string? leaseId = null, bool allowCompetingConsumers = false, CancellationToken ct = default)
    {
        HttpRequestMessage Build()
        {
            var request = new HttpRequestMessage(HttpMethod.Post, Path(queueId, "dequeue"));
            request.Headers.Add("daprmq-require-ack", "true");
            request.Headers.Add("daprmq-count", count.ToString(CultureInfo.InvariantCulture));
            request.Headers.Add("daprmq-ttl-seconds", lockTtlSeconds.ToString(CultureInfo.InvariantCulture));
            if (leaseId != null)
            {
                request.Headers.Add("daprmq-lease-id", leaseId);
            }

            if (allowCompetingConsumers)
            {
                request.Headers.Add("daprmq-allow-competing-consumers", "true");
            }

            return request;
        }

        using var response = await SendAsync("DequeueLocked", queueId, Build, unknownIsRetryable: false, null, ct);

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        if (response.StatusCode == HttpStatusCode.Locked)
        {
            var locked = await response.Content.ReadFromJsonAsync<LockedResponseWire>(JsonOptions, ct);
            return new DequeueLockedResult(Array.Empty<DequeueLockedItemDto>(), true, locked?.Message);
        }

        if (!response.IsSuccessStatusCode)
        {
            var message = await ReadErrorMessageAsync(response, ct);
            // Dequeue's guard rejection carries no wire error code - 410 here is unambiguously the
            // session-lease guard (plain lock expiry doesn't apply to Dequeue), 400 covers both a
            // bad/missing daprmq-lease-id and ordinary request validation (e.g. bad count).
            throw response.StatusCode == HttpStatusCode.Gone
                ? new SessionLeaseExpiredException(message)
                : new ValidationException(message);
        }

        var result = await ReadRequiredAsync<DequeueLockedResponseWire>(response, ct);
        var items = result.Items
            .Select(i => new DequeueLockedItemDto(i.Payload, i.PayloadBase64 is { } b64 ? Convert.FromBase64String(b64) : null, i.Priority, i.LockId, i.LockExpiresAt, i.ExpiryAt, i.ExpiryTtlSeconds, i.OriginalExpiryTtlSeconds,
                i.ObjectClaimToken, i.PayloadSize, i.ContentType) {
                    ApplicationProperties = ApplicationPropertyMaps.From(i.ApplicationProperties), DeliveryCount = i.DeliveryCount,
                    PayloadIsText = string.IsNullOrEmpty(i.ObjectClaimToken) ? null : i.PayloadIsText ?? false
                })
            .ToList();
        return new DequeueLockedResult(items, result.Locked, result.Message);
    }

    public async Task AcknowledgeAsync(string queueId, string lockId, string? leaseId = null, CancellationToken ct = default)
    {
        using var response = await SendAsync("Acknowledge", queueId,
            () => BuildJsonRequest(Path(queueId, "acknowledge"), new { lockId }, leaseId), unknownIsRetryable: false, null, ct);
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadFromJsonAsync<AcknowledgeResponseWire>(JsonOptions, ct);
        throw MapLockError(body?.ErrorCode, body?.Message ?? await ReadErrorMessageAsync(response, ct));
    }

    public async Task<AcknowledgeBatchResult> AcknowledgeBatchAsync(string queueId, IReadOnlyList<string> lockIds, string? leaseId = null, CancellationToken ct = default)
    {
        // Re-sending is harmless: locks an earlier attempt settled come back LOCK_NOT_FOUND.
        using var response = await SendAsync("AcknowledgeBatch", queueId,
            () => BuildJsonRequest(Path(queueId, "acknowledge-batch"), new { lockIds }, leaseId), unknownIsRetryable: true, null, ct);
        if (response.IsSuccessStatusCode)
        {
            var result = await ReadRequiredAsync<AcknowledgeBatchResponseWire>(response, ct);
            return new AcknowledgeBatchResult(
                result.ItemsAcknowledged,
                (result.Results ?? []).Select(r => new LockAcknowledgeResult(r.LockId, r.Outcome)).ToList());
        }

        var body = await response.Content.ReadFromJsonAsync<AcknowledgeBatchResponseWire>(JsonOptions, ct);
        throw MapLockError(body?.ErrorCode, body?.Message ?? await ReadErrorMessageAsync(response, ct));
    }

    public async Task ExtendLockAsync(string queueId, string lockId, int additionalTtlSeconds, string? leaseId = null, CancellationToken ct = default)
    {
        using var response = await SendAsync("ExtendLock", queueId,
            () => BuildJsonRequest(Path(queueId, "extend-lock"), new { lockId, additionalTtlSeconds }, leaseId), unknownIsRetryable: false, null, ct);
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var message = await ReadErrorMessageAsync(response, ct);
        // ExtendLock's error body carries no wire error code (unlike Acknowledge/DeadLetter), so
        // this is a best-effort status-based mapping only.
        throw response.StatusCode switch
        {
            HttpStatusCode.Gone => new LockExpiredException(message),
            HttpStatusCode.NotFound => new LockNotFoundException(message),
            _ => new ValidationException(message)
        };
    }

    public async Task DeadLetterAsync(string queueId, string lockId, string? leaseId = null, CancellationToken ct = default)
    {
        using var response = await SendAsync("DeadLetter", queueId,
            () => BuildJsonRequest(Path(queueId, "deadletter"), new { lockId }, leaseId), unknownIsRetryable: false, null, ct);
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadFromJsonAsync<DeadLetterResponseWire>(JsonOptions, ct);
        throw MapLockError(body?.ErrorCode, body?.Message ?? await ReadErrorMessageAsync(response, ct));
    }

    public async Task<NackResult> NackAsync(string queueId, string lockId, string? leaseId = null, CancellationToken ct = default)
    {
        using var response = await SendAsync("Nack", queueId,
            () => BuildJsonRequest(Path(queueId, "nack"), new { lockId }, leaseId), unknownIsRetryable: false, null, ct);
        if (response.IsSuccessStatusCode)
        {
            var result = await ReadRequiredAsync<NackResponseWire>(response, ct);
            return new NackResult(result.DeadLettered, result.DeliveryCount, result.DlqId);
        }

        var body = await response.Content.ReadFromJsonAsync<NackResponseWire>(JsonOptions, ct);
        throw MapLockError(body?.ErrorCode, body?.Message ?? await ReadErrorMessageAsync(response, ct));
    }

    public async Task<SessionLease?> AcceptSessionAsync(string queueId, string? sessionId = null, int leaseSeconds = 30, CancellationToken ct = default)
    {
        using var response = await SendAsync("AcceptSession", queueId,
            () => BuildJsonRequest(Path(queueId, "sessions/accept"), new { sessionId, leaseSeconds }, null), unknownIsRetryable: false, null, ct);

        if (response.StatusCode == HttpStatusCode.NoContent)
        {
            return null;
        }

        if (!response.IsSuccessStatusCode)
        {
            var message = await ReadErrorMessageAsync(response, ct);
            throw response.StatusCode switch
            {
                HttpStatusCode.NotFound => new SessionNotFoundException(message),
                HttpStatusCode.Locked => new SessionLockedException(message),
                HttpStatusCode.BadGateway => new SessionActorUnavailableException(message),
                _ => new ValidationException(message)
            };
        }

        var result = await ReadRequiredAsync<AcceptSessionResponseWire>(response, ct);
        return new SessionLease(result.SessionId, result.LeaseId, result.LeaseExpiresAt);
    }

    public async Task<SessionLease> RenewSessionLeaseAsync(string queueId, string sessionId, string leaseId, int additionalSeconds = 30, CancellationToken ct = default)
    {
        using var response = await SendAsync("RenewSessionLease", queueId,
            () => BuildJsonRequest(Path(queueId, $"sessions/{Uri.EscapeDataString(sessionId)}/renew"), new { leaseId, additionalSeconds }, null),
            unknownIsRetryable: false, null, ct);

        if (!response.IsSuccessStatusCode)
        {
            var message = await ReadErrorMessageAsync(response, ct);
            throw response.StatusCode == HttpStatusCode.Gone
                ? new SessionLeaseExpiredException(message)
                : new InvalidLeaseIdException(message);
        }

        var result = await ReadRequiredAsync<RenewSessionLeaseResponseWire>(response, ct);
        return new SessionLease(sessionId, leaseId, result.NewExpiresAt);
    }

    public async Task ReleaseSessionAsync(string queueId, string sessionId, string leaseId, CancellationToken ct = default)
    {
        using var response = await SendAsync("ReleaseSession", queueId,
            () => BuildJsonRequest(Path(queueId, $"sessions/{Uri.EscapeDataString(sessionId)}/release"), new { leaseId }, null),
            unknownIsRetryable: false, null, ct);

        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidLeaseIdException(await ReadErrorMessageAsync(response, ct));
        }
    }

    public async IAsyncEnumerable<SessionDelivery> ConsumeSessionAsync(
        string queueId, string? sessionId, int leaseSeconds, int prefetchCount,
        [EnumeratorCancellation] CancellationToken ct = default,
        int sessionIdleTimeoutSeconds = 0, ConsumeSessionOptions? options = null)
    {
        options ??= new ConsumeSessionOptions();

        // The caller's token is deliberately not bound to the call: cancelling a call drops acks
        // the server hasn't applied yet, and those have already been reported as done. Stopping -
        // by token, break or error - half-closes instead, and the call is only cancelled if the
        // server hasn't finished within SessionDrainTimeout.
        using var call = _grpcClient.ConsumeSession();
        using var drainCts = new CancellationTokenSource();
        using var writeLock = new SemaphoreSlim(1, 1);
        var halfClosed = false;

        // One writer at a time: acks come from consumer code while a stop can half-close the stream.
        async Task WriteAsync(global::DaprMQ.ApiServer.Grpc.ConsumeSessionRequest request)
        {
            await writeLock.WaitAsync();
            try
            {
                if (halfClosed)
                {
                    ct.ThrowIfCancellationRequested();
                    throw new InvalidOperationException("The session stream is closing; this message can no longer be settled on it.");
                }
                await call.RequestStream.WriteAsync(request);
            }
            finally
            {
                writeLock.Release();
            }
        }

        async Task HalfCloseAsync()
        {
            await writeLock.WaitAsync();
            try
            {
                if (!halfClosed)
                {
                    halfClosed = true;
                    await call.RequestStream.CompleteAsync();
                }
            }
            catch
            {
                // best-effort - the stream may already be broken
            }
            finally
            {
                writeLock.Release();
                drainCts.CancelAfter(SessionDrainTimeout);
            }
        }

        SessionDelivery OnThisStream(SessionDelivery delivery) => delivery with
        {
            AckAsync = _ => WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeSessionRequest
            {
                Ack = new global::DaprMQ.ApiServer.Grpc.ConsumeSessionAck { LockId = delivery.LockId }
            }),
            DeadLetterAsync = _ => WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeSessionRequest
            {
                DeadLetter = new global::DaprMQ.ApiServer.Grpc.ConsumeSessionDeadLetter { LockId = delivery.LockId }
            }),
            NackAsync = _ => WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeSessionRequest
            {
                Nack = new global::DaprMQ.ApiServer.Grpc.ConsumeSessionNack { LockId = delivery.LockId }
            })
        };

        static Task Unbound(CancellationToken _) => throw new InvalidOperationException("Not bound to a stream.");

        async Task SendStoppingAsync(ConsumeStop stop)
        {
            try
            {
                await WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeSessionRequest
                {
                    Stopping = new global::DaprMQ.ApiServer.Grpc.ConsumeSessionStopping { RunningLockIds = { stop.RunningLockIds() } }
                });
            }
            catch
            {
                // The stream closed or broke first.
            }
        }

        // Reads pass drainCts, never ct: cancelling a read's token cancels the whole call.
        using var stopping = ct.Register(() => _ = HalfCloseAsync());
        try
        {
            var start = new global::DaprMQ.ApiServer.Grpc.ConsumeSessionStart
            {
                QueueId = queueId,
                LeaseSeconds = leaseSeconds,
                PrefetchCount = prefetchCount,
                SessionIdleTimeoutSeconds = sessionIdleTimeoutSeconds
            };
            if (sessionId != null)
            {
                start.SessionId = sessionId;
            }
            if (options.Resume is { } resume)
            {
                start.ResumeToken = resume.Token;
                start.HeldLockIds.Add(resume.Held.Select(d => d.LockId));
            }

            await WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeSessionRequest { Start = start });

            // After Start, which must be the first frame: this runs at once if the caller is already stopping.
            using var windingDown = options.Stopping is { } stop ? stop.Token.Register(() => _ = SendStoppingAsync(stop)) : default;

            var assignedSessionId = sessionId ?? string.Empty;

            while (await call.ResponseStream.MoveNext(drainCts.Token))
            {
                if (ct.IsCancellationRequested)
                {
                    continue; // stopping: let the server finish, but hand out nothing more
                }

                var response = call.ResponseStream.Current;
                switch (response.PayloadCase)
                {
                    case global::DaprMQ.ApiServer.Grpc.ConsumeSessionResponse.PayloadOneofCase.SessionAssigned:
                        assignedSessionId = response.SessionAssigned.SessionId;
                        options.OnAssigned?.Invoke(assignedSessionId, response.SessionAssigned.ResumeToken);
                        foreach (var held in options.Resume?.Held ?? [])
                        {
                            yield return OnThisStream(held);
                        }
                        break;

                    case global::DaprMQ.ApiServer.Grpc.ConsumeSessionResponse.PayloadOneofCase.Delivered:
                        var delivered = response.Delivered;
                        var payload = new GrpcPayload(
                            delivered.BodyCase == global::DaprMQ.ApiServer.Grpc.SessionDelivered.BodyOneofCase.Payload ? delivered.Payload : null,
                            delivered.BodyCase == global::DaprMQ.ApiServer.Grpc.SessionDelivered.BodyOneofCase.PayloadRaw ? delivered.PayloadRaw.ToByteArray() : null,
                            NullIfEmpty(delivered.ContentType));
                        yield return OnThisStream(new SessionDelivery
                        {
                            SessionId = assignedSessionId,
                            LockId = delivered.LockId,
                            Text = payload.Text,
                            Bytes = payload.Bytes,
                            ObjectClaimToken = NullIfEmpty(delivered.ObjectClaimToken),
                            PayloadSize = delivered.ObjectClaimToken.Length > 0 ? delivered.PayloadSize : null,
                            PayloadIsText = delivered.ObjectClaimToken.Length > 0 ? delivered.PayloadIsText : null,
                            ContentType = payload.ContentType,
                            OpenPayloadAsync = OpenPayloadFor(delivered.ObjectClaimToken, payload),
                            Priority = delivered.Priority,
                            LockExpiresAt = delivered.LockExpiresAt,
                            ExpiryAt = delivered.HasExpiryAt ? delivered.ExpiryAt : null,
                            ExpiryTtlSeconds = delivered.HasExpiryTtlSeconds ? delivered.ExpiryTtlSeconds : null,
                            OriginalExpiryTtlSeconds = delivered.HasOriginalExpiryTtlSeconds ? delivered.OriginalExpiryTtlSeconds : null,
                            ApplicationProperties = ApplicationPropertyMaps.From(delivered.ApplicationProperties),
                            AckAsync = Unbound,
                            DeadLetterAsync = Unbound,
                            NackAsync = Unbound
                        });
                        break;

                    case global::DaprMQ.ApiServer.Grpc.ConsumeSessionResponse.PayloadOneofCase.Error:
                        if (response.Error.LockId.Length == 0)
                        {
                            throw MapSessionError(response.Error.ErrorCode, response.Error.Message);
                        }
                        var rejected = MapLockError(response.Error.ErrorCode, response.Error.Message);
                        if (options.OnSettleFailed == null)
                        {
                            throw rejected;
                        }
                        options.OnSettleFailed(response.Error.LockId, rejected);
                        break;

                    case global::DaprMQ.ApiServer.Grpc.ConsumeSessionResponse.PayloadOneofCase.SessionDrained:
                        options.OnDrained?.Invoke();
                        break;

                    case global::DaprMQ.ApiServer.Grpc.ConsumeSessionResponse.PayloadOneofCase.Draining:
                        yield break; // closes the stream, once the server has applied the settles sent on it

                    case global::DaprMQ.ApiServer.Grpc.ConsumeSessionResponse.PayloadOneofCase.SessionLost:
                        // Nothing sent on a lost session can still be applied, so don't wait for the server to
                        // finish: a handler may be waiting to hear it should stop.
                        drainCts.Cancel();
                        throw new SessionLostException(response.SessionLost.Message);
                }
            }

            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            // However the consumer stopped, let the server apply what it was sent before the call
            // is disposed (which cancels it if still running).
            await HalfCloseAsync();
            try
            {
                while (await call.ResponseStream.MoveNext(drainCts.Token))
                {
                }
            }
            catch
            {
                // drain timed out, or the stream had already failed
            }
        }
    }

    public async IAsyncEnumerable<QueueDelivery> ConsumeAsync(
        string queueId, ConsumeOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        options ??= new ConsumeOptions();

        // Same stopping rule as ConsumeSessionAsync: the caller's token half-closes rather than
        // cancels, so the server applies every settlement already sent and returns the rest.
        using var call = _grpcClient.Consume();
        using var drainCts = new CancellationTokenSource();
        // Not disposed: a delivery can still be settled after the stream ends, and must get
        // StreamClosedException rather than ObjectDisposedException.
        var writeLock = new SemaphoreSlim(1, 1);
        var halfClosed = false;

        async Task WriteAsync(global::DaprMQ.ApiServer.Grpc.ConsumeRequest request)
        {
            await writeLock.WaitAsync();
            try
            {
                if (halfClosed)
                {
                    throw new StreamClosedException("The Consume stream is closed; this item can no longer be settled on it.");
                }
                await call.RequestStream.WriteAsync(request);
            }
            finally
            {
                writeLock.Release();
            }
        }

        async Task HalfCloseAsync()
        {
            await writeLock.WaitAsync();
            try
            {
                if (!halfClosed)
                {
                    halfClosed = true;
                    await call.RequestStream.CompleteAsync();
                }
            }
            catch
            {
                // best-effort - the stream may already be broken
            }
            finally
            {
                writeLock.Release();
                drainCts.CancelAfter(SessionDrainTimeout);
            }
        }

        static Task Unbound(CancellationToken _) => throw new InvalidOperationException("Not bound to a stream.");

        QueueDelivery OnThisStream(QueueDelivery delivery) => delivery with
        {
            StartedAsync = _ => WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeRequest
            {
                Started = new global::DaprMQ.ApiServer.Grpc.ConsumeStarted { LockIds = { delivery.LockId } }
            }),
            AckAsync = _ => WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeRequest
            {
                Ack = new global::DaprMQ.ApiServer.Grpc.ConsumeAck { LockId = delivery.LockId }
            }),
            NackAsync = _ => WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeRequest
            {
                Nack = new global::DaprMQ.ApiServer.Grpc.ConsumeNack { LockId = delivery.LockId }
            }),
            DeadLetterAsync = _ => WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeRequest
            {
                DeadLetter = new global::DaprMQ.ApiServer.Grpc.ConsumeDeadLetter { LockId = delivery.LockId }
            })
        };

        async Task SendStoppingAsync(ConsumeStop stop)
        {
            try
            {
                await WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeRequest
                {
                    Stopping = new global::DaprMQ.ApiServer.Grpc.ConsumeStopping { RunningLockIds = { stop.RunningLockIds() } }
                });
            }
            catch
            {
                // The stream closed or broke first.
            }
        }

        using var stopping = ct.Register(() => _ = HalfCloseAsync());
        try
        {
            await WriteAsync(new global::DaprMQ.ApiServer.Grpc.ConsumeRequest
            {
                Start = new global::DaprMQ.ApiServer.Grpc.ConsumeStart
                {
                    QueueId = queueId,
                    PrefetchCount = Math.Max(options.PrefetchCount, 1),
                    LockTtlSeconds = options.LockTtl > TimeSpan.Zero ? (int)Math.Ceiling(options.LockTtl.TotalSeconds) : 30,
                    AllowCompetingConsumers = options.AllowCompetingConsumers,
                    LockRenewal = options.RenewOnlyStarted
                        ? global::DaprMQ.ApiServer.Grpc.ConsumeLockRenewal.RenewStarted
                        : global::DaprMQ.ApiServer.Grpc.ConsumeLockRenewal.RenewDelivered,
                    MaxRenewalSeconds = options.MaxAutoLockRenewalDuration > TimeSpan.Zero ? (int)Math.Ceiling(options.MaxAutoLockRenewalDuration.TotalSeconds) : 0,
                    HeldLocks = { options.HeldLocks.Select(ToWire) }
                }
            });

            // After Start, which must be the first frame: this runs at once if the caller is already stopping.
            using var windingDown = options.Stopping is { } stop ? stop.Token.Register(() => _ = SendStoppingAsync(stop)) : default;

            foreach (var held in options.HeldLocks)
            {
                yield return OnThisStream(held.Delivery);
            }

            while (await call.ResponseStream.MoveNext(drainCts.Token))
            {
                if (ct.IsCancellationRequested)
                {
                    continue; // stopping: let the server finish, but hand out nothing more
                }

                var response = call.ResponseStream.Current;
                switch (response.PayloadCase)
                {
                    case global::DaprMQ.ApiServer.Grpc.ConsumeResponse.PayloadOneofCase.Delivered:
                        var delivered = response.Delivered;
                        var payload = new GrpcPayload(
                            delivered.BodyCase == global::DaprMQ.ApiServer.Grpc.ConsumeDelivered.BodyOneofCase.Payload ? delivered.Payload : null,
                            delivered.BodyCase == global::DaprMQ.ApiServer.Grpc.ConsumeDelivered.BodyOneofCase.PayloadRaw ? delivered.PayloadRaw.ToByteArray() : null,
                            NullIfEmpty(delivered.ContentType));
                        yield return OnThisStream(new QueueDelivery
                        {
                            LockId = delivered.LockId,
                            Text = payload.Text,
                            Bytes = payload.Bytes,
                            ObjectClaimToken = NullIfEmpty(delivered.ObjectClaimToken),
                            PayloadSize = delivered.ObjectClaimToken.Length > 0 ? delivered.PayloadSize : null,
                            PayloadIsText = delivered.ObjectClaimToken.Length > 0 ? delivered.PayloadIsText : null,
                            ContentType = payload.ContentType,
                            OpenPayloadAsync = OpenPayloadFor(delivered.ObjectClaimToken, payload),
                            Priority = delivered.Priority,
                            LockExpiresAt = delivered.LockExpiresAt,
                            DeliveryCount = delivered.DeliveryCount,
                            ExpiryAt = delivered.HasExpiryAt ? delivered.ExpiryAt : null,
                            ExpiryTtlSeconds = delivered.HasExpiryTtlSeconds ? delivered.ExpiryTtlSeconds : null,
                            OriginalExpiryTtlSeconds = delivered.HasOriginalExpiryTtlSeconds ? delivered.OriginalExpiryTtlSeconds : null,
                            ApplicationProperties = ApplicationPropertyMaps.From(delivered.ApplicationProperties),
                            AckAsync = Unbound,
                            NackAsync = Unbound,
                            DeadLetterAsync = Unbound
                        });
                        break;

                    case global::DaprMQ.ApiServer.Grpc.ConsumeResponse.PayloadOneofCase.SettleFailed:
                        var failed = response.SettleFailed;
                        options.OnSettleFailed?.Invoke(failed.LockId, MapLockError(failed.ErrorCode, failed.Message));
                        break;

                    case global::DaprMQ.ApiServer.Grpc.ConsumeResponse.PayloadOneofCase.LockLost:
                        options.OnLockLost?.Invoke(response.LockLost.LockId, response.LockLost.Reason);
                        break;

                    case global::DaprMQ.ApiServer.Grpc.ConsumeResponse.PayloadOneofCase.Draining:
                        yield break; // closes the stream, once the server has applied the settles sent on it

                    case global::DaprMQ.ApiServer.Grpc.ConsumeResponse.PayloadOneofCase.Error:
                        throw MapLockError(response.Error.ErrorCode, response.Error.Message);
                }
            }

            ct.ThrowIfCancellationRequested();
        }
        finally
        {
            await HalfCloseAsync();
            try
            {
                while (await call.ResponseStream.MoveNext(drainCts.Token))
                {
                }
            }
            catch
            {
                // drain timed out, or the stream had already failed
            }
        }
    }

    private static global::DaprMQ.ApiServer.Grpc.ConsumeHeldLock ToWire(HeldLock held)
    {
        var wire = new global::DaprMQ.ApiServer.Grpc.ConsumeHeldLock { LockId = held.Delivery.LockId };
        if (held.StartedAgo is { } ago)
        {
            wire.StartedSecondsAgo = (int)ago.TotalSeconds;
        }
        return wire;
    }

    /// <summary>
    /// Waits until the server reports SERVING for <paramref name="service"/> over the standard gRPC
    /// health protocol (grpc.health.v1.Health/Watch). The default,
    /// <see cref="OperationsHealthService"/>, means queue operations can be served end to end;
    /// "daprmq.DaprMQ" means just this server instance is ready. Reconnects while the server isn't
    /// listening; has no deadline of its own, so bound it with <paramref name="ct"/>.
    /// </summary>
    /// <exception cref="NotSupportedException">The server doesn't expose the health service.</exception>
    public async Task WaitForReadyAsync(string service = OperationsHealthService, CancellationToken ct = default)
    {
        var healthClient = _healthClient
            ?? throw new InvalidOperationException("This DaprMQClient was created without a health client.");
        var backoff = ReadyBackoffInitial;

        while (true)
        {
            try
            {
                using var call = healthClient.Watch(new HealthCheckRequest { Service = service }, cancellationToken: ct);
                await foreach (var response in call.ResponseStream.ReadAllAsync(ct))
                {
                    if (response.Status == HealthCheckResponse.Types.ServingStatus.Serving)
                    {
                        return;
                    }
                    backoff = ReadyBackoffInitial;
                }
                // Stream ended before SERVING (e.g. server shutting down) - reconnect.
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Unimplemented)
            {
                throw new NotSupportedException("The DaprMQ server does not expose the gRPC health service; upgrade the server.", ex);
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Cancelled && ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ct);
            }
            catch (RpcException ex) when (ex.StatusCode == StatusCode.Unavailable)
            {
                // Server not listening yet - retry with backoff.
            }

            await Task.Delay(backoff, ct);
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, ReadyBackoffMax.Ticks));
        }
    }

    /// <summary>
    /// Sends one REST call under the retry contract (sdks/testing/RETRIES_AND_READINESS.md):
    /// not-delivered failures are retried within <see cref="DaprMQRetryOptions.Timeout"/>, unknown
    /// outcomes only when <paramref name="unknownIsRetryable"/>. Every attempt tells the server how
    /// much retry time is left (daprmq-retry-timeout); it never cuts a delivered call short, which
    /// runs until the caller cancels or HttpClient.Timeout. Returns any other response to map.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        string operation, string queueId, Func<HttpRequestMessage> build, bool unknownIsRetryable,
        IReadOnlyList<string?>? idempotencyKeys, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, bool canRetry = true)
    {
        var retries = canRetry && _retry.Timeout > TimeSpan.Zero;
        var deadline = DateTimeOffset.UtcNow + _retry.Timeout;
        var backoff = _retry.InitialBackoff;

        while (true)
        {
            var remaining = deadline - DateTimeOffset.UtcNow;
            using var request = build();
            if (retries)
            {
                var ms = Math.Max(1, (long)remaining.TotalMilliseconds);
                request.Headers.Add(RetryTimeoutHeader, ms.ToString(CultureInfo.InvariantCulture));
            }

            DeliveryOutcome outcome;
            string reason;
            try
            {
                var response = await _httpClient.SendAsync(request, completion, ct);
                var marker = response.Headers.TryGetValues(DeliveryMarkerHeader, out var values) ? values.FirstOrDefault() : null;
                if (marker is not ("not-delivered" or "unknown"))
                {
                    return response;
                }

                outcome = marker == "not-delivered" ? DeliveryOutcome.NotDelivered : DeliveryOutcome.Unknown;
                reason = await ReadErrorMessageAsync(response, ct);
                response.Dispose();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                // HttpClient.Timeout cut the attempt off after it was sent.
                outcome = DeliveryOutcome.Unknown;
                reason = $"no response in time ({ex.Message})";
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError is HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError)
            {
                outcome = DeliveryOutcome.NotDelivered; // nothing was sent
                reason = ex.Message;
            }
            catch (HttpRequestException ex)
            {
                outcome = DeliveryOutcome.Unknown; // sent, then the connection broke
                reason = ex.Message;
            }

            var retryable = outcome == DeliveryOutcome.NotDelivered || unknownIsRetryable;
            var delay = TimeSpan.FromTicks((long)(Random.Shared.NextDouble() * backoff.Ticks));
            var timeLeft = deadline - DateTimeOffset.UtcNow - delay;
            if (!retries || !retryable || timeLeft < _retry.MinAttemptWindow)
            {
                throw outcome == DeliveryOutcome.NotDelivered
                    ? new DaprMQUnavailableException($"DaprMQ is unavailable; {operation} was not performed: {reason}", operation, queueId)
                    : new DeliveryUnknownException($"The outcome of {operation} is unknown: it may or may not have been performed ({reason})", operation, queueId, idempotencyKeys);
            }

            await Task.Delay(delay, ct);
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _retry.MaxBackoff.Ticks));
        }
    }

    private enum DeliveryOutcome
    {
        NotDelivered,
        Unknown,
    }

    public async ValueTask DisposeAsync()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }

        if (_ownsGrpcChannel && _grpcChannel != null)
        {
            await _grpcChannel.ShutdownAsync();
        }
    }

    private static string Path(string queueId, string suffix) => $"queue/{Uri.EscapeDataString(queueId)}/{suffix}";

    private static HttpRequestMessage BuildJsonRequest(string path, object body, string? leaseId)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, options: JsonOptions)
        };
        if (leaseId != null)
        {
            request.Headers.Add("daprmq-lease-id", leaseId);
        }
        return request;
    }

    private static async Task<T> ReadRequiredAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, ct)
            ?? throw new DaprMQException($"Empty or malformed response body from {response.RequestMessage?.RequestUri}");
    }

    private static async Task<string> ReadErrorMessageAsync(HttpResponseMessage response, CancellationToken ct)
    {
        try
        {
            var error = await response.Content.ReadFromJsonAsync<ErrorResponseWire>(JsonOptions, ct);
            return error?.Message ?? $"Request failed with status {(int)response.StatusCode}";
        }
        catch
        {
            return $"Request failed with status {(int)response.StatusCode}";
        }
    }

    private static async Task<DaprMQException> MapGenericErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var message = await ReadErrorMessageAsync(response, ct);
        return response.StatusCode switch
        {
            HttpStatusCode.BadRequest => new ValidationException(message),
            HttpStatusCode.NotFound => new ActorNotFoundException(message),
            HttpStatusCode.RequestEntityTooLarge => new PayloadTooLargeException(message),
            _ => new DaprMQException(message)
        };
    }

    private static DaprMQException MapLockError(string? errorCode, string message) => errorCode switch
    {
        "LOCK_NOT_FOUND" => new LockNotFoundException(message),
        "LOCK_EXPIRED" => new LockExpiredException(message),
        "SESSION_LEASE_EXPIRED" => new SessionLeaseExpiredException(message),
        "INVALID_LEASE_ID" => new InvalidLeaseIdException(message),
        "INVALID_LOCK_ID" or "INVALID_TTL" or "VALIDATION_ERROR" or "INVALID_ARGUMENT" => new ValidationException(message),
        _ => new DaprMQException(message, errorCode)
    };

    private static DaprMQException MapSessionError(string errorCode, string message) => errorCode switch
    {
        "SESSION_NOT_FOUND" => new SessionNotFoundException(message),
        "SESSION_LOCKED" => new SessionLockedException(message),
        "NO_SESSIONS_AVAILABLE" => new NoSessionsAvailableException(message),
        "SESSION_ACTOR_UNAVAILABLE" => new SessionActorUnavailableException(message),
        _ => new DaprMQException(message, errorCode)
    };
}
