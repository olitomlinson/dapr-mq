import { describe, expect, it } from "vitest";
import { DaprMQClient } from "../src/client.js";
import { jsonItem } from "../src/types.js";
import type { QueueDelivery } from "../src/types.js";
import type { DaprMQGrpcClient } from "../src/grpc/daprmqGrpcClient.js";
import { fakeFetch } from "./fakeFetch.js";
import { FakeDuplexStream, fakeGrpcClient } from "./fakeGrpcClient.js";

const httpClient = (fetchImpl: typeof fetch) =>
  new DaprMQClient({ httpBaseUrl: "http://localhost:5000", fetch: fetchImpl, grpcClient: {} as DaprMQGrpcClient });

describe("typed payloads", () => {
  it("jsonItem serializes the value into text", () => {
    expect(jsonItem({ orderId: 42 }, { priority: 0 })).toEqual({ text: '{"orderId":42}', priority: 0 });
  });

  it("enqueue sends text as payload and bytes as payloadBase64, each with its content type", async () => {
    const fake = fakeFetch(200, { success: true, message: "ok", itemsEnqueued: 2 });

    await httpClient(fake.fetch).enqueue("q", [
      { text: "hi", contentType: "text/plain" },
      { bytes: new Uint8Array([1, 2, 3]), contentType: "image/png" },
    ]);

    const [text, raw] = JSON.parse(fake.lastRequest!.body!).items;
    expect([text.payload, text.payloadBase64, text.contentType]).toEqual(["hi", undefined, "text/plain"]);
    expect([raw.payload, raw.payloadBase64, raw.contentType]).toEqual([undefined, "AQID", "image/png"]);
  });

  it("dequeueLocked returns each form with its content type", async () => {
    const fake = fakeFetch(200, {
      items: [
        { payload: "hi", contentType: "text/plain", priority: 1, lockId: "L1", lockExpiresAt: 1 },
        { payloadBase64: "AQID", contentType: "image/png", priority: 1, lockId: "L2", lockExpiresAt: 1 },
      ],
      locked: false,
    });

    const result = await httpClient(fake.fetch).dequeueLocked("q", { count: 2 });

    const [text, raw] = result!.items;
    expect([text.text, text.bytes, text.contentType]).toEqual(["hi", undefined, "text/plain"]);
    expect(new TextDecoder().decode(text.payload())).toBe("hi");
    expect([raw.text, raw.bytes, raw.contentType]).toEqual([undefined, new Uint8Array([1, 2, 3]), "image/png"]);
    const opened = await raw.openPayload();
    expect([await opened.bytes(), opened.contentType]).toEqual([new Uint8Array([1, 2, 3]), "image/png"]);
  });

  it("consume delivers payloadRaw as bytes with the content type", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData({
      payload: "delivered",
      delivered: {
        lockId: "L1", body: "payloadRaw", payloadRaw: Buffer.from([1, 2, 3]), contentType: "image/png",
        priority: 1, lockExpiresAt: 1, deliveryCount: 1, objectClaimToken: "", payloadSize: 0,
      },
    });
    stream.emitEnd();

    const deliveries: QueueDelivery[] = [];
    for await (const d of new DaprMQClient({ httpBaseUrl: "http://localhost:5000", grpcClient: fakeGrpcClient(stream) }).consume("q")) {
      deliveries.push(d);
    }

    expect([deliveries[0].text, deliveries[0].bytes, deliveries[0].contentType]).toEqual([undefined, new Uint8Array([1, 2, 3]), "image/png"]);
  });

  it("dequeueLocked says whether a claim token's payload was sent as text", async () => {
    const fake = fakeFetch(200, {
      items: [
        { objectClaimToken: "t1", payloadSize: 9, payloadIsText: true, contentType: "text/plain", priority: 1, lockId: "L1", lockExpiresAt: 1 },
        { objectClaimToken: "t2", payloadSize: 9, contentType: "image/png", priority: 1, lockId: "L2", lockExpiresAt: 1 },
        { payload: "hi", contentType: "text/plain", priority: 1, lockId: "L3", lockExpiresAt: 1 },
      ],
      locked: false,
    });

    const result = await httpClient(fake.fetch).dequeueLocked("q", { count: 3 });

    expect(result!.items.map((i) => i.payloadIsText)).toEqual([true, false, undefined]);
  });

  it("consume says whether a claim token's payload was sent as text", async () => {
    const stream = new FakeDuplexStream();
    stream.emitData({
      payload: "delivered",
      delivered: {
        lockId: "L1", contentType: "text/plain", priority: 1, lockExpiresAt: 1, deliveryCount: 1,
        objectClaimToken: "t1", payloadSize: 9, payloadIsText: true,
      },
    });
    stream.emitEnd();

    const deliveries: QueueDelivery[] = [];
    for await (const d of new DaprMQClient({ httpBaseUrl: "http://localhost:5000", grpcClient: fakeGrpcClient(stream) }).consume("q")) {
      deliveries.push(d);
    }

    expect(deliveries[0].payloadIsText).toBe(true);
  });
});
