# API Reference

Complete reference for the DaprMQ REST API, exposed by the ApiServer at `http://localhost:8002` (adjust host/port for your deployment).

Most endpoints are scoped to a queue via `{queueId}` in the path — each distinct `queueId` maps to its own `QueueActor` instance. Topic endpoints are scoped to `{topicId}`, mapping to a `TopicActor` instance that fans out to per-subscriber queues (see [Topics](#topics)). Session-scoped operations route to a derived `QueueActor` instance (`{queueId}-session-{sessionId}`) via a `SessionCoordinatorActor` (see [Sessions](#sessions)).

## Table of Contents

- [Enqueue](#enqueue)
- [Enqueue Large Object](#enqueue-large-object)
- [Dequeue](#dequeue)
- [Acknowledge](#acknowledge)
- [Acknowledge Batch](#acknowledge-batch)
- [Extend Lock](#extend-lock)
- [Nack](#nack)
- [Dead Letter](#dead-letter)
- [Message Expiry](#message-expiry)
- [Scheduled Delivery](#scheduled-delivery)
- [Consume (gRPC stream)](#consume-grpc-stream)
- [HTTP Sink](#http-sink)
- [Topics](#topics)
- [Sessions](#sessions)
- [Error Codes](#error-codes)

---

## Enqueue

Enqueue one or more items onto the queue.

```
POST /queue/{queueId}/enqueue
Content-Type: application/json
```

**Body**

```json
{
  "items": [
    { "item": { "task": "send_email", "to": "a@example.com" }, "priority": 0, "idempotencyKey": "order-42-confirmation" }
  ]
}
```

- `item` — arbitrary JSON, stored and returned as-is.
- `priority` — `0` is the fast lane, `1+` is normal (lower value = higher priority). Default `1`.
- `idempotencyKey` — optional. If set and this queue has dedup enabled (the default), an item is silently skipped instead of being enqueued again if the same key was already used within the configured TTL window (`IDEMPOTENCY_KEY_TTL_SECONDS`, default 24h). Max 128 characters, no control characters (including NUL).
- `expiryTtlSeconds` — optional, per-item. The message's time to live in seconds; omitted, the server's default applies (one year). An item still waiting in the queue past its expiry is never delivered. See [Message Expiry](#message-expiry).
- `deliverAt` — optional, per-item. ISO 8601 time; the item is delivered no sooner than it. A request with any future `deliverAt` is scheduled as a whole. See [Scheduled Delivery](#scheduled-delivery).
- `sessionId` — optional, per-item. Routes this item to the session-scoped queue `{queueId}-session-{sessionId}` instead of `{queueId}` — see [Sessions](#sessions). All items in one request must have the same `sessionId` (or all have none), so one enqueue targets one queue and commits as a whole; a request that mixes them gets `400`. To enqueue to several sessions, make one call per session.
- Up to 1000 items per request.

**Response — `200 OK`**

```json
{ "success": true, "message": "Enqueued 1 items to queue my-queue", "itemsEnqueued": 1, "itemsDeduplicated": 0 }
```

- `itemsDeduplicated` — how many items in this request were skipped because their `idempotencyKey` was already used. Not an error: `success` stays `true`, and `itemsEnqueued + itemsDeduplicated` equals the number of items sent.

A scheduled request returns `itemsEnqueued: 0`, `itemsScheduled` (the number of items) and `scheduleIds`, one per request item in order; an immediate one has no `scheduleIds`. See [Scheduled Delivery](#scheduled-delivery).

**Example**

```bash
curl -X POST http://localhost:8002/queue/my-queue/enqueue \
  -H "Content-Type: application/json" \
  -d '{"items": [{"item": {"task": "send_email"}, "priority": 0}]}'
```

---

## Enqueue Large Object

Streams a large binary/object payload directly into an external object store (Azure Blob, S3, GCS — whichever Dapr Binary Store `binarystore.*` component is configured, named by `DAPRMQ_BLOB_STORE_NAME`, default `daprmq-blobstore`) instead of embedding it inline in queue state. The body streams through in chunks, so it is bounded only by `DAPRMQ_OBJECT_MAX_BYTES` (default 100 MiB; `blobStore.maxObjectBytes` in Helm), not by the sidecar's max body size. The queue state only ever stores a small reference to the object, never the bytes themselves.

```
POST /queue/{queueId}/enqueue-object
```

Unlike `enqueue`, the request **body is the raw object content** (not JSON) — send whatever bytes you want stored (a file, an image, a large payload, etc).

**Headers**

| Header | Required | Default | Description |
|---|---|---|---|
| `priority` | no | `1` | Same semantics as `enqueue` — `0` is the fast lane. |
| `content-type` | no | _(none)_ | Recorded alongside the object reference; returned as-is on dequeue. |
| `prefix` | no | `{queueId}` | User-controlled path segment the object is stored under, e.g. `store-a`, `store-b`. The key is `{prefix}/{objectId}`; an operator-wide prefix, if any, is the component's own `prefix` metadata (never client-controlled). Restricted to `[A-Za-z0-9_-]` segments — no `..` or leading `/`. |
| `idempotency-key` | no | _(none)_ | Same semantics as `enqueue`'s `idempotencyKey` — there's no JSON body here to carry it, so it's a header instead. |
| `session-id` | no | _(none)_ | Same semantics as `enqueue`'s `sessionId` — routes to `{queueId}-session-{sessionId}` instead of `{queueId}`. See [Sessions](#sessions). |
| `expiry-ttl-seconds` | no | server default | Same semantics as `enqueue`'s `expiryTtlSeconds`. See [Message Expiry](#message-expiry). |
| `deliver-at` | no | _(none)_ | Same semantics as `enqueue`'s `deliverAt`; the object uploads now and its reference is delivered at the time given. See [Scheduled Delivery](#scheduled-delivery). |

**Response — `200 OK`** — same shape as `enqueue`.

```json
{ "success": true, "message": "Enqueued 1 items to queue my-queue", "itemsEnqueued": 1 }
```

**Error responses** — as `enqueue`, plus:

| HTTP Status | Meaning |
|---|---|
| `400 Bad Request` | Invalid `prefix` |
| `413 Payload Too Large` | Body exceeds `DAPRMQ_OBJECT_MAX_BYTES`, or the store's own maximum object size |
| `507 Insufficient Storage` | The object store is full |

**Example — enqueue a file**

```bash
curl -X POST http://localhost:8002/queue/my-queue/enqueue-object \
  -H "content-type: application/pdf" \
  -H "priority: 0" \
  --data-binary @report.pdf
```

**Example — enqueue with a custom storage prefix**

```bash
curl -X POST http://localhost:8002/queue/my-queue/enqueue-object \
  -H "prefix: store-b" \
  --data-binary @large-image.png
```

### Dequeuing large objects

Dequeuing is always JSON — the queue never streams raw object bytes inline, regardless of how many items are dequeued or how large the object is. For an offloaded item, the response's `item` field is replaced with a small opaque **claim token**:

```json
{ "item": { "objectClaimToken": "eyJhbGciOiJIUzI1NiIs...", "contentType": "application/pdf" }, "priority": 0 }
```

Fetch the actual bytes with the claim token via:

```
GET /object/{token}
```

**Example — dequeue, then download the object**

```bash
RESPONSE=$(curl -s -X POST http://localhost:8002/queue/my-queue/dequeue -H "require-ack: false")
TOKEN=$(echo "$RESPONSE" | jq -r '.items[0].item.objectClaimToken')

curl -o downloaded-report.pdf "http://localhost:8002/object/$TOKEN"
```

**Response — `200 OK`** — raw object bytes, with `Content-Type` set from the value recorded at enqueue time (falls back to `application/octet-stream` if none was given).

**Error responses**:

| HTTP Status | Meaning |
|---|---|
| `400 Bad Request` | Token is malformed, tampered, or otherwise invalid |
| `410 Gone` | Token has expired |
| `404 Not Found` | Token is valid but the underlying object has already been deleted |

The claim token is self-contained (it encodes the blob reference, content type, and its own expiry) and is validated standalone — no queue, lock, or actor lookup is involved in resolving it.

**Example — dequeue with acknowledgement, capturing the lock id**

`require-ack: true` still returns the lock id in the normal JSON item shape, just like inline items:

```bash
curl -X POST http://localhost:8002/queue/my-queue/dequeue \
  -H "require-ack: true" \
  -H "ttl-seconds: 60"

# {"items":[{"item":{"objectClaimToken":"...","contentType":"application/pdf"},"priority":0,"lockId":"aB3xQ9k2LmZ","lockExpiresAt":1780000123.45}]}

curl -X POST http://localhost:8002/queue/my-queue/acknowledge \
  -H "Content-Type: application/json" \
  -d '{"lockId": "aB3xQ9k2LmZ"}'
```

### Cleanup lifecycle

Cleanup uses two configurable TTLs (`blobStore.reap.backstopSeconds` / `blobStore.reap.postDownloadSeconds` in Helm — see [ARCHITECTURE.md](ARCHITECTURE.md)):

- **Backstop** — scheduled once the item is irrecoverably removed from the queue (shortly after plain `dequeue`, or after `acknowledge` for a `dequeue`-with-ack item). Covers the case where the claim token is never redeemed, so the object still gets cleaned up eventually. If the lock instead expires and the item is redelivered, no backstop is scheduled (the object is still referenced by the requeued item). `deadletter` also does not schedule cleanup - the dead-lettered item still references the same object.
- **Post-download extension** — every successful `GET /object/{token}` delays the deletion period futher, but only if that's later than whatever is currently scheduled. A repeated download never shortens the window.

Deletion is handled by a background process and retried a few times on transient failure — it is not synchronous with any triggering HTTP call.

---

## Dequeue

Dequeue one or more items from the front of the queue (lowest priority first, FIFO within a priority).

```
POST /queue/{queueId}/dequeue
```

**Headers**

| Header | Default | Description |
|---|---|---|
| `require-ack` | `false` | If `true`, creates a lock instead of permanently removing the item — see [Acknowledge](#acknowledge). |
| `count` | `1` | Number of items to dequeue (`0`–`100`). |
| `ttl-seconds` | `30` | Lock TTL in seconds, only used when `require-ack: true` (`1`–`300`). |
| `allow-competing-consumers` | `false` | Allow multiple parallel locks instead of the legacy single-lock behavior. |
| `lease-id` | _(none)_ | Required when `{queueId}` is a session-scoped queue (`{originalQueueId}-session-{sessionId}`) with an active lease — see [Sessions](#sessions). Missing/wrong → `400`; a lease that has since expired → `410`. Ignored (no-op) on an ordinary queue. |

**Response — `200 OK`**

```json
{ "items": [{ "item": { "task": "send_email" }, "priority": 0, "expiryAt": 1811536000, "expiryTtlSeconds": 31536000 }] }
```

With `require-ack: true` each item also has `lockId` and `lockExpiresAt`. `expiryAt` and `expiryTtlSeconds` are the message's expiry, not the lock's; items from a dead-letter queue also carry `originalExpiryTtlSeconds`. See [Message Expiry](#message-expiry).

**Response — `204 No Content`** — queue is empty, or every item reached had expired.

**Response — `503 Service Unavailable`** — only with `DAPRMQ_DEADLETTER_ON_EXPIRY` on: expired items at the head couldn't be moved to the dead-letter queue, so nothing was dequeued. Retry.

**Response — `423 Locked`** — another lock is currently active and competing consumers aren't enabled.

**Example**

```bash
curl -X POST http://localhost:8002/queue/my-queue/dequeue \
  -H "require-ack: true" \
  -H "ttl-seconds: 60" \
  -H "count: 10"
```

---

## Acknowledge

Finalize a locked item (created via `dequeue` with `require-ack: true`), permanently removing it from the queue.

```
POST /queue/{queueId}/acknowledge
Content-Type: application/json
```

**Headers**

| Header | Default | Description |
|---|---|---|
| `lease-id` | _(none)_ | Required when `{queueId}` is a session-scoped queue with an active lease — see [Sessions](#sessions). |

**Body**

```json
{ "lockId": "aB3xQ9k2LmZ" }
```

**Response — `200 OK`**

```json
{ "success": true, "message": "Successfully acknowledged 1 item", "itemsAcknowledged": 1 }
```

**Error responses** — `404` (`LOCK_NOT_FOUND`), `410` (`LOCK_EXPIRED`), `400` (`INVALID_LOCK_ID`).

**Example**

```bash
curl -X POST http://localhost:8002/queue/my-queue/acknowledge \
  -H "Content-Type: application/json" \
  -d '{"lockId": "aB3xQ9k2LmZ"}'
```

---

## Acknowledge Batch

Settle up to 1,000 locks in one call: one request, one actor turn, one state transaction. Use it to settle what a bulk dequeue (`count` > 1) returned, instead of one acknowledge per lock: every call on a queue waits its turn on that queue's actor, so 1,000 single acks take 1,000 turns.

```
POST /queue/{queueId}/acknowledge-batch
Content-Type: application/json
```

**Headers**

| Header | Default | Description |
|---|---|---|
| `lease-id` | _(none)_ | Required when `{queueId}` is a session-scoped queue with an active lease — see [Sessions](#sessions). Checked once for the whole batch. |

**Body**

```json
{ "lockIds": ["aB3xQ9k2LmZ", "Zm8pW4r7TqN"] }
```

1 to 1,000 ids, no duplicates.

**Response — `200 OK`**

Returned whenever the request is valid, even if no lock settled. Each lock gets its own outcome, in request order; one lock failing never fails the rest.

```json
{
  "success": true,
  "message": "Acknowledged 1 of 2 locks",
  "itemsAcknowledged": 1,
  "results": [
    { "lockId": "aB3xQ9k2LmZ", "outcome": "ACKNOWLEDGED" },
    { "lockId": "Zm8pW4r7TqN", "outcome": "LOCK_EXPIRED" }
  ]
}
```

| Outcome | Meaning |
|---|---|
| `ACKNOWLEDGED` | Settled by this call |
| `LOCK_NOT_FOUND` | No such lock: never existed, or already settled (including by an earlier attempt of this same batch) |
| `LOCK_EXPIRED` | Plain queue only: the TTL passed, so the item is already returning to the queue (same rule as single acknowledge) |
| `INVALID_LOCK_ID` | Empty id |

All `ACKNOWLEDGED` locks are saved in one transaction: either all of them are settled, or the call fails and none are.

**Error responses** (whole call) — `400` (`VALIDATION_ERROR`: empty list, more than 1,000 ids, duplicates; `INVALID_LEASE_ID`), `410` (`SESSION_LEASE_EXPIRED`), `503` (`UNAVAILABLE`), `504` (`DELIVERY_UNKNOWN`).

**Safe to re-send.** After `DELIVERY_UNKNOWN`, sending the same batch again is harmless: locks the first attempt settled come back `LOCK_NOT_FOUND`, which in a retry means "already done". The SDKs retry an unknown batch acknowledge automatically and pass `LOCK_NOT_FOUND` through unchanged.

**Example**

```bash
curl -X POST http://localhost:8002/queue/my-queue/acknowledge-batch \
  -H "Content-Type: application/json" \
  -d '{"lockIds": ["aB3xQ9k2LmZ", "Zm8pW4r7TqN"]}'
```

gRPC: `AcknowledgeBatch(AcknowledgeBatchRequest { queue_id, lock_ids[], lease_id? }) → AcknowledgeBatchResponse { success, message, items_acknowledged, error_code, results[] { lock_id, outcome } }`. Whole-call errors map to `INVALID_ARGUMENT` (validation, wrong lease) and `FAILED_PRECONDITION` (lease expired).

---

## Extend Lock

Extend the TTL of an existing lock.

```
POST /queue/{queueId}/extend-lock
Content-Type: application/json
```

**Headers**

| Header | Default | Description |
|---|---|---|
| `lease-id` | _(none)_ | Required when `{queueId}` is a session-scoped queue with an active lease — see [Sessions](#sessions). |

**Body**

```json
{ "lockId": "aB3xQ9k2LmZ", "additionalTtlSeconds": 30 }
```

**Response — `200 OK`**

```json
{ "newExpiresAt": 1780000200, "lockId": "aB3xQ9k2LmZ" }
```

---

## Nack

Return a locked item to the queue for redelivery and void the lock (Azure Service Bus *Abandon*). The item goes back to the **position it was taken from**, not the tail, so it is the next item delivered and FIFO order is kept.

A nack counts as a delivery attempt. It increments the item's delivery count, and once that exceeds the server's max delivery count (`DAPRMQ_MAX_DELIVERY_COUNT`, default 10) the item is moved to `{queueId}-deadletter` instead. The response reports this as `deadLettered: true`.

```
POST /queue/{queueId}/nack
Content-Type: application/json
```

**Headers**

| Header | Default | Description |
|---|---|---|
| `lease-id` | _(none)_ | Required when `{queueId}` is a session-scoped queue with an active lease — see [Sessions](#sessions). |

**Body**

```json
{ "lockId": "aB3xQ9k2LmZ" }
```

**Response — `200 OK`**

```json
{ "success": true, "message": "Item returned to queue", "deadLettered": false, "deliveryCount": 1 }
```

Past the max delivery count:

```json
{ "success": true, "message": "Item exceeded max delivery count and was moved to dead letter queue", "deadLettered": true, "deliveryCount": 11, "dlqId": "my-queue-deadletter" }
```

**Error responses** — `404` (`LOCK_NOT_FOUND`), `410` (`LOCK_EXPIRED`, `SESSION_LEASE_EXPIRED`), `400` (`INVALID_LOCK_ID`, `INVALID_LEASE_ID`, `DLQ_ENQUEUE_FAILED`).

**Ordering on sessions.** With `prefetchCount` 1 (the default), a nacked item is the very next delivery, so session FIFO holds. With `prefetchCount` > 1, the items delivered after the nacked one are already locked and in the consumer's hands, so they are processed before the nacked item comes back, and the session is processed out of order. This matches Azure Service Bus, where abandoning a message with prefetch enabled can likewise reorder delivery. If you need strict per-session ordering and use Nack, keep `prefetchCount` at 1.

**Example**

```bash
curl -X POST http://localhost:8002/queue/my-queue/nack \
  -H "Content-Type: application/json" \
  -d '{"lockId": "aB3xQ9k2LmZ"}'
```

gRPC: `Nack(NackRequest { queue_id, lock_id, lease_id? }) → NackResponse { success, message, error_code, dead_lettered, delivery_count, dlq_id }`.

---

## Dead Letter

Move a locked item to its dead letter queue (`{queueId}-deadletter`) and void the lock.

```
POST /queue/{queueId}/deadletter
Content-Type: application/json
```

**Headers**

| Header | Default | Description |
|---|---|---|
| `lease-id` | _(none)_ | Required when `{queueId}` is a session-scoped queue with an active lease — see [Sessions](#sessions). |

**Body**

```json
{ "lockId": "aB3xQ9k2LmZ" }
```

**Response — `200 OK`**

```json
{ "success": true, "message": "Item moved to dead letter queue", "dlqId": "my-queue-deadletter" }
```

The dead letter queue is itself a normal queue — dequeue from `{queueId}-deadletter` the same way you would any other queue, with three differences:

- Its items expire after the dead-letter period (`DAPRMQ_DEADLETTER_EXPIRY_TTL_SECONDS`, 28 days by default), counted from when they were dead-lettered; each keeps the producer's time to live as `originalExpiryTtlSeconds`. See [Message Expiry](#message-expiry).
- Nothing in it can be dead-lettered again: `deadletter` on a dead-letter queue returns `400` with `errorCode: "DEADLETTER_NOT_ALLOWED"` and leaves the lock as it was.
- The max delivery count doesn't apply: a nack or a lapsed lock always returns the item to the queue.

---

## Message Expiry

Every message expires. The producer gives a time to live (`expiryTtlSeconds` on [Enqueue](#enqueue) and [Publish](#publish), the `expiry-ttl-seconds` header on [Enqueue Large Object](#enqueue-large-object), `expiry_ttl_seconds` on gRPC `EnqueueItem`); omitted, the server's default applies. The API server turns it into an absolute `expiryAt` once, when it receives the request, and the item carries both through every move: lock, nack, dead-letter and topic fan-out. Every subscriber's copy of a topic publish expires at the same moment.

- **Validation.** A time to live below the minimum or over 10 years (315,360,000 seconds) is rejected with `400` (gRPC `InvalidArgument`), not adjusted.
- **Waiting items only.** An item still in the queue past its expiry is never delivered: dequeues, consume streams and HTTP sinks skip it and remove it. An item already locked belongs to its consumer, which can acknowledge, nack, extend or dead-letter it as usual, even after it expires. Expiry is checked again whenever the item would go back into the queue (a nack, a lapsed lock or session lease): an expired item is removed instead, and that doesn't count as a delivery.
- **Removal is lazy.** There is no background sweep. Expired items take space and count towards queue depth until a dequeue reaches them.
- **What happens to a removed item.** Dropped, and logged, by default. With `DAPRMQ_DEADLETTER_ON_EXPIRY` on, it's moved to `{queueId}-deadletter` instead; if that fails, the dequeue returns `503` and the items stay for a later attempt. Items in a dead-letter queue are always dropped.
- **Delivered items** carry `expiryAt` (Unix seconds) and `expiryTtlSeconds`, and, from a dead-letter queue, `originalExpiryTtlSeconds`. On gRPC the dequeue results carry them as parallel arrays with `0` for none, and stream deliveries as optional fields.

**Configuration** (broker-wide; startup fails on an out-of-range value)

| Variable | Default | Meaning |
|---|---|---|
| `DAPRMQ_MIN_EXPIRY_TTL_SECONDS` | `600` (10 minutes) | Shortest time to live accepted. Keeps every expiry well clear of clock skew between nodes. |
| `DAPRMQ_DEFAULT_EXPIRY_TTL_SECONDS` | `31536000` (365 days) | Applied when the producer gives none. |
| `DAPRMQ_DEADLETTER_EXPIRY_TTL_SECONDS` | `2419200` (28 days) | Time to live of a dead-lettered item, from when it was dead-lettered. |
| `DAPRMQ_DEADLETTER_ON_EXPIRY` | `false` | Dead-letter expired items instead of dropping them. |
| `DAPRMQ_EXPIRY_SWEEP_BATCH_SIZE` | `200` | Most expired items one dequeue removes before it commits and the server calls again. |

---

## Scheduled Delivery

An item can be held back until a given time: `deliverAt` (ISO 8601) on [Enqueue](#enqueue) and [Publish](#publish) items, the `deliver-at` header on [Enqueue Large Object](#enqueue-large-object), `deliver_at` (`google.protobuf.Timestamp`) on gRPC `EnqueueItem`. At that time the item is enqueued (or published) as normal, at the tail of its priority, so from the queue's point of view it is an ordinary enqueue that happened later. Until then it isn't in the queue: it doesn't count towards depth, KEDA or the console, and can't be dequeued.

- **No sooner than.** An item is never delivered before its `deliverAt`, and normally within about a second after it. Delivery is in due-time order to the second per queue, session or topic; items due in the same second keep the order they were scheduled in.
- **A request with any future `deliverAt` is scheduled as a whole,** so it still commits as one. Its items with no `deliverAt`, or one in the past, are delivered about a second later rather than at once; send them in their own request to avoid that.
- **Response.** A scheduled enqueue returns `200` with `itemsEnqueued: 0`, `itemsScheduled` and `scheduleIds`, one per request item in order. A scheduled publish returns `202` with `{ "accepted": true, "scheduleIds": [...] }` and no `publishId` or `sequence`, since the topic hasn't received the items yet.
- **Success means durable.** A scheduled item is stored and a reminder armed before the response. It is removed only by delivery or cancel: if the queue keeps failing, delivery retries with back-off (5 s doubling, up to 5 minutes), never dropping it.
- **Duplicates.** Delivery is at least once. Each item is delivered with its own `idempotencyKey`, or a generated one when it has none, so a queue with dedup on (the default) never sees a duplicate; a topic subscriber that turned dedup off can. A caller's key is checked at delivery, not when scheduling.
- **Expiry** counts from `deliverAt`: a scheduled item expires `expiryTtlSeconds` after it is due, so it can't expire before it is delivered. See [Message Expiry](#message-expiry).
- There is no limit on how far ahead `deliverAt` can be.

### Cancel

```
DELETE /queue/{queueId}/scheduled/{scheduleId}
DELETE /topic/{topicId}/scheduled/{scheduleId}
```

Cancels a scheduled item before it is delivered. A `scheduleId` is opaque: send back the one you were given, URL-encoded. It names the session itself, so a session item is cancelled with only the queue id. Cancel and delivery can't overlap: once a cancel succeeds, the item is never delivered.

| HTTP Status | Meaning |
|---|---|
| `200 OK` | Cancelled: `{ "success": true }` |
| `400 Bad Request` | Malformed `scheduleId` |
| `404 Not Found` | `SCHEDULE_NOT_FOUND`: already delivered, already cancelled, or never existed |

gRPC has `rpc CancelScheduled(CancelScheduledRequest { queue_id, schedule_id })`, mapping not found to `NotFound` and a malformed id to `InvalidArgument`. Topics are HTTP-only, as for publish.

**Example**

```bash
curl -X POST http://localhost:8002/queue/my-queue/enqueue \
  -H "Content-Type: application/json" \
  -d '{"items": [{"item": {"task": "remind"}, "deliverAt": "2026-11-10T09:00:00Z"}]}'
# {"success":true,"message":"Scheduled 1 items to queue my-queue","itemsEnqueued":0,"itemsDeduplicated":0,"itemsScheduled":1,"scheduleIds":["1794301200.0.k3Jq9xZ2LmA"]}

curl -X DELETE http://localhost:8002/queue/my-queue/scheduled/1794301200.0.k3Jq9xZ2LmA
```

See [design/scheduled-delivery.md](design/scheduled-delivery.md) for how it works.

---

## Consume (gRPC stream)

A managed consume loop for a plain queue, gRPC only: `rpc Consume(stream ConsumeRequest) returns (stream ConsumeResponse)`. Instead of polling `DequeueLocked`, the client opens one stream and the server pushes locked items to it.

1. The client sends `Start { queue_id, prefetch_count, lock_ttl_seconds, allow_competing_consumers, lock_renewal, max_renewal_seconds }` first. `prefetch_count` (1-1000, default 1) is how many delivered-but-unsettled items the stream holds; `lock_ttl_seconds` is 1-300, default 30. `lock_renewal` and `max_renewal_seconds` choose which locks are renewed (see **Locks**).
2. The server sends a `Delivered { lock_id, item_json, priority, lock_expires_at, delivery_count, expiry_at, expiry_ttl_seconds, original_expiry_ttl_seconds }` frame per item. `delivery_count` counts this delivery: 1 is the first, 2 the first redelivery after a nack or a lapsed lock. The last three are optional; see [Message Expiry](#message-expiry).
3. The client settles each item with an `Ack`, `Nack` or `DeadLetter` frame carrying its `lock_id`. When settles bring the window down to half, the server dequeues more.

**Locks.** The server renews locks shortly before they expire, `min(half the remaining time, 10s)` before, as Azure Service Bus's processor does, for as long as the stream is open, so the client never calls Extend Lock. Which locks it renews depends on `lock_renewal`:

- `RENEW_DELIVERED` (the default): every delivered, unsettled item.
- `RENEW_STARTED`: only items the client has reported with a `Started { lock_ids }` frame, the way Service Bus renews only messages a handler is processing. An item never reported started runs out its lock and goes back to the queue, which counts as a delivery (its `delivery_count` goes up), and its slot in the window is refilled. So a `prefetch_count` well above what the client handles within the TTL makes items cycle until they're dead-lettered without ever being handled, as with Service Bus prefetch: keep it near the number of concurrent handlers. A started item's lock is renewed until `max_renewal_seconds` after it started (0 = no limit), Service Bus's `MaxAutoLockRenewalDuration`. A `Started` for a lock that has already lapsed gets `SettleFailed` with `LOCK_EXPIRED`.
 When the stream ends, the server nacks every item still unsettled, so each goes back to its original position straight away; if the server itself goes away, the locks lapse after `lock_ttl_seconds` as usual.

**Errors.** A rejected settle (for example `LOCK_NOT_FOUND` after a lock was lost) comes back as a `SettleFailed { lock_id, error_code, message }` frame, and the stream carries on. An `Error { error_code, message }` frame ends the stream, for example `INVALID_ARGUMENT` when the first frame isn't `Start` or `queue_id` is empty.

**Ordering.** With `prefetch_count` 1 and `allow_competing_consumers` false, items are delivered strictly in queue order. Above 1, a nacked item comes back after the items already in flight.

**Idle queues.** While the queue is empty, the server checks it every 200 ms, backing off to every 2 s; a delivery resets the wait. So on a queue that has been idle, a new item reaches the stream within 2 s, 1 s on average.

---

## HTTP Sink

Register/unregister a pull-based push delivery sink that polls the queue and forwards items to an HTTP endpoint.

### Register

```
POST /queue/{queueId}/sink/http/register
Content-Type: application/json
```

```json
{ "url": "https://example.com/webhook", "maxConcurrency": 10, "lockTtlSeconds": 30 }
```

- `url` — must be a valid absolute URI.
- `maxConcurrency` — `1`–`100`. Caps how many locked items can be in flight at once; the sink calls `DequeueLocked` with this as the concurrency limit.
- `lockTtlSeconds` — `1`–`300`. Lock TTL used for each `DequeueLocked` call the sink makes.

Registering starts polling immediately (the sink actor calls `DequeueLocked` on a reminder loop, starting at a 1s interval and backing off dynamically when the queue is empty — see [ARCHITECTURE.md](ARCHITECTURE.md)).

**Response — `200 OK`**

```json
{ "success": true, "message": "Sink registered successfully", "httpSinkActorId": "my-queue-sink" }
```

### Unregister

```
POST /queue/{queueId}/sink/http/unregister
```

Stops polling and clears sink state.

**Response — `200 OK`**

```json
{ "success": true, "message": "Sink unregistered successfully" }
```

### Delivery behavior by response status

Every poll, the sink dequeues a batch of items with `DequeueLocked` and `POST`s them as a JSON array to the registered `url`. Your endpoint's response status code determines what the sink does next:

| Your endpoint responds with | Sink behavior |
|---|---|
| `200 OK` | **Delivery confirmed.** The sink immediately calls `Acknowledge` on every item's lock in the batch, permanently removing them from the queue — including items whose payload was offloaded to an object store (see [Delivering large objects](#delivering-large-objects)). The underlying blob isn't at risk: the backstop reap TTL gives you a window to fetch it via `GET /object/{token}` before the reaper deletes it. |
| `202 Accepted` | **Deferred acknowledgement.** The sink does *not* acknowledge anything — it assumes your endpoint will call `POST /queue/{queueId}/acknowledge` itself (e.g. after async processing completes) using the `lockId` from each delivered item. If you never acknowledge, the locks expire on their own TTL and the items are automatically re-queued for redelivery. |
| Any other status (`4xx`, `5xx`, timeout, connection refused, etc.) | **Treated as a failed delivery.** The sink does nothing further for that batch — no acknowledgement, no retry from the sink itself. The locks simply run out their `lockTtlSeconds` TTL and the items reappear at the front of the queue for the next poll (by this sink or a competing consumer) to pick up. |

Practical implications:

- **Idempotency matters.** Any non-`200`/non-`202` response (including a slow response that outlives the lock TTL) results in redelivery — design your endpoint to handle receiving the same item more than once. This is about *redelivery* of an item already on the queue; if you want the *queue itself* to stop a duplicate submission from landing in the first place, see `idempotencyKey` under [Enqueue](#enqueue) instead — the two are complementary, not alternatives.
- **`202` puts you in control of the ack, but also the risk.** If your endpoint accepts the delivery (`202`) but then crashes before acknowledging, the item redelivers once the lock expires — same as a hard failure. Use `202` when your processing is genuinely async and outlives the lock TTL; use `200` when processing completes synchronously within the request.
- **No sink-side retries or backoff on failure.** A failing endpoint doesn't get hammered with retries — the next attempt only happens on the item's normal lock-expiry/redelivery cycle, which naturally throttles retry pressure.
- **Delivered payload shape** — the POST body is a JSON array, one entry per dequeued item: `{"item": ..., "priority": 0, "lockId": "...", "lockExpiresAt": 1780000123.45, "expiryAt": 1811536000, "expiryTtlSeconds": 31536000, "originalExpiryTtlSeconds": null}` (see [Message Expiry](#message-expiry)). That's everything your endpoint needs to call `acknowledge`/`extend-lock`/`deadletter` on a `202` response.

### Delivering large objects

There is no difference in behaviour when enqueuing large objects via the HTTP sink, the consumer must manually download using the `objectClaimToken` -- same as when simply using the `/Dequeue` endpoint

```json
{
  "item": { "objectClaimToken": "eyJhbGciOiJIUzI1NiIs...", "contentType": "application/pdf" },
  "priority": 0,
  "lockId": "aB3xQ9k2LmZ",
  "lockExpiresAt": 1780000123.45
}
```

Your endpoint fetches the actual bytes itself, while the lock is still active, via:

```
GET /object/{token}
```

**Example**

```bash
curl -o report.pdf http://localhost:8002/object/eyJhbGciOiJIUzI1NiIs...
```

**Response — `200 OK`** — raw object bytes, with `Content-Type` set from the value recorded at enqueue time (falls back to `application/octet-stream` if none was given).

**Error responses**:

| HTTP Status | Meaning |
|---|---|
| `400 Bad Request` | Token is malformed, tampered, or otherwise invalid |
| `410 Gone` | Token has expired |
| `404 Not Found` | Token is valid but the underlying object has already been deleted |

### Fetch the object before it's reaped

A `200 OK` response acknowledges blob-reference items the same as inline ones — the sink doesn't wait for you to download the object first. That means the underlying blob's cleanup clock (the backstop reap TTL, scheduled at `Acknowledge`) starts ticking as soon as the sink acknowledges, not when you fetch it. Download promptly via `GET /object/{token}`; a successful download extends the deletion window further (see [cleanup lifecycle](#cleanup-lifecycle)) but a very slow or never-attempted fetch risks the object having already been reaped.

If you need more processing time before committing to acknowledgement, use `202 Accepted` instead of `200 OK` — that defers the ack entirely (see the table above), giving you the full `lockTtlSeconds` window to fetch the object and call `acknowledge` yourself. `extend-lock`/`deadletter` also work against the same `lockId` in that case.

---

## Topics

Fan-out pub/sub: publishing to a topic delivers the item to every subscriber's own queue. Each subscriber gets full FIFO/lock/DLQ semantics via the existing queue API (Dequeue/DequeueLocked/Acknowledge/ExtendLock), unmodified — `Subscribe` just tells you which `queueId` was provisioned for you. See [ARCHITECTURE.md](ARCHITECTURE.md#topics-pubsub) for the fan-out design.

Push delivery is HTTP-sink only — either pass `httpSink` to `Subscribe` to register it in the same call, or register one afterwards against the returned `queueActorId` via the existing [HTTP Sink](#http-sink) endpoints.

**Topics are created on demand — there is no separate create-topic call.** `{topicId}` maps to a Dapr virtual actor: the first request against a given `{topicId}` (`Subscribe` or `Publish`) activates it automatically, initializing empty topic state if it doesn't already exist. Same behavior as `{queueId}` for the queue endpoints above - just start calling `Subscribe`/`Publish` with the id you want.

### Publish

```
POST /topic/{topicId}/publish
Content-Type: application/json
```

```json
{ "items": [{ "item": { "task": "send_email" }, "priority": 0, "idempotencyKey": "order-42-confirmation", "expiryTtlSeconds": 3600 }] }
```

`expiryTtlSeconds` is optional, as on [Enqueue](#enqueue). The expiry is stamped once at publish, so every subscriber's copy expires at the same moment however late it's relayed.

`deliverAt` is optional, as on [Enqueue](#enqueue): a publish with any future `deliverAt` reaches the topic at that time and returns `202` with `scheduleIds` instead of `publishId` and `sequence`. Cancel with `DELETE /topic/{topicId}/scheduled/{scheduleId}`. See [Scheduled Delivery](#scheduled-delivery).

Async accept — relay to subscribers happens out of band. Not a delivery receipt.

`idempotencyKey` is forwarded unchanged to every subscriber's queue, but whether it's honored is each subscriber's own choice (see `dedupEnabled` under [Subscribe](#subscribe)) — dedup is enforced independently per destination queue, never at the topic itself. This `202 Accepted` response reflects only that publishing was accepted, not any per-subscriber dedup outcome.

**Response — `202 Accepted`**

```json
{ "accepted": true, "publishId": "3f9a...", "sequence": 0 }
```

### Subscribe

```
POST /topic/{topicId}/subscribers/{subscriberId}
Content-Type: application/json
```

Registers a subscriber and provisions its queue (`{topicId}-sub-{subscriberId}`). Only receives items published after this call — not a replay log.

**Body** — optional; omit entirely for a pull-only subscription.

```json
{ "httpSink": { "url": "https://example.com/webhook", "maxConcurrency": 10, "lockTtlSeconds": 30 }, "dedupEnabled": false }
```

`httpSink` registers push delivery on the provisioned queue in the same call — same fields and validation as [HTTP Sink Register](#register), `maxConcurrency`/`lockTtlSeconds` default to `5`/`30` if omitted. If sink registration itself fails after the subscription is created (e.g. the sink actor is transiently unreachable), `Subscribe` still succeeds — the subscription is valid either way, and a sink can always be registered afterwards via `POST /queue/{queueActorId}/sink/http/register`.

`dedupEnabled` — optional, defaults to unset (queue keeps its default of dedup **enabled**). Set to `false` if this subscriber wants every delivery even when the publisher attaches an `idempotencyKey` — e.g. an audit-log consumer, or one that's already idempotent downstream and doesn't need the queue to filter anything. Applies only to this subscriber's own provisioned queue; other subscribers on the same topic are unaffected. Configuring it is best-effort — if it fails (e.g. the queue actor is transiently unreachable), `Subscribe` still succeeds with the queue's default (dedup enabled) in place, the same way a failed `httpSink` registration doesn't fail `Subscribe` either.

**Response — `201 Created`**

```json
{ "success": true, "queueActorId": "my-topic-sub-worker-1" }
```

`400 Bad Request` if `httpSink` is present but invalid (bad URL, `maxConcurrency`/`lockTtlSeconds` out of range). `409 Conflict` if `subscriberId` is already subscribed.

### Unsubscribe

```
DELETE /topic/{topicId}/subscribers/{subscriberId}
```

Removes the subscriber from future publishes. Does **not** delete the subscriber's provisioned queue or its contents.

**Response — `200 OK`** — `{ "success": true }`. `404 Not Found` if not currently subscribed.

### List Subscribers

```
GET /topic/{topicId}/subscribers
```

**Response — `200 OK`** — `{ "subscriberIds": ["worker-1", "worker-2"] }`

### Publish Status

```
GET /topic/{topicId}/publish/{publishId}
```

Observability aid for in-flight relay, not a permanent audit log — becomes `404` once the publish's items have been fully delivered and reaped from the topic's internal log.

**Response — `200 OK`**

```json
{ "complete": false, "targetSubscriberIds": ["worker-1", "worker-2"], "deliveredSubscriberIds": ["worker-1"] }
```

### Reset Circuit Breaker

```
POST /topic/{topicId}/subscribers/{subscriberId}/reset-circuit-breaker
```

A subscriber whose queue `Enqueue` fails continuously for an hour is blacklisted and stops consuming relay resources. This is the only way to bring it back — no automatic recovery. Safe to call on a healthy subscriber (no-op).

**Response — `200 OK`** — `{ "success": true }`. `404 Not Found` if `subscriberId` isn't currently subscribed.

### Circuit Breaker Status

```
GET /topic/{topicId}/subscribers/{subscriberId}/circuit-breaker
```

**Response — `200 OK`**

```json
{ "consecutiveFailures": 3, "firstFailureAt": 1780000000.0, "nextRetryAt": 1780000008.0, "blacklisted": false }
```

`404 Not Found` if the subscriber currently has no circuit breaker state (i.e. it's healthy).

---

## Sessions

Exclusive, leased ownership of an ordered sub-group within a queue (modeled on Azure Service Bus sessions). A consumer calls `Accept Session` to claim a session, then calls the existing, unmodified `dequeue`/`acknowledge`/`extend-lock`/`nack`/`deadletter` routes with `{queueId}` set to `{originalQueueId}-session-{sessionId}` and a `lease-id` header carrying the returned `leaseId` — no new routes are needed for those five. See [design/sessions.md](design/sessions.md) for the underlying actor design.

### Accept Session

Claim exclusive ownership of a session — "any available" (`sessionId` omitted) or targeted (`sessionId` provided, for sticky routing).

```
POST /queue/{queueId}/sessions/accept
Content-Type: application/json
```

**Body**

```json
{ "sessionId": null, "leaseSeconds": 30 }
```

- `sessionId` — optional. Omit for "any available" (claims the first free known session). Provide to target a specific session id.
- `leaseSeconds` — `1`–`300`, default `30`.

**Response — `200 OK`**

```json
{ "sessionId": "order-42", "leaseId": "aB3xQ9k2LmZ", "leaseExpiresAt": 1780000200.0 }
```

**Response — `204 No Content`** — any-available mode and no session is currently free (directory empty, or every known session is locked).

**Response — `404 Not Found`** — targeted mode and `sessionId` isn't a known session.

**Response — `423 Locked`** — targeted mode and the session is currently leased by another consumer.

**Response — `502 Bad Gateway`** — the claim succeeded on `SessionCoordinatorActor` but syncing the lease onto the session's own queue actor failed; safe to retry, nothing was claimed.

**Example**

```bash
curl -X POST http://localhost:8002/queue/my-queue/sessions/accept \
  -H "Content-Type: application/json" \
  -d '{"leaseSeconds": 30}'
```

### Renew Session Lease

Heartbeat to keep an already-claimed session lease alive.

```
POST /queue/{queueId}/sessions/{sessionId}/renew
Content-Type: application/json
```

**Body**

```json
{ "leaseId": "aB3xQ9k2LmZ", "additionalSeconds": 30 }
```

**Response — `200 OK`**

```json
{ "newExpiresAt": 1780000230.0 }
```

**Error responses** — `410` (`SESSION_LEASE_EXPIRED`), `400` (missing/wrong `leaseId`).

### Release Session

Explicitly give up a claimed session lease, freeing it for another consumer immediately rather than waiting out the lease TTL.

```
POST /queue/{queueId}/sessions/{sessionId}/release
Content-Type: application/json
```

**Body**

```json
{ "leaseId": "aB3xQ9k2LmZ" }
```

**Response — `200 OK`**

```json
{ "success": true }
```

Idempotent — releasing an already-released or unknown session also returns `200`. `400` on a `leaseId` that doesn't match the current holder.

### gRPC

The same three operations are also exposed as unary RPCs on the `DaprMQ` gRPC service (`AcceptSession`/`RenewSessionLease`/`ReleaseSession`, plain request/response messages, failures surfaced as `RpcException` with a mapped `StatusCode`) — see `daprmq.proto` for exact field names.

For a managed multi-item consume loop, `ConsumeSession` is a bidirectional streaming RPC: the client sends a `Start { queueId, sessionId?, leaseSeconds, prefetchCount, sessionIdleTimeoutSeconds }` frame first (`prefetchCount` defaults to 1; above 1, a `Nack` can reorder the session — see [Nack](#nack)), the server claims the session server-side and streams back one `SessionAssigned` frame followed by a `Delivered` frame per item; the client sends `Ack`/`DeadLetter`/`Nack` frames as it finishes each item (a `Nack` puts the item back at the head of the session, and the stream redelivers it). The stream's own liveness is the heartbeat — the server renews the lease on its own schedule for as long as the stream stays open, so no explicit client heartbeat traffic is needed. Closing the stream releases the session immediately. If no message arrives within `sessionIdleTimeoutSeconds` (0/unset defaults to `leaseSeconds`), the server treats the session as drained: it ends the stream with a terminal `SessionDrained` frame and releases the session (an any-available stream's release can wait up to 500ms, `DAPRMQ_SESSION_RELEASE_HANDOFF_MS`, so the consumer's next stream can release it and claim in one call) — not an error, equivalent to the stream ending cleanly. Other terminal frames are `Error` (the initial claim failed) or `SessionLost` (the lease couldn't be maintained after a successful claim).

---

## Error Codes

| HTTP Status | Meaning |
|---|---|
| `204 No Content` | Queue is empty, or (Sessions) no session currently available |
| `400 Bad Request` | Validation error (bad priority, count, lock id, session/lease id, time to live, etc.), or `DEADLETTER_NOT_ALLOWED` on a dead-letter queue |
| `404 Not Found` | Lock not found / actor not found / (Sessions) unknown session id / (Scheduled Delivery) `SCHEDULE_NOT_FOUND` |
| `410 Gone` | Lock has expired, or (Sessions) session lease has expired |
| `423 Locked` | Queue is locked by another in-flight operation, or (Sessions) session already leased |
| `502 Bad Gateway` | (Sessions) claim succeeded but syncing the lease onto the session's queue actor failed |
| `503 Service Unavailable` | The operation wasn't performed and can be retried (`Retry-After` set), for example no worker reachable, or expired items couldn't be dead-lettered |
| `500 Internal Server Error` | Unexpected server-side error |

See [ARCHITECTURE.md](ARCHITECTURE.md) for the full list of internal `ErrorCode` values (`QueueEmpty`, `Locked`, `LockNotFound`, `LockExpired`, `ValidationError`, `ActorNotFound`, `SessionNotFound`, `SessionLocked`, `SessionLeaseExpired`, `InvalidLeaseId`, `NoSessionsAvailable`, `SessionActorUnavailable`).
