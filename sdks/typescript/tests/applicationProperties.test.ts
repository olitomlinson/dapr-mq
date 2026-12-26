// Application properties (proposals/done/pubsub-application-properties.md): set on enqueue, delivered on every path.
import { describe, expect, it } from "vitest";
import { DaprMQClient, type RetryOptions } from "../src/client.js";
import type { DaprMQGrpcClient } from "../src/grpc/daprmqGrpcClient.js";
import type { QueueDelivery, SessionDelivery } from "../src/types.js";
import { FakeDuplexStream, fakeGrpcClient } from "./fakeGrpcClient.js";

const FAST: RetryOptions = { timeoutMs: 5000, minAttemptWindowMs: 10, initialBackoffMs: 1, maxBackoffMs: 5 };
const OK = { success: true, message: "ok", itemsEnqueued: 1, itemsDeduplicated: 0 };
const PROPS = { tenant: "acme", greeting: "héllo ✓" };

interface Recorded {
  headers: Record<string, string>;
  body: string;
}

function fakeFetch(answer: () => Response) {
  const requests: Recorded[] = [];
  const fetchImpl = (async (_input: RequestInfo | URL, init?: RequestInit) => {
    const body = init?.body == null ? "" : await new Response(init.body).text();
    requests.push({ headers: (init?.headers ?? {}) as Record<string, string>, body });
    return answer();
  }) as typeof fetch;
  return { fetchImpl, requests };
}

const json = (body: unknown) => () => new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" } });
const httpClient = (fetchImpl: typeof fetch) =>
  new DaprMQClient({ httpBaseUrl: "http://localhost:5000", fetch: fetchImpl, grpcClient: {} as DaprMQGrpcClient, retry: FAST });

describe("application properties", () => {
  it("enqueue sends them only when set", async () => {
    const { fetchImpl, requests } = fakeFetch(json(OK));

    await httpClient(fetchImpl).enqueue("q", [{ text: JSON.stringify(1), applicationProperties: PROPS }, { text: JSON.stringify(2) }]);

    const [first, second] = JSON.parse(requests[0].body).items;
    expect(first.applicationProperties).toEqual(PROPS);
    expect(second.applicationProperties).toBeUndefined();
  });

  it("dequeueLocked maps each item's, empty when it has none", async () => {
    const { fetchImpl } = fakeFetch(json({
      items: [
        { payload: JSON.stringify(1), priority: 1, lockId: "L1", lockExpiresAt: 1, applicationProperties: PROPS },
        { payload: JSON.stringify(2), priority: 1, lockId: "L2", lockExpiresAt: 1 },
      ],
      locked: false,
    }));

    const result = await httpClient(fetchImpl).dequeueLocked("q", { count: 2 });

    expect(result!.items[0].applicationProperties).toEqual(PROPS);
    expect(result!.items[1].applicationProperties).toEqual({});
  });

  it("dequeueLocked also maps each item's delivery count", async () => {
    const { fetchImpl } = fakeFetch(json({
      items: [{ payload: JSON.stringify(1), priority: 1, lockId: "L1", lockExpiresAt: 1, deliveryCount: 3 }],
      locked: false,
    }));

    const result = await httpClient(fetchImpl).dequeueLocked("q");

    expect(result!.items[0].deliveryCount).toBe(3);
  });

  it("enqueueStream sends a percent-encoded header per property", async () => {
    const { fetchImpl, requests } = fakeFetch(json(OK));

    await httpClient(fetchImpl).enqueueStream("q", new TextEncoder().encode("x"), "text/plain", { applicationProperties: PROPS });

    expect(requests[0].headers["app-property-tenant"]).toBe("acme");
    expect(requests[0].headers["app-property-greeting"]).toBe("h%C3%A9llo%20%E2%9C%93");
  });

  it("dequeueStream reads the property headers", async () => {
    const { fetchImpl } = fakeFetch(() => new Response("x", {
      status: 200,
      headers: { "daprmq-lock-id": "l1", "app-property-tenant": "acme", "app-property-greeting": "h%C3%A9llo%20%E2%9C%93" },
    }));

    const result = await httpClient(fetchImpl).dequeueStream("q");

    expect(result!.item!.applicationProperties).toEqual(PROPS);
  });

  it("consume deliveries carry them", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData({ payload: "delivered", delivered: { lockId: "L1", body: "payload", payload: "{}", priority: 1, lockExpiresAt: 1, deliveryCount: 1, applicationProperties: PROPS } });
    stream.emitData({ payload: "delivered", delivered: { lockId: "L2", body: "payload", payload: "{}", priority: 1, lockExpiresAt: 1, deliveryCount: 1 } });
    stream.emitEnd();

    const deliveries: QueueDelivery[] = [];
    for await (const d of new DaprMQClient({ httpBaseUrl: "http://localhost:5000", grpcClient: fakeGrpcClient(stream) }).consume("q")) {
      deliveries.push(d);
    }

    expect(deliveries[0].applicationProperties).toEqual(PROPS);
    expect(deliveries[1].applicationProperties).toEqual({});
  });

  it("consumeSession deliveries carry them", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData({ payload: "sessionAssigned", sessionAssigned: { sessionId: "s1", leaseExpiresAt: 1 } });
    stream.emitData({ payload: "delivered", delivered: { lockId: "L1", body: "payload", payload: "{}", priority: 0, lockExpiresAt: 1, applicationProperties: PROPS } });
    stream.emitEnd();

    const deliveries: SessionDelivery[] = [];
    for await (const d of new DaprMQClient({ httpBaseUrl: "http://localhost:5000", grpcClient: fakeGrpcClient(stream) }).consumeSession("q")) {
      deliveries.push(d);
    }

    expect(deliveries[0].applicationProperties).toEqual(PROPS);
  });
});
