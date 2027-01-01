import { LockNotFoundError, SessionLostError, type DaprMQError } from "./errors.js";
import { deliveredPayload, type DeliveredPayload } from "./payload.js";
import {
  BREAK_NOTICED_WITHIN_MS,
  MAX_BACKOFF_HOLDING_LOCKS_MS,
  MAX_LOCK_TTL_MS,
  MAX_RECONNECT_JITTER_MS,
  sleep,
  STREAM_WORKED_AFTER_MS,
} from "./reconnect.js";
import type { ApplicationProperties, ConsumeSessionOptions, MessageExpiry, SessionDelivery } from "./types.js";

/** nackMessage returns the message to the front of the session for redelivery. */
export type SessionHandlerFailureAction = "deadLetterMessage" | "abandonSession" | "both" | "nackMessage";

export interface SessionQueueConsumerOptions {
  maxConcurrentSessions?: number;
  /** Sticky routing to one specific session. Must pair with maxConcurrentSessions === 1. */
  targetSessionId?: string;
  /**
   * Default 30, at most 300. Also how long the consumer has to reconnect after a break before it loses the
   * session, and how long a session waits for another consumer after a crash.
   */
  leaseSeconds?: number;
  prefetchCount?: number;
  minBackoffSeconds?: number;
  maxBackoffSeconds?: number;
  onHandlerException?: SessionHandlerFailureAction;
  /** Milliseconds stop() lets in-flight handlers finish and settle before aborting their signal. */
  drainTimeoutMs?: number;
  /**
   * Max time (seconds) to wait for a message on the currently held session before the server
   * treats it as drained and this slot moves on to claim another. 0/unset = server default
   * (currently leaseSeconds). Mirrors Azure Service Bus's SessionIdleTimeout.
   */
  sessionIdleTimeoutSeconds?: number;
}

interface ResolvedOptions {
  maxConcurrentSessions: number;
  targetSessionId: string | undefined;
  leaseSeconds: number;
  prefetchCount: number;
  minBackoffSeconds: number;
  maxBackoffSeconds: number;
  onHandlerException: SessionHandlerFailureAction;
  drainTimeoutMs: number;
  sessionIdleTimeoutSeconds: number;
}

/**
 * No leaseId here (unlike the low-level unary session API) - the ConsumeSession wire protocol
 * never exposes one to the client, since the server tracks the lease internally. See
 * SessionDelivery.
 */
export interface SessionMessageContext extends MessageExpiry, DeliveredPayload, ApplicationProperties {
  queueId: string;
  sessionId: string;
  lockId: string;
  priority: number;
  /**
   * Why the session was lost; undefined while it is held. Once it is set, the handler's signal is aborted
   * too: the session may already be with another consumer, and this message won't be settled. SESSION_LOST
   * means its lease ran out or was taken, and STREAM_LOST that the consumer couldn't reconnect within
   * leaseSeconds.
   */
  readonly lockLostReason: string | undefined;
}

/** The slice of DaprMQClient that SessionQueueConsumer needs - satisfied by DaprMQClient itself. */
export interface SessionCapableClient {
  consumeSession(queueId: string, options: ConsumeSessionOptions): AsyncIterable<SessionDelivery>;
}

type SessionHandler = (context: SessionMessageContext, signal: AbortSignal) => Promise<void>;
type Settlement = "ack" | "nack" | "deadLetter";

/**
 * Manages a pool of `maxConcurrentSessions` independent slots, each looping over a
 * consumeSession stream: claim a session, hand each delivered item to the caller's handler,
 * ack/deadLetter it, and repeat until the session drains - then claim another. Backoff on a
 * failed claim doubles on a miss, resets on a successful claim, and is capped.
 *
 * If a stream breaks, or its server shuts down, the handler carries on: the slot resumes the session on
 * another stream, and settles the message there.
 */
export class SessionQueueConsumer {
  private readonly client: SessionCapableClient;
  private readonly queueId: string;
  private readonly options: ResolvedOptions;
  private readonly handler: SessionHandler;
  /** Aborted when stopping begins: no more sessions or messages are started. */
  private readonly stopController = new AbortController();
  /** Aborted once drainTimeoutMs runs out. */
  private readonly drainController = new AbortController();

  private slotPromises: Promise<void>[] | undefined;

  /** Test seam - substituted by tests to assert on requested backoff durations without waiting real time. */
  delay: (ms: number, signal: AbortSignal) => Promise<void> = sleep;

  constructor(
    client: SessionCapableClient,
    queueId: string,
    options: SessionQueueConsumerOptions,
    handler: SessionHandler,
  ) {
    const maxConcurrentSessions = options.maxConcurrentSessions ?? 4;
    if (options.targetSessionId != null && maxConcurrentSessions !== 1) {
      throw new Error("targetSessionId requires maxConcurrentSessions === 1.");
    }

    this.client = client;
    this.queueId = queueId;
    this.options = {
      maxConcurrentSessions,
      targetSessionId: options.targetSessionId,
      leaseSeconds: options.leaseSeconds ?? 30,
      prefetchCount: options.prefetchCount ?? 1,
      minBackoffSeconds: options.minBackoffSeconds ?? 1,
      maxBackoffSeconds: options.maxBackoffSeconds ?? 60,
      onHandlerException: options.onHandlerException ?? "deadLetterMessage",
      drainTimeoutMs: options.drainTimeoutMs ?? 30_000,
      sessionIdleTimeoutSeconds: options.sessionIdleTimeoutSeconds ?? 0,
    };
    this.handler = handler;
  }

  start(): void {
    this.slotPromises = Array.from({ length: this.options.maxConcurrentSessions }, () => this.runSlot());
  }

  /**
   * Stops claiming new sessions, lets in-flight handlers finish and settle for up to drainTimeoutMs (then
   * aborts their signal), reconnecting if it has to, and resolves once every stream has closed - closing the
   * stream is itself what releases the session, no separate releaseSession call is needed here. Prefetched,
   * unhandled messages return to the session at once, without counting as deliveries.
   */
  async stop(): Promise<void> {
    this.stopController.abort();
    if (this.slotPromises) {
      const timer = setTimeout(() => this.drainController.abort(), this.options.drainTimeoutMs);
      await Promise.all(this.slotPromises);
      clearTimeout(timer);
    }
  }

  private async runSlot(): Promise<void> {
    const stopSignal = this.stopController.signal;
    let backoffSeconds = this.options.minBackoffSeconds;

    while (!stopSignal.aborted) {
      const session = new ClaimedSession(
        this.client,
        this.queueId,
        this.options,
        this.handler,
        (ms, signal) => this.delay(ms, signal),
        stopSignal,
        this.drainController.signal,
      );
      if (await session.run()) {
        backoffSeconds = this.options.minBackoffSeconds;
        continue;
      }

      try {
        await this.delay(backoffSeconds * 1000, stopSignal);
      } catch {
        break;
      }

      backoffSeconds = Math.min(backoffSeconds * 2, this.options.maxBackoffSeconds);
    }
  }
}

/** One message, from its delivery until it is settled. It outlives the stream that delivered it. */
interface SessionMessage {
  /** Settles on the latest stream, which is open only while connected. */
  delivery: SessionDelivery;
  connected: boolean;
  /** How it was settled, whether that has been written to a stream, and when it was decided. */
  settlement?: Settlement;
  sent: boolean;
  settledAt: number;
}

/** A settled message may be kept to settle again, which doesn't need the payload. */
function withoutPayload({ sessionId, lockId, priority, lockExpiresAt, ack, nack, deadLetter }: SessionDelivery): SessionDelivery {
  const noPayload = deliveredPayload({}, () => Promise.reject(new Error("The message is settled.")));
  return { sessionId, lockId, priority, lockExpiresAt, ack, nack, deadLetter, applicationProperties: {}, ...noPayload };
}

/**
 * One session, from its claim until it is drained, lost or given up. It outlives its streams: if one breaks,
 * or its server shuts down, a running handler carries on while another stream resumes the session.
 */
class ClaimedSession {
  /** The handlers' signal: aborted if the session is lost, or once the drain timeout runs out. */
  private readonly handlerController = new AbortController();
  /** Closes the stream, and ends the session with it. */
  private readonly closeController = new AbortController();

  private sessionId: string | undefined;
  private resumeToken: string | undefined;
  private drained = false;
  private abandoned = false;
  private lostReason: string | undefined;

  /** For the handler, in order. */
  private waiting: SessionMessage[] = [];
  /** Until its settlement is recorded. */
  private running: SessionMessage | undefined;
  /** From a handler's start until its message's settlement is sent. */
  private busy = false;
  private handling: Promise<void> = Promise.resolve();
  /** Oldest first, until the server must have received it. */
  private settled: SessionMessage[] = [];
  /** Gives the session up. Set while there is no stream. */
  private reconnectTimer: ReturnType<typeof setTimeout> | undefined;

  constructor(
    private readonly client: SessionCapableClient,
    private readonly queueId: string,
    private readonly options: ResolvedOptions,
    private readonly handler: SessionHandler,
    private readonly delay: (ms: number, signal: AbortSignal) => Promise<void>,
    private readonly stopSignal: AbortSignal,
    private readonly drainSignal: AbortSignal,
  ) {
    this.sessionId = options.targetSessionId;
  }

  private get window(): number {
    return Math.max(this.options.prefetchCount, 1);
  }

  /** Resolves once the session is over and its handler has finished, to whether one was claimed at all. Never rejects. */
  async run(): Promise<boolean> {
    // On stop the stream stays open until the running message is settled on it, then closes: closing it
    // under a handler would lose that message's ack.
    const onStop = () => this.closeIfDone();
    const onDrainExpired = () => {
      this.handlerController.abort();
      this.closeIfDone();
    };
    this.stopSignal.addEventListener("abort", onStop);
    this.drainSignal.addEventListener("abort", onDrainExpired);
    try {
      return await this.runStreams();
    } finally {
      this.abandoned = true; // start nothing more
      this.stopReconnectTimer();
      await this.handling;
      this.stopSignal.removeEventListener("abort", onStop);
      this.drainSignal.removeEventListener("abort", onDrainExpired);
    }
  }

  private async runStreams(): Promise<boolean> {
    const closed = this.closeController.signal;
    let claimed = false;
    let backoffMs = 1_000;

    while (!closed.aborted) {
      const openedAt = performance.now();
      const stream = await this.serveStream();
      claimed ||= stream.claimed || this.resumeToken !== undefined;
      if (stream.over || this.resumeToken === undefined || closed.aborted) {
        break;
      }
      this.streamEnded();

      // A stream that worked is reopened at once, but for a short random delay, so that a gateway's
      // consumers don't all reconnect together when it goes away.
      let waitMs = backoffMs;
      if (stream.worked || performance.now() - openedAt >= STREAM_WORKED_AFTER_MS) {
        waitMs = Math.random() * MAX_RECONNECT_JITTER_MS;
        backoffMs = 1_000;
      } else {
        backoffMs = Math.min(backoffMs * 2, MAX_BACKOFF_HOLDING_LOCKS_MS);
      }
      try {
        await this.delay(waitMs, closed);
      } catch {
        break;
      }
    }
    return claimed;
  }

  /**
   * Runs one stream until it breaks, the server ends it, or the session is to be closed. Returns whether it
   * had claimed the session, whether it worked (it delivered something, or the server ended it), and whether
   * the session is over with it.
   */
  private async serveStream(): Promise<{ claimed: boolean; worked: boolean; over: boolean }> {
    const reclaiming = this.takeReclaimable();
    let claimed = false;
    let worked = false;
    try {
      const stream = this.client.consumeSession(this.queueId, {
        sessionId: this.sessionId,
        leaseSeconds: this.options.leaseSeconds,
        prefetchCount: this.options.prefetchCount,
        sessionIdleTimeoutSeconds: this.options.sessionIdleTimeoutSeconds,
        resume: this.resumeToken === undefined ? undefined : { token: this.resumeToken, held: [...reclaiming.values()].map((m) => m.delivery) },
        onAssigned: (sessionId, resumeToken) => {
          this.sessionId = sessionId;
          this.resumeToken = resumeToken;
          this.stopReconnectTimer();
        },
        onDrained: () => (this.drained = true),
        onSettleFailed: (_, error) => this.settleFailed(error),
        stopping: { signal: this.stopSignal, stillToSettle: () => this.stillToSettle() },
        signal: this.closeController.signal,
      });
      // The stream is always read, even while a handler runs, so a lost session is seen at once.
      for await (const delivery of stream) {
        claimed = true;
        const known = reclaiming.get(delivery.lockId);
        if (known) {
          reclaiming.delete(delivery.lockId);
          this.reclaimed(known, delivery);
          continue;
        }
        worked = true;
        // Once stopping, it's never started: the server returns it.
        this.waiting.push({ delivery, connected: true, sent: false, settledAt: 0 });
        this.startNext();
      }
      return { claimed: true, worked: true, over: this.drained };
    } catch (err) {
      if (err instanceof SessionLostError) {
        this.lose("SESSION_LOST");
        return { claimed: true, worked, over: true };
      }
      return { claimed, worked, over: false }; // nothing to claim, or the stream broke
    }
  }

  private stopReconnectTimer(): void {
    clearTimeout(this.reconnectTimer);
    this.reconnectTimer = undefined;
  }

  /** Leaves the session for the next stream to resume, and gives it up once its lease must have run out. */
  private streamEnded(): void {
    const now = performance.now();
    this.settled = this.settled.filter((m) => !(m.connected && m.sent && now - m.settledAt > BREAK_NOTICED_WITHIN_MS));
    for (const message of [...this.settled, ...this.held()]) {
      message.connected = false;
    }
    this.reconnectTimer ??= setTimeout(
      () => {
        this.lose("STREAM_LOST");
        this.closeController.abort();
      },
      Math.min(Math.max(this.options.leaseSeconds, 1) * 1000, MAX_LOCK_TTL_MS),
    );
  }

  /** Messages not yet settled, in order. */
  private held(): SessionMessage[] {
    return this.running ? [this.running, ...this.waiting] : [...this.waiting];
  }

  /**
   * What the next stream reclaims, by lock id: every message still held, every settlement not sent yet,
   * and the last ones sent, which the server may not have received. It never delivers past the window, so
   * each delivery shows that earlier settlements arrived: at most a window of messages is in doubt.
   */
  private takeReclaimable(): Map<string, SessionMessage> {
    const held = this.held();
    let inDoubt = this.window - held.length - this.settled.filter((m) => !m.sent).length;
    this.settled = this.settled
      .reverse()
      .filter((m) => !m.sent || inDoubt-- > 0)
      .reverse();
    return new Map([...this.settled, ...held].map((m) => [m.delivery.lockId, m]));
  }

  /** A message from an earlier stream is on this one, so carry on from wherever it had got to. */
  private reclaimed(message: SessionMessage, delivery: SessionDelivery): void {
    message.delivery = delivery;
    message.connected = true;
    message.sent = false;
    if (message.settlement) {
      void this.sendSettlement(message).then(() => this.closeIfDone());
    }
    this.startNext();
  }

  /**
   * What the server mustn't return when this consumer stops: the message with a running handler, and ones
   * whose settlement it may not have received.
   */
  private stillToSettle(): string[] {
    return [...this.settled, ...(this.running ? [this.running] : [])].map((m) => m.delivery.lockId);
  }

  private settleFailed(error: DaprMQError): void {
    if (error instanceof LockNotFoundError) {
      return; // settled already: a settlement is sent again when the first may not have arrived
    }
    // The item stays locked for as long as the session is held, so let the session go: it is then
    // delivered again, in order.
    this.abandoned = true;
    this.closeIfDone();
  }

  /** Records why the session was lost, and aborts its handler. Only the first reason counts. */
  private lose(reason: string): void {
    this.lostReason ??= reason;
    this.handlerController.abort();
  }

  /**
   * Starts the next message if no handler is running. One whose stream broke waits to be reclaimed first, as
   * the session may be gone.
   */
  private startNext(): void {
    if (this.busy || this.abandoned || this.stopSignal.aborted || this.lostReason || !this.waiting[0]?.connected) {
      return;
    }
    const message = this.waiting.shift()!;
    this.running = message;
    this.busy = true;
    this.handling = Promise.resolve().then(() => this.handle(message));
  }

  private async handle(message: SessionMessage): Promise<void> {
    const { settlement, abandon } = await this.runHandler(message.delivery);
    this.running = undefined;
    this.abandoned ||= abandon;
    if (settlement) {
      message.delivery = withoutPayload(message.delivery);
      message.settlement = settlement;
      message.settledAt = performance.now();
      this.settled.push(message);
      while (this.settled.length > this.window && this.settled[0].sent) {
        this.settled.shift();
      }
      if (message.connected) {
        await this.sendSettlement(message); // else the next stream sends it
      }
    }
    this.busy = false;
    this.startNext();
    this.closeIfDone();
  }

  /** Writes the settlement. If the stream has broken, the next one sends it. */
  private async sendSettlement(message: SessionMessage): Promise<void> {
    const { delivery, settlement } = message;
    try {
      await delivery[settlement!]();
    } catch {
      return; // still unsent
    }
    if (message.delivery === delivery) {
      message.sent = true;
    }
  }

  /**
   * Once stopping, or giving the session up, closes the stream when no handler is running and every settlement
   * has been sent. Past the drain timeout it no longer waits for a stream to send them on.
   */
  private closeIfDone(): void {
    if ((this.abandoned || this.stopSignal.aborted) && !this.busy && (this.drainSignal.aborted || this.settled.every((m) => m.sent))) {
      this.closeController.abort();
    }
  }

  /**
   * Resolves to how to settle the message (undefined to leave it: it returns, or has returned, with the
   * session), and whether to give the session up. Never rejects.
   */
  private async runHandler(delivery: SessionDelivery): Promise<{ settlement?: Settlement; abandon: boolean }> {
    const lostReason = () => this.lostReason;
    const context: SessionMessageContext = {
      queueId: this.queueId,
      sessionId: delivery.sessionId,
      lockId: delivery.lockId,
      text: delivery.text,
      bytes: delivery.bytes,
      payload: delivery.payload,
      decodeJson: delivery.decodeJson,
      priority: delivery.priority,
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
        return lostReason();
      },
    };

    let failed = false;
    try {
      await this.handler(context, this.handlerController.signal);
    } catch {
      failed = true;
    }
    if (lostReason()) {
      return { abandon: true }; // no longer this consumer's to settle
    }
    if (!failed) {
      return { settlement: "ack", abandon: false };
    }
    if (this.stopSignal.aborted) {
      return { abandon: true }; // stopping: leave it to return with the session
    }
    switch (this.options.onHandlerException) {
      case "nackMessage":
        return { settlement: "nack", abandon: false };
      case "abandonSession":
        return { abandon: true };
      case "both":
        return { settlement: "deadLetter", abandon: true };
      case "deadLetterMessage":
        return { settlement: "deadLetter", abandon: false };
    }
  }
}
