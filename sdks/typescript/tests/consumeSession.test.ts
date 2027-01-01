import { afterEach, describe, expect, it } from "vitest";
import { DaprMQClient } from "../src/client.js";
import { DaprMQError, LockNotFoundError, NoSessionsAvailableError, SessionLostError } from "../src/errors.js";
import { FakeDuplexStream, fakeGrpcClient } from "./fakeGrpcClient.js";
import type { SessionDelivery } from "../src/types.js";

function createClient(stream: FakeDuplexStream): DaprMQClient {
  return new DaprMQClient({ httpBaseUrl: "http://localhost:5000", grpcClient: fakeGrpcClient(stream) });
}

describe("DaprMQClient.consumeSession", () => {
  it("deliveries carry their expiry", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData({ payload: "sessionAssigned", sessionAssigned: { sessionId: "s1", leaseExpiresAt: 1 } });
    stream.emitData({ payload: "delivered", delivered: { lockId: "L1", body: "payload", payload: "{}", priority: 0, lockExpiresAt: 1, ...{ expiryAt: 1800003600, expiryTtlSeconds: 3600, originalExpiryTtlSeconds: 600 } } });
    stream.emitData({ payload: "delivered", delivered: { lockId: "L2", body: "payload", payload: "{}", priority: 0, lockExpiresAt: 1 } });
    stream.emitEnd();

    const deliveries: SessionDelivery[] = [];
    for await (const delivery of createClient(stream).consumeSession("q")) {
      deliveries.push(delivery);
    }

    const expiryOf = (d: { expiryAt?: number; expiryTtlSeconds?: number; originalExpiryTtlSeconds?: number }) => ({ expiryAt: d.expiryAt, expiryTtlSeconds: d.expiryTtlSeconds, originalExpiryTtlSeconds: d.originalExpiryTtlSeconds });
    expect(expiryOf(deliveries[0])).toEqual({ expiryAt: 1800003600, expiryTtlSeconds: 3600, originalExpiryTtlSeconds: 600 });
    expect(expiryOf(deliveries[1])).toEqual({ expiryAt: undefined, expiryTtlSeconds: undefined, originalExpiryTtlSeconds: undefined });
  });

  it("yields a delivered item and ack() writes an ack frame", async () => {
    const stream = new FakeDuplexStream();
    const client = createClient(stream);

    stream.emitData({ payload: "sessionAssigned", sessionAssigned: { sessionId: "order-42", leaseExpiresAt: 1780000200.0 } });
    stream.emitData({ payload: "delivered", delivered: { lockId: "L1", body: "payload", payload: '{"task":"x"}', priority: 0, lockExpiresAt: 123.0 } });

    const deliveries: SessionDelivery[] = [];
    for await (const delivery of client.consumeSession("q", {})) {
      deliveries.push(delivery);
      await delivery.ack();
      stream.emitEnd();
    }

    expect(deliveries).toHaveLength(1);
    expect(deliveries[0].sessionId).toBe("order-42");
    expect(deliveries[0].lockId).toBe("L1");
    expect(deliveries[0].decodeJson()).toEqual({ task: "x" });

    expect(stream.written).toHaveLength(2); // Start, then Ack
    expect(stream.written[0].start).toBeDefined();
    expect(stream.written[1].ack?.lockId).toBe("L1");
  });

  it("throws the mapped exception on an error frame", async () => {
    const stream = new FakeDuplexStream();
    const client = createClient(stream);

    stream.emitData({ payload: "error", error: { errorCode: "NO_SESSIONS_AVAILABLE", message: "none free" } });
    stream.emitEnd();

    await expect(async () => {
      for await (const _ of client.consumeSession("q", {})) {
        // drain
      }
    }).rejects.toBeInstanceOf(NoSessionsAvailableError);
  });

  it("throws SessionLostError on a sessionLost frame", async () => {
    const stream = new FakeDuplexStream();
    const client = createClient(stream);

    stream.emitData({ payload: "sessionAssigned", sessionAssigned: { sessionId: "order-42", leaseExpiresAt: 1780000200.0 } });
    stream.emitData({ payload: "sessionLost", sessionLost: { message: "lease lost" } });
    stream.emitEnd();

    await expect(async () => {
      for await (const _ of client.consumeSession("q", {})) {
        // drain
      }
    }).rejects.toBeInstanceOf(SessionLostError);
  });

  it("ends enumeration cleanly (no throw) on a sessionDrained frame", async () => {
    const stream = new FakeDuplexStream();
    const client = createClient(stream);

    stream.emitData({ payload: "sessionAssigned", sessionAssigned: { sessionId: "order-42", leaseExpiresAt: 1780000200.0 } });
    stream.emitData({ payload: "sessionDrained", sessionDrained: { sessionId: "order-42" } });
    stream.emitEnd();

    const deliveries: SessionDelivery[] = [];
    for await (const delivery of client.consumeSession("q", {})) {
      deliveries.push(delivery);
    }

    expect(deliveries).toHaveLength(0);
  });

  it("forwards sessionIdleTimeoutSeconds on the start frame", async () => {
    const stream = new FakeDuplexStream();
    const client = createClient(stream);
    stream.emitEnd();

    for await (const _ of client.consumeSession("q", { sessionIdleTimeoutSeconds: 5 })) {
      // drain
    }

    expect(stream.written[0].start?.sessionIdleTimeoutSeconds).toBe(5);
  });

  it("deadLetter() writes a deadLetter frame", async () => {
    const stream = new FakeDuplexStream();
    const client = createClient(stream);

    stream.emitData({ payload: "sessionAssigned", sessionAssigned: { sessionId: "s1", leaseExpiresAt: 1.0 } });
    stream.emitData({ payload: "delivered", delivered: { lockId: "L2", body: "payload", payload: "{}", priority: 1, lockExpiresAt: 1.0 } });

    for await (const delivery of client.consumeSession("q", { sessionId: "s1" })) {
      await delivery.deadLetter();
      stream.emitEnd();
    }

    expect(stream.written[1].deadLetter?.lockId).toBe("L2");
  });

  it("nack() writes a nack frame", async () => {
    const stream = new FakeDuplexStream();
    const client = createClient(stream);

    stream.emitData({ payload: "sessionAssigned", sessionAssigned: { sessionId: "s1", leaseExpiresAt: 1.0 } });
    stream.emitData({ payload: "delivered", delivered: { lockId: "L3", body: "payload", payload: "{}", priority: 1, lockExpiresAt: 1.0 } });

    for await (const delivery of client.consumeSession("q", { sessionId: "s1" })) {
      await delivery.nack();
      stream.emitEnd();
    }

    expect(stream.written[1].nack?.lockId).toBe("L3");
  });

  describe("stopping", () => {
    const delivered = (lockId: string) =>
      ({ payload: "delivered", delivered: { lockId, body: "payload", payload: "{}", priority: 0, lockExpiresAt: 1 } }) as const;
    const originalDrainTimeout = DaprMQClient.sessionDrainTimeoutMs;
    afterEach(() => {
      DaprMQClient.sessionDrainTimeoutMs = originalDrainTimeout;
    });

    it("break after acking half-closes and waits for the server before cancelling", async () => {
      const stream = new FakeDuplexStream(50);
      const client = createClient(stream);
      stream.emitData(delivered("L1"));

      for await (const delivery of client.consumeSession("q", {})) {
        await delivery.ack();
        break; // consumer shutting down
      }

      expect(stream.written[1].ack?.lockId).toBe("L1");
      expect(stream.ended).toBe(true);
      expect(stream.cancelledBeforeServerEnded).toBe(false);
    });

    it("aborting after acking half-closes and waits for the server before cancelling", async () => {
      const stream = new FakeDuplexStream(50);
      const client = createClient(stream);
      stream.emitData(delivered("L1"));
      const stop = new AbortController();

      for await (const delivery of client.consumeSession("q", { signal: stop.signal })) {
        await delivery.ack();
        stop.abort();
      }

      expect(stream.written[1].ack?.lockId).toBe("L1");
      expect(stream.ended).toBe(true);
      expect(stream.cancelledBeforeServerEnded).toBe(false);
    });

    it("cancels the call if the server never ends it after the half-close", async () => {
      DaprMQClient.sessionDrainTimeoutMs = 50;
      const stream = new FakeDuplexStream(); // never ends on its own
      const client = createClient(stream);
      const stop = new AbortController();
      stop.abort();

      for await (const _ of client.consumeSession("q", { signal: stop.signal })) {
        // nothing is handed out
      }

      expect(stream.ended).toBe(true);
      expect(stream.cancelled).toBe(true);
    });

    it("hands out nothing that arrives after the half-close", async () => {
      const stream = new FakeDuplexStream();
      stream.onHalfClose = () => {
        stream.emitData(delivered("L2"));
        stream.emitEnd();
      };
      const client = createClient(stream);
      stream.emitData(delivered("L1"));
      const stop = new AbortController();
      const seen: string[] = [];

      for await (const delivery of client.consumeSession("q", { signal: stop.signal })) {
        seen.push(delivery.lockId);
        stop.abort();
      }

      expect(seen).toEqual(["L1"]);
    });

    it("settling after the half-close rejects without writing", async () => {
      const stream = new FakeDuplexStream(0);
      const client = createClient(stream);
      stream.emitData(delivered("L1"));
      const stop = new AbortController();
      const kept: SessionDelivery[] = [];

      for await (const delivery of client.consumeSession("q", { signal: stop.signal })) {
        kept.push(delivery);
        stop.abort();
      }

      await expect(kept[0].ack()).rejects.toThrow(DaprMQError);
      expect(stream.written).toHaveLength(1); // just the Start frame
    });
  });
});

describe("DaprMQClient.consumeSession resuming a session", () => {
  const assigned = { payload: "sessionAssigned", sessionAssigned: { sessionId: "s1", leaseExpiresAt: 1, resumeToken: "T" } } as const;
  const delivered = (lockId: string, text = "{}") =>
    ({ payload: "delivered", delivered: { lockId, body: "payload", payload: text, priority: 0, lockExpiresAt: 1, objectClaimToken: "", payloadSize: 0, contentType: "" } }) as const;

  it("sends the token and held locks, and hands those out again to settle on this stream", async () => {
    const first = new FakeDuplexStream();
    first.emitData(assigned);
    first.emitData(delivered("L1", '{"n":1}'));
    first.emitEnd();
    const held: SessionDelivery[] = [];
    let claimed: string[] = [];
    for await (const delivery of createClient(first).consumeSession("q", { onAssigned: (id, token) => (claimed = [id, token]) })) {
      held.push(delivery);
    }
    expect(claimed).toEqual(["s1", "T"]);
    await expect(held[0].ack()).rejects.toThrow(DaprMQError); // that stream has gone

    const second = new FakeDuplexStream(0);
    second.emitData(assigned);
    second.emitData(delivered("L2"));
    const seen: [string, string | undefined][] = [];
    for await (const delivery of createClient(second).consumeSession("q", { sessionId: "s1", resume: { token: "T", held } })) {
      seen.push([delivery.lockId, delivery.text]);
      await delivery.ack();
      if (seen.length === 2) {
        break;
      }
    }

    expect(seen).toEqual([["L1", '{"n":1}'], ["L2", "{}"]]);
    expect(second.written[0].start).toMatchObject({ sessionId: "s1", resumeToken: "T", heldLockIds: ["L1"] });
    expect(second.written.slice(1).map((r) => r.ack?.lockId)).toEqual(["L1", "L2"]);
  });

  it("hands out nothing held when the session was lost", async () => {
    const stream = new FakeDuplexStream(0);
    stream.emitData({ payload: "sessionLost", sessionLost: { message: "lease ran out" } });
    const held = [{ lockId: "L1" } as SessionDelivery];

    await expect(async () => {
      for await (const _ of createClient(stream).consumeSession("q", { sessionId: "s1", resume: { token: "T", held } })) {
        expect.fail("nothing was resumed");
      }
    }).rejects.toThrow(SessionLostError);
  });

  it("ends when the server is draining, without saying the session is drained", async () => {
    const stream = new FakeDuplexStream(0);
    stream.emitData(assigned);
    stream.emitData({ payload: "draining", draining: {} });
    stream.emitData(delivered("L1"));
    let drained = false;

    for await (const _ of createClient(stream).consumeSession("q", { onDrained: () => (drained = true) })) {
      expect.fail("nothing is handed out after draining");
    }

    expect(drained).toBe(false);
    expect(stream.ended).toBe(true);
  });

  it("reports a rejected settlement, and carries on", async () => {
    const stream = new FakeDuplexStream(0);
    stream.emitData(assigned);
    stream.emitData({ payload: "error", error: { errorCode: "LOCK_NOT_FOUND", message: "gone", lockId: "L0" } });
    stream.emitData(delivered("L1"));
    stream.emitData({ payload: "sessionDrained", sessionDrained: { sessionId: "s1" } });
    const rejected: [string, DaprMQError][] = [];
    const seen: string[] = [];
    let drained = false;

    for await (const delivery of createClient(stream).consumeSession("q", {
      onSettleFailed: (lockId, error) => rejected.push([lockId, error]),
      onDrained: () => (drained = true),
    })) {
      seen.push(delivery.lockId);
    }

    expect(rejected).toEqual([["L0", expect.any(LockNotFoundError)]]);
    expect(seen).toEqual(["L1"]);
    expect(drained).toBe(true);
  });

  it("tells the server what is still running when stopping", async () => {
    const stream = new FakeDuplexStream(0);
    stream.emitData(assigned);
    stream.emitData(delivered("L1"));
    const stop = new AbortController();

    for await (const _ of createClient(stream).consumeSession("q", { stopping: { signal: stop.signal, stillToSettle: () => ["L1"] } })) {
      stop.abort();
      break;
    }

    expect(stream.written[1].stopping).toEqual({ runningLockIds: ["L1"] });
  });
});
