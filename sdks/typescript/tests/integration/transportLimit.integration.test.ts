// The SDK must receive a Consume delivery larger than gRPC's default 4 MB message limit. The largest
// payload delivered inline is 4 MiB (DAPRMQ_INLINE_DELIVERY_MAX_BYTES); with its frame around it, the
// message passes 4 MB. Mirrors the .NET SDK's TransportLimitTests.
import { randomUUID } from "node:crypto";
import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { DaprMQClient } from "../../src/client.js";
import { QueueConsumer, type QueueMessageContext } from "../../src/queueConsumer.js";
import { dockerAvailable, startDaprMQServer, type DaprMQServer } from "./daprmqServer.js";

describe.skipIf(!dockerAvailable())("Transport limits (integration)", () => {
  let server: DaprMQServer;
  let client: DaprMQClient;

  beforeAll(async () => {
    server = await startDaprMQServer();
    // The SDK's own channel, with no options from the test.
    client = new DaprMQClient({ httpBaseUrl: server.httpUrl, grpcAddress: server.grpcAddress });
  }, 180_000);

  afterAll(async () => {
    client?.close();
    await server?.stop();
  }, 60_000);

  it("TL01_Consume_Delivers_An_Item_At_The_Delivery_Cap", async () => {
    // {"data":"..."} adds 11 bytes, so the payload is exactly the delivery cap.
    const dataLength = 4 * 1024 * 1024 - 11;
    const queueId = `ts-it-${randomUUID().replaceAll("-", "")}`;
    await client.enqueue(queueId, [{ text: JSON.stringify({ data: "a".repeat(dataLength) }) }]);

    let resolve!: (length: number) => void;
    const received = new Promise<number>((r, reject) => {
      resolve = r;
      setTimeout(() => reject(new Error("no message handled")), 30_000);
    });
    const consumer = new QueueConsumer(client, queueId, {}, async (ctx: QueueMessageContext) => {
      resolve((ctx.decodeJson() as { data: string }).data.length);
    });
    consumer.start();
    try {
      expect(await received).toBe(dataLength);
    } finally {
      await consumer.stop();
    }
  }, 60_000);
});
