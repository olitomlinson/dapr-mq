import type { DaprMQError } from "./errors.js";
import type { DeliveredPayload } from "./payload.js";

/**
 * One item to enqueue: `text` or `bytes`, exactly one, with a `contentType` (application/json when
 * omitted). Each comes back in the form it was sent. `jsonItem` builds a JSON item.
 */
export interface EnqueueItem {
  /** The payload as text, sent as is. */
  text?: string;
  /** The payload as raw bytes (base64 on the HTTP wire). */
  bytes?: Uint8Array;
  /** A media type, at most 255 characters; application/json when omitted. */
  contentType?: string;
  priority?: number;
  idempotencyKey?: string;
  /** Routes the item to that session of the queue. Every item in one enqueue call must have the same sessionId (or none); the server rejects a call that mixes them. */
  sessionId?: string;
  /**
   * The message's time to live in seconds. Omitted uses the server's default (one year unless
   * configured); the server rejects values below its minimum (10 minutes by default) or over 10
   * years. An item still queued past its expiry is never delivered.
   */
  expiryTtlSeconds?: number;
  /**
   * Deliver no sooner than this time. If any item in a call has a future deliverAt, the whole call is
   * scheduled and its other items are delivered about a second later. The item's expiry then counts
   * from deliverAt.
   */
  deliverAt?: Date;
  /**
   * String key/value pairs stored and delivered with the item. Keys are case-insensitive HTTP header names;
   * the server rejects more than 64, or more than 64 KiB in all.
   */
  applicationProperties?: Record<string, string>;
}

/** An item whose payload is `value` serialized as JSON, as application/json, with any other fields. */
export function jsonItem(value: unknown, fields: Omit<EnqueueItem, "text" | "bytes" | "contentType"> = {}): EnqueueItem {
  return { ...fields, text: JSON.stringify(value) };
}

/** The producer's application properties, delivered with the item: empty when it has none. */
export interface ApplicationProperties {
  applicationProperties: Record<string, string>;
}

/**
 * A delivered message's expiry. Every field is undefined when absent: an item with no expiry, or one
 * that was never dead-lettered.
 */
export interface MessageExpiry {
  /** When the message expires, in Unix seconds. */
  expiryAt?: number;
  /** The time to live expiryAt was computed from. */
  expiryTtlSeconds?: number;
  /** On an item from a dead-letter queue, the producer's original time to live. */
  originalExpiryTtlSeconds?: number;
}

export interface EnqueueResult {
  success: boolean;
  message: string;
  itemsEnqueued: number;
  itemsDeduplicated: number;
  itemsScheduled: number;
  /** One per item when the call was scheduled (undefined otherwise); pass one to cancelScheduled. */
  scheduleIds?: string[];
}

export interface DequeueLockedItem extends MessageExpiry, DeliveredPayload, ApplicationProperties {
  priority: number;
  lockId: string;
  lockExpiresAt: number;
  /** How many times the item has been delivered, counting this delivery (1 on the first). */
  deliveryCount: number;
}

export interface DequeueLockedResult {
  items: DequeueLockedItem[];
  locked: boolean;
  message?: string;
}

/** Per-lock outcomes of a batch acknowledge. */
export const AcknowledgeOutcome = {
  /** Settled by this call. */
  Acknowledged: "ACKNOWLEDGED",
  /**
   * No such lock: never existed, or already settled. After the client retried a batch whose outcome
   * was unknown, this can mean the earlier attempt acknowledged it.
   */
  LockNotFound: "LOCK_NOT_FOUND",
  /** Plain queue only: the lock's TTL passed, so the item is returning to the queue. */
  LockExpired: "LOCK_EXPIRED",
  /** Empty lock id. */
  InvalidLockId: "INVALID_LOCK_ID",
} as const;

export interface LockAcknowledgeResult {
  lockId: string;
  /** One of the AcknowledgeOutcome values. */
  outcome: string;
}

export interface AcknowledgeBatchResult {
  itemsAcknowledged: number;
  /** One entry per requested lock, in request order. */
  results: LockAcknowledgeResult[];
}

export interface NackResult {
  /** True if the nack exceeded the server's max delivery count, so the item was dead-lettered. */
  deadLettered: boolean;
  deliveryCount: number;
  dlqId?: string;
}

export interface SessionLease {
  sessionId: string;
  leaseId: string;
  leaseExpiresAt: number;
}

/**
 * One delivered, locked item from consumeSession. There is no leaseId here - the ConsumeSession
 * wire protocol never exposes one to the client (the server tracks the lease internally and
 * applies it when it calls Acknowledge/DeadLetter/Nack on the caller's behalf), so
 * ack/deadLetter/nack are the only way to resolve this item.
 */
export interface SessionDelivery extends MessageExpiry, DeliveredPayload, ApplicationProperties {
  sessionId: string;
  lockId: string;
  priority: number;
  lockExpiresAt: number;
  ack(): Promise<void>;
  deadLetter(): Promise<void>;
  /** Returns the item to the front of the session for redelivery. */
  nack(): Promise<void>;
}

/**
 * One delivered, locked item from `consume`. The server renews its lock until it is settled. A
 * rejected settlement arrives later through `onSettleFailed`; the promises here only cover sending
 * the frame.
 */
export interface QueueDelivery extends MessageExpiry, DeliveredPayload, ApplicationProperties {
  lockId: string;
  priority: number;
  lockExpiresAt: number;
  /** 1 on a first delivery, 2 on the first redelivery after a nack or a lapsed lock, and so on. */
  deliveryCount: number;
  /** Reports that a handler has started the item, so the server renews its lock: needed only with `renewOnlyStarted`. */
  started(): Promise<void>;
  ack(): Promise<void>;
  /** Returns the item to its original position for redelivery (+1 delivery count). */
  nack(): Promise<void>;
  deadLetter(): Promise<void>;
}

/** A lock kept from a stream that broke, for the next stream to reclaim. */
export interface HeldLock {
  delivery: QueueDelivery;
  /** How long ago its handler started; undefined if none has. */
  startedAgoMs?: number;
}

/**
 * Winds a stream down before it is closed. When `signal` aborts, the server delivers nothing more, and
 * at once returns every unsettled item except `stillToSettle()` (lock ids), without counting it as a
 * delivery. The stream stays open to settle those.
 */
export interface ConsumeStop {
  signal: AbortSignal;
  stillToSettle: () => string[];
}

export interface ConsumeOptions {
  /** Delivered but unsettled items to keep in flight (1-1000, default 1). Above 1, a nack can reorder the queue. */
  prefetchCount?: number;
  /**
   * Lock TTL, sent in whole seconds rounded up (default 30 s). The server renews each delivered
   * item's lock until it is settled, so this only bounds how long an item stays locked after this
   * client disappears without closing the stream.
   */
  lockTtlMs?: number;
  /**
   * Renews only the locks of items reported as `started()`. One not started within the lock TTL goes
   * back to the queue, counting as a delivery. Default false: every delivered item's lock is renewed.
   */
  renewOnlyStarted?: boolean;
  /** With renewOnlyStarted, how long after an item starts its lock is renewed. 0/unset = no limit. */
  maxAutoLockRenewalMs?: number;
  /**
   * Locks still held from a stream that broke, or whose server shut down (at most 1000). They are left to
   * run until they expire; closing a stream returns its items at once instead. The loop hands
   * them out again first, and they are settled on this stream. One the queue no longer holds goes to `onLockLost`.
   */
  heldLocks?: HeldLock[];
  /** Lets this stream hold locks while other consumers hold theirs. Default false: one lock holder at a time. */
  allowCompetingConsumers?: boolean;
  /** Called when the server rejects an ack, nack or dead-letter. The stream carries on. */
  onSettleFailed?: (lockId: string, error: DaprMQError) => void;
  /**
   * Called when an unsettled item's lock is lost: it may be delivered again, and settling this delivery
   * will fail. Like onSettleFailed, called as the loop reads the stream, so not while its body is awaiting.
   */
  onLockLost?: (lockId: string, reason: string) => void;
  /** Winds the stream down before `signal` closes it. */
  stopping?: ConsumeStop;
  /** Closes the stream. */
  signal?: AbortSignal;
}

/** A session to carry on with, claimed by a stream that broke or whose server shut down. */
export interface SessionResume {
  /** From that stream's `onAssigned`. It stays the same however often the session is resumed. */
  token: string;
  /**
   * Deliveries still held, or settled without knowing that the settlement arrived (at most 1000). The
   * server returns the session's other items to their positions, without counting a delivery.
   */
  held: SessionDelivery[];
}

export interface ConsumeSessionOptions {
  /** Claims that session. Omitted, any available one. */
  sessionId?: string;
  /** 1-300, default 30. The server renews the lease for as long as the stream stays open. */
  leaseSeconds?: number;
  /** Delivered but unsettled items to keep in flight (default 1). Above 1, a nack can reorder the session. */
  prefetchCount?: number;
  /** Ends the stream once no message has arrived for this long. 0/unset = leaseSeconds. */
  sessionIdleTimeoutSeconds?: number;
  /**
   * With `sessionId`, carries on with that session, which the server keeps until its lease runs out; after
   * that the loop throws SessionLostError. The loop hands out the held deliveries again first, to settle on
   * this stream. If the session can't be reached, it fails with a gRPC UNAVAILABLE error: try again.
   */
  resume?: SessionResume;
  /** Called when the session is claimed or resumed, with the token to resume it by. */
  onAssigned?: (sessionId: string, resumeToken: string) => void;
  /**
   * Called when the session has run out of messages and been released, just before the loop ends. If the loop
   * ends without it, and you didn't stop it, the server is shutting down: resume the session.
   */
  onDrained?: () => void;
  /**
   * Called when the server rejects an ack, nack or dead-letter. The stream carries on. LockNotFoundError
   * after resuming means it was already settled.
   */
  onSettleFailed?: (lockId: string, error: DaprMQError) => void;
  /** Winds the stream down before `signal` closes it. */
  stopping?: ConsumeStop;
  /** Closes the stream, which releases the session. */
  signal?: AbortSignal;
}
