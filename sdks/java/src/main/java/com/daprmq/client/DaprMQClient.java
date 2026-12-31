package com.daprmq.client;

import com.daprmq.client.errors.ActorNotFoundException;
import com.daprmq.client.errors.DaprMQException;
import com.daprmq.client.errors.DaprMQUnavailableException;
import com.daprmq.client.errors.DeliveryUnknownException;
import com.daprmq.client.errors.InvalidLeaseIdException;
import com.daprmq.client.errors.LockExpiredException;
import com.daprmq.client.errors.LockNotFoundException;
import com.daprmq.client.errors.ObjectClaimExpiredException;
import com.daprmq.client.errors.ObjectNotFoundException;
import com.daprmq.client.errors.ObjectStoreFullException;
import com.daprmq.client.errors.PayloadTooLargeException;
import com.daprmq.client.errors.ScheduleNotFoundException;
import com.daprmq.client.errors.SessionActorUnavailableException;
import com.daprmq.client.errors.SessionLeaseExpiredException;
import com.daprmq.client.errors.SessionLockedException;
import com.daprmq.client.errors.SessionNotFoundException;
import com.daprmq.client.errors.ValidationException;
import com.daprmq.client.internal.Json;
import com.daprmq.client.types.AcknowledgeBatchResult;
import com.daprmq.client.types.DequeueLockedItem;
import com.daprmq.client.types.DequeueLockedResult;
import com.daprmq.client.types.DequeueStreamResult;
import com.daprmq.client.types.EnqueueItem;
import com.daprmq.client.types.EnqueueResult;
import com.daprmq.client.types.EnqueueStreamOptions;
import com.daprmq.client.types.LockAcknowledgeResult;
import com.daprmq.client.types.MessageExpiry;
import com.daprmq.client.types.NackResult;
import com.daprmq.client.types.PayloadStream;
import com.daprmq.client.types.SessionLease;
import com.daprmq.client.types.StreamedItem;
import com.daprmq.grpc.DaprMQGrpc;
import com.fasterxml.jackson.databind.JsonNode;
import io.grpc.ManagedChannel;
import io.grpc.netty.shaded.io.grpc.netty.NettyChannelBuilder;
import io.grpc.netty.shaded.io.netty.channel.ChannelOption;
import io.grpc.Status;
import io.grpc.StatusRuntimeException;
import io.grpc.health.v1.HealthCheckRequest;
import io.grpc.health.v1.HealthCheckResponse;
import io.grpc.health.v1.HealthGrpc;

import java.io.IOException;
import java.net.ConnectException;
import java.net.URI;
import java.net.http.HttpConnectTimeoutException;
import java.net.URLEncoder;
import java.io.InputStream;
import java.net.http.HttpClient;
import java.net.http.HttpRequest;
import java.net.http.HttpResponse;
import java.nio.charset.StandardCharsets;
import java.time.Duration;
import java.util.ArrayList;
import java.util.Base64;
import java.util.Iterator;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.CancellationException;
import java.util.concurrent.ThreadLocalRandom;
import java.util.concurrent.TimeUnit;
import java.util.function.Supplier;

/**
 * REST-backed for every operation except {@link #consumeSession}, which is the one method built
 * on the {@code ConsumeSession} gRPC streaming RPC - everything else (enqueue, dequeueLocked,
 * acknowledge, extendLock, deadLetter, nack, acceptSession, renewSessionLease, releaseSession) is a
 * plain HTTP call under the hood.
 */
public final class DaprMQClient implements AutoCloseable, SessionCapableClient, QueueCapableClient {
    /** The health service {@link #waitForReady()} watches by default: queue operations can be served. */
    public static final String OPERATIONS_HEALTH_SERVICE = "daprmq.DaprMQ.operations";

    /**
     * The largest gRPC message the SDK's own channel accepts: 16 MiB. gRPC's 4 MB default rejects a
     * Consume delivery of an item at the 4 MiB inline delivery cap once its frame is added. A channel
     * you build yourself and pass in needs the same {@code maxInboundMessageSize}.
     */
    public static final int MAX_RECEIVE_MESSAGE_BYTES = 16 * 1024 * 1024;
    private static final String DELIVERY_MARKER = "daprmq-delivery";
    private static final String RETRY_TIMEOUT_HEADER = "daprmq-retry-timeout";
    /** Each attempt's own limit: matches the server's per-call safety limit (DELIVERY_ATTEMPT_MAX_SECONDS). */
    private static final Duration ATTEMPT_TIMEOUT = Duration.ofSeconds(100);

    private final String httpBaseUrl;
    private final HttpClient httpClient;
    private final DaprMQGrpc.DaprMQStub asyncStub;
    private final HealthGrpc.HealthBlockingStub healthStub;
    private final RetryOptions retry;
    private final ManagedChannel ownedChannel;
    private final Runnable retryConnection;

    /**
     * DI-friendly constructor - the caller already owns {@code grpcChannel}'s lifecycle; it is not
     * shut down by {@link #close()}.
     */
    public DaprMQClient(String httpBaseUrl, ManagedChannel grpcChannel) {
        this(httpBaseUrl, grpcChannel, RetryOptions.defaults());
    }

    /** As {@link #DaprMQClient(String, ManagedChannel)}, with retry behaviour. */
    public DaprMQClient(String httpBaseUrl, ManagedChannel grpcChannel, RetryOptions retry) {
        this(httpBaseUrl, HttpClient.newHttpClient(), DaprMQGrpc.newStub(grpcChannel), HealthGrpc.newBlockingStub(grpcChannel), retry, null, grpcChannel::resetConnectBackoff);
    }

    /** Test seam - lets tests substitute a mock/in-process stub directly. */
    DaprMQClient(String httpBaseUrl, HttpClient httpClient, DaprMQGrpc.DaprMQStub asyncStub) {
        this(httpBaseUrl, httpClient, asyncStub, null, RetryOptions.defaults());
    }

    /** Test seam - also substitutes the health stub and retry behaviour. */
    DaprMQClient(String httpBaseUrl, HttpClient httpClient, DaprMQGrpc.DaprMQStub asyncStub, HealthGrpc.HealthBlockingStub healthStub, RetryOptions retry) {
        this(httpBaseUrl, httpClient, asyncStub, healthStub, retry, null, () -> { });
    }

    private DaprMQClient(String httpBaseUrl, HttpClient httpClient, DaprMQGrpc.DaprMQStub asyncStub,
                         HealthGrpc.HealthBlockingStub healthStub, RetryOptions retry, ManagedChannel ownedChannel, Runnable retryConnection) {
        this.httpBaseUrl = httpBaseUrl.replaceAll("/+$", "");
        this.httpClient = httpClient;
        this.asyncStub = asyncStub;
        this.healthStub = healthStub;
        this.retry = retry;
        this.ownedChannel = ownedChannel;
        this.retryConnection = retryConnection;
    }

    /** Convenience factory - builds and owns a plaintext gRPC channel, closed by {@link #close()}. */
    public static DaprMQClient create(String httpBaseUrl, String grpcTarget) {
        return create(httpBaseUrl, grpcTarget, RetryOptions.defaults());
    }

    /** As {@link #create(String, String)}, with retry behaviour. */
    public static DaprMQClient create(String httpBaseUrl, String grpcTarget, RetryOptions retry) {
        ManagedChannel channel = NettyChannelBuilder.forTarget(grpcTarget).usePlaintext()
                // Notice a connection that died silently within about 20 seconds, and don't let one attempt to
                // reconnect take long (the default is 20 seconds): a consumer's locks are running out.
                .keepAliveTime(10, TimeUnit.SECONDS)
                .keepAliveTimeout(10, TimeUnit.SECONDS)
                // A server that is shutting down waits for this connection, which grpc-java leaves open once its streams
                // have ended, until another frame arrives: an idle connection's next ping.
                .keepAliveWithoutCalls(true)
                .withOption(ChannelOption.CONNECT_TIMEOUT_MILLIS, 5_000)
                .maxInboundMessageSize(MAX_RECEIVE_MESSAGE_BYTES)
                .build();
        return new DaprMQClient(httpBaseUrl, HttpClient.newHttpClient(), DaprMQGrpc.newStub(channel), HealthGrpc.newBlockingStub(channel), retry, channel, channel::resetConnectBackoff);
    }

    public EnqueueResult enqueue(String queueId, List<EnqueueItem> items) {
        // Keys are fixed before the first attempt, so a retry re-sends the same ones.
        List<String> keys = new ArrayList<>();
        List<Map<String, Object>> wireItems = new ArrayList<>();
        for (EnqueueItem i : items) {
            String key = i.idempotencyKey() != null ? i.idempotencyKey()
                    : retry.autoIdempotencyKeys() ? UUID.randomUUID().toString().replace("-", "") : null;
            keys.add(key);
            Map<String, Object> m = new LinkedHashMap<>();
            if (i.text() != null) {
                m.put("payload", i.text());
            }
            if (i.bytes() != null) {
                m.put("payloadBase64", Base64.getEncoder().encodeToString(i.bytes()));
            }
            if (i.contentType() != null) {
                m.put("contentType", i.contentType());
            }
            m.put("priority", i.priority());
            m.put("idempotencyKey", key);
            m.put("sessionId", i.sessionId());
            if (i.expiryTtlSeconds() != null) {
                m.put("expiryTtlSeconds", i.expiryTtlSeconds());
            }
            if (i.deliverAt() != null) {
                m.put("deliverAt", i.deliverAt().toString());
            }
            if (i.applicationProperties() != null && !i.applicationProperties().isEmpty()) {
                m.put("applicationProperties", i.applicationProperties());
            }
            wireItems.add(m);
        }
        Map<String, Object> body = new LinkedHashMap<>();
        body.put("items", wireItems);

        // An unknown outcome is only safe to repeat when the server can de-duplicate every item.
        boolean allKeyed = keys.stream().allMatch(k -> k != null);
        HttpResponse<String> response = send("enqueue", queueId, jsonRequest(path(queueId, "enqueue"), body, null), allKeyed, keys);
        if (!isSuccess(response.statusCode())) {
            throw mapGenericError(response.statusCode(), response.body());
        }

        JsonNode result = Json.requireParsed(response.body(), response.uri().toString());
        return new EnqueueResult(
                result.path("success").asBoolean(),
                result.path("message").asText(),
                result.path("itemsEnqueued").asInt(),
                result.path("itemsDeduplicated").asInt(0),
                result.path("itemsScheduled").asInt(0),
                scheduleIds(result.path("scheduleIds")));
    }

    private static List<String> scheduleIds(JsonNode ids) {
        if (!ids.isArray()) {
            return null;
        }
        List<String> out = new ArrayList<>();
        ids.forEach(id -> out.add(id.asText()));
        return List.copyOf(out);
    }

    /**
     * Cancels a scheduled item before it is delivered. Throws {@link ScheduleNotFoundException} once it has
     * been delivered, was already cancelled, or never existed.
     */
    public void cancelScheduled(String queueId, String scheduleId) {
        // Not repeated on an unknown outcome: a second cancel of one that went through is SCHEDULE_NOT_FOUND.
        HttpRequest.Builder request = HttpRequest.newBuilder()
                .uri(URI.create(path(queueId, "scheduled/" + encode(scheduleId))))
                .DELETE();
        HttpResponse<String> response = send("cancelScheduled", queueId, request, false, null);
        if (isSuccess(response.statusCode())) {
            return;
        }
        if (response.statusCode() == 404) {
            throw new ScheduleNotFoundException(Json.errorMessageFrom(response.body(), 404));
        }
        throw mapGenericError(response.statusCode(), response.body());
    }

    /** Streams one item's payload to the queue. Not retried: a forward-only stream can't be resent. */
    public EnqueueResult enqueueStream(String queueId, InputStream content, String contentType) {
        return enqueueStream(queueId, content, contentType, EnqueueStreamOptions.defaults());
    }

    public EnqueueResult enqueueStream(String queueId, InputStream content, String contentType, EnqueueStreamOptions options) {
        return enqueueStream(queueId, () -> content, contentType, options, false);
    }

    /**
     * Streams one item's payload to the queue, opening {@code source} once per attempt, so a failed
     * attempt can be retried from the start (for example {@code () -> Files.newInputStream(path)}).
     */
    public EnqueueResult enqueueStream(String queueId, Supplier<InputStream> source, String contentType, EnqueueStreamOptions options) {
        return enqueueStream(queueId, source, contentType, options, true);
    }

    private EnqueueResult enqueueStream(String queueId, Supplier<InputStream> source, String contentType,
                                        EnqueueStreamOptions options, boolean canRetry) {
        EnqueueStreamOptions o = options == null ? EnqueueStreamOptions.defaults() : options;
        // Fixed before the first attempt, so a retry re-sends the same key.
        String key = o.idempotencyKey() != null ? o.idempotencyKey()
                : retry.autoIdempotencyKeys() ? UUID.randomUUID().toString().replace("-", "") : null;
        HttpRequest.Builder request = HttpRequest.newBuilder()
                .uri(URI.create(path(queueId, "enqueue-stream")))
                .header("content-type", contentType)
                .header("daprmq-priority", String.valueOf(o.priority()))
                // The publisher calls source once per attempt.
                .POST(HttpRequest.BodyPublishers.ofInputStream(source));
        if (key != null) {
            request.header("daprmq-idempotency-key", key);
        }
        if (o.sessionId() != null) {
            request.header("daprmq-session-id", o.sessionId());
        }
        if (o.expiryTtlSeconds() != null) {
            request.header("daprmq-expiry-ttl-seconds", String.valueOf(o.expiryTtlSeconds()));
        }
        if (o.deliverAt() != null) {
            request.header("daprmq-deliver-at", o.deliverAt().toString());
        }
        if (o.applicationProperties() != null) {
            o.applicationProperties().forEach((k, v) -> request.header(APP_PROPERTY_PREFIX + k, percentEncode(v)));
        }

        HttpResponse<String> response = send("enqueueStream", queueId, request, key != null,
                key == null ? null : List.of(key), HttpResponse.BodyHandlers.ofString(), canRetry, null);
        int status = response.statusCode();
        if (!isSuccess(status)) {
            String message = Json.errorMessageFrom(response.body(), status);
            throw switch (status) {
                case 413 -> new PayloadTooLargeException(message);
                case 507 -> new ObjectStoreFullException(message);
                default -> mapGenericError(status, response.body());
            };
        }
        JsonNode result = Json.requireParsed(response.body(), response.uri().toString());
        return new EnqueueResult(
                result.path("success").asBoolean(),
                result.path("message").asText(),
                result.path("itemsEnqueued").asInt(),
                result.path("itemsDeduplicated").asInt(0),
                result.path("itemsScheduled").asInt(0),
                scheduleIds(result.path("scheduleIds")));
    }

    public DequeueStreamResult dequeueStream(String queueId) {
        return dequeueStream(queueId, 30, null, false);
    }

    /**
     * Locks one item and returns its payload as a stream, however large; null when the queue is
     * empty. The call returns once the headers arrive. The lock starts then, so reading the payload
     * counts against {@code lockTtlSeconds}. Close the item, then settle it by lock id.
     */
    public DequeueStreamResult dequeueStream(String queueId, int lockTtlSeconds, String leaseId, boolean allowCompetingConsumers) {
        HttpRequest.Builder request = HttpRequest.newBuilder()
                .uri(URI.create(path(queueId, "dequeue-stream")))
                .header("daprmq-require-ack", "true")
                .header("daprmq-ttl-seconds", String.valueOf(lockTtlSeconds))
                .POST(HttpRequest.BodyPublishers.noBody());
        if (leaseId != null) {
            request.header("daprmq-lease-id", leaseId);
        }
        if (allowCompetingConsumers) {
            request.header("daprmq-allow-competing-consumers", "true");
        }

        // ofInputStream returns once the headers arrive; the body is the payload, read by the caller.
        HttpResponse<InputStream> response = send("dequeueStream", queueId, request, false, null,
                HttpResponse.BodyHandlers.ofInputStream(), true, ATTEMPT_TIMEOUT);
        int status = response.statusCode();
        if (status == 204) {
            bodyText(response.body());
            return null;
        }
        if (status == 423) {
            JsonNode locked = Json.tryParse(bodyText(response.body()));
            return new DequeueStreamResult(null, true, locked == null ? null : Json.textOrNull(locked, "message"));
        }
        if (!isSuccess(status)) {
            String message = Json.errorMessageFrom(bodyText(response.body()), status);
            throw status == 410 ? new SessionLeaseExpiredException(message) : new ValidationException(message);
        }

        var headers = response.headers();
        String lockId = headers.firstValue("daprmq-lock-id").orElse(null);
        if (lockId == null) {
            bodyText(response.body());
            throw new DaprMQException("dequeue-stream returned no daprmq-lock-id");
        }
        return new DequeueStreamResult(new StreamedItem(
                response.body(),
                headers.firstValue("content-type").orElse("application/octet-stream"),
                headers.firstValueAsLong("content-length").isPresent() ? headers.firstValueAsLong("content-length").getAsLong() : null,
                headers.firstValue("daprmq-priority").map(Integer::parseInt).orElse(0),
                lockId,
                headers.firstValue("daprmq-lock-expires-at").map(Double::parseDouble).orElse(0d),
                headers.firstValue("daprmq-delivery-count").map(Integer::parseInt).orElse(1),
                headers.firstValue("daprmq-expiry-at").map(Double::parseDouble).orElse(null),
                propertiesFromHeaders(headers)), false, null);
    }

    /** Opens the payload behind a claim token from a buffered delivery, as a stream. */
    public PayloadStream openObject(String objectClaimToken) {
        HttpRequest.Builder request = HttpRequest.newBuilder()
                .uri(URI.create(httpBaseUrl + "/object/" + encode(objectClaimToken)))
                .GET();
        // A read: repeating one whose outcome is unknown is safe.
        HttpResponse<InputStream> response = send("openObject", null, request, true, null,
                HttpResponse.BodyHandlers.ofInputStream(), true, ATTEMPT_TIMEOUT);
        int status = response.statusCode();
        if (!isSuccess(status)) {
            String body = bodyText(response.body());
            String message = Json.errorMessageFrom(body, status);
            throw switch (status) {
                case 400 -> new ValidationException(message);
                case 410 -> new ObjectClaimExpiredException(message);
                case 404 -> new ObjectNotFoundException(message);
                default -> mapGenericError(status, body);
            };
        }
        var headers = response.headers();
        return new PayloadStream(
                response.body(),
                headers.firstValue("content-type").orElse("application/octet-stream"),
                headers.firstValueAsLong("content-length").isPresent() ? headers.firstValueAsLong("content-length").getAsLong() : null);
    }

    public DequeueLockedResult dequeueLocked(String queueId) {
        return dequeueLocked(queueId, 1, 30, null);
    }

    public DequeueLockedResult dequeueLocked(String queueId, int count, int lockTtlSeconds, String leaseId) {
        return dequeueLocked(queueId, count, lockTtlSeconds, leaseId, false);
    }

    /**
     * {@code allowCompetingConsumers} lets several consumers hold locks on the queue at once (the
     * server otherwise answers 423 Locked while any lock is outstanding) - needed when scaling a
     * consumer out to multiple replicas.
     */
    public DequeueLockedResult dequeueLocked(String queueId, int count, int lockTtlSeconds, String leaseId, boolean allowCompetingConsumers) {
        Map<String, String> headers = new LinkedHashMap<>();
        headers.put("daprmq-require-ack", "true");
        headers.put("daprmq-count", String.valueOf(count));
        headers.put("daprmq-ttl-seconds", String.valueOf(lockTtlSeconds));
        if (leaseId != null) {
            headers.put("daprmq-lease-id", leaseId);
        }
        if (allowCompetingConsumers) {
            headers.put("daprmq-allow-competing-consumers", "true");
        }

        HttpRequest.Builder request = HttpRequest.newBuilder().uri(URI.create(path(queueId, "dequeue"))).POST(HttpRequest.BodyPublishers.noBody());
        headers.forEach(request::header);
        HttpResponse<String> response = send("dequeueLocked", queueId, request, false, null);

        if (response.statusCode() == 204) {
            return null;
        }

        if (response.statusCode() == 423) {
            JsonNode locked = Json.tryParse(response.body());
            String message = locked == null ? null : Json.textOrNull(locked, "message");
            return new DequeueLockedResult(List.of(), true, message);
        }

        if (!isSuccess(response.statusCode())) {
            String message = Json.errorMessageFrom(response.body(), response.statusCode());
            // Dequeue's guard rejection carries no wire error code - 410 here is unambiguously the
            // session-lease guard (plain lock expiry doesn't apply to Dequeue), 400 covers both a
            // bad/missing daprmq-lease-id and ordinary request validation (e.g. bad count).
            throw response.statusCode() == 410 ? new SessionLeaseExpiredException(message) : new ValidationException(message);
        }

        JsonNode result = Json.requireParsed(response.body(), response.uri().toString());
        List<DequeueLockedItem> items = new ArrayList<>();
        for (JsonNode i : result.path("items")) {
            MessageExpiry expiry = new MessageExpiry(
                    i.hasNonNull("expiryAt") ? i.get("expiryAt").asDouble() : null,
                    i.hasNonNull("expiryTtlSeconds") ? i.get("expiryTtlSeconds").asInt() : null,
                    i.hasNonNull("originalExpiryTtlSeconds") ? i.get("originalExpiryTtlSeconds").asInt() : null);
            String token = Json.textOrNull(i, "objectClaimToken");
            items.add(new DequeueLockedItem(
                    Json.textOrNull(i, "payload"),
                    i.hasNonNull("payloadBase64") ? Base64.getDecoder().decode(i.get("payloadBase64").asText()) : null,
                    i.path("priority").asInt(), i.path("lockId").asText(), i.path("lockExpiresAt").asDouble(), expiry,
                    token == null || token.isEmpty() ? null : token,
                    i.hasNonNull("payloadSize") ? i.get("payloadSize").asLong() : null,
                    token == null || token.isEmpty() ? null : i.path("payloadIsText").asBoolean(false),
                    Json.textOrNull(i, "contentType"),
                    propertiesOf(i.path("applicationProperties")),
                    i.path("deliveryCount").asInt(1)));
        }
        return new DequeueLockedResult(items, result.path("locked").asBoolean(), Json.textOrNull(result, "message"));
    }

    public void acknowledge(String queueId, String lockId) {
        acknowledge(queueId, lockId, null);
    }

    public void acknowledge(String queueId, String lockId, String leaseId) {
        Map<String, Object> body = Map.of("lockId", lockId);
        HttpResponse<String> response = postJson("acknowledge", queueId, path(queueId, "acknowledge"), body, leaseId);
        if (isSuccess(response.statusCode())) {
            return;
        }

        JsonNode parsed = Json.tryParse(response.body());
        String errorCode = parsed == null ? null : Json.textOrNull(parsed, "errorCode");
        String message = (parsed != null && parsed.hasNonNull("message"))
                ? parsed.get("message").asText()
                : Json.errorMessageFrom(response.body(), response.statusCode());
        throw mapLockError(errorCode, message);
    }

    public AcknowledgeBatchResult acknowledgeBatch(String queueId, List<String> lockIds) {
        return acknowledgeBatch(queueId, lockIds, null);
    }

    /**
     * Acknowledges up to 1,000 locks in one call, with an outcome per lock: one lock that expired or
     * was already settled does not fail the rest. Throws only for whole-call failures (bad lease,
     * invalid request). An unknown outcome is retried automatically, since re-sending is harmless;
     * after such a retry, {@code LOCK_NOT_FOUND} can mean "already settled".
     */
    public AcknowledgeBatchResult acknowledgeBatch(String queueId, List<String> lockIds, String leaseId) {
        Map<String, Object> body = Map.of("lockIds", lockIds);
        HttpResponse<String> response = send("acknowledgeBatch", queueId,
                jsonRequest(path(queueId, "acknowledge-batch"), body, leaseId), true, null);
        JsonNode parsed = Json.tryParse(response.body());
        if (isSuccess(response.statusCode())) {
            List<LockAcknowledgeResult> results = new ArrayList<>();
            if (parsed != null) {
                for (JsonNode r : parsed.path("results")) {
                    results.add(new LockAcknowledgeResult(r.path("lockId").asText(), r.path("outcome").asText()));
                }
            }
            return new AcknowledgeBatchResult(parsed == null ? 0 : parsed.path("itemsAcknowledged").asInt(0), results);
        }

        String errorCode = parsed == null ? null : Json.textOrNull(parsed, "errorCode");
        String message = (parsed != null && parsed.hasNonNull("message"))
                ? parsed.get("message").asText()
                : Json.errorMessageFrom(response.body(), response.statusCode());
        throw mapLockError(errorCode, message);
    }

    public void extendLock(String queueId, String lockId, int additionalTtlSeconds) {
        extendLock(queueId, lockId, additionalTtlSeconds, null);
    }

    public void extendLock(String queueId, String lockId, int additionalTtlSeconds, String leaseId) {
        Map<String, Object> body = new LinkedHashMap<>();
        body.put("lockId", lockId);
        body.put("additionalTtlSeconds", additionalTtlSeconds);

        HttpResponse<String> response = postJson("extendLock", queueId, path(queueId, "extend-lock"), body, leaseId);
        if (isSuccess(response.statusCode())) {
            return;
        }

        String message = Json.errorMessageFrom(response.body(), response.statusCode());
        // ExtendLock's error body carries no wire error code (unlike Acknowledge/DeadLetter), so
        // this is a best-effort status-based mapping only.
        throw switch (response.statusCode()) {
            case 410 -> new LockExpiredException(message);
            case 404 -> new LockNotFoundException(message);
            default -> new ValidationException(message);
        };
    }

    public void deadLetter(String queueId, String lockId) {
        deadLetter(queueId, lockId, null);
    }

    public void deadLetter(String queueId, String lockId, String leaseId) {
        Map<String, Object> body = Map.of("lockId", lockId);
        HttpResponse<String> response = postJson("deadLetter", queueId, path(queueId, "deadletter"), body, leaseId);
        if (isSuccess(response.statusCode())) {
            return;
        }

        JsonNode parsed = Json.tryParse(response.body());
        String errorCode = parsed == null ? null : Json.textOrNull(parsed, "errorCode");
        String message = (parsed != null && parsed.hasNonNull("message"))
                ? parsed.get("message").asText()
                : Json.errorMessageFrom(response.body(), response.statusCode());
        throw mapLockError(errorCode, message);
    }

    public NackResult nack(String queueId, String lockId) {
        return nack(queueId, lockId, null);
    }

    /**
     * Returns a locked item to its original position in the queue. Counts as a delivery attempt:
     * past the server's max delivery count the item is dead-lettered instead
     * ({@link NackResult#deadLettered()}).
     */
    public NackResult nack(String queueId, String lockId, String leaseId) {
        Map<String, Object> body = Map.of("lockId", lockId);
        HttpResponse<String> response = postJson("nack", queueId, path(queueId, "nack"), body, leaseId);
        JsonNode parsed = Json.tryParse(response.body());
        if (isSuccess(response.statusCode())) {
            return new NackResult(
                    parsed != null && parsed.path("deadLettered").asBoolean(false),
                    parsed == null ? 0 : parsed.path("deliveryCount").asInt(0),
                    parsed == null ? null : Json.textOrNull(parsed, "dlqId"));
        }

        String errorCode = parsed == null ? null : Json.textOrNull(parsed, "errorCode");
        String message = (parsed != null && parsed.hasNonNull("message"))
                ? parsed.get("message").asText()
                : Json.errorMessageFrom(response.body(), response.statusCode());
        throw mapLockError(errorCode, message);
    }

    public SessionLease acceptSession(String queueId) {
        return acceptSession(queueId, null, 30);
    }

    public SessionLease acceptSession(String queueId, String sessionId, int leaseSeconds) {
        Map<String, Object> body = new LinkedHashMap<>();
        body.put("sessionId", sessionId);
        body.put("leaseSeconds", leaseSeconds);

        HttpResponse<String> response = postJson("acceptSession", queueId, path(queueId, "sessions/accept"), body, null);

        if (response.statusCode() == 204) {
            return null;
        }

        if (!isSuccess(response.statusCode())) {
            String message = Json.errorMessageFrom(response.body(), response.statusCode());
            throw switch (response.statusCode()) {
                case 404 -> new SessionNotFoundException(message);
                case 423 -> new SessionLockedException(message);
                case 502 -> new SessionActorUnavailableException(message);
                default -> new ValidationException(message);
            };
        }

        JsonNode result = Json.requireParsed(response.body(), response.uri().toString());
        return new SessionLease(result.path("sessionId").asText(), result.path("leaseId").asText(), result.path("leaseExpiresAt").asDouble());
    }

    public SessionLease renewSessionLease(String queueId, String sessionId, String leaseId) {
        return renewSessionLease(queueId, sessionId, leaseId, 30);
    }

    public SessionLease renewSessionLease(String queueId, String sessionId, String leaseId, int additionalSeconds) {
        Map<String, Object> body = new LinkedHashMap<>();
        body.put("leaseId", leaseId);
        body.put("additionalSeconds", additionalSeconds);

        HttpResponse<String> response = postJson("renewSessionLease", queueId, path(queueId, "sessions/" + encode(sessionId) + "/renew"), body, null);

        if (!isSuccess(response.statusCode())) {
            String message = Json.errorMessageFrom(response.body(), response.statusCode());
            throw response.statusCode() == 410 ? new SessionLeaseExpiredException(message) : new InvalidLeaseIdException(message);
        }

        JsonNode result = Json.requireParsed(response.body(), response.uri().toString());
        return new SessionLease(sessionId, leaseId, result.path("newExpiresAt").asDouble());
    }

    public void releaseSession(String queueId, String sessionId, String leaseId) {
        Map<String, Object> body = Map.of("leaseId", leaseId);
        HttpResponse<String> response = postJson("releaseSession", queueId, path(queueId, "sessions/" + encode(sessionId) + "/release"), body, null);
        if (!isSuccess(response.statusCode())) {
            throw new InvalidLeaseIdException(Json.errorMessageFrom(response.body(), response.statusCode()));
        }
    }

    public QueueStream consume(String queueId) {
        return consume(queueId, ConsumeOptions.defaults());
    }

    /**
     * Opens a Consume stream on a plain queue: the server keeps up to {@code prefetchCount} locked
     * items delivered, refills as they are settled, and renews their locks. Iterate the returned
     * stream's deliveries; {@link QueueStream#close()} returns the unsettled ones straight away. See
     * {@link QueueConsumer}, which runs a handler over one.
     */
    @Override
    public QueueStream consume(String queueId, ConsumeOptions options) {
        // The channel's own wait between failed attempts to connect grows to 2 minutes and can't be configured;
        // whoever reopens a stream paces it.
        retryConnection.run();
        return new QueueStream(asyncStub::consume, queueId, options, this::openObject);
    }

    public SessionStream consumeSession(String queueId) {
        return consumeSession(queueId, ConsumeSessionOptions.defaults());
    }

    /**
     * Managed consume loop for exactly one session: claims a session (any-available or targeted),
     * streams delivered items back, and lets the caller ack/deadLetter each one via the returned
     * stream's deliveries. See {@link SessionStream} and {@link SessionQueueConsumer} (which runs a
     * pool of these).
     */
    @Override
    public SessionStream consumeSession(String queueId, ConsumeSessionOptions options) {
        retryConnection.run(); // as in consume
        return new SessionStream(asyncStub::consumeSession, queueId, options, this::openObject);
    }

    /**
     * Blocks until queue operations can be served (gRPC health service
     * {@value #OPERATIONS_HEALTH_SERVICE}), or the thread is interrupted
     * ({@link CancellationException}).
     */
    public void waitForReady() {
        waitForReady(OPERATIONS_HEALTH_SERVICE, null);
    }

    /** As {@link #waitForReady()}, giving up after {@code timeout}: false if it ran out first. */
    public boolean waitForReady(Duration timeout) {
        return waitForReady(OPERATIONS_HEALTH_SERVICE, timeout);
    }

    /**
     * Waits until the server reports SERVING for {@code service} over the standard gRPC health
     * protocol (grpc.health.v1.Health/Watch); "daprmq.DaprMQ" means just this server instance is
     * ready. Reconnects while the server isn't listening.
     *
     * @param timeout how long to wait, or null for no limit
     * @return true once SERVING; false if {@code timeout} ran out first
     * @throws UnsupportedOperationException if the server doesn't expose the health service
     * @throws CancellationException if the thread is interrupted
     */
    public boolean waitForReady(String service, Duration timeout) {
        if (healthStub == null) {
            throw new IllegalStateException("This DaprMQClient was created without a gRPC channel or health stub.");
        }
        long deadline = timeout == null ? Long.MAX_VALUE : System.nanoTime() + timeout.toNanos();
        long backoffMillis = 250;

        while (true) {
            long remainingNanos = deadline - System.nanoTime();
            if (remainingNanos <= 0) {
                return false;
            }
            HealthGrpc.HealthBlockingStub stub = timeout == null ? healthStub : healthStub.withDeadlineAfter(remainingNanos, TimeUnit.NANOSECONDS);
            try {
                Iterator<HealthCheckResponse> stream = stub.watch(HealthCheckRequest.newBuilder().setService(service).build());
                while (stream.hasNext()) {
                    if (stream.next().getStatus() == HealthCheckResponse.ServingStatus.SERVING) {
                        return true;
                    }
                    backoffMillis = 250;
                }
                // Stream ended before SERVING (e.g. server shutting down) - reconnect.
            } catch (StatusRuntimeException e) {
                Status.Code code = e.getStatus().getCode();
                if (code == Status.Code.UNIMPLEMENTED) {
                    throw new UnsupportedOperationException("The DaprMQ server does not expose the gRPC health service; upgrade the server.", e);
                }
                if (code == Status.Code.DEADLINE_EXCEEDED) {
                    return false;
                }
                if (code == Status.Code.CANCELLED && Thread.currentThread().isInterrupted()) {
                    throw new CancellationException("waitForReady interrupted");
                }
                if (code != Status.Code.UNAVAILABLE) {
                    throw e;
                }
                // Server not listening yet - retry with backoff.
            }
            sleep(Math.min(backoffMillis, Math.max(1, TimeUnit.NANOSECONDS.toMillis(deadline - System.nanoTime()))));
            backoffMillis = Math.min(backoffMillis * 2, 2_000);
        }
    }

    @Override
    public void close() {
        if (ownedChannel != null) {
            ownedChannel.shutdown();
            try {
                ownedChannel.awaitTermination(5, TimeUnit.SECONDS);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            }
        }
    }

    private String path(String queueId, String suffix) {
        return httpBaseUrl + "/queue/" + encode(queueId) + "/" + suffix;
    }

    private static String encode(String s) {
        return URLEncoder.encode(s, StandardCharsets.UTF_8).replace("+", "%20");
    }

    private static boolean isSuccess(int status) {
        return status >= 200 && status < 300;
    }

    private HttpResponse<String> postJson(String operation, String queueId, String path, Object body, String leaseId) {
        return send(operation, queueId, jsonRequest(path, body, leaseId), false, null);
    }

    private static HttpRequest.Builder jsonRequest(String path, Object body, String leaseId) {
        HttpRequest.Builder builder = HttpRequest.newBuilder()
                .uri(URI.create(path))
                .header("content-type", "application/json")
                .POST(HttpRequest.BodyPublishers.ofString(Json.write(body)));
        if (leaseId != null) {
            builder.header("daprmq-lease-id", leaseId);
        }
        return builder;
    }

    /**
     * One REST call under the retry contract (sdks/testing/RETRIES_AND_READINESS.md): not-delivered
     * failures are retried within the retry timeout, unknown outcomes only when
     * {@code unknownIsRetryable}. Every attempt tells the server how much retry time is left
     * (daprmq-retry-timeout); it never cuts a delivered call short, which runs until the thread is
     * interrupted or the per-attempt limit. Returns any other response for the caller to map.
     */
    private HttpResponse<String> send(String operation, String queueId, HttpRequest.Builder request,
                                      boolean unknownIsRetryable, List<String> idempotencyKeys) {
        return send(operation, queueId, request, unknownIsRetryable, idempotencyKeys, HttpResponse.BodyHandlers.ofString(), true, ATTEMPT_TIMEOUT);
    }

    /**
     * {@code canRetry} false sends once (a body that can only be read once); {@code attemptTimeout}
     * null leaves an attempt unbounded (an upload of any size).
     */
    private <T> HttpResponse<T> send(String operation, String queueId, HttpRequest.Builder request,
                                     boolean unknownIsRetryable, List<String> idempotencyKeys,
                                     HttpResponse.BodyHandler<T> handler, boolean canRetry, Duration attemptTimeout) {
        boolean retries = canRetry && !retry.timeout().isZero() && !retry.timeout().isNegative();
        long deadline = System.nanoTime() + retry.timeout().toNanos();
        long backoffNanos = retry.initialBackoff().toNanos();

        while (true) {
            long remainingNanos = deadline - System.nanoTime();
            HttpRequest.Builder attempt = request.copy();
            if (attemptTimeout != null) {
                attempt.timeout(attemptTimeout);
            }
            if (retries) {
                long ms = Math.max(1, TimeUnit.NANOSECONDS.toMillis(remainingNanos));
                attempt.setHeader(RETRY_TIMEOUT_HEADER, String.valueOf(ms));
            }

            boolean notDelivered;
            String reason;
            try {
                HttpResponse<T> response = httpClient.send(attempt.build(), handler);
                String marker = response.headers().firstValue(DELIVERY_MARKER).orElse(null);
                if (!"not-delivered".equals(marker) && !"unknown".equals(marker)) {
                    return response;
                }
                notDelivered = "not-delivered".equals(marker);
                reason = Json.errorMessageFrom(bodyText(response.body()), response.statusCode());
            } catch (ConnectException | HttpConnectTimeoutException e) {
                notDelivered = true; // the connection never opened: nothing was sent
                reason = e.toString();
            } catch (IOException e) {
                notDelivered = false; // sent, then broke or timed out
                reason = e.toString();
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
                throw new CancellationException(operation + " interrupted");
            }

            boolean retryable = notDelivered || unknownIsRetryable;
            long delayNanos = (long) (ThreadLocalRandom.current().nextDouble() * backoffNanos);
            long timeLeftNanos = deadline - System.nanoTime() - delayNanos;
            if (!retries || !retryable || timeLeftNanos < retry.minAttemptWindow().toNanos()) {
                if (notDelivered) {
                    throw new DaprMQUnavailableException("DaprMQ is unavailable; " + operation + " was not performed: " + reason, operation, queueId);
                }
                throw new DeliveryUnknownException("The outcome of " + operation + " is unknown: it may or may not have been performed (" + reason + ")",
                        operation, queueId, idempotencyKeys);
            }

            sleep(TimeUnit.NANOSECONDS.toMillis(delayNanos));
            backoffNanos = Math.min(backoffNanos * 2, retry.maxBackoff().toNanos());
        }
    }

    /** The body as text; a streamed body is read to the end and closed. */
    private static String bodyText(Object body) {
        if (body instanceof InputStream in) {
            try (in) {
                return new String(in.readAllBytes(), StandardCharsets.UTF_8);
            } catch (IOException e) {
                return null;
            }
        }
        return (String) body;
    }

    private static void sleep(long millis) {
        try {
            Thread.sleep(millis);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            throw new CancellationException("interrupted");
        }
    }

    private static DaprMQException mapGenericError(int status, String body) {
        String message = Json.errorMessageFrom(body, status);
        return switch (status) {
            case 400 -> new ValidationException(message);
            case 404 -> new ActorNotFoundException(message);
            case 413 -> new PayloadTooLargeException(message);
            default -> new DaprMQException(message);
        };
    }

    static DaprMQException mapLockError(String errorCode, String message) {
        if (errorCode == null) {
            return new DaprMQException(message);
        }
        return switch (errorCode) {
            case "LOCK_NOT_FOUND" -> new LockNotFoundException(message);
            case "LOCK_EXPIRED" -> new LockExpiredException(message);
            case "SESSION_LEASE_EXPIRED" -> new SessionLeaseExpiredException(message);
            case "INVALID_LEASE_ID" -> new InvalidLeaseIdException(message);
            case "INVALID_LOCK_ID", "INVALID_TTL", "VALIDATION_ERROR", "INVALID_ARGUMENT" -> new ValidationException(message);
            default -> new DaprMQException(message, errorCode);
        };
    }

    private static final String APP_PROPERTY_PREFIX = "app-property-";

    /** Percent-encodes every byte outside RFC 3986's unreserved set, as the server requires of property headers. */
    static String percentEncode(String value) {
        StringBuilder out = new StringBuilder();
        for (byte b : value.getBytes(java.nio.charset.StandardCharsets.UTF_8)) {
            int c = b & 0xff;
            if ((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '.' || c == '_' || c == '~') {
                out.append((char) c);
            } else {
                out.append('%').append(Character.toUpperCase(Character.forDigit(c >> 4, 16))).append(Character.toUpperCase(Character.forDigit(c & 0xf, 16)));
            }
        }
        return out.toString();
    }

    /** Decodes dequeue-stream's {@code app-property-<key>} headers. Header names arrive lower-cased. */
    private static Map<String, String> propertiesFromHeaders(java.net.http.HttpHeaders headers) {
        Map<String, String> properties = new LinkedHashMap<>();
        headers.map().forEach((name, values) -> {
            String lower = name.toLowerCase(java.util.Locale.ROOT);
            if (lower.startsWith(APP_PROPERTY_PREFIX) && !values.isEmpty()) {
                properties.put(lower.substring(APP_PROPERTY_PREFIX.length()),
                        java.net.URLDecoder.decode(values.get(0).replace("+", "%2B"), java.nio.charset.StandardCharsets.UTF_8));
            }
        });
        return properties;
    }

    private static Map<String, String> propertiesOf(JsonNode node) {
        Map<String, String> properties = new LinkedHashMap<>();
        node.fields().forEachRemaining(e -> properties.put(e.getKey(), e.getValue().asText()));
        return properties;
    }
}
