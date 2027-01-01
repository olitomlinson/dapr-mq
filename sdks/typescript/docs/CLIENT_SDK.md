# @daprmq/client (TypeScript)

A TypeScript/Node client for DaprMQ's HTTP/gRPC API - `DaprMQClient` for direct queue and session operations, plus `SessionQueueConsumer`, a managed multi-session consume loop built on the `ConsumeSession` streaming RPC. Lives at `sdks/typescript/`, physically separate from the server codebase under `dotnet/`.

## Install / Reference

Not yet published to npm. Reference the package directly (workspace or `file:` dependency):

```json
{
  "dependencies": {
    "@daprmq/client": "file:../path/to/sdks/typescript"
  }
}
```

```bash
cd sdks/typescript && npm install && npm run build
```

## Constructing a client

```ts
import { DaprMQClient, jsonItem } from "@daprmq/client";

const client = new DaprMQClient({
  httpBaseUrl: "http://localhost:8002",
  grpcAddress: "localhost:8003",
});

// ... when you're done with it (only closes what it owns - see below) ...
client.close();
```

`DaprMQClient` is REST-backed for every operation except `consumeSession`, which is the one method built on the `ConsumeSession` gRPC streaming RPC - everything else (`enqueue`, `dequeueLocked`, `acknowledge`, `acknowledgeBatch`, `extendLock`, `nack`, `deadLetter`, `acceptSession`, `renewSessionLease`, `releaseSession`) is a plain `fetch` call under the hood.

The gRPC channel accepts messages up to `MAX_RECEIVE_MESSAGE_BYTES` (16 MiB), so a `consume` delivery at the server's inline cap fits. It also sends keepalive pings, so a consumer notices a connection that died silently within about 20 seconds, and waits at most 5 seconds between attempts to reconnect.

`grpcAddress` is required unless you pass a pre-built `grpcClient` (e.g. in tests - see `fetch`/`grpcClient` in `DaprMQClientOptions`, both DI/test seams). `client.close()` only tears down the gRPC client if this instance built it; a `grpcClient` you supplied yourself is left alone.

Errors map to typed exceptions exported alongside the client (`LockNotFoundError`, `LockExpiredError`, `SessionNotFoundError`, `SessionLockedError`, `SessionLeaseExpiredError`, `InvalidLeaseIdError`, `SessionActorUnavailableError`, `NoSessionsAvailableError`, `SessionLostError`, `ValidationError`, `ActorNotFoundError`, `DaprMQUnavailableError`, `DeliveryUnknownError`, and for large payloads `PayloadTooLargeError`, `ObjectStoreFullError`, `ObjectClaimExpiredError`, `ObjectNotFoundError`), all deriving from `DaprMQError`. A `204 No Content` (queue empty / no session available) is not an error - `dequeueLocked`/`acceptSession` resolve to `null` instead of throwing.

## Retries, failures and waiting for a server

Calls ride out a DaprMQ that briefly can't serve them, such as a worker restarting, under the shared
contract in [RETRIES_AND_READINESS.md](../../testing/RETRIES_AND_READINESS.md). [docs/TIMEOUTS_AND_RETRIES.md](../../../docs/TIMEOUTS_AND_RETRIES.md) covers what to program for, across all SDKs:

```ts
const client = new DaprMQClient({
  httpBaseUrl, grpcAddress,
  retry: {
    timeoutMs: 30_000,         // default: how long to keep retrying an outage. 0 = off
    autoIdempotencyKeys: true, // optional: makes every enqueue safe to retry
  },
});
```

- **Slow is not failed.** A call that reached a busy queue waits its turn for as long as it takes, up to your own cancellation (and a 100 s per-call safety limit). The retry timeout never cuts it short.
- **Certainly not performed** (the server reports it couldn't serve the call, or the connection was
  refused): retried until `timeoutMs`, then `DaprMQUnavailableError`. Always safe to repeat later.
- **Outcome unknown** (the connection broke after sending, or no response arrived in time): an
  `enqueue` whose items all have an `idempotencyKey`, and `acknowledgeBatch`, are retried; anything else throws
  `DeliveryUnknownError` straight away. It carries the `operation`, the `queueId` and, for enqueue,
  the items' `idempotencyKeys`. What to do next:
  - **Enqueue without keys:** re-send and accept a possible duplicate.
  - **`dequeueLocked`:** don't re-send. If it ran, the items come back when their locks expire.
  - **acknowledge / extendLock / deadLetter / nack:** re-sending is safe in effect. A `LockNotFoundError`
    then means the first attempt worked.
- **Aborting your `signal`** stops retrying and rejects with the abort reason.

`await client.waitForReady({ signal })` waits until queue operations can be served (gRPC health
service `daprmq.DaprMQ.operations`), without writing anything. Pass `service: "daprmq.DaprMQ"` to wait
only for the server instance itself.

## Basic queue operations

```ts
await client.enqueue("my-queue", [
  jsonItem({ task: "send_email" }),
  { text: "Order 42 shipped", contentType: "text/plain" },
  { bytes: pngBytes, contentType: "image/png" },
]);

const result = await client.dequeueLocked("my-queue", { lockTtlSeconds: 60 });
if (result) {
  for (const item of result.items) {
    const task = item.decodeJson<Task>(); // or item.text / item.bytes, as sent, with item.contentType
    await client.acknowledge("my-queue", item.lockId);
  }
}
```

An item's payload is `text` or `bytes`, exactly one, with a `contentType` (application/json when omitted). `jsonItem(value, fields?)` serializes `value` into `text`. A delivery comes back in the form it was sent: `text` or `bytes`, with `contentType`; `payload()` returns the bytes of either, and `decodeJson()` parses either.

**Message expiry.** Every message expires. Set `expiryTtlSeconds` on an enqueued item to give it a time to live; omitted, the server's default applies (one year unless configured). The server rejects values below its minimum (10 minutes by default) or over 10 years with a `ValidationError`. An item still waiting in the queue past its expiry is never delivered. One already locked can still be acked, nacked or dead-lettered. Delivered items (`DequeueLockedItem`, `QueueDelivery`, `SessionDelivery` and the consumer contexts) extend `MessageExpiry`, with `expiryAt` (Unix seconds) and `expiryTtlSeconds`. Items from a dead-letter queue get the dead-letter period (28 days by default) as their expiry and also carry `originalExpiryTtlSeconds`, the producer's time to live.

```ts
await client.enqueue("quotes", [jsonItem({ price: 42 }, { expiryTtlSeconds: 3600 })]);
```

**Scheduled delivery.** Set `deliverAt` (a `Date`) on an enqueue item to deliver it no sooner than that time (up to about a second after). If any item in a call has a future `deliverAt`, the whole call is scheduled: `scheduleIds` on the result then has one id per item, and items without a future `deliverAt` arrive about a second later. A scheduled item's expiry counts from its `deliverAt`. Cancel one before it is delivered with `cancelScheduled(queueId, scheduleId)`; once it has been delivered, was already cancelled, or never existed, that throws `ScheduleNotFoundError`.

```typescript
const result = await client.enqueue("reminders", [jsonItem({ userId: 7 }, { deliverAt: new Date(Date.now() + 24 * 3600_000) })]);
await client.cancelScheduled("reminders", result.scheduleIds![0]);
```

**Competing consumers.** By default a queue serves one lock at a time - while any item is locked, further locked dequeues come back `locked` (HTTP 423). When several consumers share a queue (e.g. replicas scaled out by KEDA), pass `{ allowCompetingConsumers: true }` so each can hold its own locks concurrently.

## Large payloads

Items of any size need nothing special to enqueue. How a large one comes back depends on the call:

- **Streaming calls** (`enqueueStream`, `dequeueStream`) carry the payload as bytes, of any content type, up to the server's object limit (1 GiB by default). Neither the SDK nor the server holds it in memory.
- **Buffered calls** (`dequeueLocked`, `consume`, `consumeSession`, `QueueConsumer`, `SessionQueueConsumer`) deliver a payload of up to 4 MiB inline in `text` or `bytes`. A larger one arrives with neither, and `objectClaimToken`, `payloadSize` and `payloadIsText` (whether it was sent as text) set: open it with `openObject(token)`, or `openPayload()` on the item.

```ts
import { createReadStream, createWriteStream } from "node:fs";
import { Readable } from "node:stream";
import { pipeline } from "node:stream/promises";

// Stream in. Bytes, a Blob, and a function that opens a fresh stream are re-sent after a failed
// attempt; a stream or async iterable is sent once and never retried.
await client.enqueueStream("videos", () => createReadStream("clip.mp4"), "video/mp4", { priority: 1 });

// Stream out: always locked. Read the payload, then settle by lockId.
const result = await client.dequeueStream("videos", { lockTtlSeconds: 120 });
if (result?.item) {
  const item = result.item;
  await pipeline(Readable.fromWeb(item.body), createWriteStream("out.mp4"));
  await client.acknowledge("videos", item.lockId);
}

// Buffered dequeue of an item over the cap: fetch it by its claim token.
for (const i of (await client.dequeueLocked("orders"))?.items ?? []) {
  if (i.objectClaimToken) {
    const payload = await client.openObject(i.objectClaimToken);
    const data = await payload.bytes(); // payload.body, payload.contentType, payload.length
  }
}
```

The lock on a streamed item starts when `dequeueStream` returns, before the body is read, so reading the payload counts against `lockTtlSeconds` (default 30). For a large payload, pass a longer one or call `extendLock` while reading. Settle only after the read succeeds: `acknowledge`, or `nack`/`deadLetter` on failure. An unsettled lock expires and the item returns to its position with its delivery count + 1. A `PayloadStream` is read once, through `body` or `bytes()`/`text()`/`json()`; `close()` releases one you don't read, and does not release the lock. An empty queue returns `null`; a locked one returns `{ locked: true }`.

`QueueDelivery`, `SessionDelivery`, `DequeueLockedItem` and the consumers' contexts have `openPayload(signal?)`, which returns the payload as a `PayloadStream` either way: fetched by its token, or the inline payload with its content type. A handler that never calls it transfers nothing extra.

```ts
new QueueConsumer(client, "orders", {}, async (ctx) => {
  const payload = await ctx.openPayload();
  await process(await payload.bytes());
});
```

Failures: `PayloadTooLargeError` (over the object limit), `ObjectStoreFullError` (the Binary Store is out of space), `ObjectClaimExpiredError` (the token outlived its claim period, 24 hours after settlement by default), `ObjectNotFoundError`, and `ValidationError` for a malformed token.

## Consuming a queue over a stream (`consume`, `QueueConsumer`)

`consume` opens a gRPC stream on a plain queue. The server keeps up to `prefetchCount` locked items delivered, refills as they are settled, and renews their locks until they are settled, so there's no polling and no `extendLock`:

```ts
for await (const delivery of client.consume("my-queue", {
  prefetchCount: 50,
  allowCompetingConsumers: true,
  onSettleFailed: (lockId, err) => console.warn(`settle ${lockId}: ${err.message}`),
  signal,
})) {
  // ... process delivery.text or delivery.bytes; delivery.deliveryCount is 1 on a first delivery ...
  await delivery.ack(); // or nack() / deadLetter()
}
```

A rejected settle doesn't end the stream: it goes to `onSettleFailed`. Nor does losing an unsettled item's lock: `onLockLost` gets the lock id and the [reason](../../../docs/API_REFERENCE.md#consume-grpc-stream), and settling that delivery will fail. Both are called as the loop reads the stream, so not while its body is awaiting something. Leaving the loop, or aborting `signal`, half-closes the stream: the server applies the settles already sent and returns every unsettled item straight away. Settling afterwards rejects with `StreamClosedError`.

If the connection breaks, or its server shuts down, the server doesn't return the unsettled items: they stay locked until their locks expire. To carry on with them, pass the deliveries you still hold as `heldLocks` on the next call: the loop hands them out again first, and you settle those new copies. `stopping` winds a stream down before you close it: when its `signal` aborts, the server returns everything except `stillToSettle()` at once. `QueueConsumer` does all this for you.

`QueueConsumer` is the recommended way to run a long-lived consumer. It runs your handler over the stream, and keeps its messages if the connection breaks (see **Dropped connections**):

```ts
import { QueueConsumer } from "@daprmq/client";

const consumer = new QueueConsumer(client, "my-queue", { maxConcurrentHandlers: 10 }, async (ctx, signal) => {
  // ctx.lockId, ctx.text or ctx.bytes, ctx.contentType, ctx.priority, ctx.deliveryCount
  await process(ctx.decodeJson(), signal); // resolving acks; rejecting applies onHandlerError
});
consumer.start();
// ... run your application ...
await consumer.stop();
```

Stopping - `await consumer.stop()` - stops handing out messages, and the server returns every message no handler has started straight away, without counting it as a delivery. Running handlers get up to `drainTimeoutMs` to finish and settle, then their `signal` is aborted; the stream closes once they are done. Call it when your application gets `SIGTERM`. `drainTimeoutMs` has to be shorter than the time the application has to exit: in Kubernetes both default to 30 seconds, so raise `terminationGracePeriodSeconds`. For a job that takes a batch and exits (a KEDA ScaledJob, a cron job), use `dequeueLocked` instead: a stream's prefetch would lock messages the job never handles.

| Option | Default | Notes |
| --- | --- | --- |
| `maxActiveMessages` | `maxConcurrentHandlers`, or 100 when handlers are unlimited | The stream's prefetch count: messages locked to this consumer, handled or waiting. One still waiting for a handler after `lockTtlMs` goes back to the queue, counting as a delivery |
| `maxConcurrentHandlers` | 0 (unlimited) | Bounded by `maxActiveMessages` |
| `lockTtlMs` | 30 s | Renewed by the server while the message's handler runs. Also how long the consumer has to reconnect after a break |
| `maxAutoLockRenewalMs` | 5 min | How long after its handler starts a message's lock is renewed. A handler still running when the lock then expires has its `signal` aborted (see **Lost locks**). 0 is no limit |
| `allowCompetingConsumers` | `true` | Replicas share the queue |
| `strictOrder` | `false` | Queue order even after a nack: a window of 1, one handler, no competing consumers |
| `onHandlerError` | `"nack"` | Or `"deadLetter"` |
| `maxRetriableErrorsPerSec` | 10 | Paces nacks after handler errors; 0 for unpaced |
| `minBackoffSeconds` / `maxBackoffSeconds` | 1 / 60 | Seconds between failed attempts to connect, doubling each time; at most 5 while the consumer holds messages. A working stream that breaks is reopened within half a second |
| `drainTimeoutMs` | 30 s | How long `stop()` waits for running handlers before aborting their `signal` |

**Lost locks.** If a message's lock is lost while its handler runs, the handler's `signal` is aborted, because another consumer may already have the message. `ctx.lockLostReason` says why, and is `undefined` when `signal` was aborted by `stop()` instead. The consumer doesn't settle that delivery, whatever the handler does, and `onHandlerError` doesn't apply.

- Don't pass `signal` to cleanup that must still run.
- The abort can arrive after the message has been redelivered, so handlers still need to be idempotent.
- A handler that ignores `signal` keeps its handler slot until it returns.
- Read `ctx.lockLostReason` from `ctx` itself: a copy made earlier (`{ ...ctx }`) doesn't change.
- A handler that blocks the event loop also blocks the abort, and the keepalive pings that hold the connection open.

**Dropped connections.** Handlers carry on when the connection breaks. The consumer reconnects, reclaims the locks of everything it holds, and settles on the new stream. That isn't counted as a delivery.

- When a gateway shuts down in a rollout, it says so first, and the consumer moves to another one the same way.
- An ack made while disconnected is sent once the consumer reconnects. One sent just before the break is sent again, in case it was lost.
- If the consumer can't reconnect within `lockTtlMs`, the locks have expired. Handlers' signals are then aborted, and `ctx.lockLostReason` is `STREAM_LOST`.
- If the consumer process crashes, its messages wait for their locks to expire, up to `lockTtlMs`, before anyone else gets them. So does a message that was on its way to the consumer when the connection broke. With `strictOrder`, nothing else is delivered meanwhile.

## Sessions - manual API

For sticky routing, admin tooling, or callers who don't want a managed consume loop:

```ts
const lease = await client.acceptSession("my-queue", { sessionId: "order-42" });
if (lease) {
  const dequeued = await client.dequeueLocked(`my-queue-session-${lease.sessionId}`, { leaseId: lease.leaseId });
  // ... acknowledge/extendLock/deadLetter against the same derived queue id + leaseId ...
  await client.releaseSession("my-queue", lease.sessionId, lease.leaseId);
}
```

See [API_REFERENCE.md](../../../docs/API_REFERENCE.md#sessions) and [design/sessions.md](../../../docs/design/sessions.md) for the underlying actor-id convention and lease semantics.

## Sessions - managed consume loop (`SessionQueueConsumer`)

`SessionQueueConsumer` is the recommended way to consume sessions: it runs `maxConcurrentSessions` independent slots, each looping over its own `consumeSession` stream - claim a session, hand each delivered item to your handler, ack or dead-letter it, repeat until the session drains, then claim another. No manual lease heartbeating is needed; the server renews the lease on its own schedule for as long as the stream stays open.

```ts
import { SessionQueueConsumer } from "@daprmq/client";

const consumer = new SessionQueueConsumer(
  client,
  "my-queue",
  {
    maxConcurrentSessions: 8,
    leaseSeconds: 30,
    prefetchCount: 1,
    onHandlerException: "deadLetterMessage",
  },
  async (context, signal) => {
    // context.sessionId, context.lockId, context.text or context.bytes, context.contentType, context.priority
    await process(context.decodeJson(), signal);
    // returning normally acks the item; throwing triggers onHandlerException's behavior
  },
);

consumer.start();
// ... run your application ...
await consumer.stop(); // stops claiming, lets in-flight handlers settle, closes streams
```

`stop()` stops claiming sessions and closes idle streams at once. A handler that is running finishes and its message is settled (acked, or per `onHandlerException`) before its stream closes; prefetched messages not yet handled return to the session at once, without counting as deliveries. Stopping aborts the handler's `signal` only if handlers are still running after `drainTimeoutMs` (default 30 s). `stop()` resolves once every stream has closed, so the sessions are released by then. A `consumeSession` stream stopped by its `signal`, by leaving the `for await`, or by an error half-closes: settlements already sent are applied before the session is released, and the call is cancelled only if the server hasn't ended it within 5 s. Settling after that rejects with `StreamClosedError`.

If the stream breaks, or its gateway shuts down in a rollout, the running handler carries on. The slot resumes the session on another stream, usually within half a second, and settles the message there; no other consumer gets the session in between. The slot has `leaseSeconds` (default 30, at most 300) to reconnect. The same setting is how long a session waits for another consumer after this one crashes, so raising it trades one for the other. With `consumeSession`, resuming is up to you: keep the session id and token from `onAssigned`, and pass them back in `sessionId` and `resume` with the deliveries you still hold.

If the session is lost, the running handler's `signal` is aborted and `context.lockLostReason` says why: `SESSION_LOST` if its lease ran out or was taken, or `STREAM_LOST` if the slot couldn't reconnect within `leaseSeconds`. The message isn't settled and `onHandlerException` doesn't apply; prefetched messages are dropped, and the slot claims another session.

`onHandlerException` is one of `"deadLetterMessage"` (default), `"nackMessage"` (return the item to the front of the session for redelivery - counts toward the server's max delivery count, past which it is dead-lettered), `"abandonSession"`, or `"both"`. Session ordering holds only at the default prefetch of 1: with a larger prefetch, items already delivered are handled before a nacked item comes back.

`client.acknowledgeBatch(queueId, lockIds, { leaseId })` settles up to 1,000 locks in one call (one actor turn, one state save), typically everything a bulk `dequeueLocked` with `count` returned. It resolves to `{ itemsAcknowledged, results }` with one `{ lockId, outcome }` per lock in request order; `outcome` is one of the `AcknowledgeOutcome` values (`ACKNOWLEDGED`, `LOCK_NOT_FOUND`, `LOCK_EXPIRED`, `INVALID_LOCK_ID`). A lock that can't be settled never fails the others; only a whole-call problem throws (`SessionLeaseExpiredError`, `InvalidLeaseIdError`, `ValidationError` for an empty list, more than 1,000 ids or duplicates). An unknown outcome is retried automatically, so after a retry `LOCK_NOT_FOUND` can mean the first attempt already settled that lock.

`client.nack(queueId, lockId, { leaseId })` (and `delivery.nack()` on a `SessionDelivery`) returns a locked item to its original position; it resolves to `{ deadLettered, deliveryCount, dlqId }`.

`SessionMessageContext` deliberately has no `leaseId` - the `ConsumeSession` wire protocol never exposes one to the client (the server tracks it internally and applies it when calling `acknowledge`/`deadLetter` on your behalf), which is exactly what makes the managed loop simpler than the manual API above.

Sticky routing to one specific session: set `targetSessionId` alongside `maxConcurrentSessions: 1` (any other combination throws - a targeted claim only ever occupies one slot).

On a failed claim (no session currently available), a slot backs off with a doubling/cap/reset-on-success shape (`minBackoffSeconds` → `maxBackoffSeconds`, reset to `minBackoffSeconds` the moment a claim succeeds).

### Why one shared gRPC client

**All of a `SessionQueueConsumer`'s `maxConcurrentSessions` slots share the single gRPC client owned by its `DaprMQClient`** - never construct a separate `DaprMQClient` per slot. The underlying `@grpc/grpc-js` client multiplexes every RPC, including long-lived streams, over one (or a small number of, if the server's per-connection stream cap is exceeded) underlying HTTP/2 connection - this is what makes running 10s-100s of concurrent `consumeSession` streams cheap. Giving each slot its own client would open that many separate HTTP/2 connections for no benefit - see the "multiplexing many sessions over one stream" discussion in [design/sessions.md](../../../docs/design/sessions.md) for the full reasoning.

## Testing your own code against this SDK

`DaprMQClientOptions.fetch` and `.grpcClient` are DI/test seams - substitute a fake `fetch` and a fake gRPC client to exercise code that depends on `DaprMQClient` without a live server. See `sdks/typescript/tests/fakeFetch.ts` and `sdks/typescript/tests/fakeGrpcClient.ts` for the pattern this SDK's own test suite uses.
