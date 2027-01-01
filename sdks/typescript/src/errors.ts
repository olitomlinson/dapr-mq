export class DaprMQError extends Error {
  readonly code?: string;

  constructor(message: string, code?: string) {
    super(message);
    this.name = "DaprMQError";
    this.code = code;
  }
}

export class LockNotFoundError extends DaprMQError {
  constructor(message: string) {
    super(message, "LOCK_NOT_FOUND");
    this.name = "LockNotFoundError";
  }
}

/** The scheduled item was delivered, already cancelled, or never existed. */
export class ScheduleNotFoundError extends DaprMQError {
  constructor(message: string) {
    super(message, "SCHEDULE_NOT_FOUND");
    this.name = "ScheduleNotFoundError";
  }
}

export class LockExpiredError extends DaprMQError {
  constructor(message: string) {
    super(message, "LOCK_EXPIRED");
    this.name = "LockExpiredError";
  }
}

export class ActorNotFoundError extends DaprMQError {
  constructor(message: string) {
    super(message, "ACTOR_NOT_FOUND");
    this.name = "ActorNotFoundError";
  }
}

export class ValidationError extends DaprMQError {
  constructor(message: string) {
    super(message, "VALIDATION_ERROR");
    this.name = "ValidationError";
  }
}

export class SessionNotFoundError extends DaprMQError {
  constructor(message: string) {
    super(message, "SESSION_NOT_FOUND");
    this.name = "SessionNotFoundError";
  }
}

export class SessionLockedError extends DaprMQError {
  constructor(message: string) {
    super(message, "SESSION_LOCKED");
    this.name = "SessionLockedError";
  }
}

export class SessionLeaseExpiredError extends DaprMQError {
  constructor(message: string) {
    super(message, "SESSION_LEASE_EXPIRED");
    this.name = "SessionLeaseExpiredError";
  }
}

export class InvalidLeaseIdError extends DaprMQError {
  constructor(message: string) {
    super(message, "INVALID_LEASE_ID");
    this.name = "InvalidLeaseIdError";
  }
}

export class SessionActorUnavailableError extends DaprMQError {
  constructor(message: string) {
    super(message, "SESSION_ACTOR_UNAVAILABLE");
    this.name = "SessionActorUnavailableError";
  }
}

export class NoSessionsAvailableError extends DaprMQError {
  constructor(message: string) {
    super(message, "NO_SESSIONS_AVAILABLE");
    this.name = "NoSessionsAvailableError";
  }
}

/**
 * Thrown by consumeSession when a session was successfully claimed but its lease could not be
 * maintained afterwards (server sent a terminal SessionLost frame) - distinct from a claim that
 * never succeeded in the first place.
 */
export class SessionLostError extends DaprMQError {
  constructor(message: string) {
    super(message, "SESSION_LOST");
    this.name = "SessionLostError";
  }
}

/**
 * A QueueDelivery or SessionDelivery was settled after its stream closed or broke. Unless another stream
 * reclaims it, the server has returned the item (or will once its lock, or the session's lease, lapses), so
 * it will be redelivered.
 */
export class StreamClosedError extends DaprMQError {
  constructor(message: string) {
    super(message, "STREAM_CLOSED");
    this.name = "StreamClosedError";
  }
}

/**
 * The operation was certainly not performed - DaprMQ couldn't serve it - and retrying ran out of
 * `RetryOptions.timeoutMs`. Always safe to repeat later.
 */
export class DaprMQUnavailableError extends DaprMQError {
  constructor(
    message: string,
    readonly operation: string,
    readonly queueId: string,
  ) {
    super(message, "UNAVAILABLE");
    this.name = "DaprMQUnavailableError";
  }
}

/**
 * The operation may or may not have been performed (e.g. the connection broke after it was sent),
 * and it isn't safe to repeat automatically. See sdks/testing/RETRIES_AND_READINESS.md for what to do
 * per operation; an enqueue whose items all carry an idempotency key is retried instead.
 */
export class DeliveryUnknownError extends DaprMQError {
  constructor(
    message: string,
    readonly operation: string,
    readonly queueId: string,
    /** For enqueue: each item's key, in order (undefined where the item had none). */
    readonly idempotencyKeys: (string | undefined)[] = [],
  ) {
    super(message, "DELIVERY_UNKNOWN");
    this.name = "DeliveryUnknownError";
  }
}

/** The payload is over the server's object limit (`DAPRMQ_OBJECT_MAX_BYTES`, 1 GiB by default). */
export class PayloadTooLargeError extends DaprMQError {
  constructor(message: string) {
    super(message, "PAYLOAD_TOO_LARGE");
    this.name = "PayloadTooLargeError";
  }
}

/** The Binary Store has no room for the payload. */
export class ObjectStoreFullError extends DaprMQError {
  constructor(message: string) {
    super(message, "OBJECT_STORE_FULL");
    this.name = "ObjectStoreFullError";
  }
}

/** The claim token outlived its claim period (24 hours after settlement by default). */
export class ObjectClaimExpiredError extends DaprMQError {
  constructor(message: string) {
    super(message, "OBJECT_CLAIM_EXPIRED");
    this.name = "ObjectClaimExpiredError";
  }
}

/** No payload behind the claim token. */
export class ObjectNotFoundError extends DaprMQError {
  constructor(message: string) {
    super(message, "OBJECT_NOT_FOUND");
    this.name = "ObjectNotFoundError";
  }
}
