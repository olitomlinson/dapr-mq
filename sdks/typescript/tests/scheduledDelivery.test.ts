import { describe, expect, it } from "vitest";
import { DaprMQClient } from "../src/client.js";
import { ScheduleNotFoundError, ValidationError } from "../src/errors.js";
import { fakeFetch } from "./fakeFetch.js";
import type { DaprMQGrpcClient } from "../src/grpc/daprmqGrpcClient.js";

function createClient(fetchImpl: typeof fetch): DaprMQClient {
  return new DaprMQClient({ httpBaseUrl: "http://localhost:5000", fetch: fetchImpl, grpcClient: {} as DaprMQGrpcClient });
}

describe("scheduled delivery", () => {
  it("sends deliverAt as a UTC ISO 8601 time, only when set", async () => {
    const fake = fakeFetch(200, { success: true, message: "ok", itemsEnqueued: 0, itemsScheduled: 2, scheduleIds: ["a", "b"] });
    const client = createClient(fake.fetch);

    await client.enqueue("q", [{ text: JSON.stringify(1), deliverAt: new Date("2026-11-09T11:05:00+01:00") }, { text: JSON.stringify(2) }]);

    const [first, second] = JSON.parse(fake.lastRequest!.body!).items;
    expect(first.deliverAt).toBe("2026-11-09T10:05:00.000Z");
    expect(second.deliverAt).toBeUndefined();
  });

  it("maps the schedule ids of a scheduled enqueue", async () => {
    const fake = fakeFetch(200, { success: true, message: "ok", itemsEnqueued: 0, itemsScheduled: 2, scheduleIds: ["a", "b"] });
    const client = createClient(fake.fetch);

    const result = await client.enqueue("q", [{ text: JSON.stringify(1), deliverAt: new Date() }, { text: JSON.stringify(2) }]);

    expect(result.itemsScheduled).toBe(2);
    expect(result.scheduleIds).toEqual(["a", "b"]);
  });

  it("leaves scheduleIds undefined on an immediate enqueue", async () => {
    const fake = fakeFetch(200, { success: true, message: "ok", itemsEnqueued: 1, itemsDeduplicated: 0 });
    const client = createClient(fake.fetch);

    const result = await client.enqueue("q", [{ text: JSON.stringify(1) }]);

    expect(result.itemsScheduled).toBe(0);
    expect(result.scheduleIds).toBeUndefined();
  });

  it("cancelScheduled sends DELETE to the scheduled path", async () => {
    const fake = fakeFetch(200, { success: true });
    const client = createClient(fake.fetch);

    await client.cancelScheduled("my queue", "1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI");

    expect(fake.lastRequest!.method).toBe("DELETE");
    expect(fake.lastRequest!.url).toBe("http://localhost:5000/queue/my%20queue/scheduled/1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI");
  });

  it("cancelScheduled throws ScheduleNotFoundError on 404", async () => {
    const fake = fakeFetch(404, { message: "Scheduled item not found", success: false, errorCode: "SCHEDULE_NOT_FOUND" });
    const client = createClient(fake.fetch);

    await expect(client.cancelScheduled("q", "1.0.x")).rejects.toBeInstanceOf(ScheduleNotFoundError);
  });

  it("cancelScheduled throws ValidationError on 400", async () => {
    const fake = fakeFetch(400, { message: "Malformed scheduleId", success: false });
    const client = createClient(fake.fetch);

    await expect(client.cancelScheduled("q", "garbage")).rejects.toBeInstanceOf(ValidationError);
  });
});
