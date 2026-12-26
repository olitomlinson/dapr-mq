// Typed items (proposals/done/typed-items.md): text and bytes payloads with a content type, each
// delivered back in the form it was sent. Mirrors the .NET SDK's TypedPayloadTests.
import { randomUUID } from "node:crypto";
import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { DaprMQClient } from "../../src/client.js";
import { jsonItem } from "../../src/types.js";
import { dockerAvailable, startDaprMQServer, type DaprMQServer } from "./daprmqServer.js";

const PNG = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0x00, 0xff]);

describe.skipIf(!dockerAvailable())("Typed payloads (integration)", () => {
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

  it("T01_Json_Text_And_Bytes_Round_Trip_Through_DequeueLocked", async () => {
    const queueId = newQueueId();
    await client.enqueue(queueId, [
      jsonItem({ id: 42, status: "shipped" }),
      { text: "Order 42 shipped", contentType: "text/plain" },
      { bytes: PNG, contentType: "image/png" },
    ]);

    const [json, text, raw] = (await client.dequeueLocked(queueId, { count: 3 }))!.items;
    expect([json.decodeJson(), json.contentType]).toEqual([{ id: 42, status: "shipped" }, "application/json"]);
    expect([text.text, text.bytes, text.contentType]).toEqual(["Order 42 shipped", undefined, "text/plain"]);
    expect([raw.text, raw.bytes, raw.contentType]).toEqual([undefined, PNG, "image/png"]);
  });

  it("T02_Bytes_Arrive_As_Bytes_Over_Consume", async () => {
    const queueId = newQueueId();
    await client.enqueue(queueId, [{ bytes: PNG, contentType: "image/png" }]);

    for await (const d of client.consume(queueId)) {
      expect([d.text, d.bytes, d.contentType]).toEqual([undefined, PNG, "image/png"]);
      const opened = await d.openPayload();
      expect([await opened.bytes(), opened.contentType]).toEqual([PNG, "image/png"]);
      await d.ack();
      break;
    }
  });

  it("T03_A_Small_EnqueueStream_Body_Is_Delivered_Inline_As_Bytes", async () => {
    const queueId = newQueueId();
    await client.enqueueStream(queueId, PNG, "image/png");

    const [item] = (await client.dequeueLocked(queueId))!.items;
    expect([item.objectClaimToken, item.bytes, item.contentType]).toEqual([undefined, PNG, "image/png"]);
  });
});
