import { deliveredPayload, type DeliveredPayload } from "./payload.js";
import type { ApplicationProperties, ConsumeOptions, HeldLock, MessageExpiry, QueueDelivery } from "./types.js";

/** nack returns the message to its original position for redelivery (+1 delivery count). */
export type QueueHandlerFailureAction = "nack" | "deadLetter";

export interface QueueConsumerOptions {
  /**
   * Delivered but unsettled messages the server keeps in flight to this consumer: the stream's
   * prefetchCount (1-1000). Messages over maxConcurrentHandlers wait locked, and one still waiting
   * after lockTtlMs returns to the queue, counting as a delivery. Default maxConcurrentHandlers, so
   * nothing waits, or 100 when handlers are unlimited.
   */
  maxActiveMessages?: number;
  /** Handlers running at once. 0/unset = unlimited, which maxActiveMessages bounds. */
  maxConcurrentHandlers?: number;
  /**
   * Passed to the stream (default 30 s); the server renews each lock while its handler runs. Also how
   * long the consumer has to reconnect after a break before its locks expire.
   */
  lockTtlMs?: number;
  /**
   * How long the server keeps renewing a message's lock after its handler starts. A handler still running
   * past it loses the lock, and its signal is aborted. Default 5 minutes; 0 = no limit.
   */
  maxAutoLockRenewalMs?: number;
  /** Lets replicas share the queue, each holding its own locks. Default true. */
  allowCompetingConsumers?: boolean;
  /**
   * Handles messages one at a time in queue order, including after a nack: forces a window of 1,
   * one handler, and no competing consumers.
   */
  strictOrder?: boolean;
  /** Default "nack". */
  onHandlerError?: QueueHandlerFailureAction;
  /** Paces nacks after handler errors, so a failing handler doesn't spin. Default 10; 0 = unpaced. */
  maxRetriableErrorsPerSec?: number;
  /**
   * Wait between failed attempts to connect, doubling to the max (defaults 1 s, 60 s; at most 5 s while
   * the consumer holds messages). A stream that was working and breaks is reopened at once.
   */
  minBackoffSeconds?: number;
  maxBackoffSeconds?: number;
  /** Milliseconds stop() lets running handlers finish and settle before aborting their signal. */
  drainTimeoutMs?: number;
}

export interface QueueMessageContext extends MessageExpiry, DeliveredPayload, ApplicationProperties {
  queueId: string;
  lockId: string;
  priority: number;
  /** 1 on a first delivery, 2 on the first redelivery, and so on. */
  deliveryCount: number;
  /**
   * Why the message's lock was lost, or undefined while it is held. Once it is set, the handler's signal
   * is aborted too: the message may already be with another consumer, and this delivery won't be settled.
   * RENEWAL_LIMIT means the handler ran past maxAutoLockRenewalMs, and STREAM_LOST that the consumer
   * couldn't reconnect within lockTtlMs.
   */
  readonly lockLostReason: string | undefined;
}

/** The slice of DaprMQClient that QueueConsumer needs - satisfied by DaprMQClient itself. */
export interface QueueCapableClient {
  consume(queueId: string, options: ConsumeOptions): AsyncIterable<QueueDelivery>;
}

function sleep(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    const abort = () => {
      clearTimeout(timer);
      reject(new DOMException("Aborted", "AbortError"));
    };
    const timer = setTimeout(() => {
      signal.removeEventListener("abort", abort);
      resolve();
    }, ms);
    if (signal.aborted) {
      abort();
    } else {
      signal.addEventListener("abort", abort, { once: true });
    }
  });
}

/**
 * How long a dead connection can go unnoticed, with margin: two 10-second keepalive waits. Anything
 * written before that was received.
 */
const BREAK_NOTICED_WITHIN_MS = 30_000;
const STREAM_WORKED_AFTER_MS = 10_000;
const MAX_RECONNECT_JITTER_MS = 500;
/** Held locks are running out, with as little as 10 seconds left when the stream breaks. */
const MAX_BACKOFF_HOLDING_LOCKS_MS = 5_000;
/** The server's limit. */
const MAX_LOCK_TTL_MS = 300_000;

/** One message, from its delivery until it is settled or its lock is lost. It outlives the stream that delivered it. */
interface Consumed {
  /** Settles on the latest stream, which is open only while connected. */
  delivery: QueueDelivery;
  connected: boolean;
  /** Undefined while the lock is held. */
  lostReason?: string;

  /** Both undefined until its handler starts. */
  startedAt?: number;
  controller?: AbortController;

  /** How it was settled, whether that has been written to a stream, and when it was decided. */
  settlement?: "ack" | "nack" | "deadLetter";
  sent: boolean;
  settledAt: number;
}

/** A settled message may be kept to settle again, which doesn't need the payload. */
function withoutPayload({ lockId, priority, lockExpiresAt, deliveryCount, started, ack, nack, deadLetter }: QueueDelivery): QueueDelivery {
  const noPayload = deliveredPayload({}, () => Promise.reject(new Error("The message is settled.")));
  return { lockId, priority, lockExpiresAt, deliveryCount, started, ack, nack, deadLetter, applicationProperties: {}, ...noPayload };
}

/**
 * Runs a handler over a plain queue's consume stream: success acks the message, and an error nacks or
 * dead-letters it. If the stream breaks, or its server shuts down, handlers carry on: the consumer opens
 * another, reclaims their locks, and settles their messages there.
 */
export class QueueConsumer {
  private readonly client: QueueCapableClient;
  private readonly queueId: string;
  private readonly handler: (context: QueueMessageContext, signal: AbortSignal) => Promise<void>;
  private readonly streamOptions: ConsumeOptions & { prefetchCount: number; lockTtlMs: number };
  private readonly handlerLimit: number;
  private readonly onHandlerError: QueueHandlerFailureAction;
  private readonly maxRetriableErrorsPerSec: number;
  private readonly minBackoffMs: number;
  private readonly maxBackoffMs: number;
  private readonly drainTimeoutMs: number;

  /** Aborted when stopping begins: no more messages are started, and the server returns those waiting. */
  private readonly stopController = new AbortController();
  /** Aborted when stopping is over: closes the stream. */
  private readonly doneController = new AbortController();
  private drainExpired = false;
  private nextNackAt = 0;
  private running: Promise<void> | undefined;
  private stopped: Promise<void> | undefined;

  // Everything below outlives any one stream.
  /** Delivered and not yet settled, by lock id: running, or in waiting. */
  private readonly held = new Map<string, Consumed>();
  /** For a handler, in order. */
  private waiting: Consumed[] = [];
  /** Oldest first, until the server must have received it. */
  private settled: Consumed[] = [];
  /** Running handlers, including those whose lock was lost. */
  private readonly handling = new Map<Consumed, Promise<void>>();

  /** Test seam for the reconnect backoff and nack pacing. */
  delay: (ms: number, signal: AbortSignal) => Promise<void> = sleep;

  constructor(
    client: QueueCapableClient,
    queueId: string,
    options: QueueConsumerOptions,
    handler: (context: QueueMessageContext, signal: AbortSignal) => Promise<void>,
  ) {
    const strict = options.strictOrder ?? false;
    this.client = client;
    this.queueId = queueId;
    this.handler = handler;
    this.handlerLimit = strict ? 1 : (options.maxConcurrentHandlers ?? 0);
    this.streamOptions = {
      prefetchCount: strict ? 1 : Math.max(options.maxActiveMessages ?? (this.handlerLimit > 0 ? this.handlerLimit : 100), 1),
      lockTtlMs: options.lockTtlMs ?? 30_000,
      allowCompetingConsumers: !strict && (options.allowCompetingConsumers ?? true),
      // As Service Bus's processor: only messages in a handler are renewed.
      renewOnlyStarted: true,
      maxAutoLockRenewalMs: options.maxAutoLockRenewalMs ?? 300_000,
      keepLocksOnBreak: true,
      onLockLost: (lockId, reason) => this.lose(lockId, reason),
      stopping: { signal: this.stopController.signal, stillToSettle: () => this.stillToSettle() },
      signal: this.doneController.signal,
    };
    this.onHandlerError = options.onHandlerError ?? "nack";
    this.maxRetriableErrorsPerSec = options.maxRetriableErrorsPerSec ?? 10;
    this.minBackoffMs = (options.minBackoffSeconds ?? 1) * 1000;
    this.maxBackoffMs = (options.maxBackoffSeconds ?? 60) * 1000;
    this.drainTimeoutMs = options.drainTimeoutMs ?? 30_000;
  }

  start(): void {
    this.running ??= this.run();
  }

  /**
   * Stops handing out messages, and has the server return those no handler has started straight away,
   * without counting it as a delivery. Lets running handlers finish and settle for up to drainTimeoutMs
   * (then aborts their signal), reconnecting if it has to, and closes the stream.
   */
  stop(): Promise<void> {
    return (this.stopped ??= this.drain());
  }

  private async drain(): Promise<void> {
    this.stopController.abort(); // the stream tells the server
    this.finishIfIdle();
    const timer = setTimeout(() => {
      this.drainExpired = true;
      for (const message of this.handling.keys()) {
        message.controller!.abort();
      }
      this.finishIfIdle();
    }, this.drainTimeoutMs);
    await this.running;
    clearTimeout(timer);
  }

  private async run(): Promise<void> {
    const done = this.doneController.signal;
    let backoffMs = this.minBackoffMs;

    while (!done.aborted) {
      const openedAt = performance.now();
      const worked = await this.serveStream();
      const holding = this.streamEnded();
      if (done.aborted) {
        return;
      }

      // A stream that worked is reopened at once, but for a short random delay, so that a gateway's
      // consumers don't all reconnect together when it goes away.
      let waitMs = backoffMs;
      if (worked || performance.now() - openedAt >= STREAM_WORKED_AFTER_MS) {
        waitMs = Math.random() * MAX_RECONNECT_JITTER_MS;
        backoffMs = this.minBackoffMs;
      } else {
        backoffMs = Math.min(backoffMs * 2, this.maxBackoffMs);
      }
      try {
        await this.delay(holding ? Math.min(waitMs, MAX_BACKOFF_HOLDING_LOCKS_MS) : waitMs, done);
      } catch {
        return;
      }
    }
  }

  /**
   * Runs one stream until it breaks, the server ends it, or the consumer is done. Returns whether it
   * worked: it delivered something, or the server ended it.
   */
  private async serveStream(): Promise<boolean> {
    const reclaiming = this.takeReclaimable();
    const now = performance.now();
    const heldLocks: HeldLock[] = [...reclaiming.values()].map(({ delivery, startedAt }) => ({
      delivery,
      startedAgoMs: startedAt === undefined ? undefined : now - startedAt,
    }));
    let worked = false;
    try {
      // The stream is always read, even with every handler busy, so a lost lock is seen at once.
      for await (const delivery of this.client.consume(this.queueId, { ...this.streamOptions, heldLocks })) {
        const known = reclaiming.get(delivery.lockId);
        if (known) {
          reclaiming.delete(delivery.lockId);
          this.reclaimed(known, delivery);
          continue;
        }
        worked = true;
        // Once stopping, it's never started: the server returns it.
        const message: Consumed = { delivery, connected: true, sent: false, settledAt: 0 };
        this.held.set(delivery.lockId, message);
        this.waiting.push(message);
        this.startWaiting();
      }
      return true;
    } catch {
      return worked;
    }
  }

  /**
   * What the next stream reclaims, by lock id: every message still held, every settlement not sent yet,
   * and the last ones sent, which the server may not have received. It never delivers past the window, so
   * each delivery shows that earlier settlements arrived: at most a window of messages is in doubt.
   */
  private takeReclaimable(): Map<string, Consumed> {
    const unsent = this.settled.filter((m) => !m.sent).length;
    let inDoubt = this.streamOptions.prefetchCount - this.held.size - unsent;
    this.settled = this.settled
      .reverse()
      .filter((m) => !m.sent || inDoubt-- > 0)
      .reverse();

    const started = [...this.held.values()].filter((m) => m.startedAt !== undefined);
    return new Map([...this.settled, ...started, ...this.waiting].map((m) => [m.delivery.lockId, m]));
  }

  /** A message from an earlier stream is on this one, so carry on from wherever it had got to. */
  private reclaimed(message: Consumed, delivery: QueueDelivery): void {
    message.delivery = delivery;
    message.connected = true;
    message.sent = false;
    if (message.settlement) {
      void this.sendSettlement(message).then(() => this.finishIfIdle());
    } else if (message.lostReason) {
      delivery.nack().catch(() => {}); // given up on while reconnecting
    } else if (message.startedAt !== undefined) {
      delivery.started().catch(() => {}); // its handler may have started after the locks to reclaim were listed
    } else {
      this.startWaiting();
    }
  }

  /**
   * Leaves everything held for the next stream to reclaim, and gives up on it once its locks must have
   * expired. Returns whether there is anything to reclaim.
   */
  private streamEnded(): boolean {
    const now = performance.now();
    this.settled = this.settled.filter((m) => !(m.connected && m.sent && now - m.settledAt > BREAK_NOTICED_WITHIN_MS));
    for (const message of this.settled) {
      message.connected = false;
    }
    // A delivery is replaced on reclaiming, so it tells a later break from this one.
    const disconnected = [...this.held.values()].filter((m) => m.connected).map((message) => ({ message, delivery: message.delivery }));
    for (const { message } of disconnected) {
      message.connected = false;
    }
    if (disconnected.length > 0) {
      sleep(Math.min(this.streamOptions.lockTtlMs, MAX_LOCK_TTL_MS), this.doneController.signal).then(
        () => {
          for (const { message, delivery } of disconnected) {
            if (message.delivery === delivery) {
              this.lose(delivery.lockId, "STREAM_LOST");
            }
          }
        },
        () => {}, // stopped
      );
    }
    return this.held.size + this.settled.length > 0;
  }

  /** Drops a waiting message, or aborts a running one's handler. One already settled is past caring. */
  private lose(lockId: string, reason: string): void {
    const message = this.held.get(lockId);
    if (!message) {
      return;
    }
    this.held.delete(lockId);
    message.lostReason = reason;
    if (message.controller) {
      message.controller.abort();
    } else {
      this.waiting = this.waiting.filter((m) => m !== message);
    }
  }

  /**
   * What the server mustn't return when this consumer stops: messages with a running handler, and ones
   * whose settlement it may not have received.
   */
  private stillToSettle(): string[] {
    const started = [...this.held.values()].filter((m) => m.startedAt !== undefined);
    return [...started, ...this.settled].map((m) => m.delivery.lockId);
  }

  /**
   * Starts waiting messages, in order, while there are handlers free. One whose stream broke waits to be
   * reclaimed first, as its lock may be gone.
   */
  private startWaiting(): void {
    while (
      this.waiting[0]?.connected &&
      !this.stopController.signal.aborted &&
      (this.handlerLimit <= 0 || this.handling.size < this.handlerLimit)
    ) {
      const message = this.waiting.shift()!;
      message.startedAt = performance.now();
      message.controller = new AbortController();
      // In the map before the handler runs, which could stop the consumer.
      const handling = Promise.resolve()
        .then(() => this.handle(message, message.controller!.signal))
        .finally(() => {
          this.handling.delete(message);
          this.startWaiting();
          this.finishIfIdle();
        });
      this.handling.set(message, handling);
    }
  }

  /**
   * Once stopping, closes the stream when no handler is running and every settlement has been sent. Past
   * the drain timeout it no longer waits for a stream to send them on.
   */
  private finishIfIdle(): void {
    if (this.stopController.signal.aborted && this.handling.size === 0 && (this.drainExpired || this.settled.every((m) => m.sent))) {
      this.doneController.abort();
    }
  }

  /**
   * Runs the handler and settles the message, unless its lock was lost: the message is then no longer
   * this consumer's to settle, and nacking it would only pace the others. Never rejects.
   */
  private async handle(message: Consumed, signal: AbortSignal): Promise<void> {
    const { delivery } = message;
    delivery.started().catch(() => {}); // if the stream breaks here, the next one says so
    const context: QueueMessageContext = {
      queueId: this.queueId,
      lockId: delivery.lockId,
      text: delivery.text,
      bytes: delivery.bytes,
      payload: delivery.payload,
      decodeJson: delivery.decodeJson,
      priority: delivery.priority,
      deliveryCount: delivery.deliveryCount,
      expiryAt: delivery.expiryAt,
      expiryTtlSeconds: delivery.expiryTtlSeconds,
      originalExpiryTtlSeconds: delivery.originalExpiryTtlSeconds,
      applicationProperties: delivery.applicationProperties,
      objectClaimToken: delivery.objectClaimToken,
      payloadSize: delivery.payloadSize,
      payloadIsText: delivery.payloadIsText,
      contentType: delivery.contentType,
      openPayload: delivery.openPayload,
      get lockLostReason() {
        return message.lostReason;
      },
    };
    try {
      await this.handler(context, signal);
    } catch {
      if (this.stopController.signal.aborted || message.lostReason) {
        return; // left unsettled: returned when the stream closes, or already lost
      }
      if (this.onHandlerError === "deadLetter") {
        await this.settle(message, "deadLetter");
        return;
      }
      try {
        await this.paceNack(signal);
      } catch {
        return;
      }
      await this.settle(message, "nack");
      return;
    }
    await this.settle(message, "ack");
  }

  /** Settles the message on its stream, or on the next one if that has broken. Does nothing if the lock was lost. */
  private async settle(message: Consumed, settlement: "ack" | "nack" | "deadLetter"): Promise<void> {
    if (message.lostReason) {
      return;
    }
    this.held.delete(message.delivery.lockId);
    message.delivery = withoutPayload(message.delivery);
    message.settlement = settlement;
    message.settledAt = performance.now();
    this.settled.push(message);
    const window = this.streamOptions.prefetchCount;
    if (this.settled.length > 2 * window) {
      // Halved now and then rather than trimmed each time, which would copy the array per message.
      const unsent = this.settled.findIndex((m) => !m.sent);
      this.settled.splice(0, Math.min(this.settled.length - window, unsent < 0 ? Infinity : unsent));
    }
    if (message.connected) {
      await this.sendSettlement(message); // else the next stream sends it
    }
  }

  /** Writes the settlement. If the stream has broken, the next one sends it. */
  private async sendSettlement(message: Consumed): Promise<void> {
    const { delivery, settlement } = message;
    try {
      await delivery[settlement!]();
      message.sent = true;
    } catch {
      // still unsent
    }
  }

  /** Waits for this nack's slot: at most maxRetriableErrorsPerSec nacks a second. */
  private async paceNack(signal: AbortSignal): Promise<void> {
    if (this.maxRetriableErrorsPerSec <= 0) {
      return;
    }
    const now = performance.now();
    const slot = Math.max(this.nextNackAt, now);
    this.nextNackAt = slot + 1000 / this.maxRetriableErrorsPerSec;
    if (slot > now) {
      await this.delay(slot - now, signal);
    }
  }
}
