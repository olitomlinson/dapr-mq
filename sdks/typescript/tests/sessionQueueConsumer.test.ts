import { describe, expect, it, vi } from "vitest";
import { DaprMQError, LockNotFoundError, NoSessionsAvailableError, SessionLostError } from "../src/errors.js";
import { deliveredPayload } from "../src/payload.js";
import { SessionQueueConsumer, type SessionCapableClient, type SessionMessageContext } from "../src/sessionQueueConsumer.js";
import type { ConsumeSessionOptions, SessionDelivery } from "../src/types.js";

function makeDelivery(
  sessionId: string,
  lockId: string,
  expiry: Partial<Pick<SessionDelivery, "expiryAt" | "expiryTtlSeconds" | "originalExpiryTtlSeconds">> = {},
): { delivery: SessionDelivery; acked: () => boolean; deadLettered: () => boolean; nacked: () => boolean } {
  let acked = false;
  let deadLettered = false;
  let nacked = false;
  const delivery: SessionDelivery = {
    sessionId,
    lockId,
    ...deliveredPayload({ text: "{}" }, () => Promise.reject(new Error("no object"))),
    priority: 0,
    lockExpiresAt: 0,
    ack: async () => {
      acked = true;
    },
    deadLetter: async () => {
      deadLettered = true;
    },
    nack: async () => {
      nacked = true;
    },
    ...expiry,
  };
  return { delivery, acked: () => acked, deadLettered: () => deadLettered, nacked: () => nacked };
}

function macrotaskYield(): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, 0));
}

async function* singleItemThenComplete(delivery: SessionDelivery): AsyncIterable<SessionDelivery> {
  await macrotaskYield();
  yield delivery;
}

async function* throwingSequence(err: Error): AsyncIterable<SessionDelivery> {
  await macrotaskYield();
  throw err;
}

async function waitUntil(condition: () => boolean, timeoutMs: number): Promise<void> {
  const start = Date.now();
  while (!condition() && Date.now() - start < timeoutMs) {
    await new Promise((r) => setTimeout(r, 10));
  }
}

describe("SessionQueueConsumer", () => {
  it("passes the message's expiry to the handler", async () => {
    const { delivery } = makeDelivery("s1", "L1", { expiryAt: 1800003600, expiryTtlSeconds: 3600, originalExpiryTtlSeconds: 600 });
    let seen: SessionMessageContext | undefined;
    const client: SessionCapableClient = { consumeSession: () => singleItemThenComplete(delivery) };
    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1 }, async (ctx) => {
      seen = ctx;
    });

    consumer.start();
    await waitUntil(() => seen !== undefined, 2000);
    await consumer.stop();

    expect([seen!.expiryAt, seen!.expiryTtlSeconds, seen!.originalExpiryTtlSeconds]).toEqual([1800003600, 3600, 600]);
  });

  it("claims, delivers, handles, and acks on the happy path", async () => {
    const { delivery, acked, deadLettered } = makeDelivery("s1", "L1");
    let handlerCalled: () => void;
    const handlerCalledPromise = new Promise<void>((resolve) => {
      handlerCalled = resolve;
    });

    const client: SessionCapableClient = {
      consumeSession: () => singleItemThenComplete(delivery),
    };

    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1 }, async (ctx: SessionMessageContext) => {
      expect(ctx.sessionId).toBe("s1");
      expect(ctx.lockId).toBe("L1");
      handlerCalled();
    });

    consumer.start();
    await handlerCalledPromise;
    await waitUntil(acked, 2000);
    await consumer.stop();

    expect(acked()).toBe(true);
    expect(deadLettered()).toBe(false);
  });

  it("backs off doubling on repeated NoSessionsAvailableError, then resets on a claim", async () => {
    let callCount = 0;
    const delays: number[] = [];

    const client: SessionCapableClient = {
      consumeSession: () => {
        callCount++;
        return callCount <= 3 ? throwingSequence(new NoSessionsAvailableError("none")) : singleItemThenComplete(makeDelivery("s1", "L1").delivery);
      },
    };

    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1, minBackoffSeconds: 1, maxBackoffSeconds: 60 }, async () => {});
    consumer.delay = (ms) =>
      new Promise((resolve) => {
        delays.push(ms / 1000);
        setTimeout(resolve, 0);
      });

    consumer.start();
    await waitUntil(() => delays.length >= 3, 2000);
    await consumer.stop();

    expect(delays.length).toBeGreaterThanOrEqual(3);
    expect(delays[0]).toBe(1);
    expect(delays[1]).toBe(2);
    expect(delays[2]).toBe(4);
  });

  it("caps backoff at maxBackoffSeconds", async () => {
    const delays: number[] = [];

    const client: SessionCapableClient = {
      consumeSession: () => throwingSequence(new NoSessionsAvailableError("none")),
    };

    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1, minBackoffSeconds: 1, maxBackoffSeconds: 4 }, async () => {});
    consumer.delay = (ms) =>
      new Promise((resolve) => {
        delays.push(ms / 1000);
        setTimeout(resolve, 0);
      });

    consumer.start();
    await waitUntil(() => delays.length >= 5, 2000);
    await consumer.stop();

    expect(delays.length).toBeGreaterThanOrEqual(5);
    expect(delays[0]).toBe(1);
    expect(delays[1]).toBe(2);
    expect(delays[2]).toBe(4);
    expect(delays[3]).toBe(4); // capped
    expect(delays[4]).toBe(4);
  });

  it("dead-letters the message by default when the handler throws", async () => {
    const { delivery, acked, deadLettered } = makeDelivery("s1", "L1");
    let deadLetterTriggered: () => void;
    const deadLetterTriggeredPromise = new Promise<void>((resolve) => {
      deadLetterTriggered = resolve;
    });

    const client: SessionCapableClient = {
      consumeSession: () => singleItemThenComplete(delivery),
    };

    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1, onHandlerException: "deadLetterMessage" }, async () => {
      deadLetterTriggered();
      throw new Error("handler blew up");
    });

    consumer.start();
    await deadLetterTriggeredPromise;
    await waitUntil(deadLettered, 2000);
    await consumer.stop();

    expect(deadLettered()).toBe(true);
    expect(acked()).toBe(false);
  });

  it("nackMessage nacks instead of dead-lettering when the handler throws", async () => {
    const { delivery, acked, deadLettered, nacked } = makeDelivery("s1", "L1");
    const client: SessionCapableClient = {
      consumeSession: () => singleItemThenComplete(delivery),
    };

    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1, onHandlerException: "nackMessage" }, async () => {
      throw new Error("handler blew up");
    });

    consumer.start();
    await waitUntil(nacked, 2000);
    await consumer.stop();

    expect(nacked()).toBe(true);
    expect(deadLettered()).toBe(false);
    expect(acked()).toBe(false);
  });

  it("abandonSession does not dead-letter and keeps the slot alive", async () => {
    const { delivery, acked, deadLettered } = makeDelivery("s1", "L1");
    const consumeSession = vi.fn(() => singleItemThenComplete(delivery));
    const client: SessionCapableClient = { consumeSession };

    let handlerRan: () => void;
    const handlerRanPromise = new Promise<void>((resolve) => {
      handlerRan = resolve;
    });

    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1, onHandlerException: "abandonSession" }, async () => {
      handlerRan();
      throw new Error("handler blew up");
    });

    consumer.start();
    await handlerRanPromise;
    await waitUntil(() => consumeSession.mock.calls.length >= 2, 2000);
    await consumer.stop();

    expect(deadLettered()).toBe(false);
    expect(acked()).toBe(false);
    expect(consumeSession.mock.calls.length).toBeGreaterThanOrEqual(2);
  });

  /**
   * Hands out `items` on each stream, then waits; like the real stream, it hands out nothing
   * further once its signal aborts, then ends. Records how each stream was closed.
   */
  function streamingClient(...items: SessionDelivery[]) {
    const signals: AbortSignal[] = [];
    const closed: boolean[] = [];
    const client: SessionCapableClient = {
      consumeSession: (_queueId, { signal }) => {
        signals.push(signal!);
        const index = closed.push(false) - 1;
        return (async function* () {
          try {
            for (const item of items) {
              if (signal!.aborted) return;
              yield item;
            }
            if (!signal!.aborted) {
              await new Promise((resolve) => signal!.addEventListener("abort", resolve, { once: true }));
            }
          } finally {
            closed[index] = true;
          }
        })();
      },
    };
    return { client, signals, closed };
  }

  it("stop() during a handler lets it finish and ack before closing the stream", async () => {
    const { delivery, acked } = makeDelivery("s1", "L1");
    const { client, signals, closed } = streamingClient(delivery);
    let entered!: () => void;
    const enteredPromise = new Promise<void>((resolve) => (entered = resolve));
    let handlerAborted: boolean | undefined;
    let streamClosedUnderHandler: boolean | undefined;

    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1 }, async (_ctx, signal) => {
      entered();
      await new Promise((r) => setTimeout(r, 200));
      handlerAborted = signal.aborted;
      streamClosedUnderHandler = closed[0] || signals[0].aborted;
    });

    consumer.start();
    await enteredPromise;
    await consumer.stop();

    expect(handlerAborted).toBe(false);
    expect(streamClosedUnderHandler).toBe(false);
    expect(acked()).toBe(true);
    expect(closed[0]).toBe(true);
  });

  it("stop() past drainTimeoutMs aborts the handler's signal", async () => {
    const { delivery, acked, deadLettered } = makeDelivery("s1", "L1");
    const { client } = streamingClient(delivery);
    let entered!: () => void;
    const enteredPromise = new Promise<void>((resolve) => (entered = resolve));
    let handlerAborted = false;

    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1, drainTimeoutMs: 100 }, async (_ctx, signal) => {
      entered();
      await new Promise((resolve) => signal.addEventListener("abort", resolve, { once: true }));
      handlerAborted = true;
      throw new Error("aborted");
    });

    consumer.start();
    await enteredPromise;
    const started = Date.now();
    await consumer.stop();

    expect(Date.now() - started).toBeLessThan(2000);
    expect(handlerAborted).toBe(true);
    expect(acked()).toBe(false);
    expect(deadLettered()).toBe(false);
  });

  it("aborts the handler when its session is lost, and settles nothing more", { timeout: 5_000 }, async () => {
    const first = makeDelivery("s1", "L1");
    const second = makeDelivery("s1", "L2");
    let lose!: () => void;
    const lost = new Promise<void>((resolve) => (lose = resolve));
    let opened = 0;
    const client: SessionCapableClient = {
      consumeSession: () =>
        (async function* () {
          if (++opened > 1) {
            throw new NoSessionsAvailableError("none");
          }
          yield first.delivery;
          yield second.delivery;
          await lost;
          throw new SessionLostError("lease lost");
        })(),
    };
    const handled: string[] = [];
    let reasons: (string | undefined)[] = [];
    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1, prefetchCount: 2 }, async (ctx, signal) => {
      handled.push(ctx.lockId);
      const before = ctx.lockLostReason;
      lose();
      await new Promise((resolve) => signal.addEventListener("abort", resolve, { once: true }));
      reasons = [before, ctx.lockLostReason];
      throw new Error("aborted");
    });
    consumer.delay = () => macrotaskYield();

    consumer.start();
    await waitUntil(() => opened >= 2, 2000);
    await consumer.stop();

    expect(reasons).toEqual([undefined, "SESSION_LOST"]);
    expect(handled).toEqual(["L1"]); // L2 went with the session
    expect([first, second].map((d) => d.acked() || d.deadLettered() || d.nacked())).toEqual([false, false]);
  });

  it("stop() while idle closes the stream promptly", async () => {
    const { client, signals, closed } = streamingClient();
    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1 }, async () => {});

    consumer.start();
    await waitUntil(() => signals.length === 1, 2000);
    const started = Date.now();
    await consumer.stop();

    expect(Date.now() - started).toBeLessThan(1000);
    expect(signals[0].aborted).toBe(true);
    expect(closed[0]).toBe(true);
  });

  it("stop() during a handler does not start a prefetched message", async () => {
    const first = makeDelivery("s1", "L1");
    const second = makeDelivery("s1", "L2");
    const { client } = streamingClient(first.delivery, second.delivery);
    let entered!: () => void;
    const enteredPromise = new Promise<void>((resolve) => (entered = resolve));
    const handled: string[] = [];

    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1, prefetchCount: 2 }, async (ctx) => {
      handled.push(ctx.lockId);
      entered();
      await new Promise((r) => setTimeout(r, 100));
    });

    consumer.start();
    await enteredPromise;
    await consumer.stop();

    expect(handled).toEqual(["L1"]);
    expect(first.acked()).toBe(true);
    expect(second.acked()).toBe(false);
  });

  it("stop() drains gracefully without throwing", async () => {
    const client: SessionCapableClient = {
      consumeSession: () => throwingSequence(new NoSessionsAvailableError("none")),
    };

    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 2 }, async () => {});
    consumer.delay = () => macrotaskYield();

    consumer.start();
    await new Promise((r) => setTimeout(r, 20));
    await expect(consumer.stop()).resolves.toBeUndefined();
  });

  it("throws when targetSessionId is set without maxConcurrentSessions === 1", () => {
    const client: SessionCapableClient = { consumeSession: () => singleItemThenComplete(makeDelivery("s1", "L1").delivery) };

    expect(() => new SessionQueueConsumer(client, "q", { targetSessionId: "s1", maxConcurrentSessions: 2 }, async () => {})).toThrow();
  });
});

describe("SessionQueueConsumer resuming its session", () => {
  type Script = (options: ConsumeSessionOptions) => AsyncIterable<string>;

  /**
   * A client whose nth consumeSession stream hands out the lock ids of scripts[n], assigned session s1 with
   * token T. As the real client does, it hands held deliveries out again first, and hands out nothing once its
   * signal aborts. Settlements are recorded by stream.
   */
  function scripted(...scripts: Script[]) {
    const opened: ConsumeSessionOptions[] = [];
    const settles: string[] = [];
    const client: SessionCapableClient = {
      consumeSession: (_queueId, options) => {
        const n = opened.push(options);
        const script = scripts.shift();
        const delivery = (lockId: string): SessionDelivery => {
          const record = (how: string) => async () => void settles.push(`${how} ${lockId} on ${n}`);
          return { ...makeDelivery("s1", lockId).delivery, ack: record("ack"), nack: record("nack"), deadLetter: record("dead-letter") };
        };
        return (async function* () {
          if (!script) {
            throw new NoSessionsAvailableError("none");
          }
          options.onAssigned!("s1", "T");
          for (const held of options.resume?.held ?? []) {
            yield delivery(held.lockId);
          }
          for await (const lockId of script(options)) {
            yield delivery(lockId);
          }
        })();
      },
    };
    return { client, opened, settles };
  }

  const gate = () => {
    let open!: () => void;
    const opened = new Promise<void>((resolve) => (open = resolve));
    return { open, opened };
  };
  const aborted = (signal: AbortSignal) =>
    new Promise<void>((resolve) => (signal.aborted ? resolve() : signal.addEventListener("abort", () => resolve(), { once: true })));
  const broken = () => new Error("connection reset");

  /** Hands out the lock ids, then fails (or, for a server shutting down, just ends) once told. */
  const deliverThenEnd = (when: Promise<void>, error: Error | undefined, ...lockIds: string[]): Script =>
    async function* ({ signal }) {
      yield* lockIds;
      await Promise.race([when, aborted(signal!)]);
      if (error && !signal!.aborted) {
        throw error;
      }
    };
  const staysOpen = (...lockIds: string[]) => deliverThenEnd(new Promise(() => {}), undefined, ...lockIds);

  async function until(condition: () => boolean, what: string): Promise<void> {
    await waitUntil(condition, 2000);
    expect(condition(), what).toBe(true);
  }

  async function withConsumer(
    client: SessionCapableClient,
    handler: ConstructorParameters<typeof SessionQueueConsumer>[3],
    test: (consumer: SessionQueueConsumer) => Promise<void>,
    options: { leaseSeconds?: number; delay?: SessionQueueConsumer["delay"]; onHandlerException?: "deadLetterMessage" } = {},
  ): Promise<void> {
    const { delay, ...rest } = options;
    const consumer = new SessionQueueConsumer(client, "q", { maxConcurrentSessions: 1, prefetchCount: 2, drainTimeoutMs: 1_000, ...rest }, handler);
    consumer.delay = delay ?? (() => new Promise((resolve) => setTimeout(resolve, 10)));
    consumer.start();
    try {
      await test(consumer);
    } finally {
      await consumer.stop();
    }
  }

  it.each([
    ["the connection broke", broken()],
    ["the server is shutting down", undefined],
  ])("carries on under its handler, and settles on the stream that resumed the session (%s)", async (_, error) => {
    const end = gate();
    const finish = gate();
    const { client, opened, settles } = scripted(deliverThenEnd(end.opened, error, "L1", "L2"), staysOpen("L3"));
    const contexts: SessionMessageContext[] = [];
    const handler = async (ctx: SessionMessageContext, signal: AbortSignal) => {
      contexts.push(ctx);
      if (ctx.lockId === "L1") {
        await finish.opened;
      }
      signal.throwIfAborted();
    };

    await withConsumer(client, handler, async () => {
      await until(() => contexts.length === 1, "L1 to start");
      end.open();
      await until(() => opened.length === 2, "the session to be resumed");
      finish.open();
      await until(() => settles.length === 3, "every message to be settled");
    });

    expect(settles).toEqual(["ack L1 on 2", "ack L2 on 2", "ack L3 on 2"]);
    expect(opened[0].resume).toBeUndefined();
    expect([opened[1].sessionId, opened[1].resume!.token]).toEqual(["s1", "T"]);
    expect(opened[1].resume!.held.map((d) => d.lockId)).toEqual(["L1", "L2"]);
    expect(contexts.map((c) => c.lockId)).toEqual(["L1", "L2", "L3"]); // in order, once each
    expect(contexts.map((c) => c.lockLostReason)).toEqual([undefined, undefined, undefined]);
  });

  it("sends an ack made while disconnected on the next stream, and starts nothing else until then", async () => {
    const end = gate();
    const finish = gate();
    const reconnect = gate();
    const { client, settles } = scripted(deliverThenEnd(end.opened, broken(), "L1", "L2"), staysOpen());
    const handled: string[] = [];
    const handler = async (ctx: SessionMessageContext) => {
      handled.push(ctx.lockId);
      await finish.opened;
    };

    await withConsumer(
      client,
      handler,
      async () => {
        await until(() => handled.length === 1, "L1 to start");
        end.open();
        await new Promise((r) => setTimeout(r, 30));
        finish.open();
        await new Promise((r) => setTimeout(r, 50));
        expect(handled).toEqual(["L1"]);
        expect(settles).toEqual([]);

        reconnect.open();
        await until(() => settles.length === 2, "both to be settled");
      },
      { delay: () => reconnect.opened },
    );

    expect(settles).toEqual(["ack L1 on 2", "ack L2 on 2"]);
  });

  it("sends an ack again when the stream breaks just after it, as it may not have arrived", async () => {
    const end = gate();
    const { client, opened, settles } = scripted(deliverThenEnd(end.opened, broken(), "L1"), staysOpen());

    await withConsumer(client, async () => {}, async () => {
      await until(() => settles.length === 1, "the first ack");
      end.open();
      await until(() => settles.length === 2, "the second ack");
      // The server says it was settled already; that's no reason to let go of the session.
      opened[1].onSettleFailed!("L1", new LockNotFoundError("gone"));
      await new Promise((r) => setTimeout(r, 50));
      expect(opened.length).toBe(2);
    });

    expect(settles).toEqual(["ack L1 on 1", "ack L1 on 2"]);
  });

  it("aborts the handler when it can't reconnect within the lease, and claims anew", async () => {
    const { client, opened } = scripted(deliverThenEnd(Promise.resolve(), broken(), "L1"));
    const refusing: SessionCapableClient = {
      consumeSession: (queueId, options) => (options.resume ? (opened.push(options), throwingSequence(broken())) : client.consumeSession(queueId, options)),
    };
    let reason: string | undefined;
    const handler = async (ctx: SessionMessageContext, signal: AbortSignal) => {
      await aborted(signal);
      reason = ctx.lockLostReason;
    };

    await withConsumer(
      refusing,
      handler,
      async () => {
        await until(() => reason !== undefined, "the handler to be aborted");
        await until(() => opened.at(-1)!.resume === undefined, "a new claim");
      },
      { leaseSeconds: 1 },
    );

    expect(reason).toBe("STREAM_LOST");
    expect(opened.filter((o) => o.resume?.token === "T").length).toBeGreaterThan(1); // it kept trying until then
    expect(opened.at(-1)!.sessionId).toBeUndefined(); // any session
  });

  it("tells the handler when the session was lost by the time it's resumed, and claims anew", async () => {
    const { client, opened, settles } = scripted(
      deliverThenEnd(Promise.resolve(), broken(), "L1"),
      async function* () {
        throw new SessionLostError("lease ran out");
      },
    );
    let reason: string | undefined;
    const handler = async (ctx: SessionMessageContext, signal: AbortSignal) => {
      await aborted(signal);
      reason = ctx.lockLostReason;
    };

    await withConsumer(client, handler, async () => {
      await until(() => opened.length > 2, "a new claim");
    });

    expect(reason).toBe("SESSION_LOST");
    expect([opened[2].sessionId, opened[2].resume]).toEqual([undefined, undefined]);
    expect(settles).toEqual([]);
  });

  it("stop() while disconnected still acks through the next stream", async () => {
    const end = gate();
    const finish = gate();
    const { client, opened, settles } = scripted(deliverThenEnd(end.opened, broken(), "L1", "L2"), staysOpen());
    const handled: string[] = [];
    const handler = async (ctx: SessionMessageContext) => {
      handled.push(ctx.lockId);
      await finish.opened;
    };

    await withConsumer(client, handler, async (consumer) => {
      await until(() => handled.length === 1, "L1 to start");
      const stopping = consumer.stop();
      end.open();
      await until(() => opened.length === 2, "the session to be resumed");
      expect(opened[1].stopping!.signal.aborted).toBe(true);
      expect(opened[1].stopping!.stillToSettle()).toEqual(["L1"]); // L2 is the server's to return
      finish.open();
      await stopping;
    });

    expect(settles).toEqual(["ack L1 on 2"]);
    expect(handled).toEqual(["L1"]);
  });

  it("lets the session go when a settlement is rejected, so the item is delivered again in order", async () => {
    const { client, opened, settles } = scripted(staysOpen("L1"));

    await withConsumer(client, async () => {}, async () => {
      await until(() => settles.length === 1, "the ack");
      opened[0].onSettleFailed!("L1", new DaprMQError("dead-letter queue unreachable", "DLQ_ENQUEUE_FAILED"));
      await until(() => opened.length > 1, "a new claim");
    });

    expect(opened[1].resume).toBeUndefined();
  });
});
