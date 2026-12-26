import { randomUUID } from "node:crypto";
import { afterAll, beforeAll, describe, expect, it } from "vitest";
import { DaprMQClient } from "../../src/client.js";
import { ScheduleNotFoundError } from "../../src/errors.js";
import { dockerAvailable, startDaprMQServer, type DaprMQServer } from "./daprmqServer.js";

// SD-01..SD-02 from sdks/testing/INTEGRATION_TESTS.md: scheduled delivery.

const sleep = (ms: number) => new Promise<void>((resolve) => setTimeout(resolve, ms));

describe.skipIf(!dockerAvailable())("Scheduled delivery (integration)", () => {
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

  it("SD-01: a scheduled item is delivered only after it is due", async () => {
    const queueId = newQueueId();

    const result = await client.enqueue(queueId, [{ text: JSON.stringify({ seq: 1 }), deliverAt: new Date(Date.now() + 3000) }]);

    expect(result.scheduleIds).toHaveLength(1);
    expect(await client.dequeueLocked(queueId)).toBeNull();

    const deadline = Date.now() + 20_000;
    let delivered = null;
    while (delivered === null && Date.now() < deadline) {
      await sleep(500);
      delivered = await client.dequeueLocked(queueId);
    }
    expect(delivered?.items).toHaveLength(1);
  }, 30_000);

  it("SD-02: a cancelled item is never delivered, and a second cancel is ScheduleNotFound", async () => {
    const queueId = newQueueId();
    const result = await client.enqueue(queueId, [{ text: JSON.stringify({ seq: 1 }), deliverAt: new Date(Date.now() + 2000) }]);
    const [scheduleId] = result.scheduleIds!;

    await client.cancelScheduled(queueId, scheduleId);
    await expect(client.cancelScheduled(queueId, scheduleId)).rejects.toBeInstanceOf(ScheduleNotFoundError);

    await sleep(5000);
    expect(await client.dequeueLocked(queueId)).toBeNull();
  }, 30_000);
});
