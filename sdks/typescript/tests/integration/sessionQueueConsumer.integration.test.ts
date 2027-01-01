import { randomUUID } from "node:crypto";
import { afterAll, afterEach, beforeAll, describe, expect, it } from "vitest";
import { DaprMQClient } from "../../src/client.js";
import { SessionLockedError } from "../../src/errors.js";
import { SessionQueueConsumer, type SessionMessageContext } from "../../src/sessionQueueConsumer.js";
import { dockerAvailable, startDaprMQServer, type DaprMQServer } from "./daprmqServer.js";
import { TcpProxy } from "./tcpProxy.js";

const ITEMS_PER_SESSION = 5;
const SLOW_HANDLER_MS = 300;

const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

describe.skipIf(!dockerAvailable())("SessionQueueConsumer (integration)", () => {
  let server: DaprMQServer;

  beforeAll(async () => {
    server = await startDaprMQServer();
  }, 180_000);

  afterAll(async () => {
    await server?.stop();
  }, 60_000);

  it("K02_MultiSession_PreservesPerSessionOrder_AndIsolatesThroughput", async () => {
    const queueId = `ts-it-${randomUUID().replaceAll("-", "")}`;
    const client = new DaprMQClient({ httpBaseUrl: server.httpUrl, grpcAddress: server.grpcAddress });

    try {
      for (let seq = 1; seq <= ITEMS_PER_SESSION; seq++) {
        for (const sessionId of ["fast", "slow"]) {
          await client.enqueue(queueId, [{ text: JSON.stringify({ sessionId, seq }), priority: 1, sessionId }]);
        }
      }

      const observed: Record<string, number[]> = { fast: [], slow: [] };
      const started = Date.now();
      let fastCompletedMs: number | undefined;
      let resolveDone!: () => void;
      const allDone = new Promise<void>((resolve) => (resolveDone = resolve));

      const consumer = new SessionQueueConsumer(
        client,
        queueId,
        { maxConcurrentSessions: 2, leaseSeconds: 30, prefetchCount: 10, minBackoffSeconds: 1, maxBackoffSeconds: 2 },
        async (ctx) => {
          if (ctx.sessionId === "slow") {
            await sleep(SLOW_HANDLER_MS);
          }
          observed[ctx.sessionId]!.push((ctx.decodeJson() as { seq: number }).seq);
          if (ctx.sessionId === "fast" && observed.fast!.length === ITEMS_PER_SESSION) {
            fastCompletedMs = Date.now() - started;
          }
          if (observed.fast!.length === ITEMS_PER_SESSION && observed.slow!.length === ITEMS_PER_SESSION) {
            resolveDone();
          }
        },
      );

      consumer.start();
      try {
        await Promise.race([
          allDone,
          sleep(30_000).then(() => {
            throw new Error("timed out waiting for both sessions to drain");
          }),
        ]);
      } finally {
        await consumer.stop();
      }

      const expected = Array.from({ length: ITEMS_PER_SESSION }, (_, i) => i + 1);
      expect(observed.fast).toEqual(expected);
      expect(observed.slow).toEqual(expected);

      // "slow" needs >= ITEMS_PER_SESSION * 300ms (sequential within its own stream); "fast" must
      // finish well inside that, proving the sessions run on independent streams/slots.
      const slowFloorMs = ITEMS_PER_SESSION * SLOW_HANDLER_MS;
      expect(fastCompletedMs).toBeDefined();
      expect(fastCompletedMs!).toBeLessThan(slowFloorMs);
    } finally {
      client.close();
    }
  }, 60_000);

  it("K09_Stop_DrainsInFlightHandlers_AndReleasesSessions", async () => {
    const queueId = `ts-it-${randomUUID().replaceAll("-", "")}`;
    const sessionId = "drain-on-stop";
    const client = new DaprMQClient({ httpBaseUrl: server.httpUrl, grpcAddress: server.grpcAddress });

    try {
      await client.enqueue(queueId, [{ text: JSON.stringify({ seq: 1 }), priority: 1, sessionId }]);
      let entered!: () => void;
      const handlerEntered = new Promise<void>((resolve) => (entered = resolve));
      let completed = false;
      let aborted = false;

      const consumer = new SessionQueueConsumer(client, queueId, { maxConcurrentSessions: 1 }, async (_ctx, signal) => {
        entered();
        await sleep(2_000); // stop() lands while this runs; it must not be aborted
        aborted = signal.aborted;
        completed = true;
      });

      consumer.start();
      await handlerEntered;
      const started = Date.now();
      await consumer.stop();

      expect(completed).toBe(true);
      expect(aborted).toBe(false);
      expect(Date.now() - started).toBeLessThan(30_000);
      // The session is released by the time stop() returns, and the handler's ack was applied first.
      const lease = await client.acceptSession(queueId, { sessionId, leaseSeconds: 60 });
      expect(lease).not.toBeNull();
      expect(await client.dequeueLocked(`${queueId}-session-${sessionId}`, { leaseId: lease!.leaseId })).toBeNull();
    } finally {
      client.close();
    }
  }, 60_000);

  const cleanups: (() => Promise<void> | void)[] = [];
  afterEach(async () => {
    for (const cleanup of cleanups.splice(0).reverse()) {
      await cleanup();
    }
  }, 60_000);

  const newClient = (grpcAddress = server.grpcAddress) => {
    const client = new DaprMQClient({ httpBaseUrl: server.httpUrl, grpcAddress });
    cleanups.push(() => client.close());
    return client;
  };

  const proxiedClient = async (target: string) => {
    const proxy = new TcpProxy(target);
    const proxied = newClient(await proxy.start());
    cleanups.push(() => proxy.close());
    return { proxy, proxied };
  };

  const range = (from: number, to: number) => Array.from({ length: to - from + 1 }, (_, i) => from + i);

  const enqueueSession = async (sessionId: string, seqs: number[]) => {
    const queueId = `ts-it-${randomUUID().replaceAll("-", "")}`;
    await newClient().enqueue(queueId, seqs.map((seq) => ({ text: JSON.stringify({ seq }), sessionId })));
    return queueId;
  };

  const startConsumer = (client: DaprMQClient, queueId: string, handler: (ctx: SessionMessageContext, signal: AbortSignal, seq: number) => Promise<void>) => {
    const consumer = new SessionQueueConsumer(
      client,
      queueId,
      { maxConcurrentSessions: 1, prefetchCount: 5, sessionIdleTimeoutSeconds: 30 },
      (ctx, signal) => handler(ctx, signal, (ctx.decodeJson() as { seq: number }).seq),
    );
    consumer.start();
    cleanups.push(() => consumer.stop());
    return consumer;
  };

  async function waitFor(condition: () => boolean, because: string, timeoutMs = 30_000): Promise<void> {
    const deadline = Date.now() + timeoutMs;
    while (!condition()) {
      if (Date.now() > deadline) {
        throw new Error(`timed out waiting for ${because}`);
      }
      await sleep(50);
    }
  }

  /** Claims the session, which must be free, and resolves to the seq of its first item (undefined if none). */
  const nextOnSession = async (queueId: string, sessionId: string): Promise<number | undefined> => {
    const client = newClient();
    const lease = await client.acceptSession(queueId, { sessionId });
    const left = await client.dequeueLocked(`${queueId}-session-${sessionId}`, { leaseId: lease!.leaseId });
    return (left?.items[0].decodeJson() as { seq: number } | undefined)?.seq;
  };

  const gate = () => {
    let open!: () => void;
    const opened = new Promise<void>((resolve) => (open = resolve));
    return { open, opened };
  };

  it("K12_BrokenConnections_ResumeTheSession_AndEveryMessageIsHandledOnceInOrder", async () => {
    const { proxy, proxied } = await proxiedClient(server.grpcAddress);
    const queueId = await enqueueSession("broken", range(1, 40));
    const handled: number[] = [];

    const consumer = startConsumer(proxied, queueId, async (_ctx, _signal, seq) => {
      await sleep(50);
      handled.push(seq);
    });
    for (const soFar of [5, 20]) {
      await waitFor(() => handled.length >= soFar, "some messages to be handled before the break");
      proxy.breakConnections();
    }
    await waitFor(() => handled.length >= 40, "every message to be handled after reconnecting");
    await consumer.stop();

    expect(handled).toEqual(range(1, 40));
    expect(await nextOnSession(queueId, "broken")).toBeUndefined();
  }, 90_000);

  it.each<["broken" | "silent", (proxy: TcpProxy) => void]>([
    ["broken", (proxy) => proxy.breakConnections()],
    ["silent", (proxy) => proxy.goSilent()], // nothing is told: only the client's keepalive pings notice
  ])("K13_ConnectionLostUnderAHandler_ItCarriesOn_AndTheSessionStaysItsOwn (%s)", async (_, lose) => {
    const { proxy, proxied } = await proxiedClient(server.grpcAddress);
    const queueId = await enqueueSession("held", [1, 2]);
    const finish = gate();
    const handled: number[] = [];
    const reasons: (string | undefined)[] = [];
    let started = false;

    const consumer = startConsumer(proxied, queueId, async (ctx, signal, seq) => {
      if (seq === 1) {
        started = true;
        await Promise.race([finish.opened, new Promise((resolve) => signal.addEventListener("abort", resolve, { once: true }))]);
      }
      reasons.push(ctx.lockLostReason);
      handled.push(seq);
    });
    await waitFor(() => started, "the handler to start");
    lose(proxy);
    await waitFor(() => proxy.accepted === 2, "the consumer to reconnect under the running handler", 40_000);

    await expect(newClient().acceptSession(queueId, { sessionId: "held" })).rejects.toThrow(SessionLockedError);
    finish.open();
    await waitFor(() => handled.length === 2, "the next message over the new stream");
    await consumer.stop();

    expect(reasons).toEqual([undefined, undefined]);
    expect(handled).toEqual([1, 2]);
    expect(await nextOnSession(queueId, "held")).toBeUndefined();
  }, 90_000);

  it.each([
    ["the consumer carries on", false],
    ["the consumer is stopping too", true],
  ])("K14_GatewayRollout_TheSessionMovesToTheOtherGateway_UnderItsRunningHandler (%s)", async (_, stopping) => {
    const gateway = await server.startGateway();
    const { proxy, proxied } = await proxiedClient(gateway.grpcAddress);
    const queueId = await enqueueSession("s1", range(1, 20));
    const finish = gate();
    const handled: number[] = [];
    const reasons = new Set<string | undefined>();
    let started = false;
    let stopped = false;

    const consumer = startConsumer(proxied, queueId, async (ctx, _signal, seq) => {
      started = true;
      await finish.opened;
      reasons.add(ctx.lockLostReason);
      handled.push(seq);
    });
    await waitFor(() => started, "the handler to start");
    const stop = () => consumer.stop().then(() => void (stopped = true));
    const stoppedEarly = stopping ? stop() : undefined;
    // As a Kubernetes rollout does: new connections go to the other gateway, then this one is terminated.
    proxy.target = server.grpcAddress;
    const began = Date.now();
    await gateway.terminate();
    const exitMs = Date.now() - began;
    expect(stopped).toBe(false);
    finish.open();
    const expected = stopping ? 1 : 20;
    await waitFor(() => handled.length === expected, "the session to be handled through the other gateway");
    await (stoppedEarly ?? stop());

    expect([...reasons]).toEqual([undefined]);
    expect(handled).toEqual(range(1, expected));
    expect(await nextOnSession(queueId, "s1")).toBe(stopping ? 2 : undefined); // the rest, still in order
    expect(exitMs).toBeLessThan(10_000); // it didn't wait out its 30 s shutdown timeout
  }, 180_000);
});
