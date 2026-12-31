import { describe, expect, it } from "vitest";
import { StreamClosedError } from "../src/errors.js";
import { deliveredPayload } from "../src/payload.js";
import { QueueConsumer, type QueueCapableClient, type QueueMessageContext } from "../src/queueConsumer.js";
import type { ConsumeOptions, QueueDelivery } from "../src/types.js";

/**
 * Stands in for one consume stream: the test pushes deliveries and settlements are recorded. Like
 * the real stream, it first hands out the locks it was asked to reclaim, aborting its signal ends it,
 * and settling afterwards rejects.
 */
class FakeStream {
  readonly settled: [string, string][] = [];
  readonly started: string[] = [];
  /** Each time the consumer wound the stream down: the locks it still had to settle. */
  readonly stopping: string[][] = [];
  closed = false;
  private readonly items: (QueueDelivery | Error | "end" | (() => void))[] = [];
  private options: ConsumeOptions = {};
  private wake: (() => void) | undefined;

  deliver(lockId: string, deliveryCount = 1, expiry: Partial<Pick<QueueDelivery, "expiryAt" | "expiryTtlSeconds" | "originalExpiryTtlSeconds">> = {}): void {
    this.push({
      lockId,
      ...deliveredPayload({ text: '{"n":1}' }, () => Promise.reject(new Error("no object"))),
      priority: 1,
      lockExpiresAt: 0,
      deliveryCount,
      ...this.actions(lockId),
      ...expiry,
    });
  }

  private actions(lockId: string): Pick<QueueDelivery, "started" | "ack" | "nack" | "deadLetter"> {
    const send = async (record: () => void) => {
      if (this.closed) {
        throw new StreamClosedError("closed");
      }
      record();
    };
    return {
      started: () => send(() => this.started.push(lockId)),
      ack: () => send(() => this.settled.push(["ack", lockId])),
      nack: () => send(() => this.settled.push(["nack", lockId])),
      deadLetter: () => send(() => this.settled.push(["deadLetter", lockId])),
    };
  }

  loseLock(lockId: string, reason: string): void {
    this.push(() => this.options.onLockLost!(lockId, reason));
  }

  /** The server ends the stream, as when it shuts down. */
  end(): void {
    this.push("end");
  }

  /** The stream breaks, as when the gateway goes away. */
  break(): void {
    this.push(new Error("stream broke"));
  }

  private push(item: QueueDelivery | Error | "end" | (() => void)): void {
    this.items.push(item);
    this.wake?.();
  }

  async *read(options: ConsumeOptions): AsyncGenerator<QueueDelivery, void, void> {
    this.options = options;
    const signal = options.signal!;
    const { signal: stop, stillToSettle } = options.stopping!;
    const windDown = () => this.stopping.push(stillToSettle());
    if (stop.aborted) {
      windDown();
    }
    stop.addEventListener("abort", windDown);
    try {
      for (const { delivery } of options.heldLocks ?? []) {
        yield { ...delivery, ...this.actions(delivery.lockId) };
      }
      while (true) {
        while (this.items.length === 0) {
          if (signal.aborted) {
            return;
          }
          await new Promise<void>((resolve) => {
            this.wake = resolve;
            signal.addEventListener("abort", () => resolve(), { once: true });
          });
        }
        if (signal.aborted) {
          return;
        }
        const item = this.items.shift()!;
        if (item === "end") {
          return;
        }
        if (item instanceof Error) {
          throw item;
        }
        if (typeof item === "function") {
          item();
          continue;
        }
        yield item;
      }
    } finally {
      stop.removeEventListener("abort", windDown);
      this.closed = true;
    }
  }
}

class FakeClient implements QueueCapableClient {
  readonly opened: ConsumeOptions[] = [];
  constructor(readonly streams: FakeStream[]) {}

  consume(queueId: string, options: ConsumeOptions): AsyncIterable<QueueDelivery> {
    expect(queueId).toBe("q");
    this.opened.push(options);
    const stream = this.streams[Math.min(this.opened.length, this.streams.length) - 1];
    return stream.read(options);
  }
}

async function waitUntil(condition: () => boolean, timeoutMs = 2000): Promise<void> {
  const start = Date.now();
  while (!condition()) {
    if (Date.now() - start > timeoutMs) {
      throw new Error("condition not met");
    }
    await new Promise((r) => setTimeout(r, 5));
  }
}

function makeConsumer(
  client: FakeClient,
  options: ConstructorParameters<typeof QueueConsumer>[2],
  handler: (ctx: QueueMessageContext, signal: AbortSignal) => Promise<void>,
): { consumer: QueueConsumer; delays: number[] } {
  const consumer = new QueueConsumer(client, "q", options, handler);
  const delays: number[] = [];
  consumer.delay = async (ms) => {
    delays.push(ms);
    await new Promise((r) => setTimeout(r, 0));
  };
  return { consumer, delays };
}

function deferred(): { promise: Promise<void>; resolve: () => void } {
  let resolve!: () => void;
  const promise = new Promise<void>((r) => (resolve = r));
  return { promise, resolve };
}

function aborted(signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => signal.addEventListener("abort", () => resolve(), { once: true }));
}

/** Makes the consumer's wait before reconnecting last until the test releases it. */
function holdReconnect(consumer: QueueConsumer): { waiting: number; release: () => void } {
  const released = deferred();
  const hold = { waiting: 0, release: released.resolve };
  consumer.delay = async (_ms, signal) => {
    hold.waiting++;
    await Promise.race([released.promise, aborted(signal).then(() => Promise.reject(new Error("aborted")))]);
  };
  return hold;
}

const heldIds = (options: ConsumeOptions) => (options.heldLocks ?? []).map((l) => l.delivery.lockId);

const noop = async () => {};
const boom = async () => {
  throw new Error("boom");
};

describe("QueueConsumer", () => {
  it("passes the message's expiry to the handler", async () => {
    const stream = new FakeStream();
    const contexts: QueueMessageContext[] = [];
    const { consumer } = makeConsumer(new FakeClient([stream]), {}, async (ctx) => {
      contexts.push(ctx);
    });

    consumer.start();
    stream.deliver("L1", 1, { expiryAt: 1800003600, expiryTtlSeconds: 3600, originalExpiryTtlSeconds: 600 });
    await waitUntil(() => stream.settled.length === 1);
    await consumer.stop();

    const ctx = contexts[0];
    expect([ctx.expiryAt, ctx.expiryTtlSeconds, ctx.originalExpiryTtlSeconds]).toEqual([1800003600, 3600, 600]);
  });

  it("opens the stream with the defaults", async () => {
    const client = new FakeClient([new FakeStream()]);
    const { consumer } = makeConsumer(client, {}, noop);

    consumer.start();
    await waitUntil(() => client.opened.length === 1);
    await consumer.stop();

    expect(client.opened[0]).toMatchObject({
      prefetchCount: 100,
      lockTtlMs: 30_000,
      allowCompetingConsumers: true,
      renewOnlyStarted: true,
      maxAutoLockRenewalMs: 300_000,
      keepLocksOnBreak: true,
    });
  });

  it("holds only as many messages as it has handlers for by default", async () => {
    const client = new FakeClient([new FakeStream()]);
    const { consumer } = makeConsumer(client, { maxConcurrentHandlers: 7 }, noop);

    consumer.start();
    await waitUntil(() => client.opened.length === 1);
    await consumer.stop();

    expect(client.opened[0].prefetchCount).toBe(7); // nothing waits locked, unrenewed
  });

  it("acks on success and passes the delivery to the handler", async () => {
    const stream = new FakeStream();
    const contexts: QueueMessageContext[] = [];
    const { consumer } = makeConsumer(new FakeClient([stream]), {}, async (ctx) => {
      contexts.push(ctx);
    });

    consumer.start();
    stream.deliver("L1", 3);
    await waitUntil(() => stream.settled.length === 1);
    await consumer.stop();

    expect(stream.settled).toEqual([["ack", "L1"]]);
    expect(contexts).toEqual([expect.objectContaining({ queueId: "q", lockId: "L1", text: JSON.stringify({ n: 1 }), contentType: "application/json", priority: 1, deliveryCount: 3 })]);
    expect(contexts[0]!.decodeJson()).toEqual({ n: 1 });
  });

  it("nacks a failed message by default", async () => {
    const stream = new FakeStream();
    const { consumer } = makeConsumer(new FakeClient([stream]), {}, boom);

    consumer.start();
    stream.deliver("L1");
    await waitUntil(() => stream.settled.length === 1);
    await consumer.stop();

    expect(stream.settled).toEqual([["nack", "L1"]]);
  });

  it("dead-letters a failed message when configured", async () => {
    const stream = new FakeStream();
    const { consumer } = makeConsumer(new FakeClient([stream]), { onHandlerError: "deadLetter" }, boom);

    consumer.start();
    stream.deliver("L1");
    await waitUntil(() => stream.settled.length === 1);
    await consumer.stop();

    expect(stream.settled).toEqual([["deadLetter", "L1"]]);
  });

  it("paces nacks at maxRetriableErrorsPerSec", async () => {
    const stream = new FakeStream();
    const { consumer, delays } = makeConsumer(new FakeClient([stream]), { maxRetriableErrorsPerSec: 10, strictOrder: true }, boom);

    consumer.start();
    for (const lockId of ["L1", "L2", "L3"]) {
      stream.deliver(lockId);
    }
    await waitUntil(() => stream.settled.length === 3);
    await consumer.stop();

    // The first nack goes straight away; each later one waits for its own slot, 100 ms after the
    // previous one (the fake delay doesn't pass that time).
    expect(delays).toHaveLength(2);
    expect(delays[0]).toBeGreaterThanOrEqual(50);
    expect(delays[0]).toBeLessThanOrEqual(100);
    expect(delays[1]).toBeGreaterThanOrEqual(150);
    expect(delays[1]).toBeLessThanOrEqual(200);
  });

  it("never exceeds maxConcurrentHandlers", async () => {
    const stream = new FakeStream();
    let running = 0;
    let peak = 0;
    const { consumer } = makeConsumer(new FakeClient([stream]), { maxConcurrentHandlers: 2 }, async () => {
      peak = Math.max(peak, ++running);
      await new Promise((r) => setTimeout(r, 30));
      running--;
    });

    consumer.start();
    for (let i = 0; i < 8; i++) {
      stream.deliver(`L${i}`);
    }
    await waitUntil(() => stream.settled.length === 8);
    await consumer.stop();

    expect(peak).toBe(2);
  });

  it("strictOrder opens a window of one without competing consumers and handles one at a time", async () => {
    const stream = new FakeStream();
    const client = new FakeClient([stream]);
    let running = 0;
    let peak = 0;
    const { consumer } = makeConsumer(client, { strictOrder: true }, async () => {
      peak = Math.max(peak, ++running);
      await new Promise((r) => setTimeout(r, 10));
      running--;
    });

    consumer.start();
    for (let i = 0; i < 4; i++) {
      stream.deliver(`L${i}`);
    }
    await waitUntil(() => stream.settled.length === 4);
    await consumer.stop();

    expect([client.opened[0].prefetchCount, client.opened[0].allowCompetingConsumers]).toEqual([1, false]);
    expect(peak).toBe(1);
    expect(stream.settled.map(([, lockId]) => lockId)).toEqual(["L0", "L1", "L2", "L3"]);
  });

  it("stop lets the running handler ack before closing the stream, and starts no more", async () => {
    const stream = new FakeStream();
    const started: string[] = [];
    let release!: () => void;
    const released = new Promise<void>((r) => (release = r));
    const { consumer } = makeConsumer(new FakeClient([stream]), { maxConcurrentHandlers: 1 }, async (ctx) => {
      started.push(ctx.lockId);
      await released;
    });

    consumer.start();
    stream.deliver("L1");
    stream.deliver("L2"); // prefetched; waits for the one handler slot
    await waitUntil(() => started.length === 1);

    const stopping = consumer.stop();
    await new Promise((r) => setTimeout(r, 50));
    expect(stream.closed).toBe(false); // the stream must stay open while a handler runs
    release();
    await stopping;

    expect(started).toEqual(["L1"]);
    expect(stream.settled).toEqual([["ack", "L1"]]);
    expect(stream.closed).toBe(true);
  });

  it("stop aborts handlers once drainTimeoutMs runs out", async () => {
    const stream = new FakeStream();
    let aborted = false;
    const { consumer } = makeConsumer(new FakeClient([stream]), { drainTimeoutMs: 100 }, (_ctx, signal) =>
      new Promise<void>((_, reject) =>
        signal.addEventListener("abort", () => {
          aborted = true;
          reject(new Error("aborted"));
        }),
      ),
    );

    consumer.start();
    stream.deliver("L1");
    await new Promise((r) => setTimeout(r, 50));
    await consumer.stop();

    expect(aborted).toBe(true);
    expect(stream.settled).toEqual([]); // left unsettled: the server returns it when the stream closes
  });

  it("reopens a broken stream, backing off until a delivery resets it", async () => {
    const [broken1, broken2, delivering, broken3, last] = [new FakeStream(), new FakeStream(), new FakeStream(), new FakeStream(), new FakeStream()];
    broken1.break();
    broken2.break();
    delivering.deliver("L1");
    const client = new FakeClient([broken1, broken2, delivering, broken3, last]);
    const { consumer, delays } = makeConsumer(client, { minBackoffSeconds: 1, maxBackoffSeconds: 60 }, noop);

    consumer.start();
    await waitUntil(() => delivering.settled.length === 1);
    delivering.break();
    await waitUntil(() => client.opened.length === 4);
    broken3.break();
    await waitUntil(() => client.opened.length === 5);
    await consumer.stop();

    // A stream that delivered is reopened at once, but for a short random delay.
    expect(delays.map((ms) => (ms < 500 ? "at once" : ms))).toEqual([1000, 2000, "at once", 1000]);
  });

  it("a lost lock aborts only that handler, and drops a message still waiting", async () => {
    const stream = new FakeStream();
    const finish = deferred();
    let reason: string | undefined;
    let reasonBefore: string | undefined = "unset";
    const { consumer } = makeConsumer(new FakeClient([stream]), { maxConcurrentHandlers: 1, maxActiveMessages: 3 }, async (ctx, signal) => {
      if (ctx.lockId !== "L1") {
        return;
      }
      reasonBefore = ctx.lockLostReason;
      await aborted(signal);
      reason = ctx.lockLostReason;
      await finish.promise;
      throw new Error("aborted");
    });

    consumer.start();
    for (const lockId of ["L1", "L2", "L3"]) {
      stream.deliver(lockId);
    }
    await waitUntil(() => stream.started.length === 1);
    stream.loseLock("L2", "NOT_STARTED"); // seen even though the only handler is busy
    stream.loseLock("L1", "RENEWAL_LIMIT");
    await waitUntil(() => reason !== undefined);
    finish.resolve();
    await waitUntil(() => stream.settled.length === 1);
    await consumer.stop();

    expect([reasonBefore, reason]).toEqual([undefined, "RENEWAL_LIMIT"]);
    expect(stream.started).toEqual(["L1", "L3"]);
    expect(stream.settled).toEqual([["ack", "L3"]]); // neither L1 nor L2
  });

  it("reclaims its locks under a running handler when the stream breaks", async () => {
    const [first, second] = [new FakeStream(), new FakeStream()];
    const client = new FakeClient([first, second]);
    const finish = deferred();
    const handled: string[] = [];
    const { consumer } = makeConsumer(client, { maxConcurrentHandlers: 1, maxActiveMessages: 2 }, async (ctx) => {
      handled.push(ctx.lockId);
      await finish.promise;
    });

    consumer.start();
    first.deliver("L1");
    first.deliver("L2");
    await waitUntil(() => first.started.length === 1);
    first.break();
    await waitUntil(() => second.started.length === 1); // its handler is running: said again on the new stream
    finish.resolve();
    await waitUntil(() => second.settled.length === 2);
    await consumer.stop();

    const held = client.opened[1].heldLocks!;
    expect(held.map((l) => [l.delivery.lockId, l.startedAgoMs !== undefined])).toEqual([["L1", true], ["L2", false]]);
    expect(second.settled).toEqual([["ack", "L1"], ["ack", "L2"]]);
    expect(first.settled).toEqual([]);
    expect(handled).toEqual(["L1", "L2"]); // neither ran twice
  });

  it("sends an ack made while disconnected on the next stream, even when stopping", async () => {
    const [first, second] = [new FakeStream(), new FakeStream()];
    const client = new FakeClient([first, second]);
    const finish = deferred();
    const { consumer } = makeConsumer(client, {}, () => finish.promise);
    const reconnect = holdReconnect(consumer);

    consumer.start();
    first.deliver("L1");
    await waitUntil(() => first.started.length === 1);
    first.break();
    await waitUntil(() => reconnect.waiting === 1);
    const stopping = consumer.stop();
    finish.resolve();
    await new Promise((r) => setTimeout(r, 20));
    reconnect.release();
    await stopping;

    expect(heldIds(client.opened[1])).toEqual(["L1"]);
    expect(second.stopping).toEqual([["L1"]]); // the server mustn't return it before its ack arrives
    expect(second.settled).toEqual([["ack", "L1"]]);
  });

  it("resends only the acks the server may have missed", async () => {
    const [first, second] = [new FakeStream(), new FakeStream()];
    const client = new FakeClient([first, second]);
    const { consumer } = makeConsumer(client, { maxConcurrentHandlers: 1, maxActiveMessages: 2 }, noop);

    consumer.start();
    for (const lockId of ["L1", "L2", "L3"]) {
      first.deliver(lockId);
    }
    await waitUntil(() => first.settled.length === 3);
    first.break();
    await waitUntil(() => second.settled.length === 2);
    await consumer.stop();

    // L3 was delivered to a window of 2, so L1 had been settled by then.
    expect(heldIds(client.opened[1])).toEqual(["L2", "L3"]);
    expect(second.settled).toEqual([["ack", "L2"], ["ack", "L3"]]);
    expect(client.opened[1].heldLocks!.map((l) => l.delivery.payload().length)).toEqual([0, 0]); // payloads aren't kept for it
  });

  it("gives up on its locks when it can't reconnect within the lock TTL", async () => {
    const client = new FakeClient([new FakeStream(), new FakeStream()]);
    const [first] = client.streams;
    let reason: string | undefined;
    const { consumer } = makeConsumer(client, { lockTtlMs: 100 }, async (ctx, signal) => {
      await aborted(signal);
      reason = ctx.lockLostReason;
      throw new Error("aborted");
    });
    const reconnect = holdReconnect(consumer);

    consumer.start();
    first.deliver("L1");
    await waitUntil(() => first.started.length === 1);
    first.break();
    await waitUntil(() => reason !== undefined);
    reconnect.release();
    await waitUntil(() => client.opened.length === 2);
    await consumer.stop();

    expect(reason).toBe("STREAM_LOST");
    expect(heldIds(client.opened[1])).toEqual([]);
  });

  it("moves to another server, with its locks, when its own ends the stream", async () => {
    const [first, second] = [new FakeStream(), new FakeStream()];
    const client = new FakeClient([first, second]);
    const finish = deferred();
    const { consumer, delays } = makeConsumer(client, {}, () => finish.promise);

    consumer.start();
    first.deliver("L1");
    await waitUntil(() => first.started.length === 1);
    first.end();
    await waitUntil(() => client.opened.length === 2);
    finish.resolve();
    await waitUntil(() => second.settled.length === 1);
    await consumer.stop();

    expect(heldIds(client.opened[1])).toEqual(["L1"]);
    expect(second.settled).toEqual([["ack", "L1"]]);
    expect(delays[0]).toBeLessThan(500);
  });

  it("stop tells the server what is still running, and closes the stream once that has settled", async () => {
    const stream = new FakeStream();
    const finish = deferred();
    const { consumer } = makeConsumer(new FakeClient([stream]), { maxConcurrentHandlers: 1, maxActiveMessages: 2 }, () => finish.promise);

    consumer.start();
    stream.deliver("L1");
    stream.deliver("L2");
    await waitUntil(() => stream.started.length === 1);
    const stopping = consumer.stop();

    expect(stream.stopping).toEqual([["L1"]]);
    expect(stream.closed).toBe(false);
    finish.resolve();
    await stopping;
    expect(stream.settled).toEqual([["ack", "L1"]]);
  });

  it("stop with nothing running winds the stream down before closing it", async () => {
    const stream = new FakeStream();
    const client = new FakeClient([stream]);
    const { consumer } = makeConsumer(client, {}, noop);

    consumer.start();
    await waitUntil(() => client.opened.length === 1);
    let closedFirst: boolean | undefined;
    client.opened[0].stopping!.signal.addEventListener("abort", () => (closedFirst = client.opened[0].signal!.aborted));
    await consumer.stop();

    expect(stream.stopping).toEqual([[]]); // else messages on their way would count as delivered
    expect(closedFirst).toBe(false);
  });

  it("stop gives up reconnecting at drainTimeoutMs", async () => {
    const stream = new FakeStream();
    const finish = deferred();
    const { consumer } = makeConsumer(new FakeClient([stream]), { drainTimeoutMs: 100 }, () => finish.promise);
    const reconnect = holdReconnect(consumer);

    consumer.start();
    stream.deliver("L1");
    await waitUntil(() => stream.started.length === 1);
    stream.break();
    await waitUntil(() => reconnect.waiting === 1);
    finish.resolve();
    const began = Date.now();
    await consumer.stop(); // its ack has no stream to go on

    expect(Date.now() - began).toBeGreaterThanOrEqual(90);
  });
});
