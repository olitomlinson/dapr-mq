import { AsyncMessageQueue } from "./asyncMessageQueue.js";
import type { DeliveredPayload } from "./payload.js";
import {
  NoSessionsAvailableError,
  SessionActorUnavailableError,
  SessionLockedError,
  SessionLostError,
  SessionNotFoundError,
} from "./errors.js";
import type { ApplicationProperties, MessageExpiry, SessionDelivery } from "./types.js";

/** nackMessage returns the message to the front of the session for redelivery. */
export type SessionHandlerFailureAction = "deadLetterMessage" | "abandonSession" | "both" | "nackMessage";

export interface SessionQueueConsumerOptions {
  maxConcurrentSessions?: number;
  /** Sticky routing to one specific session. Must pair with maxConcurrentSessions === 1. */
  targetSessionId?: string;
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
   * SESSION_LOST once the session's lease has been lost, undefined while it is held. Once it is set, the
   * handler's signal is aborted too: the session may already be with another consumer, and this message
   * won't be settled.
   */
  readonly lockLostReason: string | undefined;
}

/** The slice of DaprMQClient that SessionQueueConsumer needs - satisfied by DaprMQClient itself. */
export interface SessionCapableClient {
  consumeSession(
    queueId: string,
    options: {
      sessionId?: string;
      leaseSeconds?: number;
      prefetchCount?: number;
      sessionIdleTimeoutSeconds?: number;
      signal?: AbortSignal;
    },
  ): AsyncIterable<SessionDelivery>;
}

function sleep(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve, reject) => {
    if (signal.aborted) {
      reject(new DOMException("Aborted", "AbortError"));
      return;
    }
    const timer = setTimeout(resolve, ms);
    signal.addEventListener(
      "abort",
      () => {
        clearTimeout(timer);
        reject(new DOMException("Aborted", "AbortError"));
      },
      { once: true },
    );
  });
}

interface Slot {
  handling: boolean;
  /**
   * Closes the slot's current stream: aborted when stopping begins if the slot is idle; otherwise
   * the slot leaves the stream once the running message is settled.
   */
  streamController: AbortController;
  /** Its handlers' signal: aborted if the current session is lost, or once drainTimeoutMs runs out. */
  handlerController: AbortController;
  sessionLost: boolean;
}

/**
 * Manages a pool of `maxConcurrentSessions` independent slots, each looping over a
 * consumeSession stream: claim a session, hand each delivered item to the caller's handler,
 * ack/deadLetter it, and repeat until the session drains - then claim another. Backoff on a
 * failed claim doubles on a miss, resets on a successful claim, and is capped.
 */
export class SessionQueueConsumer {
  private readonly client: SessionCapableClient;
  private readonly queueId: string;
  private readonly options: ResolvedOptions;
  private readonly handler: (context: SessionMessageContext, signal: AbortSignal) => Promise<void>;
  /** Aborted when stopping begins: no more sessions or messages are started. */
  private readonly stopController = new AbortController();
  private readonly slots: Slot[] = [];

  private slotPromises: Promise<void>[] | undefined;

  /** Test seam - substituted by tests to assert on requested backoff durations without waiting real time. */
  delay: (ms: number, signal: AbortSignal) => Promise<void> = sleep;

  constructor(
    client: SessionCapableClient,
    queueId: string,
    options: SessionQueueConsumerOptions,
    handler: (context: SessionMessageContext, signal: AbortSignal) => Promise<void>,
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
    this.slotPromises = Array.from({ length: this.options.maxConcurrentSessions }, () => {
      const slot: Slot = { handling: false, streamController: new AbortController(), handlerController: new AbortController(), sessionLost: false };
      this.slots.push(slot);
      return this.runSlot(slot);
    });
  }

  /**
   * Stops claiming new sessions, lets in-flight handlers finish and settle for up to
   * drainTimeoutMs (then aborts their signal), and resolves once every stream has closed -
   * closing the stream is itself what releases the session, no separate releaseSession call is
   * needed here. Prefetched, unhandled messages return with their session.
   */
  async stop(): Promise<void> {
    this.stopController.abort();
    for (const slot of this.slots) {
      if (!slot.handling) {
        slot.streamController.abort();
      }
    }

    if (this.slotPromises && this.slotPromises.length > 0) {
      const slots = Promise.all(this.slotPromises);
      let timer: ReturnType<typeof setTimeout> | undefined;
      const drained = await Promise.race([
        slots.then(() => true),
        new Promise<boolean>((resolve) => (timer = setTimeout(() => resolve(false), this.options.drainTimeoutMs))),
      ]);
      clearTimeout(timer);
      if (!drained) {
        for (const slot of this.slots) {
          slot.handlerController.abort();
        }
      }
      await slots;
    }
  }

  private async runSlot(slot: Slot): Promise<void> {
    const stopSignal = this.stopController.signal;
    let backoffSeconds = this.options.minBackoffSeconds;

    while (!stopSignal.aborted) {
      let sessionWasClaimed = false;
      slot.streamController = new AbortController();
      slot.handlerController = new AbortController();
      slot.sessionLost = false;
      let reading: Promise<void> | undefined;
      try {
        const stream = this.client.consumeSession(this.queueId, {
          sessionId: this.options.targetSessionId,
          leaseSeconds: this.options.leaseSeconds,
          prefetchCount: this.options.prefetchCount,
          sessionIdleTimeoutSeconds: this.options.sessionIdleTimeoutSeconds,
          signal: slot.streamController.signal,
        });

        // Read even while a handler runs (the server sends at most prefetchCount), so a lost session is
        // seen at once.
        const deliveries = new AsyncMessageQueue<SessionDelivery>();
        reading = this.readSession(slot, stream, deliveries);

        for await (const delivery of deliveries) {
          sessionWasClaimed = true;
          if (stopSignal.aborted || slot.sessionLost) {
            break; // stopping, or gone with the session: don't start another message, even a prefetched one
          }
          slot.handling = true;
          try {
            await this.handleDelivery(slot, delivery);
          } finally {
            slot.handling = false;
          }
          if (stopSignal.aborted) {
            break;
          }
        }

        sessionWasClaimed = true; // stream ended cleanly after a successful claim (drained)
      } catch (err) {
        if (stopSignal.aborted) {
          break;
        }
        if (err instanceof SessionLostError) {
          sessionWasClaimed = true; // claim succeeded; the lease was lost afterward
        } else if (
          err instanceof NoSessionsAvailableError ||
          err instanceof SessionNotFoundError ||
          err instanceof SessionLockedError ||
          err instanceof SessionActorUnavailableError
        ) {
          // claim itself failed - fall through to backoff below
        } else {
          // Any other exception surfacing mid-stream - including a handler exception re-thrown by
          // handleDelivery under abandonSession/both - ends this slot's current stream early.
          // sessionWasClaimed is already true by the time the loop body can throw, so the outer
          // loop retries immediately rather than backing off as if the claim itself had failed.
        }
      } finally {
        // Closing the stream, and waiting for that, releases the session.
        slot.streamController.abort();
        await reading;
      }

      if (stopSignal.aborted) {
        break;
      }

      if (sessionWasClaimed) {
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

  /** Moves a session's deliveries, then how its stream ended, to `deliveries`. Never rejects. */
  private async readSession(slot: Slot, stream: AsyncIterable<SessionDelivery>, deliveries: AsyncMessageQueue<SessionDelivery>): Promise<void> {
    try {
      for await (const delivery of stream) {
        deliveries.push(delivery);
      }
      deliveries.end();
    } catch (err) {
      if (err instanceof SessionLostError) {
        slot.sessionLost = true;
        slot.handlerController.abort();
      }
      deliveries.fail(err as Error);
    }
  }

  private async handleDelivery(slot: Slot, delivery: SessionDelivery): Promise<void> {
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
        return slot.sessionLost ? "SESSION_LOST" : undefined;
      },
    };

    try {
      await this.handler(context, slot.handlerController.signal);
      if (slot.sessionLost) {
        return; // no longer this consumer's to settle
      }
      await delivery.ack();
    } catch (err) {
      if (slot.sessionLost) {
        return;
      }
      if (this.stopController.signal.aborted) {
        throw err; // stopping: leave it unsettled to return with the session
      }
      switch (this.options.onHandlerException) {
        case "deadLetterMessage":
          await delivery.deadLetter();
          break;
        case "abandonSession":
          throw err; // unwinds the stream loop, ending this slot's stream early
        case "both":
          await delivery.deadLetter();
          throw err;
        case "nackMessage":
          await delivery.nack();
          break;
      }
    }
  }
}
