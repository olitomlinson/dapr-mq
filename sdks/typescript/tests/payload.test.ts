// Large payloads over HTTP: enqueueStream, dequeueStream, openObject and openPayload.
import { describe, expect, it } from "vitest";
import { DaprMQClient, type RetryOptions } from "../src/client.js";
import {
  DaprMQUnavailableError,
  ObjectClaimExpiredError,
  ObjectNotFoundError,
  ObjectStoreFullError,
  PayloadTooLargeError,
  ValidationError,
} from "../src/errors.js";
import type { DaprMQGrpcClient } from "../src/grpc/daprmqGrpcClient.js";

const FAST: RetryOptions = { timeoutMs: 5000, minAttemptWindowMs: 10, initialBackoffMs: 1, maxBackoffMs: 5 };
const OK = { success: true, message: "ok", itemsEnqueued: 1, itemsDeduplicated: 0 };

type Answer = () => Response | Promise<Response>;
const json = (status: number, body: unknown, headers: Record<string, string> = {}): Answer => () =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json", ...headers } });
const notDelivered = json(503, { message: "unavailable" }, { "daprmq-delivery": "not-delivered" });

interface Recorded {
  url: string;
  method: string;
  headers: Record<string, string>;
  body: string;
}

/** Answers each attempt in turn (the last repeats), recording each request with its body read. */
function sequence(...answers: Answer[]) {
  const requests: Recorded[] = [];
  const fetchImpl = (async (input: RequestInfo | URL, init?: RequestInit) => {
    const body = init?.body == null ? "" : await new Response(init.body).text();
    requests.push({ url: String(input), method: init?.method ?? "GET", headers: (init?.headers ?? {}) as Record<string, string>, body });
    return answers[Math.min(requests.length, answers.length) - 1]();
  }) as typeof fetch;
  return { fetchImpl, requests };
}

const client = (fetchImpl: typeof fetch) =>
  new DaprMQClient({ httpBaseUrl: "http://localhost:5000", fetch: fetchImpl, grpcClient: {} as DaprMQGrpcClient, retry: FAST });
const bytes = (s: string) => new TextEncoder().encode(s);

describe("enqueueStream", () => {
  it("sends the body and options as headers", async () => {
    const { fetchImpl, requests } = sequence(json(200, OK));
    const at = new Date(Date.UTC(2030, 0, 2, 3, 4, 5));

    await client(fetchImpl).enqueueStream("my queue", bytes("abcd"), "image/png", {
      priority: 0,
      idempotencyKey: "k1",
      sessionId: "s1",
      expiryTtlSeconds: 600,
      deliverAt: at,
    });

    const [request] = requests;
    expect(request.url).toBe("http://localhost:5000/queue/my%20queue/enqueue-stream");
    expect(request.body).toBe("abcd");
    expect(request.headers).toMatchObject({
      "content-type": "image/png",
      "daprmq-priority": "0",
      "daprmq-idempotency-key": "k1",
      "daprmq-session-id": "s1",
      "daprmq-expiry-ttl-seconds": "600",
      "daprmq-deliver-at": at.toISOString(),
    });
  });

  it("re-opens a stream factory on each attempt", async () => {
    const { fetchImpl, requests } = sequence(notDelivered, json(200, OK));
    let opened = 0;

    await client(fetchImpl).enqueueStream(
      "q",
      () => {
        opened++;
        return new Blob([bytes("payload")]).stream();
      },
      "text/plain",
    );

    expect(opened).toBe(2);
    expect(requests.map((r) => r.body)).toEqual(["payload", "payload"]);
  });

  it("sends an async iterable once", async () => {
    const { fetchImpl, requests } = sequence(notDelivered, json(200, OK));
    async function* chunks() {
      yield bytes("a");
      yield bytes("b");
    }

    await expect(client(fetchImpl).enqueueStream("q", chunks(), "text/plain")).rejects.toBeInstanceOf(DaprMQUnavailableError);
    expect(requests.map((r) => r.body)).toEqual(["ab"]);
  });

  it.each([
    [413, PayloadTooLargeError],
    [507, ObjectStoreFullError],
    [400, ValidationError],
  ])("maps %i to %O", async (status, error) => {
    const { fetchImpl } = sequence(json(status, { message: "no" }));
    await expect(client(fetchImpl).enqueueStream("q", bytes("x"), "text/plain")).rejects.toBeInstanceOf(error);
  });
});

describe("dequeueStream", () => {
  it("returns on the headers, before the body is sent", async () => {
    let release!: () => void;
    const released = new Promise<void>((r) => (release = r));
    const body = new ReadableStream<Uint8Array>({
      async pull(controller) {
        await released;
        controller.enqueue(new Uint8Array([9, 8, 7, 6]));
        controller.close();
      },
    });
    const headers = {
      "content-type": "video/mp4",
      "content-length": "4",
      "daprmq-lock-id": "l1",
      "daprmq-lock-expires-at": "1234.5",
      "daprmq-priority": "2",
      "daprmq-delivery-count": "3",
      "daprmq-expiry-at": "9999.25",
    };
    const { fetchImpl, requests } = sequence(() => new Response(body, { status: 200, headers }));

    // Nothing is sent until it returns, so waiting for the body would time out.
    const result = await Promise.race([
      client(fetchImpl).dequeueStream("q", { lockTtlSeconds: 90, leaseId: "lease-1", allowCompetingConsumers: true }),
      new Promise<never>((_, reject) => setTimeout(() => reject(new Error("dequeueStream waited for the body")), 5000)),
    ]);

    const item = result!.item!;
    expect([item.contentType, item.length, item.lockId, item.priority, item.deliveryCount, item.lockExpiresAt, item.expiryAt]).toEqual([
      "video/mp4",
      4,
      "l1",
      2,
      3,
      1234.5,
      9999.25,
    ]);
    release();
    expect(Array.from(await item.bytes())).toEqual([9, 8, 7, 6]);
    expect(requests[0].headers).toMatchObject({
      "daprmq-require-ack": "true",
      "daprmq-ttl-seconds": "90",
      "daprmq-lease-id": "lease-1",
      "daprmq-allow-competing-consumers": "true",
    });
  });

  it("returns null when empty and locked when locked", async () => {
    expect(await client(sequence(() => new Response(null, { status: 204 })).fetchImpl).dequeueStream("q")).toBeNull();
    expect(await client(sequence(json(423, { message: "locked" })).fetchImpl).dequeueStream("q")).toEqual({ locked: true, message: "locked" });
  });
});

describe("openObject", () => {
  it("escapes the token and reads the payload", async () => {
    const { fetchImpl, requests } = sequence(json(200, { a: 1 }));

    const payload = await client(fetchImpl).openObject("a/b c");

    expect(await payload.json()).toEqual({ a: 1 });
    expect(payload.contentType).toBe("application/json");
    expect(requests[0].method).toBe("GET");
    expect(requests[0].url).toBe("http://localhost:5000/object/a%2Fb%20c");
  });

  it.each([
    [400, ValidationError],
    [410, ObjectClaimExpiredError],
    [404, ObjectNotFoundError],
  ])("maps %i to %O", async (status, error) => {
    await expect(client(sequence(json(status, { message: "no" })).fetchImpl).openObject("tok")).rejects.toBeInstanceOf(error);
  });
});

describe("openPayload", () => {
  it("fetches a dequeueLocked item's payload by its claim token", async () => {
    const locked = {
      items: [{ priority: 1, lockId: "l1", lockExpiresAt: 1, objectClaimToken: "tok", payloadSize: 10, contentType: "image/png" }],
      locked: false,
    };
    const { fetchImpl, requests } = sequence(json(200, locked), () => new Response(bytes("png!"), { headers: { "content-type": "image/png" } }));

    const [item] = (await client(fetchImpl).dequeueLocked("q"))!.items;

    expect([item.text, item.objectClaimToken, item.payloadSize, item.contentType]).toEqual([undefined, "tok", 10, "image/png"]);
    expect(await (await item.openPayload()).text()).toBe("png!");
    expect(requests[1].url).toBe("http://localhost:5000/object/tok");
  });

  it("returns an inline item's JSON", async () => {
    const locked = { items: [{ payload: JSON.stringify({ n: 1 }), priority: 1, lockId: "l1", lockExpiresAt: 1 }], locked: false };
    const [item] = (await client(sequence(json(200, locked)).fetchImpl).dequeueLocked("q"))!.items;

    const payload = await item.openPayload();

    expect(item.objectClaimToken).toBeUndefined();
    expect(await payload.text()).toBe('{"n":1}');
    expect(payload.contentType).toBe("application/json");
  });
});
