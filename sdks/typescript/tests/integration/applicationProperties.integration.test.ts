import { randomUUID } from "node:crypto";
import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { DaprMQClient } from "../../src/client.js";
import { ValidationError } from "../../src/errors.js";
import { dockerAvailable, startDaprMQServer, type DaprMQServer } from "./daprmqServer.js";

// AP-01..AP-03 from sdks/testing/INTEGRATION_TESTS.md: application properties through the TypeScript SDK.

const PROPS = { tenant: "acme", greeting: "héllo ✓" };

describe.skipIf(!dockerAvailable())("Application properties (integration)", () => {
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

  it("AP01_Properties_ReachDequeueLockedAndConsume", async () => {
    const queueId = newQueueId();
    await client.enqueue(queueId, [{ text: JSON.stringify({ seq: 1 }), applicationProperties: PROPS }, { text: JSON.stringify({ seq: 2 }) }]);

    const locked = (await client.dequeueLocked(queueId, { count: 2, allowCompetingConsumers: true }))!;
    expect(locked.items[0].applicationProperties).toEqual(PROPS);
    expect(locked.items[1].applicationProperties).toEqual({});
    for (const item of locked.items) {
      await client.nack(queueId, item.lockId);
    }

    for await (const delivery of client.consume(queueId, { prefetchCount: 1, allowCompetingConsumers: true })) {
      expect(delivery.applicationProperties).toEqual(PROPS);
      await delivery.ack();
      break;
    }
  });

  it("AP02_Properties_RoundTripThroughTheStreamingCalls", async () => {
    const queueId = newQueueId();
    await client.enqueueStream(queueId, new TextEncoder().encode("payload"), "text/plain", { applicationProperties: PROPS });

    const result = await client.dequeueStream(queueId, { allowCompetingConsumers: true });

    expect(result!.item!.applicationProperties).toEqual(PROPS);
    await result!.item!.text();
    await client.acknowledge(queueId, result!.item!.lockId);
  });

  it("AP03_InvalidProperties_RaiseValidation", async () => {
    await expect(client.enqueue(newQueueId(), [{ text: JSON.stringify({ seq: 1 }), applicationProperties: { "has space": "v" } }]))
      .rejects.toBeInstanceOf(ValidationError);
  });
});
