import { randomUUID } from "node:crypto";
import net from "node:net";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { DaprMQClient } from "../../src/client.js";
import { QueueConsumer, type QueueMessageContext } from "../../src/queueConsumer.js";
import type { QueueDelivery } from "../../src/types.js";
import { dockerAvailable, startDaprMQServer, type DaprMQServer } from "./daprmqServer.js";

const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));
const seqOf = (item: unknown) => (item as { seq: number }).seq;

async function waitFor(condition: () => boolean, because: string, timeoutMs = 30_000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!condition()) {
    if (Date.now() > deadline) {
      throw new Error(`timed out waiting for ${because}`);
    }
    await sleep(50);
  }
}

/**
 * Forwards a local port to the server so a test can break or silently cut every open connection without
 * restarting a container, which would re-map its host ports.
 */
class TcpProxy {
  accepted = 0;
  private readonly sockets = new Set<net.Socket>();
  /** Connections up to this one have gone silent. */
  private silentTo = 0;
  private readonly server: net.Server;

  /** target is where new connections go. */
  constructor(public target: string) {
    this.server = net.createServer((inbound) => {
      const colon = this.target.lastIndexOf(":");
      const outbound = net.connect(Number(this.target.slice(colon + 1)), this.target.slice(0, colon));
      const connection = ++this.accepted;
      for (const [from, to] of [[inbound, outbound], [outbound, inbound]]) {
        this.sockets.add(from);
        from.on("data", (chunk) => {
          if (connection > this.silentTo) {
            to.write(chunk);
          }
        });
        from.on("close", () => {
          this.sockets.delete(from);
          to.destroy();
        });
        from.on("error", () => {});
      }
    });
  }

  async start(): Promise<string> {
    await new Promise<void>((resolve) => this.server.listen(0, "127.0.0.1", resolve));
    return `127.0.0.1:${(this.server.address() as net.AddressInfo).port}`;
  }

  /** Drops every connection open now; new ones are still accepted. */
  breakConnections(): void {
    for (const s of this.sockets) {
      s.resetAndDestroy();
    }
  }

  /**
   * Discards everything sent either way on the connections open now and closes nothing, as when a node or
   * its network disappears: neither end is told. New connections work.
   */
  goSilent(): void {
    this.silentTo = this.accepted;
  }

  close(): void {
    this.breakConnections();
    this.server.close();
  }
}

describe.skipIf(!dockerAvailable())("Consume stream and QueueConsumer (integration)", () => {
  let server: DaprMQServer;
  let client: DaprMQClient;

  beforeAll(async () => {
    server = await startDaprMQServer();
    client = new DaprMQClient({ httpBaseUrl: server.httpUrl, grpcAddress: server.grpcAddress });
  }, 180_000);

  afterAll(async () => {
    client?.close();
    await server?.stop();
  }, 60_000);

  const newQueueId = () => `ts-it-${randomUUID().replaceAll("-", "")}`;
  const enqueueSeqs = (queueId: string, ...seqs: number[]) => client.enqueue(queueId, seqs.map((seq) => ({ text: JSON.stringify({ seq }) })));
  const range = (from: number, to: number) => Array.from({ length: to - from + 1 }, (_, i) => from + i);

  it("QS01_Consume_DeliversInOrder_AndAckRemovesItems", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 1, 2, 3);

    const delivered: QueueDelivery[] = [];
    for await (const delivery of client.consume(queueId, { prefetchCount: 2, allowCompetingConsumers: true })) {
      delivered.push(delivery);
      await delivery.ack();
      if (delivered.length === 3) {
        break;
      }
    }

    expect(delivered.map((d) => seqOf(d.decodeJson()))).toEqual([1, 2, 3]);
    expect(delivered.map((d) => d.deliveryCount)).toEqual([1, 1, 1]);
    expect(await client.dequeueLocked(queueId)).toBeNull();
  });

  it("QS02_Consume_NackRedeliversWithTheNextDeliveryCount", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 1);

    const delivered: QueueDelivery[] = [];
    for await (const delivery of client.consume(queueId)) {
      delivered.push(delivery);
      if (delivered.length === 1) {
        await delivery.nack();
        continue;
      }
      await delivery.ack();
      break;
    }

    expect(delivered.map((d) => seqOf(d.decodeJson()))).toEqual([1, 1]);
    expect(delivered.map((d) => d.deliveryCount)).toEqual([1, 2]);
  });

  it("QS03_Consume_KeepsADeliveredItemLockedPastItsTtl", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 1);
    const settleFailures: string[] = [];

    for await (const delivery of client.consume(queueId, {
      lockTtlMs: 2_000,
      allowCompetingConsumers: true,
      onSettleFailed: (lockId) => settleFailures.push(lockId),
    })) {
      await sleep(6_000);
      expect(await client.dequeueLocked(queueId, { allowCompetingConsumers: true })).toBeNull();
      await delivery.ack();
      break;
    }

    expect(settleFailures).toEqual([]);
  }, 30_000);

  it("QS04_ClosingTheStream_ReturnsUnsettledItemsStraightAway", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 1);

    for await (const _ of client.consume(queueId, { lockTtlMs: 300_000 })) {
      break;
    }

    const back = await client.dequeueLocked(queueId);
    expect(back?.items.map((i) => seqOf(i.decodeJson()))).toEqual([1]);
  });

  it("QC01_HandlerSuccess_Acks_AndTheQueueEndsEmpty", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, ...range(1, 20));
    const handled: number[] = [];

    const consumer = new QueueConsumer(client, queueId, {}, async (ctx) => {
      handled.push(seqOf(ctx.decodeJson()));
    });
    consumer.start();
    await waitFor(() => handled.length === 20, "every message to be handled");
    await consumer.stop();

    expect([...handled].sort((a, b) => a - b)).toEqual(range(1, 20));
    expect(await client.dequeueLocked(queueId, { allowCompetingConsumers: true })).toBeNull();
  });

  it("QC02_HandlerError_NackRedeliversWithDeliveryCount2", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 1);
    const counts: number[] = [];

    const consumer = new QueueConsumer(client, queueId, {}, async (ctx) => {
      counts.push(ctx.deliveryCount);
      if (ctx.deliveryCount === 1) {
        throw new Error("first attempt fails");
      }
    });
    consumer.start();
    await waitFor(() => counts.length === 2, "the nacked message to be redelivered");
    await consumer.stop();

    expect(counts).toEqual([1, 2]);
    expect(await client.dequeueLocked(queueId, { allowCompetingConsumers: true })).toBeNull();
  });

  it("QC02_HandlerError_DeadLetterMovesItToTheDeadLetterQueue", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 7);

    const consumer = new QueueConsumer(client, queueId, { onHandlerError: "deadLetter" }, async () => {
      throw new Error("poison");
    });
    consumer.start();
    let dead = null;
    const deadline = Date.now() + 30_000;
    while (dead === null) {
      expect(Date.now()).toBeLessThan(deadline);
      dead = await client.dequeueLocked(`${queueId}-deadletter`);
      await sleep(100);
    }
    await consumer.stop();

    expect(dead.items.map((i) => seqOf(i.decodeJson()))).toEqual([7]);
  });

  it("QC03_MaxConcurrentHandlers_IsNeverExceeded", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, ...range(1, 10));
    let running = 0;
    let peak = 0;
    let handled = 0;

    const consumer = new QueueConsumer(client, queueId, { maxConcurrentHandlers: 2 }, async () => {
      peak = Math.max(peak, ++running);
      await sleep(100);
      running--;
      handled++;
    });
    consumer.start();
    await waitFor(() => handled === 10, "every message to be handled");
    await consumer.stop();

    expect(peak).toBe(2);
  });

  it("QC04_StrictOrder_HandlesInQueueOrder_IncludingAfterANack", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 1, 2, 3, 4, 5);
    const succeeded: number[] = [];
    let failedOnce = false;

    const consumer = new QueueConsumer(client, queueId, { strictOrder: true }, async (ctx: QueueMessageContext) => {
      const seq = seqOf(ctx.decodeJson());
      if (seq === 2 && !failedOnce) {
        failedOnce = true;
        throw new Error("nack 2 once");
      }
      succeeded.push(seq);
    });
    consumer.start();
    await waitFor(() => succeeded.length === 5, "every message to be handled");
    await consumer.stop();

    expect(succeeded).toEqual([1, 2, 3, 4, 5]);
  });

  /** Neither queued nor locked. */
  const assertSettled = async (queueId: string) => expect(await client.dequeueLocked(queueId)).toBeNull();

  const cleanups: (() => Promise<void> | void)[] = [];
  afterEach(async () => {
    for (const cleanup of cleanups.splice(0).reverse()) {
      await cleanup();
    }
  }, 60_000);

  const proxiedClient = async (target: string) => {
    const proxy = new TcpProxy(target);
    const proxied = new DaprMQClient({ httpBaseUrl: server.httpUrl, grpcAddress: await proxy.start() });
    cleanups.push(() => {
      proxied.close();
      proxy.close();
    });
    return { proxy, proxied };
  };

  const startConsumer = (...args: ConstructorParameters<typeof QueueConsumer>) => {
    const consumer = new QueueConsumer(...args);
    consumer.start();
    cleanups.push(() => consumer.stop());
    return consumer;
  };

  /** What handlers finished. */
  class HandledLog {
    readonly messages: { seq: number; deliveryCount: number }[] = [];
    add(ctx: QueueMessageContext): void {
      this.messages.push({ seq: seqOf(ctx.decodeJson()), deliveryCount: ctx.deliveryCount });
    }
    get seqs(): number[] {
      return this.messages.map((m) => m.seq).sort((a, b) => a - b);
    }
  }

  const gate = () => {
    let open!: () => void;
    const opened = new Promise<void>((resolve) => (open = resolve));
    return { open, opened };
  };
  const aborted = (signal: AbortSignal) => new Promise<void>((resolve) => signal.addEventListener("abort", () => resolve(), { once: true }));

  it("QC05_Stop_DrainsRunningHandlers_AndReturnsUnstartedMessagesStraightAway", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 1, 2, 3);
    const finish = gate();
    const started: number[] = [];
    let stopped = false;

    const consumer = startConsumer(client, queueId, { maxConcurrentHandlers: 1, maxActiveMessages: 10, lockTtlMs: 300_000 }, async (ctx) => {
      started.push(seqOf(ctx.decodeJson()));
      await finish.opened;
    });
    await waitFor(() => started.length === 1, "the first handler to start");
    await sleep(500); // for the other two to be delivered, and wait for the handler
    const stopping = consumer.stop().then(() => (stopped = true));

    // Another consumer gets them while the handler is still running, and they don't count as delivered.
    const returned: [number, number][] = [];
    for await (const delivery of client.consume(queueId, { allowCompetingConsumers: true, signal: AbortSignal.timeout(10_000) })) {
      returned.push([seqOf(delivery.decodeJson()), delivery.deliveryCount]);
      await delivery.ack();
      if (returned.length === 2) {
        break;
      }
    }
    expect(returned).toEqual([[2, 1], [3, 1]]);
    expect(stopped).toBe(false);

    finish.open();
    await stopping;
    expect(started).toEqual([1]);
    await assertSettled(queueId);
  }, 60_000);

  it("QC06_BrokenStream_Reconnects_AndEveryMessageIsHandledExactlyOnce", async () => {
    const { proxy, proxied } = await proxiedClient(server.grpcAddress);
    const queueId = newQueueId();
    await enqueueSeqs(queueId, ...range(1, 40));
    const handled = new HandledLog();

    const consumer = startConsumer(proxied, queueId, { maxActiveMessages: 5, maxConcurrentHandlers: 2, lockTtlMs: 20_000 }, async (ctx) => {
      await sleep(50);
      handled.add(ctx);
    });
    for (const soFar of [5, 20]) {
      await waitFor(() => handled.messages.length >= soFar, "some messages to be handled before the break");
      proxy.breakConnections();
    }
    // A message lost on its way here when the connection broke comes back only when its lock expires.
    await waitFor(() => handled.messages.length >= 40, "every message to be handled after reconnecting");
    await consumer.stop();

    expect(handled.seqs).toEqual(range(1, 40));
    await assertSettled(queueId);
  }, 90_000);

  it("QC07_HandlerPastTheRenewalLimit_IsAborted_AndTheMessageIsRedelivered", async () => {
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 1);
    const counts: number[] = [];
    let reason: string | undefined;

    const consumer = startConsumer(client, queueId, { lockTtlMs: 2_000, maxAutoLockRenewalMs: 1_000 }, async (ctx, signal) => {
      counts.push(ctx.deliveryCount);
      if (ctx.deliveryCount === 1) {
        await aborted(signal);
        reason = ctx.lockLostReason;
        throw new Error("aborted");
      }
    });
    await waitFor(() => counts.length === 2, "the message to be redelivered once its handler was aborted");
    await consumer.stop();

    expect(reason).toBe("RENEWAL_LIMIT");
    expect(counts).toEqual([1, 2]);
    await assertSettled(queueId);
  }, 60_000);

  it.each<["broken" | "silent", (proxy: TcpProxy) => void]>([
    ["broken", (proxy) => proxy.breakConnections()],
    ["silent", (proxy) => proxy.goSilent()], // nothing is told: only the client's keepalive pings notice
  ])("QC08_ConnectionLostUnderAHandler_ItCarriesOn_AndItsMessageIsAckedOnce (%s)", async (_, lose) => {
    const { proxy, proxied } = await proxiedClient(server.grpcAddress);
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 1);
    const finish = gate();
    const handled = new HandledLog();
    let started = false;
    let signalAborted: boolean | undefined;

    const consumer = startConsumer(proxied, queueId, { lockTtlMs: 60_000 }, async (ctx, signal) => {
      if (seqOf(ctx.decodeJson()) === 1) {
        started = true;
        await Promise.race([finish.opened, aborted(signal)]);
        signalAborted = signal.aborted;
      }
      handled.add(ctx);
    });
    await waitFor(() => started, "the handler to start");
    lose(proxy);
    await waitFor(() => proxy.accepted === 2, "the consumer to reconnect under the running handler", 40_000);

    // Another message arrives over the new stream while the first is still being handled.
    await enqueueSeqs(queueId, 2);
    await waitFor(() => handled.messages.length === 1, "the new stream to deliver");
    finish.open();
    await consumer.stop();

    expect(signalAborted).toBe(false);
    expect(handled.seqs).toEqual([1, 2]);
    await assertSettled(queueId);
  }, 90_000);

  /**
   * A gateway, and a client whose connections go to it. roll() terminates it as a Kubernetes rollout does,
   * with new connections going to the stack's own API server, and resolves to how long it took to exit.
   */
  const gatewayToRoll = async () => {
    const gateway = await server.startGateway();
    const { proxy, proxied } = await proxiedClient(gateway.grpcAddress);
    const roll = async () => {
      proxy.target = server.grpcAddress;
      const began = Date.now();
      await gateway.terminate();
      return Date.now() - began;
    };
    return { proxied, roll };
  };

  it("QC09_GatewayRollout_NoHandlerNotices_AndEveryMessageIsHandledOnce", async () => {
    const { proxied, roll } = await gatewayToRoll();
    const queueId = newQueueId();
    await enqueueSeqs(queueId, ...range(1, 60));
    const finishFirst = gate();
    const handled = new HandledLog();

    const consumer = startConsumer(proxied, queueId, { maxConcurrentHandlers: 3, maxActiveMessages: 6 }, async (ctx, signal) => {
      if (seqOf(ctx.decodeJson()) === 1) {
        await Promise.race([finishFirst.opened, aborted(signal)]);
        signal.throwIfAborted();
      } else {
        await sleep(100);
      }
      handled.add(ctx);
    });
    await waitFor(() => handled.messages.length >= 10, "handling to be under way");
    const exitMs = await roll();
    await waitFor(() => handled.messages.length === 59, "the rest to be handled through the other gateway");
    finishFirst.open(); // its handler ran right through the rollout
    await waitFor(() => handled.messages.length === 60, "the message whose handler spanned the rollout");
    await consumer.stop();

    expect(handled.seqs).toEqual(range(1, 60));
    expect(Math.max(...handled.messages.map((m) => m.deliveryCount))).toBe(1);
    await assertSettled(queueId);
    expect(exitMs).toBeLessThan(10_000); // it didn't wait out its 30 s shutdown timeout
  }, 180_000);

  it("QC10_ConsumerStopsDuringAGatewayRollout_ItsHandlerStillAcks", async () => {
    const { proxied, roll } = await gatewayToRoll();
    const queueId = newQueueId();
    await enqueueSeqs(queueId, 1);
    const finish = gate();
    let started = false;
    let stopped = false;

    const consumer = startConsumer(proxied, queueId, {}, async () => {
      started = true;
      await finish.opened;
    });
    await waitFor(() => started, "the handler to start");
    const stopping = consumer.stop().then(() => (stopped = true));
    await roll();
    expect(stopped).toBe(false);
    finish.open();
    await stopping;

    await assertSettled(queueId); // acked through the other gateway
  }, 180_000);
});
