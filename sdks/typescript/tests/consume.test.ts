import { describe, expect, it } from "vitest";
import { DaprMQClient } from "../src/client.js";
import { DaprMQError, LockNotFoundError, StreamClosedError, ValidationError } from "../src/errors.js";
import { FakeDuplexStream, fakeGrpcClient } from "./fakeGrpcClient.js";
import type { ConsumeResponseMessage } from "../src/grpc/daprmqGrpcClient.js";
import type { QueueDelivery } from "../src/types.js";

function createClient(stream: FakeDuplexStream): DaprMQClient {
  return new DaprMQClient({ httpBaseUrl: "http://localhost:5000", grpcClient: fakeGrpcClient(stream) });
}

function delivered(lockId: string, deliveryCount = 1): ConsumeResponseMessage {
  return {
    payload: "delivered",
    delivered: { lockId, body: "payload", payload: '{"task":"x"}', priority: 1, lockExpiresAt: 123.0, deliveryCount },
  };
}

describe("DaprMQClient.consume", () => {
  it("deliveries carry their expiry", async () => {
    const stream = new FakeDuplexStream();
    const withExpiry = delivered("L1");
    Object.assign(withExpiry.delivered!, { expiryAt: 1800003600, expiryTtlSeconds: 3600, originalExpiryTtlSeconds: 600 });
    stream.emitData(withExpiry);
    stream.emitData(delivered("L2"));
    stream.emitEnd();

    const deliveries: QueueDelivery[] = [];
    for await (const delivery of createClient(stream).consume("q")) {
      deliveries.push(delivery);
    }

    const expiryOf = (d: { expiryAt?: number; expiryTtlSeconds?: number; originalExpiryTtlSeconds?: number }) => ({ expiryAt: d.expiryAt, expiryTtlSeconds: d.expiryTtlSeconds, originalExpiryTtlSeconds: d.originalExpiryTtlSeconds });
    expect(expiryOf(deliveries[0])).toEqual({ expiryAt: 1800003600, expiryTtlSeconds: 3600, originalExpiryTtlSeconds: 600 });
    expect(expiryOf(deliveries[1])).toEqual({ expiryAt: undefined, expiryTtlSeconds: undefined, originalExpiryTtlSeconds: undefined });
  });

  it("yields a delivered item and ack() writes an ack frame", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData(delivered("L1", 2));

    const deliveries: QueueDelivery[] = [];
    for await (const delivery of createClient(stream).consume("q")) {
      deliveries.push(delivery);
      await delivery.ack();
      stream.emitEnd();
    }

    expect(deliveries).toHaveLength(1);
    const d = deliveries[0];
    expect([d.lockId, d.decodeJson(), d.priority, d.lockExpiresAt, d.deliveryCount]).toEqual(["L1", { task: "x" }, 1, 123.0, 2]);
    expect(stream.written).toHaveLength(2); // Start, then Ack
    expect(stream.written[1].ack?.lockId).toBe("L1");
  });

  it("sends the defaults on the start frame", async () => {
    const stream = new FakeDuplexStream();
    stream.emitEnd();

    for await (const _ of createClient(stream).consume("orders")) {
      // drain
    }

    expect(stream.written[0].start).toEqual({ queueId: "orders", prefetchCount: 1, lockTtlSeconds: 30, allowCompetingConsumers: false });
  });

  it("sends the options on the start frame with the lock TTL rounded up", async () => {
    const stream = new FakeDuplexStream();
    stream.emitEnd();

    for await (const _ of createClient(stream).consume("orders", { prefetchCount: 50, lockTtlMs: 10_200, allowCompetingConsumers: true })) {
      // drain
    }

    expect(stream.written[0].start).toEqual({ queueId: "orders", prefetchCount: 50, lockTtlSeconds: 11, allowCompetingConsumers: true });
  });

  it("sends the lock options, and hands out reclaimed locks first, settled on this stream", async () => {
    const earlier = new FakeDuplexStream();
    earlier.emitData(delivered("L1", 2));
    earlier.emitEnd();
    let held!: QueueDelivery;
    for await (const delivery of createClient(earlier).consume("q")) {
      held = delivery;
    }

    const stream = new FakeDuplexStream(0);
    stream.emitData(delivered("L2"));
    const seen: [string, number][] = [];
    for await (const delivery of createClient(stream).consume("q", {
      renewOnlyStarted: true,
      maxAutoLockRenewalMs: 1_500,
      keepLocksOnBreak: true,
      heldLocks: [{ delivery: held, startedAgoMs: 5_900 }, { delivery: { ...held, lockId: "L9" } }],
    })) {
      seen.push([delivery.lockId, delivery.deliveryCount]);
      await delivery.started();
      await delivery.ack();
      if (seen.length === 3) {
        break;
      }
    }

    expect(stream.written[0].start).toMatchObject({
      lockRenewal: "RENEW_STARTED",
      maxRenewalSeconds: 2,
      keepLocksOnBreak: true,
      heldLocks: [{ lockId: "L1", startedSecondsAgo: 5 }, { lockId: "L9" }],
    });
    expect(seen).toEqual([["L1", 2], ["L9", 2], ["L2", 1]]);
    expect(stream.written.slice(1, 3)).toEqual([{ started: { lockIds: ["L1"] } }, { ack: { lockId: "L1" } }]);
  });

  it("reports a lost lock and carries on", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData({ payload: "lockLost", lockLost: { lockId: "L0", reason: "RENEWAL_LIMIT" } });
    stream.emitData(delivered("L1"));
    stream.emitEnd();
    const lost: [string, string][] = [];
    const seen: string[] = [];

    for await (const delivery of createClient(stream).consume("q", { onLockLost: (lockId, reason) => lost.push([lockId, reason]) })) {
      seen.push(delivery.lockId);
    }

    expect(lost).toEqual([["L0", "RENEWAL_LIMIT"]]);
    expect(seen).toEqual(["L1"]);
  });

  it("half-closes and ends the loop when the server is draining", { timeout: 2_000 }, async () => {
    const stream = new FakeDuplexStream();
    stream.onHalfClose = () => stream.emitError(new Error("the server went away")); // still a clean end
    stream.emitData({ payload: "draining", draining: {} });

    for await (const _ of createClient(stream).consume("q", { keepLocksOnBreak: true })) {
      // nothing
    }

    expect(stream.ended).toBe(true);
  });

  it("stopping sends what is still to settle and leaves the stream open", async () => {
    const stream = new FakeDuplexStream(0);
    stream.emitData(delivered("L1"));
    const stop = new AbortController();

    for await (const delivery of createClient(stream).consume("q", { stopping: { signal: stop.signal, stillToSettle: () => ["L1"] } })) {
      stop.abort();
      expect(stream.ended).toBe(false);
      await delivery.ack();
      break;
    }

    expect(stream.written.slice(1)).toEqual([{ stopping: { runningLockIds: ["L1"] } }, { ack: { lockId: "L1" } }]);
  });

  it("rejects a settle as soon as the stream has broken", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData(delivered("L1"));
    const settles: Promise<void>[] = [];

    await expect(async () => {
      for await (const delivery of createClient(stream).consume("q")) {
        stream.emit("error", new Error("stream broke"));
        settles.push(delivery.ack());
        settles[0].catch(() => {});
      }
    }).rejects.toThrow("stream broke");

    await expect(settles[0]).rejects.toBeInstanceOf(StreamClosedError); // else the ack would be lost unnoticed
  });

  it("nack() and deadLetter() write their frames", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData(delivered("L1"));
    stream.emitData(delivered("L2"));

    for await (const delivery of createClient(stream).consume("q", { prefetchCount: 2 })) {
      await (delivery.lockId === "L1" ? delivery.nack() : delivery.deadLetter());
      if (delivery.lockId === "L2") {
        stream.emitEnd();
      }
    }

    expect(stream.written[1].nack?.lockId).toBe("L1");
    expect(stream.written[2].deadLetter?.lockId).toBe("L2");
  });

  it("sends a settleFailed frame to onSettleFailed and carries on", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData({ payload: "settleFailed", settleFailed: { lockId: "L0", errorCode: "LOCK_NOT_FOUND", message: "gone" } });
    stream.emitData(delivered("L1"));
    stream.emitEnd();
    const failures: [string, DaprMQError][] = [];

    const seen: string[] = [];
    for await (const delivery of createClient(stream).consume("q", { onSettleFailed: (lockId, err) => failures.push([lockId, err]) })) {
      seen.push(delivery.lockId);
    }

    expect(seen).toEqual(["L1"]);
    expect(failures).toHaveLength(1);
    expect(failures[0][0]).toBe("L0");
    expect(failures[0][1]).toBeInstanceOf(LockNotFoundError);
  });

  it("throws the mapped error on an error frame", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData({ payload: "error", error: { errorCode: "INVALID_ARGUMENT", message: "bad start" } });
    stream.emitEnd();

    await expect(async () => {
      for await (const _ of createClient(stream).consume("q")) {
        // drain
      }
    }).rejects.toBeInstanceOf(ValidationError);
  });

  it("rejects a settle after the stream ended with StreamClosedError", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData(delivered("L1"));
    stream.emitEnd();

    const kept: QueueDelivery[] = [];
    for await (const delivery of createClient(stream).consume("q")) {
      kept.push(delivery);
    }

    await expect(kept[0].ack()).rejects.toBeInstanceOf(StreamClosedError);
  });

  it("breaking after an ack half-closes and waits for the server before cancelling", async () => {
    const stream = new FakeDuplexStream(100);
    stream.emitData(delivered("L1"));

    for await (const delivery of createClient(stream).consume("q")) {
      await delivery.ack();
      break;
    }

    expect(stream.written[1].ack?.lockId).toBe("L1");
    expect(stream.ended).toBe(true);
    expect(stream.cancelledBeforeServerEnded).toBe(false);
  });

  it("aborting the signal hands out nothing more and waits for the server", async () => {
    const stream = new FakeDuplexStream();
    stream.onHalfClose = () => {
      stream.emitData(delivered("L2"));
      stream.emitEnd();
    };
    stream.emitData(delivered("L1"));
    const abort = new AbortController();

    const seen: string[] = [];
    for await (const delivery of createClient(stream).consume("q", { signal: abort.signal })) {
      seen.push(delivery.lockId);
      abort.abort();
    }

    expect(seen).toEqual(["L1"]);
    expect(stream.cancelledBeforeServerEnded).toBe(false);
  });

  it("cancels the call if the server never ends it after the half-close", async () => {
    const original = DaprMQClient.sessionDrainTimeoutMs;
    DaprMQClient.sessionDrainTimeoutMs = 100;
    try {
      const stream = new FakeDuplexStream(); // never ends on its own
      const abort = new AbortController();
      abort.abort();

      for await (const _ of createClient(stream).consume("q", { signal: abort.signal })) {
        // nothing
      }

      expect(stream.ended).toBe(true);
      expect(stream.cancelled).toBe(true);
    } finally {
      DaprMQClient.sessionDrainTimeoutMs = original;
    }
  });
});
