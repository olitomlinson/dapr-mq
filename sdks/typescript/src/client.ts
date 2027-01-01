import * as grpc from "@grpc/grpc-js";
import { randomUUID } from "node:crypto";
import {
  ActorNotFoundError,
  DaprMQError,
  DaprMQUnavailableError,
  DeliveryUnknownError,
  InvalidLeaseIdError,
  LockExpiredError,
  LockNotFoundError,
  ObjectClaimExpiredError,
  ObjectNotFoundError,
  ObjectStoreFullError,
  PayloadTooLargeError,
  ScheduleNotFoundError,
  NoSessionsAvailableError,
  SessionActorUnavailableError,
  SessionLeaseExpiredError,
  SessionLockedError,
  SessionLostError,
  SessionNotFoundError,
  StreamClosedError,
  ValidationError,
} from "./errors.js";
import {
  createDaprMQGrpcClient,
  type ConsumeRequestMessage,
  type ConsumeResponseMessage,
  type ConsumeSessionRequestMessage,
  type ConsumeSessionResponseMessage,
  type DaprMQGrpcClient,
} from "./grpc/daprmqGrpcClient.js";
import { createHealthGrpcClient, type HealthGrpcClient } from "./grpc/healthGrpcClient.js";
import { AsyncMessageQueue } from "./asyncMessageQueue.js";
import { PayloadStream, StreamedItem, deliveredPayload, type DequeueStreamResult } from "./payload.js";
import type {
  AcknowledgeBatchResult,
  ConsumeOptions,
  DequeueLockedResult,
  EnqueueItem,
  EnqueueResult,
  MessageExpiry,
  NackResult,
  QueueDelivery,
  ConsumeSessionOptions,
  SessionDelivery,
  SessionLease,
} from "./types.js";
import type {
  AcceptSessionResponseWire,
  AcknowledgeBatchResponseWire,
  AcknowledgeResponseWire,
  DeadLetterResponseWire,
  NackResponseWire,
  DequeueLockedResponseWire,
  EnqueueResponseWire,
  LockedResponseWire,
  RenewSessionLeaseResponseWire,
} from "./wireTypes.js";

/** The health service `waitForReady` watches by default: queue operations can be served. */
export const OPERATIONS_HEALTH_SERVICE = "daprmq.DaprMQ.operations";

/**
 * The largest gRPC message the client's channel accepts: a consume/consumeSession delivery at the
 * server's inline cap (4 MiB) passes gRPC's 4 MB default once framed.
 */
export const MAX_RECEIVE_MESSAGE_BYTES = 16 * 1024 * 1024;

/**
 * A streamed enqueue's body. Bytes, a Blob, and a function that opens a fresh stream (for example
 * `() => fs.createReadStream(path)`) are re-sent after a failed attempt; a stream or async iterable
 * is sent once and never retried.
 */
export type EnqueueStreamContent =
  | Uint8Array
  | Blob
  | ReadableStream<Uint8Array>
  | AsyncIterable<Uint8Array>
  | (() => ReadableStream<Uint8Array> | AsyncIterable<Uint8Array>);

export interface EnqueueStreamOptions {
  priority?: number;
  idempotencyKey?: string;
  sessionId?: string;
  expiryTtlSeconds?: number;
  deliverAt?: Date;
  /** Sent as percent-encoded app-property-{key} headers. */
  applicationProperties?: Record<string, string>;
  signal?: AbortSignal;
}

export interface DequeueStreamOptions {
  /** How long the lock lasts, counted from when dequeueStream returns, so reading counts against it. Default 30. */
  lockTtlSeconds?: number;
  leaseId?: string;
  allowCompetingConsumers?: boolean;
  signal?: AbortSignal;
}

/** Each attempt's request body, and whether it can be sent again. */
function streamBody(content: EnqueueStreamContent): { body: () => NonNullable<RequestInit["body"]>; replayable: boolean } {
  if (content instanceof Uint8Array || content instanceof Blob) {
    return { body: () => content as NonNullable<RequestInit["body"]>, replayable: true };
  }
  if (typeof content === "function") {
    return { body: () => toReadableStream(content()), replayable: true };
  }
  return { body: () => toReadableStream(content), replayable: false };
}

function toReadableStream(source: ReadableStream<Uint8Array> | AsyncIterable<Uint8Array>): ReadableStream<Uint8Array> {
  if (source instanceof ReadableStream) {
    return source;
  }
  const iterator = source[Symbol.asyncIterator]();
  return new ReadableStream<Uint8Array>({
    async pull(controller) {
      const { value, done } = await iterator.next();
      if (done) {
        controller.close();
      } else {
        controller.enqueue(value);
      }
    },
    async cancel(reason) {
      await iterator.return?.(reason);
    },
  });
}

/** An item's payload fields as sent on HTTP: text as is, bytes as base64. */
function payloadWire(item: EnqueueItem): { payload?: string; payloadBase64?: string; contentType?: string } {
  return {
    payload: item.text,
    payloadBase64: item.bytes ? Buffer.from(item.bytes.buffer, item.bytes.byteOffset, item.bytes.byteLength).toString("base64") : undefined,
    contentType: item.contentType,
  };
}

/** A gRPC delivery's payload in the form it was sent: the `body` oneof names the field set. */
function grpcPayload(delivered: { body?: string; payload?: string; payloadRaw?: Uint8Array }): { text?: string; bytes?: Uint8Array } {
  if (delivered.body === "payload") return { text: delivered.payload };
  if (delivered.body === "payloadRaw") return { bytes: new Uint8Array(delivered.payloadRaw!) };
  return {};
}

function headerNumber(headers: Headers, name: string): number | undefined {
  const value = headers.get(name);
  const n = value === null || value === "" ? NaN : Number(value);
  return Number.isFinite(n) ? n : undefined;
}

const DELIVERY_MARKER = "daprmq-delivery";
const RETRY_TIMEOUT_HEADER = "daprmq-retry-timeout";
/** Fetch failure causes that mean nothing was sent (the connection never opened). */
const NOT_SENT_CODES = new Set(["ECONNREFUSED", "ENOTFOUND", "EAI_AGAIN", "EHOSTUNREACH", "ENETUNREACH", "UND_ERR_CONNECT_TIMEOUT"]);

/** How calls ride out a DaprMQ that can't serve them yet (sdks/testing/RETRIES_AND_READINESS.md). */
export interface RetryOptions {
  /** How long one call may keep retrying a DaprMQ that can't serve it; also sent to the server as its retry window. Never cuts a call that was delivered short. 0 = retries off. Default 30 000. */
  timeoutMs?: number;
  /** Give each enqueued item without an idempotencyKey a fresh one, so an enqueue whose outcome is unknown is retried safely. Costs the server one extra state write per item. */
  autoIdempotencyKeys?: boolean;
  /** Tuning (normally left alone): no attempt starts with less left, since the server takes ~5 s to report it can't serve. Default 6 000. */
  minAttemptWindowMs?: number;
  initialBackoffMs?: number;
  maxBackoffMs?: number;
}

export interface DaprMQClientOptions {
  httpBaseUrl: string;
  /** Required unless `grpcClient` is supplied directly (e.g. in tests). */
  grpcAddress?: string;
  grpcCredentials?: grpc.ChannelCredentials;
  /** Test/DI seam - substitute a fetch implementation instead of the global one. */
  fetch?: typeof fetch;
  /** Test/DI seam - substitute a pre-built (or mocked) gRPC client instead of dialing grpcAddress. */
  grpcClient?: DaprMQGrpcClient;
  /** Test/DI seam - substitute a health client instead of dialing grpcAddress. */
  healthClient?: HealthGrpcClient;
  retry?: RetryOptions;
}

const PROPERTY_HEADER_PREFIX = "app-property-";

/** A copy of a delivered item's application properties: {} when it has none. */
function propertiesOf(source: { applicationProperties?: Record<string, string> }): Record<string, string> {
  return { ...(source.applicationProperties ?? {}) };
}

/**
 * dequeue-stream's app-property-{key} headers, values percent-decoded. Node's fetch caps response headers at
 * --max-http-header-size (16 KiB by default): raise it to read properties near the server's 64 KiB limit.
 */
function propertiesFromHeaders(headers: Headers): Record<string, string> {
  const properties: Record<string, string> = {};
  headers.forEach((value, name) => {
    if (name.toLowerCase().startsWith(PROPERTY_HEADER_PREFIX)) {
      properties[name.slice(PROPERTY_HEADER_PREFIX.length)] = decodeURIComponent(value);
    }
  });
  return properties;
}

/** Copies a delivered item's message expiry, leaving absent fields undefined. */
function expiryOf(source: MessageExpiry): MessageExpiry {
  return {
    expiryAt: source.expiryAt ?? undefined,
    expiryTtlSeconds: source.expiryTtlSeconds ?? undefined,
    originalExpiryTtlSeconds: source.originalExpiryTtlSeconds ?? undefined,
  };
}

export class DaprMQClient {
  /**
   * How long a stopping consumeSession stream waits, after half-closing, for the server to apply
   * what it was sent and end the stream, before it cancels the call. Overridable for tests.
   * @internal
   */
  static sessionDrainTimeoutMs = 5_000;

  private readonly httpBaseUrl: string;
  private readonly fetchImpl: typeof fetch;
  private readonly grpcClient: DaprMQGrpcClient;
  private readonly ownsGrpcClient: boolean;
  private readonly healthClient?: HealthGrpcClient;
  private readonly ownsHealthClient: boolean;
  private readonly retry: Required<RetryOptions>;
  /** openObject, bound, for deliveries' openPayload. */
  private readonly open = (token: string, options?: { signal?: AbortSignal }) => this.openObject(token, options);

  constructor(options: DaprMQClientOptions) {
    this.httpBaseUrl = options.httpBaseUrl.replace(/\/+$/, "");
    this.fetchImpl = options.fetch ?? fetch;
    this.retry = {
      timeoutMs: 30_000,
      autoIdempotencyKeys: false,
      minAttemptWindowMs: 6_000,
      initialBackoffMs: 100,
      maxBackoffMs: 2_000,
      ...options.retry,
    };
    this.healthClient = options.healthClient;
    this.ownsHealthClient = false;
    if (!options.healthClient && options.grpcAddress) {
      this.healthClient = createHealthGrpcClient(options.grpcAddress, options.grpcCredentials ?? grpc.credentials.createInsecure());
      this.ownsHealthClient = true;
    }

    if (options.grpcClient) {
      this.grpcClient = options.grpcClient;
      this.ownsGrpcClient = false;
    } else {
      if (!options.grpcAddress) {
        throw new Error("DaprMQClientOptions.grpcAddress is required unless grpcClient is supplied.");
      }
      this.grpcClient = createDaprMQGrpcClient(options.grpcAddress, options.grpcCredentials ?? grpc.credentials.createInsecure(), {
        "grpc.max_receive_message_length": MAX_RECEIVE_MESSAGE_BYTES,
        // Notice a connection that died silently within about 20 seconds, and never wait long between
        // attempts to reconnect (gRPC's default grows to 2 minutes): a consumer's locks are running out.
        "grpc.keepalive_time_ms": 10_000,
        "grpc.keepalive_timeout_ms": 10_000,
        "grpc.initial_reconnect_backoff_ms": 200,
        "grpc.max_reconnect_backoff_ms": 5_000,
      });
      this.ownsGrpcClient = true;
    }
  }

  async enqueue(queueId: string, items: EnqueueItem[], signal?: AbortSignal): Promise<EnqueueResult> {
    // Keys are fixed before the first attempt, so a retry re-sends the same ones.
    const keys = items.map((i) => i.idempotencyKey ?? (this.retry.autoIdempotencyKeys ? randomUUID().replaceAll("-", "") : undefined));
    const body = {
      items: items.map((i, n) => ({
        ...payloadWire(i),
        priority: i.priority ?? 1,
        idempotencyKey: keys[n],
        sessionId: i.sessionId,
        expiryTtlSeconds: i.expiryTtlSeconds,
        deliverAt: i.deliverAt?.toISOString(),
        applicationProperties: i.applicationProperties,
      })),
    };

    // An unknown outcome is only safe to repeat when the server can de-duplicate every item.
    const response = await this.send("enqueue", queueId, this.path(queueId, "enqueue"), {
      body,
      signal,
      unknownIsRetryable: keys.every((k) => k !== undefined),
      idempotencyKeys: keys,
    });
    if (!response.ok) {
      const text = await this.readBodyText(response);
      throw this.mapGenericError(response.status, text);
    }

    const text = await this.readBodyText(response);
    const result = this.requireParsed<EnqueueResponseWire>(text, response.url);
    return {
      success: result.success,
      message: result.message,
      itemsEnqueued: result.itemsEnqueued,
      itemsDeduplicated: result.itemsDeduplicated ?? 0,
      itemsScheduled: result.itemsScheduled ?? 0,
      scheduleIds: result.scheduleIds ?? undefined,
    };
  }

  /**
   * Streams one item's payload to the queue, in any content type, up to the server's object limit
   * (1 GiB by default), without holding it in memory. See EnqueueStreamContent for which bodies are
   * retried.
   */
  async enqueueStream(
    queueId: string,
    content: EnqueueStreamContent,
    contentType: string,
    options: EnqueueStreamOptions = {},
  ): Promise<EnqueueResult> {
    // Fixed before the first attempt, so a retry re-sends the same key.
    const key = options.idempotencyKey ?? (this.retry.autoIdempotencyKeys ? randomUUID().replaceAll("-", "") : undefined);
    const headers: Record<string, string> = { "daprmq-priority": String(options.priority ?? 1) };
    if (key !== undefined) {
      headers["daprmq-idempotency-key"] = key;
    }
    if (options.sessionId !== undefined) {
      headers["daprmq-session-id"] = options.sessionId;
    }
    if (options.expiryTtlSeconds !== undefined) {
      headers["daprmq-expiry-ttl-seconds"] = String(options.expiryTtlSeconds);
    }
    if (options.deliverAt !== undefined) {
      headers["daprmq-deliver-at"] = options.deliverAt.toISOString();
    }
    for (const [name, value] of Object.entries(options.applicationProperties ?? {})) {
      headers[PROPERTY_HEADER_PREFIX + name] = encodeURIComponent(value);
    }

    const { body, replayable } = streamBody(content);
    const response = await this.send("enqueueStream", queueId, this.path(queueId, "enqueue-stream"), {
      headers,
      signal: options.signal,
      content: body,
      contentType,
      replayable,
      unknownIsRetryable: key !== undefined,
      idempotencyKeys: [key],
    });
    const text = await this.readBodyText(response);
    if (response.status === 413) {
      throw new PayloadTooLargeError(this.errorMessageFrom(text, response.status));
    }
    if (response.status === 507) {
      throw new ObjectStoreFullError(this.errorMessageFrom(text, response.status));
    }
    if (!response.ok) {
      throw this.mapGenericError(response.status, text);
    }
    const result = this.requireParsed<EnqueueResponseWire>(text, response.url);
    return {
      success: result.success,
      message: result.message,
      itemsEnqueued: result.itemsEnqueued,
      itemsDeduplicated: result.itemsDeduplicated ?? 0,
      itemsScheduled: result.itemsScheduled ?? 0,
      scheduleIds: result.scheduleIds ?? undefined,
    };
  }

  /**
   * Locks one item and returns its payload unread, however large: it returns once the headers
   * arrive. Null when the queue is empty. The lock starts now, so reading counts against
   * lockTtlSeconds: read the item, then settle by item.lockId.
   */
  async dequeueStream(queueId: string, options: DequeueStreamOptions = {}): Promise<DequeueStreamResult | null> {
    const headers: Record<string, string> = { "daprmq-require-ack": "true", "daprmq-ttl-seconds": String(options.lockTtlSeconds ?? 30) };
    if (options.leaseId != null) {
      headers["daprmq-lease-id"] = options.leaseId;
    }
    if (options.allowCompetingConsumers) {
      headers["daprmq-allow-competing-consumers"] = "true";
    }

    // The body is the payload: returned unread, as it arrives.
    const response = await this.send("dequeueStream", queueId, this.path(queueId, "dequeue-stream"), { headers, signal: options.signal });
    if (response.status === 204) {
      await response.body?.cancel();
      return null;
    }
    if (response.status === 423) {
      const text = await this.readBodyText(response);
      return { locked: true, message: this.tryParseJson<LockedResponseWire>(text)?.message };
    }
    if (!response.ok) {
      const text = await this.readBodyText(response);
      const message = this.errorMessageFrom(text, response.status);
      throw response.status === 410 ? new SessionLeaseExpiredError(message) : new ValidationError(message);
    }

    const h = response.headers;
    const lockId = h.get("daprmq-lock-id");
    if (!lockId || !response.body) {
      await response.body?.cancel();
      throw new DaprMQError("dequeue-stream returned no daprmq-lock-id");
    }
    return {
      locked: false,
      item: new StreamedItem(
        response.body,
        h.get("content-type") ?? undefined,
        headerNumber(h, "content-length"),
        lockId,
        headerNumber(h, "daprmq-priority") ?? 0,
        headerNumber(h, "daprmq-lock-expires-at") ?? 0,
        headerNumber(h, "daprmq-delivery-count") ?? 1,
        headerNumber(h, "daprmq-expiry-at"),
        propertiesFromHeaders(h),
      ),
    };
  }

  /** Opens the payload behind a claim token from a buffered delivery, as a stream. */
  async openObject(objectClaimToken: string, options: { signal?: AbortSignal } = {}): Promise<PayloadStream> {
    // A read: repeating one whose outcome is unknown is safe.
    const response = await this.send("openObject", "", `${this.httpBaseUrl}/object/${encodeURIComponent(objectClaimToken)}`, {
      method: "GET",
      signal: options.signal,
      unknownIsRetryable: true,
    });
    if (!response.ok || !response.body) {
      const text = await this.readBodyText(response);
      const message = this.errorMessageFrom(text, response.status);
      switch (response.status) {
        case 400:
          throw new ValidationError(message);
        case 410:
          throw new ObjectClaimExpiredError(message);
        case 404:
          throw new ObjectNotFoundError(message);
        default:
          throw new DaprMQError(message);
      }
    }
    return new PayloadStream(response.body, response.headers.get("content-type") ?? undefined, headerNumber(response.headers, "content-length"));
  }

  /**
   * Cancels a scheduled item before it is delivered. Throws ScheduleNotFoundError once it has been
   * delivered, was already cancelled, or never existed.
   */
  async cancelScheduled(queueId: string, scheduleId: string, signal?: AbortSignal): Promise<void> {
    // Not repeated on an unknown outcome: a second cancel of one that went through is SCHEDULE_NOT_FOUND.
    const response = await this.send("cancelScheduled", queueId, this.path(queueId, `scheduled/${encodeURIComponent(scheduleId)}`), {
      method: "DELETE",
      signal,
    });
    if (response.ok) {
      return;
    }
    const text = await this.readBodyText(response);
    if (response.status === 404) {
      throw new ScheduleNotFoundError(this.errorMessageFrom(text, response.status));
    }
    throw this.mapGenericError(response.status, text);
  }

  async dequeueLocked(
    queueId: string,
    options: {
      count?: number;
      /** How long the locks last, in seconds. Default 30. */
      lockTtlSeconds?: number;
      leaseId?: string;
      allowCompetingConsumers?: boolean;
      signal?: AbortSignal;
    } = {},
  ): Promise<DequeueLockedResult | null> {
    const { count = 1, lockTtlSeconds = 30, leaseId, allowCompetingConsumers = false, signal } = options;
    const headers: Record<string, string> = {
      "daprmq-require-ack": "true",
      "daprmq-count": String(count),
      "daprmq-ttl-seconds": String(lockTtlSeconds),
    };
    if (leaseId != null) {
      headers["daprmq-lease-id"] = leaseId;
    }
    if (allowCompetingConsumers) {
      headers["daprmq-allow-competing-consumers"] = "true";
    }

    const response = await this.send("dequeueLocked", queueId, this.path(queueId, "dequeue"), { headers, signal });

    if (response.status === 204) {
      return null;
    }

    if (response.status === 423) {
      const text = await this.readBodyText(response);
      const locked = this.tryParseJson<LockedResponseWire>(text);
      return { items: [], locked: true, message: locked?.message };
    }

    if (!response.ok) {
      const text = await this.readBodyText(response);
      const message = this.errorMessageFrom(text, response.status);
      // Dequeue's guard rejection carries no wire error code - 410 here is unambiguously the
      // session-lease guard (plain lock expiry doesn't apply to Dequeue), 400 covers both a
      // bad/missing daprmq-lease-id and ordinary request validation (e.g. bad count).
      throw response.status === 410 ? new SessionLeaseExpiredError(message) : new ValidationError(message);
    }

    const text = await this.readBodyText(response);
    const result = this.requireParsed<DequeueLockedResponseWire>(text, response.url);
    return {
      items: result.items.map((i) => ({
        priority: i.priority,
        lockId: i.lockId,
        lockExpiresAt: i.lockExpiresAt,
        deliveryCount: i.deliveryCount ?? 1,
        ...expiryOf(i),
        applicationProperties: propertiesOf(i),
        ...deliveredPayload(
          { ...i, text: i.payload, bytes: i.payloadBase64 !== undefined ? new Uint8Array(Buffer.from(i.payloadBase64, "base64")) : undefined },
          this.open,
        ),
      })),
      locked: result.locked,
      message: result.message,
    };
  }

  async acknowledge(
    queueId: string,
    lockId: string,
    options: { leaseId?: string; signal?: AbortSignal } = {},
  ): Promise<void> {
    const response = await this.postJson("acknowledge", queueId, this.path(queueId, "acknowledge"), { lockId }, options.leaseId, options.signal);
    if (response.ok) {
      return;
    }

    const text = await this.readBodyText(response);
    const body = this.tryParseJson<AcknowledgeResponseWire>(text);
    throw this.mapLockError(body?.errorCode, body?.message ?? this.errorMessageFrom(text, response.status));
  }

  /**
   * Acknowledges up to 1,000 locks in one call, with an outcome per lock: one lock that expired or
   * was already settled does not fail the rest. Throws only for whole-call failures (bad lease,
   * invalid request). An unknown outcome is retried automatically, since re-sending is harmless;
   * after such a retry, LOCK_NOT_FOUND can mean "already settled".
   */
  async acknowledgeBatch(
    queueId: string,
    lockIds: string[],
    options: { leaseId?: string; signal?: AbortSignal } = {},
  ): Promise<AcknowledgeBatchResult> {
    const headers: Record<string, string> = {};
    if (options.leaseId != null) {
      headers["daprmq-lease-id"] = options.leaseId;
    }
    const response = await this.send("acknowledgeBatch", queueId, this.path(queueId, "acknowledge-batch"), {
      body: { lockIds },
      headers,
      signal: options.signal,
      unknownIsRetryable: true,
    });
    const text = await this.readBodyText(response);
    const body = this.tryParseJson<AcknowledgeBatchResponseWire>(text);
    if (response.ok) {
      return {
        itemsAcknowledged: body?.itemsAcknowledged ?? 0,
        results: (body?.results ?? []).map((r) => ({ lockId: r.lockId, outcome: r.outcome })),
      };
    }

    throw this.mapLockError(body?.errorCode, body?.message ?? this.errorMessageFrom(text, response.status));
  }

  async extendLock(
    queueId: string,
    lockId: string,
    additionalTtlSeconds: number,
    options: { leaseId?: string; signal?: AbortSignal } = {},
  ): Promise<void> {
    const response = await this.postJson(
      "extendLock",
      queueId,
      this.path(queueId, "extend-lock"),
      { lockId, additionalTtlSeconds },
      options.leaseId,
      options.signal,
    );
    if (response.ok) {
      return;
    }

    const text = await this.readBodyText(response);
    const message = this.errorMessageFrom(text, response.status);
    // ExtendLock's error body carries no wire error code (unlike Acknowledge/DeadLetter), so this
    // is a best-effort status-based mapping only.
    throw response.status === 410
      ? new LockExpiredError(message)
      : response.status === 404
        ? new LockNotFoundError(message)
        : new ValidationError(message);
  }

  async deadLetter(
    queueId: string,
    lockId: string,
    options: { leaseId?: string; signal?: AbortSignal } = {},
  ): Promise<void> {
    const response = await this.postJson("deadLetter", queueId, this.path(queueId, "deadletter"), { lockId }, options.leaseId, options.signal);
    if (response.ok) {
      return;
    }

    const text = await this.readBodyText(response);
    const body = this.tryParseJson<DeadLetterResponseWire>(text);
    throw this.mapLockError(body?.errorCode, body?.message ?? this.errorMessageFrom(text, response.status));
  }

  /**
   * Returns a locked item to its original position in the queue. Counts as a delivery attempt:
   * past the server's max delivery count the item is dead-lettered instead (deadLettered: true).
   */
  async nack(
    queueId: string,
    lockId: string,
    options: { leaseId?: string; signal?: AbortSignal } = {},
  ): Promise<NackResult> {
    const response = await this.postJson("nack", queueId, this.path(queueId, "nack"), { lockId }, options.leaseId, options.signal);
    const text = await this.readBodyText(response);
    const body = this.tryParseJson<NackResponseWire>(text);
    if (response.ok) {
      return { deadLettered: body?.deadLettered ?? false, deliveryCount: body?.deliveryCount ?? 0, dlqId: body?.dlqId ?? undefined };
    }

    throw this.mapLockError(body?.errorCode, body?.message ?? this.errorMessageFrom(text, response.status));
  }

  async acceptSession(
    queueId: string,
    options: { sessionId?: string; leaseSeconds?: number; signal?: AbortSignal } = {},
  ): Promise<SessionLease | null> {
    const { sessionId, leaseSeconds = 30, signal } = options;
    const response = await this.postJson("acceptSession", queueId, this.path(queueId, "sessions/accept"), { sessionId, leaseSeconds }, undefined, signal);

    if (response.status === 204) {
      return null;
    }

    if (!response.ok) {
      const text = await this.readBodyText(response);
      const message = this.errorMessageFrom(text, response.status);
      switch (response.status) {
        case 404:
          throw new SessionNotFoundError(message);
        case 423:
          throw new SessionLockedError(message);
        case 502:
          throw new SessionActorUnavailableError(message);
        default:
          throw new ValidationError(message);
      }
    }

    const text = await this.readBodyText(response);
    const result = this.requireParsed<AcceptSessionResponseWire>(text, response.url);
    return { sessionId: result.sessionId, leaseId: result.leaseId, leaseExpiresAt: result.leaseExpiresAt };
  }

  async renewSessionLease(
    queueId: string,
    sessionId: string,
    leaseId: string,
    options: { additionalSeconds?: number; signal?: AbortSignal } = {},
  ): Promise<SessionLease> {
    const { additionalSeconds = 30, signal } = options;
    const response = await this.postJson(
      "renewSessionLease",
      queueId,
      this.path(queueId, `sessions/${encodeURIComponent(sessionId)}/renew`),
      { leaseId, additionalSeconds },
      undefined,
      signal,
    );

    if (!response.ok) {
      const text = await this.readBodyText(response);
      const message = this.errorMessageFrom(text, response.status);
      throw response.status === 410 ? new SessionLeaseExpiredError(message) : new InvalidLeaseIdError(message);
    }

    const text = await this.readBodyText(response);
    const result = this.requireParsed<RenewSessionLeaseResponseWire>(text, response.url);
    return { sessionId, leaseId, leaseExpiresAt: result.newExpiresAt };
  }

  async releaseSession(queueId: string, sessionId: string, leaseId: string, signal?: AbortSignal): Promise<void> {
    const response = await this.postJson(
      "releaseSession",
      queueId,
      this.path(queueId, `sessions/${encodeURIComponent(sessionId)}/release`),
      { leaseId },
      undefined,
      signal,
    );

    if (!response.ok) {
      const text = await this.readBodyText(response);
      throw new InvalidLeaseIdError(this.errorMessageFrom(text, response.status));
    }
  }

  /**
   * Managed consume loop for exactly one session: claims a session (any-available or targeted),
   * streams delivered items back, and lets the caller ack/deadLetter each one. No LeaseId is
   * exposed here (unlike the unary session API) - the server tracks the lease internally and the
   * grpc call itself renews it for as long as the stream stays open.
   *
   * However the stream stops (`signal`, leaving the loop, or an error), it half-closes rather than
   * cancelling the call: the server applies every settlement already sent, then ends the stream and
   * releases the session. Nothing more is handed out meanwhile, settling afterwards rejects, and the
   * call is cancelled only if the server hasn't ended it within 5 s.
   *
   * If the connection breaks instead, or the server shuts down, the lease is left to run, for another
   * stream to resume the session: see `resume`. SessionQueueConsumer does that for you.
   */
  async *consumeSession(queueId: string, options: ConsumeSessionOptions = {}): AsyncGenerator<SessionDelivery, void, void> {
    const { sessionId, leaseSeconds = 30, prefetchCount = 1, sessionIdleTimeoutSeconds = 0, resume, stopping, signal } = options;
    const call = this.grpcClient.consumeSession();

    const queue = new AsyncMessageQueue<ConsumeSessionResponseMessage>();
    let serverEnded!: () => void;
    const finished = new Promise<void>((resolve) => (serverEnded = resolve));
    let over = false;
    call.on("data", (msg) => queue.push(msg));
    call.on("end", () => {
      over = true;
      queue.end();
      serverEnded();
    });
    call.on("error", (err: Error) => {
      over = true;
      queue.fail(err);
      serverEnded();
    });

    let halfClosed = false;
    let serverDraining = false;
    let drainExpired = false;
    let drainTimer: ReturnType<typeof setTimeout> | undefined;
    const halfClose = () => {
      if (halfClosed) {
        return;
      }
      halfClosed = true;
      try {
        call.end();
      } catch {
        // best-effort - the stream may already be broken
      }
      drainTimer = setTimeout(() => {
        drainExpired = true;
        call.cancel();
      }, DaprMQClient.sessionDrainTimeoutMs);
    };
    const send = async (request: ConsumeSessionRequestMessage) => {
      if (halfClosed || over) {
        throw new StreamClosedError("The session stream is closed; this message can no longer be settled on it.");
      }
      call.write(request);
    };
    const actions = (lockId: string) => ({
      ack: () => send({ ack: { lockId } }),
      deadLetter: () => send({ deadLetter: { lockId } }),
      nack: () => send({ nack: { lockId } }),
    });
    const windDown = () => {
      send({ stopping: { runningLockIds: stopping!.stillToSettle() } }).catch(() => {}); // closed: nothing to wind down
    };

    try {
      call.write({
        start: {
          queueId,
          sessionId,
          leaseSeconds,
          prefetchCount,
          sessionIdleTimeoutSeconds,
          resumeToken: resume?.token,
          heldLockIds: resume?.held.map((delivery) => delivery.lockId),
        },
      });
      stopping?.signal.addEventListener("abort", windDown);
      if (stopping?.signal.aborted) {
        windDown();
      }
      signal?.addEventListener("abort", halfClose);
      if (signal?.aborted) {
        halfClose();
      }

      let assignedSessionId = sessionId ?? "";

      for await (const response of queue) {
        if (halfClosed) {
          continue; // stopping: let the server finish, but hand out nothing more
        }
        switch (response.payload) {
          case "sessionAssigned":
            assignedSessionId = response.sessionAssigned!.sessionId;
            options.onAssigned?.(assignedSessionId, response.sessionAssigned!.resumeToken);
            for (const delivery of resume?.held ?? []) {
              if (halfClosed) {
                break;
              }
              yield { ...delivery, ...actions(delivery.lockId) };
            }
            break;

          case "delivered": {
            const delivered = response.delivered!;
            yield {
              sessionId: assignedSessionId,
              lockId: delivered.lockId,
              priority: delivered.priority,
              lockExpiresAt: delivered.lockExpiresAt,
              ...expiryOf(delivered),
              applicationProperties: propertiesOf(delivered),
              ...deliveredPayload({ ...delivered, ...grpcPayload(delivered) }, this.open),
              ...actions(delivered.lockId),
            };
            break;
          }

          case "draining":
            // The server applies the settlements already sent, then ends the stream.
            serverDraining = true;
            halfClose();
            break;

          case "error":
            if (response.error!.lockId) {
              options.onSettleFailed?.(response.error!.lockId, this.mapLockError(response.error!.errorCode, response.error!.message));
              break;
            }
            throw this.mapSessionError(response.error!.errorCode, response.error!.message);

          case "sessionLost":
            throw new SessionLostError(response.sessionLost!.message);

          case "sessionDrained":
            // Terminal, not an error - end the generator cleanly, same as the stream ending on
            // its own. SessionQueueConsumer's runSlot loop already treats a clean end as "claim
            // another".
            options.onDrained?.();
            return;
        }
      }
    } catch (err) {
      if (!drainExpired && !serverDraining) {
        throw err; // a drain that ran out cancels the call, which fails the read
      }
    } finally {
      stopping?.signal.removeEventListener("abort", windDown);
      signal?.removeEventListener("abort", halfClose);
      // However the stream stopped, let the server apply what it was sent before the call ends.
      halfClose();
      await finished;
      clearTimeout(drainTimer);
    }
  }

  /**
   * Opens a Consume stream on a plain queue: the server keeps up to `prefetchCount` locked items
   * delivered, refills as they are settled, and renews their locks. Stopping works as in
   * consumeSession: abort `signal` or leave the loop, and the stream half-closes, so the server
   * applies every settlement already sent and returns the unsettled items straight away. Settling
   * afterwards rejects with StreamClosedError. The loop also ends when the server is shutting down
   * (see `heldLocks`).
   */
  async *consume(queueId: string, options: ConsumeOptions = {}): AsyncGenerator<QueueDelivery, void, void> {
    const { prefetchCount = 1, lockTtlMs = 30_000, allowCompetingConsumers = false, heldLocks = [], stopping, signal } = options;
    const call = this.grpcClient.consume();

    const queue = new AsyncMessageQueue<ConsumeResponseMessage>();
    let serverEnded!: () => void;
    const finished = new Promise<void>((resolve) => (serverEnded = resolve));
    let over = false;
    call.on("data", (msg) => queue.push(msg));
    call.on("end", () => {
      over = true;
      queue.end();
      serverEnded();
    });
    call.on("error", (err: Error) => {
      over = true;
      queue.fail(err);
      serverEnded();
    });

    let halfClosed = false;
    let serverDraining = false;
    let drainExpired = false;
    let drainTimer: ReturnType<typeof setTimeout> | undefined;
    const halfClose = () => {
      if (halfClosed) {
        return;
      }
      halfClosed = true;
      try {
        call.end();
      } catch {
        // best-effort - the stream may already be broken
      }
      drainTimer = setTimeout(() => {
        drainExpired = true;
        call.cancel();
      }, DaprMQClient.sessionDrainTimeoutMs);
    };
    const send = async (request: ConsumeRequestMessage) => {
      if (halfClosed || over) {
        throw new StreamClosedError("The Consume stream is closed; this item can no longer be settled on it.");
      }
      call.write(request);
    };
    const actions = (lockId: string) => ({
      started: () => send({ started: { lockIds: [lockId] } }),
      ack: () => send({ ack: { lockId } }),
      nack: () => send({ nack: { lockId } }),
      deadLetter: () => send({ deadLetter: { lockId } }),
    });
    const windDown = () => {
      send({ stopping: { runningLockIds: stopping!.stillToSettle() } }).catch(() => {}); // closed: nothing to wind down
    };

    try {
      call.write({
        start: {
          queueId,
          prefetchCount: Math.max(prefetchCount, 1),
          lockTtlSeconds: lockTtlMs > 0 ? Math.ceil(lockTtlMs / 1000) : 30,
          allowCompetingConsumers,
          lockRenewal: options.renewOnlyStarted ? "RENEW_STARTED" : undefined,
          maxRenewalSeconds: options.maxAutoLockRenewalMs ? Math.ceil(options.maxAutoLockRenewalMs / 1000) : undefined,
          heldLocks:
            heldLocks.length === 0
              ? undefined
              : heldLocks.map(({ delivery, startedAgoMs }) => ({
                  lockId: delivery.lockId,
                  startedSecondsAgo: startedAgoMs === undefined ? undefined : Math.floor(startedAgoMs / 1000),
                })),
        },
      });
      stopping?.signal.addEventListener("abort", windDown);
      if (stopping?.signal.aborted) {
        windDown();
      }
      signal?.addEventListener("abort", halfClose);
      if (signal?.aborted) {
        halfClose();
      }

      for (const { delivery } of heldLocks) {
        yield { ...delivery, ...actions(delivery.lockId) };
      }

      for await (const response of queue) {
        if (halfClosed) {
          continue; // stopping: let the server finish, but hand out nothing more
        }
        switch (response.payload) {
          case "delivered": {
            const delivered = response.delivered!;
            yield {
              lockId: delivered.lockId,
              priority: delivered.priority,
              lockExpiresAt: delivered.lockExpiresAt,
              deliveryCount: delivered.deliveryCount,
              ...expiryOf(delivered),
              applicationProperties: propertiesOf(delivered),
              ...deliveredPayload({ ...delivered, ...grpcPayload(delivered) }, this.open),
              ...actions(delivered.lockId),
            };
            break;
          }

          case "settleFailed": {
            const failed = response.settleFailed!;
            options.onSettleFailed?.(failed.lockId, this.mapLockError(failed.errorCode, failed.message));
            break;
          }

          case "lockLost":
            options.onLockLost?.(response.lockLost!.lockId, response.lockLost!.reason);
            break;

          case "draining":
            // The server applies the settlements already sent, then ends the stream.
            serverDraining = true;
            halfClose();
            break;

          case "error":
            throw this.mapLockError(response.error!.errorCode, response.error!.message);
        }
      }
    } catch (err) {
      if (!drainExpired && !serverDraining) {
        throw err; // a drain that ran out cancels the call, which fails the read
      }
    } finally {
      stopping?.signal.removeEventListener("abort", windDown);
      signal?.removeEventListener("abort", halfClose);
      halfClose();
      await finished;
      clearTimeout(drainTimer);
    }
  }

  /**
   * Waits until the server reports SERVING for `service` over the standard gRPC health protocol
   * (grpc.health.v1.Health/Watch). The default means queue operations can be served end to end;
   * "daprmq.DaprMQ" means just this server instance is ready. Reconnects while the server isn't
   * listening; has no deadline of its own, so bound it with `signal`.
   */
  async waitForReady(options: { service?: string; signal?: AbortSignal } = {}): Promise<void> {
    const { service = OPERATIONS_HEALTH_SERVICE, signal } = options;
    const health = this.healthClient;
    if (!health) {
      throw new Error("This DaprMQClient was created without a gRPC address or health client.");
    }

    let backoffMs = 250;
    while (true) {
      signal?.throwIfAborted();
      const call = health.watch(service);
      const onAbort = () => call.cancel();
      signal?.addEventListener("abort", onAbort, { once: true });
      try {
        for await (const response of call) {
          if (response.status === "SERVING") {
            return;
          }
          backoffMs = 250;
        }
        // Stream ended before SERVING (e.g. server shutting down) - reconnect.
      } catch (err) {
        signal?.throwIfAborted();
        const code = (err as { code?: number }).code;
        if (code === grpc.status.UNIMPLEMENTED) {
          throw new Error("The DaprMQ server does not expose the gRPC health service; upgrade the server.", { cause: err });
        }
        if (code !== grpc.status.UNAVAILABLE) {
          throw err;
        }
        // Server not listening yet - retry with backoff.
      } finally {
        signal?.removeEventListener("abort", onAbort);
        call.cancel();
      }
      await sleep(backoffMs, signal);
      backoffMs = Math.min(backoffMs * 2, 2_000);
    }
  }

  close(): void {
    if (this.ownsGrpcClient) {
      this.grpcClient.close();
    }
    if (this.ownsHealthClient) {
      this.healthClient?.close();
    }
  }

  private path(queueId: string, suffix: string): string {
    return `${this.httpBaseUrl}/queue/${encodeURIComponent(queueId)}/${suffix}`;
  }

  private async postJson(
    operation: string,
    queueId: string,
    path: string,
    body: unknown,
    leaseId: string | undefined,
    signal: AbortSignal | undefined,
  ): Promise<Response> {
    const headers: Record<string, string> = {};
    if (leaseId != null) {
      headers["daprmq-lease-id"] = leaseId;
    }
    return this.send(operation, queueId, path, { body, headers, signal });
  }

  /**
   * One REST call under the retry contract (sdks/testing/RETRIES_AND_READINESS.md): not-delivered
   * failures are retried within the retry timeout, unknown outcomes only when `unknownIsRetryable`.
   * Every attempt tells the server how much retry time is left (daprmq-retry-timeout); it never cuts
   * a delivered call short, which runs until the caller aborts. Returns any other response to map.
   */
  private async send(
    operation: string,
    queueId: string,
    path: string,
    options: {
      method?: string;
      body?: unknown;
      headers?: Record<string, string>;
      signal?: AbortSignal;
      unknownIsRetryable?: boolean;
      idempotencyKeys?: (string | undefined)[];
      /** Makes each attempt's body, sent as contentType; one that isn't replayable is sent once. */
      content?: () => NonNullable<RequestInit["body"]>;
      contentType?: string;
      replayable?: boolean;
    },
  ): Promise<Response> {
    const { body, signal, unknownIsRetryable = false, idempotencyKeys, content, replayable = true } = options;
    const retry = this.retry;
    const retries = retry.timeoutMs > 0 && replayable;
    const deadline = Date.now() + retry.timeoutMs;
    let backoffMs = retry.initialBackoffMs;

    while (true) {
      const remaining = deadline - Date.now();
      const headers: Record<string, string> = { ...options.headers };
      if (body !== undefined) {
        headers["content-type"] = "application/json";
      }
      if (options.contentType !== undefined) {
        headers["content-type"] = options.contentType;
      }
      if (retries) {
        headers[RETRY_TIMEOUT_HEADER] = String(Math.max(1, Math.floor(remaining)));
      }
      signal?.throwIfAborted();

      let notDelivered: boolean;
      let reason: string;
      try {
        const response = await this.fetchImpl(path, {
          method: options.method ?? "POST",
          headers,
          body: content !== undefined ? content() : body === undefined ? undefined : JSON.stringify(body),
          signal,
          // Required by Node's fetch for a streamed request body.
          ...(content !== undefined ? { duplex: "half" } : {}),
        } as RequestInit);
        const marker = response.headers.get(DELIVERY_MARKER);
        if (marker !== "not-delivered" && marker !== "unknown") {
          return response;
        }
        notDelivered = marker === "not-delivered";
        const text = await this.readBodyText(response);
        reason = this.errorMessageFrom(text, response.status);
      } catch (err) {
        if (signal?.aborted) {
          throw err; // the caller gave up: cancellation, not a delivery failure
        }
        const code = ((err as { cause?: { code?: string } }).cause ?? {}).code;
        notDelivered = code !== undefined && NOT_SENT_CODES.has(code); // otherwise sent, then broke or timed out
        reason = code ?? (err as Error).message;
      }

      const retryable = notDelivered || unknownIsRetryable;
      const delayMs = Math.random() * backoffMs;
      const timeLeft = deadline - Date.now() - delayMs;
      if (!retries || !retryable || timeLeft < retry.minAttemptWindowMs) {
        throw notDelivered
          ? new DaprMQUnavailableError(`DaprMQ is unavailable; ${operation} was not performed: ${reason}`, operation, queueId)
          : new DeliveryUnknownError(
              `The outcome of ${operation} is unknown: it may or may not have been performed (${reason})`,
              operation,
              queueId,
              idempotencyKeys,
            );
      }

      await sleep(delayMs, signal);
      backoffMs = Math.min(backoffMs * 2, retry.maxBackoffMs);
    }
  }

  private async readBodyText(response: Response): Promise<string> {
    try {
      return await response.text();
    } catch {
      return "";
    }
  }

  private tryParseJson<T>(text: string): T | undefined {
    if (!text) {
      return undefined;
    }
    try {
      return JSON.parse(text) as T;
    } catch {
      return undefined;
    }
  }

  private requireParsed<T>(text: string, url: string): T {
    const parsed = this.tryParseJson<T>(text);
    if (parsed === undefined) {
      throw new DaprMQError(`Empty or malformed response body from ${url}`);
    }
    return parsed;
  }

  private errorMessageFrom(text: string, status: number): string {
    const body = this.tryParseJson<{ message?: string }>(text);
    return body?.message ?? `Request failed with status ${status}`;
  }

  private mapGenericError(status: number, text: string): DaprMQError {
    const message = this.errorMessageFrom(text, status);
    switch (status) {
      case 400:
        return new ValidationError(message);
      case 404:
        return new ActorNotFoundError(message);
      case 413:
        return new PayloadTooLargeError(message);
      default:
        return new DaprMQError(message);
    }
  }

  private mapLockError(errorCode: string | undefined, message: string): DaprMQError {
    switch (errorCode) {
      case "LOCK_NOT_FOUND":
        return new LockNotFoundError(message);
      case "LOCK_EXPIRED":
        return new LockExpiredError(message);
      case "SESSION_LEASE_EXPIRED":
        return new SessionLeaseExpiredError(message);
      case "INVALID_LEASE_ID":
        return new InvalidLeaseIdError(message);
      case "INVALID_LOCK_ID":
      case "INVALID_TTL":
      case "VALIDATION_ERROR":
      case "INVALID_ARGUMENT":
        return new ValidationError(message);
      default:
        return new DaprMQError(message, errorCode);
    }
  }

  private mapSessionError(errorCode: string, message: string): DaprMQError {
    switch (errorCode) {
      case "SESSION_NOT_FOUND":
        return new SessionNotFoundError(message);
      case "SESSION_LOCKED":
        return new SessionLockedError(message);
      case "NO_SESSIONS_AVAILABLE":
        return new NoSessionsAvailableError(message);
      case "SESSION_ACTOR_UNAVAILABLE":
        return new SessionActorUnavailableError(message);
      default:
        return new DaprMQError(message, errorCode);
    }
  }
}

function sleep(ms: number, signal?: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal?.aborted) {
      reject(signal.reason);
      return;
    }
    const onAbort = () => {
      clearTimeout(timer);
      reject(signal!.reason);
    };
    const timer = setTimeout(() => {
      signal?.removeEventListener("abort", onAbort);
      resolve();
    }, ms);
    signal?.addEventListener("abort", onAbort, { once: true });
  });
}
