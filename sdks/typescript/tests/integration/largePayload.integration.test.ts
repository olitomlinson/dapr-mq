// Phase 5 of proposals/done/large-payload-offload.md for the TypeScript SDK: streaming enqueue and
// dequeue over the HTTP endpoints, and claim-token payloads on buffered dequeue and Consume. Mirrors
// the .NET SDK's LargePayloadTests.
import { randomBytes, randomUUID } from "node:crypto";
import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { DaprMQClient } from "../../src/client.js";
import { ValidationError } from "../../src/errors.js";
import type { PayloadStream } from "../../src/payload.js";
import { QueueConsumer, type QueueMessageContext } from "../../src/queueConsumer.js";
import { dockerAvailable, startDaprMQServer, type DaprMQServer } from "./daprmqServer.js";

const FIVE_MIB = 5 * 1024 * 1024;
const bigJson = () => ({ data: "a".repeat(FIVE_MIB) });
const dataLength = async (payload: PayloadStream) => ((await payload.json()) as { data: string }).data.length;

describe.skipIf(!dockerAvailable())("Large payloads (integration)", () => {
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

  it("LP01_EnqueueStream_Then_DequeueStream_Round_Trips_Binary", async () => {
    const queueId = newQueueId();
    const payload = new Uint8Array(randomBytes(FIVE_MIB));

    const enqueued = await client.enqueueStream(queueId, payload, "image/png", { priority: 2 });
    expect(enqueued.success).toBe(true);

    const result = await client.dequeueStream(queueId);
    const item = result!.item!;
    expect([item.contentType, item.length, item.priority, item.deliveryCount]).toEqual(["image/png", FIVE_MIB, 2, 1]);
    expect(Buffer.from(await item.bytes()).equals(Buffer.from(payload))).toBe(true);
    await client.acknowledge(queueId, item.lockId);
  });

  it("LP02_DequeueStream_Empty_Queue_Returns_Null", async () => {
    expect(await client.dequeueStream(newQueueId())).toBeNull();
  });

  it("LP03_EnqueueStream_Small_JSON_Is_Delivered_Inline_By_DequeueLocked", async () => {
    const queueId = newQueueId();
    await client.enqueueStream(queueId, new TextEncoder().encode('{"n":1}'), "application/json");

    const [item] = (await client.dequeueLocked(queueId))!.items;
    // A stream's body is bytes: the server can't know they are text.
    expect([item.text, new TextDecoder().decode(item.bytes), item.contentType]).toEqual([undefined, '{"n":1}', "application/json"]);
    expect(item.decodeJson()).toEqual({ n: 1 });
    expect(item.objectClaimToken).toBeUndefined();
  });

  it("LP04_DequeueLocked_Over_The_Delivery_Cap_Returns_A_Claim_Token_And_OpenObject_Reads_It", async () => {
    const queueId = newQueueId();
    await client.enqueue(queueId, [{ text: JSON.stringify(bigJson()) }]);

    const [item] = (await client.dequeueLocked(queueId))!.items;
    expect(item.text).toBeUndefined();
    expect(item.objectClaimToken).toBeTruthy();
    expect(item.contentType).toBe("application/json");
    expect(item.payloadSize).toBeGreaterThan(FIVE_MIB);
    expect(await dataLength(await client.openObject(item.objectClaimToken!))).toBe(FIVE_MIB);
  });

  it("LP05_OpenObject_Invalid_Token_Is_A_Validation_Error", async () => {
    await expect(client.openObject("not-a-token")).rejects.toBeInstanceOf(ValidationError);
  });

  it("LP06_Consume_Large_Item_Carries_A_Token_And_OpenPayload_Reads_Either", async () => {
    const queueId = newQueueId();
    await client.enqueue(queueId, [{ text: JSON.stringify(bigJson()) }, { text: JSON.stringify({ n: 2 }) }]);

    const stream = client.consume(queueId, { prefetchCount: 2 })[Symbol.asyncIterator]();
    try {
      const big = (await stream.next()).value!;
      const small = (await stream.next()).value!;

      expect(big.text).toBeUndefined();
      expect(big.objectClaimToken).toBeTruthy();
      expect(big.contentType).toBe("application/json");
      expect(await dataLength(await big.openPayload())).toBe(FIVE_MIB);
      expect(small.objectClaimToken).toBeUndefined();
      expect(await (await small.openPayload()).json()).toEqual({ n: 2 });
      await big.ack();
      await small.ack();
    } finally {
      await stream.return?.();
    }
  }, 60_000);

  it("LP07_ConsumeSession_Large_Item_Carries_A_Token_And_OpenPayload_Reads_It", async () => {
    const queueId = newQueueId();
    await client.enqueue(queueId, [{ text: JSON.stringify(bigJson()), sessionId: "s1" }]);

    const stream = client.consumeSession(queueId, { sessionId: "s1" })[Symbol.asyncIterator]();
    try {
      const delivery = (await stream.next()).value!;
      expect(delivery.text).toBeUndefined();
      expect(delivery.objectClaimToken).toBeTruthy();
      expect(await dataLength(await delivery.openPayload())).toBe(FIVE_MIB);
      await delivery.ack();
    } finally {
      await stream.return?.();
    }
  }, 60_000);

  it("LP08_QueueConsumer_Handler_Opens_A_Large_Payload", async () => {
    const queueId = newQueueId();
    await client.enqueue(queueId, [{ text: JSON.stringify(bigJson()) }]);

    let resolve!: (length: number) => void;
    const received = new Promise<number>((r, reject) => {
      resolve = r;
      setTimeout(() => reject(new Error("no message handled")), 30_000);
    });
    const consumer = new QueueConsumer(client, queueId, {}, async (ctx: QueueMessageContext) => {
      resolve(await dataLength(await ctx.openPayload()));
    });
    consumer.start();
    try {
      expect(await received).toBe(FIVE_MIB);
    } finally {
      await consumer.stop();
    }
  }, 60_000);

  it("LP09_EnqueueStream_From_An_Async_Iterable_Round_Trips", async () => {
    // No length up front: the body goes chunked.
    const queueId = newQueueId();
    const chunk = new Uint8Array(randomBytes(1024 * 1024));
    async function* chunks() {
      for (let i = 0; i < 5; i++) {
        yield chunk;
      }
    }

    await client.enqueueStream(queueId, chunks(), "application/octet-stream");

    const item = (await client.dequeueStream(queueId))!.item!;
    expect(item.length).toBe(5 * chunk.length);
    const body = Buffer.from(await item.bytes());
    expect(body.equals(Buffer.concat(Array.from({ length: 5 }, () => chunk)))).toBe(true);
    await client.acknowledge(queueId, item.lockId);
  });
});
