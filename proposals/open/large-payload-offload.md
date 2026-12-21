# Large payloads: one storage rule, consumer-chosen delivery

**Status:** implemented (2026-12-20): phases 1 to 3 in #137 to #141, phase 5 in #144, #145, #146, #148 and #149, phase 6 in the docs PR; phase 4 was dropped. Topic publish (open question 2) followed in #153, and the transport limits (open question 6) in the transport limits PR. Builds on [binary-store-migration.md](../done/binary-store-migration.md) (implemented).

## Context

Today a payload goes to the Binary Store only when the producer chooses `POST /queue/{id}/enqueue-object`
([QueueController.cs:190](../../server/src/DaprMQ.ApiServer/Controllers/QueueController.cs#L190)). Plain
enqueue has no size threshold, so whatever the producer sends is stored inline in the segment.

That costs every queue, not only deep ones:

- **Every enqueue rewrites the whole tail segment**
  ([SegmentedQueue.cs:47](../../server/src/DaprMQ/SegmentedQueue.cs#L47)). One 5 MB item makes each of
  the next 99 enqueues to that segment write at least 5 MB to the state store.
- **The only cap is the transport.** gRPC allows 16 MB per message
  ([Program.cs:75](../../server/src/DaprMQ.ApiServer/Program.cs#L75)) and HTTP uses Kestrel's ~30 MB
  default. A 100-item segment can therefore reach hundreds of MB, past state store item limits such
  as Cosmos DB's 2 MB.
- **Large items go through the actor.** The full payload is serialized into the actor call, held in
  actor memory with the segment, and serialized again on dequeue.

There are also two gaps in the existing object path:

- **gRPC drops the claim token.** gRPC `Dequeue`, `DequeueLocked`, `Consume` and `ConsumeSession` copy
  only `ItemJson` ([DaprMQGrpcService.cs:199](../../server/src/DaprMQ.ApiServer/Services/DaprMQGrpcService.cs#L199),
  [:298](../../server/src/DaprMQ.ApiServer/Services/DaprMQGrpcService.cs#L298),
  [:1026](../../server/src/DaprMQ.ApiServer/Services/DaprMQGrpcService.cs#L1026),
  [:1387](../../server/src/DaprMQ.ApiServer/Services/DaprMQGrpcService.cs#L1387)). For an object item
  that is the internal `{"__daprmq_blob_ref__": ...}` marker
  ([BlobReferenceEnvelope.cs](../../server/src/DaprMQ.Interfaces/BlobReferenceEnvelope.cs)). The
  consumer can't fetch the payload, and the raw blob reference leaks, which
  [Models.cs:270](../../server/src/DaprMQ.Interfaces/Models.cs#L270) says must never happen.
- **A failed enqueue leaks its blob.** `enqueue-object` uploads first, then calls the actor. Reaping
  is only scheduled on dequeue or acknowledge
  ([QueueActor.cs:388](../../server/src/DaprMQ/QueueActor.cs#L388)). If the actor call fails, nothing
  ever deletes the blob, and the Binary Store has no list operation to find it later.
- **A producer can forge a blob reference.** An item counts as an envelope only because of its JSON:
  [BlobReferenceEnvelope.TryParseEnvelope](../../server/src/DaprMQ.Interfaces/BlobReferenceEnvelope.cs)
  matches any item with a string `__daprmq_blob_ref__` property, and no enqueue path rejects one. A
  producer who enqueues `{"__daprmq_blob_ref__": "<key>"}` through plain `enqueue` gets a valid claim
  token for that key on dequeue ([QueueActor.cs:1515](../../server/src/DaprMQ/QueueActor.cs#L1515)),
  so they can read any blob whose key they know. Settling the item schedules a reap for that key, so
  they can delete it too. Keys are random GUIDs, but claim tokens are signed, not encrypted, so anyone
  holding a token can read the key inside it. With no authentication on the API today there's no
  access boundary to cross yet, but the hole opens as soon as there is one.

The second gap belongs to `enqueue-object`, which this proposal removes. The third is fixed in phase
1, by never reading an item's JSON as a blob reference. Phase 2 then keeps the reference out of the
payload ([The blob reference](#the-blob-reference)). The
first is fixed in phase 2, when every buffered path returns a claim token.

## Proposal

**One way to store a payload, and the consumer chooses how to receive it.**

- **Storage rule.** A payload is bytes plus a content type. The API server stores it inline in the
  segment when it is JSON and no larger than `DAPRMQ_INLINE_MAX_BYTES`, and in the Binary Store
  otherwise. The rule is the same whichever enqueue call the producer used.
- **Delivery rule.** How the payload comes back depends on the call the consumer makes, never on how it
  was enqueued:
  - **Streaming calls** (`dequeue-stream`) always return the raw bytes.
  - **Buffered calls** (`dequeue`, `Dequeue`, `DequeueLocked`, `Consume`, `ConsumeSession`, HTTP
    sinks) return the payload inline when it is JSON and no larger than
    `DAPRMQ_INLINE_DELIVERY_MAX_BYTES`. Otherwise they return the item's metadata with a signed claim
    token, `payloadSize` and `contentType`, and the consumer fetches the payload with the token
    ([Delivery: signed claim tokens](#delivery-signed-claim-tokens)).

`QueueActor` stores and moves each item's blob reference alongside its payload. All upload, download,
read-back and claim-token signing happens in the API server (and in `HttpSinkActor` for HTTP sinks),
which gets each item's `Blob` back from the actor and knows the queue id the token carries.

### What changes first

Pre-v1, so no alias and no migration. An object item already stored in a deployment keeps the old
marker in its `ItemJson`. After phase 1 it's delivered as ordinary JSON, so its blob key is visible to
the consumer, and its blob is never reaped. Operators who care can drain or purge those queues before
upgrading.

- `POST /queue/{id}/enqueue-object` and its config are removed. `enqueue-stream` replaces it in
  phase 3.
- Nothing reads `ItemJson` for the `__daprmq_blob_ref__` marker any more: `QueueActor` signs no token
  and schedules no reap from it, `ScheduleActor` reaps nothing on cancel, and the admin console never
  treats an item as offloaded. So `QueueActor` and `ScheduleActor` lose their reaper and token
  dependencies, and `AdminReadService` its object store.
- Until phase 2, nothing creates blob references, so every item is inline and no claim token is
  issued. `Blob` is added in phase 2, with the offload that sets it, rather than as a field nothing
  sets.

Kept: `IObjectStore`, `BlobReaperActor`, the Binary Store component, `ObjectClaimToken` and
`IObjectClaimTokenIssuer`, `GET /object/{token}`, `BlobReapConfig`, and the admin and dequeue response
fields for offloaded payloads.

### The blob reference

An offloaded item's reference is a field beside its payload, never inside it:

```csharp
public record BlobRef(string Key, long Size, string ContentType);

// On EnqueueItem, QueueSegmentItem, LockState, TopicItem and ScheduledItem:
public string ItemJson { get; init; }   // empty when Blob is set
public BlobRef? Blob { get; init; }     // set only by the API server
```

- **Only the API server sets `Blob`.** Producers reach the actor through the API's own request types
  (`ApiEnqueueRequest`, the gRPC `EnqueueItem`), which have no such field. Whatever JSON a producer
  sends stays opaque payload, so a reference can't be forged on any path, now or in future.
- **The actor decides whether an item is offloaded from `Blob`,** not by parsing `ItemJson`. It signs
  tokens and schedules reaps only for items with `Blob` set.
- **Every move carries `Blob` with the item:** segments, locks, nack, lock expiry, session restore,
  dead-lettering, `ScheduleActor` and topic fan-out.
- **The admin console reads `Blob` too.** `AdminReadService` decides whether an item is offloaded,
  shows its size and content type, and downloads its payload for the console
  ([AdminReadService.cs:369](../../server/src/DaprMQ/AdminReadService.cs#L369)), all from `Blob`.
  Today it parses `ItemJson`, so the console can be pointed at any blob as well.
- **`ScheduleActor` reaps from `Blob`** when a scheduled item is cancelled
  ([ScheduleActor.Delivery.cs:186](../../server/src/DaprMQ/ScheduleActor.Delivery.cs#L186)).
- **There is no `kind`.** Delivery depends only on the consumer's call, `ContentType` and `Size`, so
  the reference doesn't need to record how the payload arrived.
- **The reference never leaves the server.** A consumer sees the payload, or a claim token for it.

### Storage: transparent offload

**Thresholds.**

| Setting | Default | Meaning |
|---|---|---|
| `DAPRMQ_INLINE_MAX_BYTES` | 64 KiB | Largest JSON payload stored inline. Larger ones go to the Binary Store. |
| `DAPRMQ_INLINE_DELIVERY_MAX_BYTES` | 4 MiB | Largest payload a buffered call returns inline. Must be at least the storage threshold. |
| `DAPRMQ_OBJECT_MAX_BYTES` | 1 GiB | Largest payload accepted by any enqueue call. |

Helm: `blobStore.inlineMaxBytes`, `blobStore.inlineDeliveryMaxBytes`, `blobStore.objectMaxBytes`.

**Enqueue** (HTTP `enqueue`, gRPC `Enqueue`, which already hold every item in memory):

1. Validate the request as today.
2. Upload each item over the threshold with content type `application/json`, set its `Blob`, and
   clear its `ItemJson`. A batch uploads at most 8 at once, and every upload finishes before
   the actor call.
3. Make the one actor call, unchanged.

The blobs are durable before the actor commits, so a 200 still means every item is stored. If an
upload fails, the server deletes the blobs already uploaded for that request and returns the upload's
error: 413 for too large, 507 when the store is full, 503 when it's unavailable. Nothing is enqueued.

**Topic publish** uploads each large payload once, under the topic's prefix, and marks its reference
`Shared`. Settling a subscriber's copy leaves a shared blob; only the deletion scheduled before the upload,
at the message's expiry plus the grace period, removes it. See [Open questions](#open-questions) 2.

### Delivery: signed claim tokens

A buffered call that doesn't return a payload inline signs a claim token for it. The token is the
existing `ObjectClaimToken`: an HMAC-signed JWT carrying the blob reference, content type and expiry,
signed with `DAPRMQ_OBJECT_CLAIM_SIGNING_KEY`. It gains the queue id, so per-queue authorization can
check it when DaprMQ has any.

The consumer fetches the payload with the token, on any API server pod:

- HTTP: `GET /object/{token}`, as today. The body is the payload, `Content-Type` is the stored
  content type, and `Content-Length` is its size.
- gRPC: `rpc GetObject(GetObjectRequest) returns (stream ObjectChunk)`, chunks of at most 64 KiB.

The server verifies the signature and expiry, then streams the blob. It never calls the actor.

- **A token can't be altered, but it can be read.** It's a signed JWT, not an encrypted one, so its
  holder can decode the blob key. That's harmless: with the reference outside the payload, knowing a
  key doesn't let anyone build an item or a token for it. Changing the token fails verification. The
  rule that a raw `BlobReference` is never exposed
  ([Models.cs:285](../../server/src/DaprMQ.Interfaces/Models.cs#L285)) means no response field carries
  one. It doesn't make the key secret.
- **Every buffered call works the same way, locked or plain.** A plain dequeue gets a token too, and
  the blob outlives the dequeue by the reap delay ([Reaping](#reaping)), so the consumer can still
  fetch it.
- **The lock isn't checked.** A fetch after the lock is lost wastes a read, but the ack still fails,
  so correctness doesn't depend on it.
- **HTTP sinks** send the token, as they do today ([HttpSinkActor.cs:172](../../server/src/DaprMQ/HttpSinkActor.cs#L172)).
  The endpoint fetches the payload with `GET /object/{token}`.

Fetching by lock id, with a read-only actor turn to find the blob and check the lock, was considered
and rejected. It costs a turn on the queue's actor for every fetch, and that actor is the per-queue
bottleneck ([per-queue-ack-aggregator.md](per-queue-ack-aggregator.md)).

**If a blob is missing on delivery or fetch,** the server logs an error and fails the call. A locked
item comes back when its lock expires, and goes to the dead-letter queue after `MaxDeliveryCount`. A
missing blob for a live item means a reaping bug, not a normal state.

### Streaming enqueue and dequeue

Required now. These calls move a payload in chunks between the client and the Binary Store, so server
memory per call depends on the chunk size, not the payload size. The cap is
`DAPRMQ_OBJECT_MAX_BYTES` (1 GiB). They are HTTP only: see [No gRPC streaming](#no-grpc-streaming).

#### HTTP

**`POST /queue/{id}/enqueue-stream`**

- The body is the payload. Metadata uses the existing headers: `content-type`, `priority`,
  `idempotency-key`, `session-id`, `prefix`, `deliver-at`, `expiry-ttl-seconds`.
- The storage rule applies. A JSON body no larger than `DAPRMQ_INLINE_MAX_BYTES` is buffered and
  stored inline. Any other body streams into `IObjectStore.UploadAsync`. The server reads up to the
  threshold plus one byte to decide which.
- `Blob.Size` is the number of bytes actually uploaded, counted while streaming, so a
  chunked upload with no `Content-Length` still gets one.

**`POST /queue/{id}/dequeue-stream`** returns one item, with the payload as the response body.

- Request: the same headers as `dequeue` (`require-ack`, `ttl-seconds`, `allow-competing-consumers`,
  `lease-id`). `count` is not accepted.
- 200 response: the body is the payload, inline or streamed from the blob. `Content-Type` is the stored
  content type, `Content-Length` is the stored size, and headers carry `priority`, `delivery-count`,
  and, in locked mode, `lock-id` and `lock-expires-at`.
- Other responses match `dequeue`: 204 empty, 423 locked, 410 lease expired, 503 and 504.

**Failure part-way through the body.** `DownloadAsync` reads the first chunk before returning
([DaprBinaryStoreObjectStore.cs:61](../../server/src/DaprMQ.ApiServer/Services/DaprBinaryStoreObjectStore.cs#L61)),
so a missing blob fails before the status line goes out. A later failure aborts the connection, and
`Content-Length` lets the client see the body was cut short. In locked mode the item comes back on lock
expiry. In plain mode it was removed before the body started, so a broken stream loses it: at-most-once,
as with plain `dequeue`, but for the length of the transfer. The docs recommend locked mode.

#### No gRPC streaming

`EnqueueStream`/`DequeueStream` were dropped (2026-12-19). The SDKs make every unary call over REST and
use gRPC only for `Consume`/`ConsumeSession`, so their `enqueueStream`/`dequeueStream` use the HTTP
endpoints. Calling the gRPC API directly isn't supported, so gRPC streaming endpoints would have no
caller. HTTP streaming is also simpler to implement in all five languages than a client-streaming
chunk protocol. gRPC `GetObject` (built in 2b) stays.

#### Consume streams: large payloads

`Consume` and `ConsumeSession` deliver many items over one stream with prefetch, automatic lock
renewal and batched acks. For a payload the delivery rule doesn't return inline,
`ConsumeDelivered` and `SessionDelivered` gain `object_claim_token`, `payload_size` and `content_type`,
and leave `item_json` empty. The SDK gives the handler a lazy stream that calls `GetObject` with the
token on first read: `GET /object/{token}`, like the SDKs' other unary calls (`GetObject` also works).

```mermaid
sequenceDiagram
    autonumber
    participant H as Handler (SDK)
    participant G as API server
    participant A as QueueActor
    participant B as Binary Store

    Note over G,A: Delivery
    G->>A: DequeueLocked (refill prefetch)
    A-->>G: item + Blob (key) + lockId
    G->>G: sign claim token {blob key, queueId, contentType, expiry}
    G-->>H: ConsumeDelivered {lockId, object_claim_token, payload_size, content_type}

    Note over H,B: Fetch, only when the handler reads the payload (any API server pod)
    H->>G: GET /object/{token}
    G->>G: verify signature and expiry
    G->>B: DownloadAsync(blob key)
    B-->>G: chunks
    G-->>H: payload bytes (streamed)

    Note over H,A: Settle (same as today)
    H->>G: Ack(lockId)
    G->>A: AcknowledgeBatch
    A->>A: schedule blob reap (BlobReapConfig delay)
```

- **The fetch is a separate call** so that each payload gets its own HTTP/2 flow control. A large
  payload streams only as fast as its handler reads, and other deliveries keep flowing on the
  `Consume` stream. Sending the payload in chunk frames on the `Consume` stream itself was rejected:
  every prefetched payload would arrive before a handler needed it, the SDK would have to hold up to
  prefetch window × payload size in memory, and one slow payload would stall the whole stream.
- **It's lazy.** A handler that settles from the metadata alone never fetches, so nothing is
  transferred for it.
- **It never calls the actor**, so the cost of a large item is one blob download, as on any other
  path.

Making consumers of large payloads call `dequeue-stream` instead of `Consume` was also rejected. A
large item at the head of the queue would stall every `Consume` consumer, or be skipped and break
FIFO, and the consumer can't know in advance what sizes producers send.

### Reaping

Unchanged. The actor schedules the reap on plain dequeue and on acknowledge, after
`BlobReapConfig`'s delay (24 hours by default). The delay must be at least the claim token TTL
(`DAPRMQ_OBJECT_CLAIM_TOKEN_TTL_SECONDS`, also 24 hours), so a token issued before settlement can
still be redeemed until it expires. Dead-letter, nack, lock expiry, session restore and scheduled
delivery carry `Blob` with the item, so the blob lives as long as the item plus the delay. See
[Open questions](#open-questions) 5.

### Orphaned blobs

A blob is orphaned when it's uploaded but never committed in an item.

| Cause | Handling |
|---|---|
| Actor returns a validation error, or `UNAVAILABLE` (not performed) | Server deletes the request's blobs. |
| Item skipped as a duplicate by idempotency key | Server deletes that item's blob. Needs per-item results: `EnqueueResponse.DeduplicatedIndexes`. |
| Upload part-way through a batch fails | Server deletes the blobs already uploaded. |
| `DELIVERY_UNKNOWN`, or the API server crashes between upload and commit | **Leaked.** The item may have been committed, so deleting is unsafe. See [Open questions](#open-questions) 3. |

Deletes go through `BlobReaperActor.ScheduleDeletion` with no delay, so a failed delete is retried.

### Not changed

- `QueueActor` segment, lock, sweep and session logic. The actor's changes are carrying `Blob` with
  each item, and per-item deduplication results.
- `ObjectClaimToken`, `GET /object/{token}` and `BlobReapConfig`, apart from the token gaining the
  queue id.
- Segment storage: state store, 100 items per segment.
- `ScheduleActor`: it forwards items, `Blob` included, unchanged.

## Limits and costs

- **Latency.** Each offloaded payload adds one upload on enqueue and one download on delivery. Inline
  payloads, the common case under 64 KiB, cost nothing extra.
- **Memory.** Buffered calls hold each payload in the API server, up to
  `DAPRMQ_INLINE_DELIVERY_MAX_BYTES` per item on delivery. Streaming calls and claim-token fetches
  avoid that.
- **Transport limits.** The delivery cap is per item. A single item always fits a gRPC message, but a
  batch dequeue (`count` > 1) of large items can still pass 16 MB, as it can today. See
  [Open questions](#open-questions) 4.
- **Ordering.** Offload happens before the actor call, so it doesn't affect FIFO order or `Sequence`.

## Tests (TDD order, per CLAUDE.md)

Each phase writes its own tests first, outside-in.

1. **Integration** (HTTP and gRPC contract):
   - Phase 1: `enqueue-object` returns 404.
   - Phase 1: an item `{"__daprmq_blob_ref__": "<key of a real blob>"}` enqueued through `enqueue`,
     gRPC `Enqueue` and topic publish comes back unchanged as ordinary JSON, with no claim token. After
     it's acknowledged, the real blob is still there.
   - No response on any path contains a blob key outside a claim token.
   - A JSON item over the storage threshold, dequeued plain, locked and through `Consume`, comes back as
     the same JSON.
   - An item over the delivery cap, dequeued plain, locked, over gRPC and through `Consume`, comes back
     with a claim token and no payload. `GET /object/{token}` and `GetObject` return its bytes.
   - A tampered or expired token is rejected.
   - `enqueue-stream` then `dequeue-stream` returns the same bytes and content type, for JSON and binary
     bodies, including chunked uploads with no `Content-Length`. A small JSON body sent to
     `enqueue-stream` comes back inline from `dequeue`.
   - A 1 GiB `enqueue-stream`/`dequeue-stream` round trip, during which neither the API server nor its
     sidecar holds the payload in memory.
   - `Consume` delivers a 20 MB item with a token, keeps delivering the items behind it, and the SDK's
     lazy stream reads it.
2. **Controller / gRPC service** (mocked actor and `IObjectStore`):
   - Items at the threshold stay inline; items one byte over are uploaded.
   - Items at the delivery cap are returned inline; items one byte over get a token.
   - A failed upload in a batch deletes the earlier blobs and doesn't call the actor.
   - An actor failure or `UNAVAILABLE` deletes the blobs; `DELIVERY_UNKNOWN` does not.
   - Deduplicated items have their blobs deleted.
   - A missing blob on locked delivery fails the call without acknowledging.
   - A token carries the queue id, and a fetch never calls the actor.
   - `dequeue-stream` sets the content type, length and lock headers, and returns 204 and 423 as
     `dequeue` does.
3. **Actor** (mocked state):
   - An item whose `ItemJson` looks like a blob reference, with no `Blob`, gets no token and schedules
     no reap.
   - `Blob` survives every move: lock, nack, lock expiry, session restore, dead-letter.
   - `EnqueueResponse.DeduplicatedIndexes` lists the skipped items.
4. **`DaprBinaryStoreObjectStore`**: `UploadAsync` reports the counted size.

## Phases

Each phase ships on its own, leaves `main` releasable, and runs `./build-and-test.sh` before merge.

1. **Remove `enqueue-object` and stop reading blob references from `ItemJson`.** Remove the endpoint,
   `DAPRMQ_OBJECT_MAX_BYTES`, their tests and docs. Remove every place that parses `ItemJson` for the
   marker ([What changes first](#what-changes-first)). Claim tokens, `GET /object/{token}` and
   `BlobReaperActor` stay. This closes the blob leak on a failed `enqueue-object` and the
   forged-reference hole. Test first: a forged reference is delivered as ordinary JSON with no token,
   and acknowledging it leaves the real blob in place.
2. **Transparent offload and claim tokens on every path.** Shipped as two PRs:
   - **2a:** `Blob` carried through every move, offload on enqueue, read-back inline on every
     delivery path, orphan handling, `DeduplicatedIndexes`, reaping from `Blob`, and deletion scheduled
     before upload (open question 3). Every payload still comes back inline, as today.
     As built: dead-lettering moves the blob's deletion to the dead-letter expiry plus 24h with
     `PostponeDeletion`, which only moves it later, so a dead-letter enqueue that fails can't shorten
     the life of a blob the original queue still holds. Settlement schedules the reap after the actor's
     turn commits, not before. Every deployment and test stack that enqueues items over
     `DAPRMQ_INLINE_MAX_BYTES` now needs the Binary Store component; the .NET SDK integration tests
     gained one.
   - **2b:** the delivery cap, claim tokens on every path, gRPC `GetObject`, the batch budget (open
     question 4), and the admin console.
     As built: `PayloadStore.DeliverAsync` applies the delivery rule for every buffered path and signs
     the token (queue id and size included); `QueueActor` no longer signs anything. HTTP items over the
     cap omit `item` and carry `objectClaimToken`, `payloadSize` and `contentType` beside the metadata.
     `GetObject` maps an expired token to `FAILED_PRECONDITION` (HTTP 410). The batch budget counts an
     item returned as a token as 512 bytes. `DAPRMQ_OBJECT_MAX_BYTES` is not enforced on buffered enqueue: no
     Binary Store size limit is configured, so its bound is the transport's (Kestrel's 30,000,000-byte
     request body default on HTTP, the 4 MB default receive limit on gRPC `Enqueue`).

   In full: `Blob` on the item, lock, topic and
   scheduled models, carried through every move; signing, reaping and the admin console read only
   `Blob`. The storage threshold on
   `enqueue`/`Enqueue`, read-back on every buffered path, the delivery cap, the queue id in the token,
   claim tokens on gRPC `Dequeue`/`DequeueLocked` and on the `Consume`/`ConsumeSession` frames (which
   fixes the gRPC gap in [Context](#context)), `GetObject`, orphan handling and `DeduplicatedIndexes`.
   No SDK changes: payloads up to the delivery cap behave as they do today.
3. **HTTP streaming.** `enqueue-stream` and `dequeue-stream`.
   As built: `DAPRMQ_OBJECT_MAX_BYTES` (default 1 GiB, Helm `blobStore.objectMaxBytes`) is enforced
   on `enqueue-stream`: a declared `Content-Length` over it gets 413 before the body is read, and the
   upload stream counts bytes and fails past it, deleting the partial blob. `enqueue-stream` raises
   Kestrel's per-request body limit to the cap. An `application/json` body up to the delivery cap is
   read into memory and parsed (400 if invalid), so a buffered dequeue never returns JSON that isn't;
   a larger one is stored unchecked. The `prefix` header is not accepted. `dequeue-stream` also sends
   `expiry-at`; `delivery-count` is only sent in locked mode, as plain dequeue items don't carry it.
   A 1 GiB round trip is covered by an integration test.
4. **gRPC streaming.** Dropped: see [No gRPC streaming](#no-grpc-streaming).
5. **SDKs.** All five get `enqueueStream`/`dequeueStream` over the HTTP endpoints, a claim-token fetch
   (`GET /object/{token}`) for buffered dequeue, and a lazy payload stream in `Consume` and
   `ConsumeSession` handlers.
6. **Docs.** [API_REFERENCE.md](../../docs/API_REFERENCE.md), [ARCHITECTURE.md](../../docs/ARCHITECTURE.md),
   Helm values, [site/index.html](../../site/index.html), and the `CLAUDE.md` Domain Knowledge (the
   storage rule, the delivery rule, and claim tokens).

## Open questions

ASB (Azure Service Bus) has no automatic offload. Premium keeps payloads up to 100 MB in the broker,
and anything larger is left to client-side claim-check libraries:
[ServiceBus.AttachmentPlugin](https://github.com/SeanFeldman/ServiceBus.AttachmentPlugin) and
[NServiceBus claim check](https://docs.particular.net/nservicebus/messaging/claimcheck/azure-blob-storage).

1. **Per-queue thresholds.** The thresholds are deployment-wide. A per-queue override would need queue
   config that the API server reads before calling the actor. ASB sets its size cap per queue, but it
   only rejects; the libraries set the offload threshold on the sender.
   - *Recommendation:* deployment-wide for now.
2. **Topic publish.** A blob shared by N subscriber queues would be reaped on the first subscriber's
   acknowledge.
   - *Recommendation:* with message expiry ([message-expiry.md](../done/message-expiry.md)), upload the
     payload once and give the blob reference a `reapAt`: the message's expiry plus a 24-hour grace period.
     `ScheduleBlobReapingIfNeeded` skips references with `reapAt`. The API server schedules the deletion
     before uploading, then publishes, so a crash at any point can't leak. Dead-lettering copies the
     blob with its own `reapAt`. The cost is one copy kept for the message's whole lifetime, a year by
     default, which is still less than today's inline copy per subscriber. A copy per subscriber
     (N uploads in `TopicActor`'s turn) and reference counting were considered and rejected.
   - *Implemented (2026-12-20):* as recommended, with a `Shared` flag on `BlobRef` in place of `reapAt`:
     the deletion is already scheduled at expiry plus grace by the upload, as for queue enqueues
     (question 3), so the queue actor only has to skip shared blobs on settlement. Dead-lettering keeps
     the one blob and postpones its deletion, which only ever moves later.
3. **Leaked blobs.** A crash or `DELIVERY_UNKNOWN` between upload and commit leaks a blob, and the
   Binary Store can't list. ASB's libraries clean up with storage lifecycle rules that delete by age.
   - *Recommendation:* every message now has an expiry, so queue enqueues can use the same pattern as
     question 2: schedule deletion at expiry plus grace before uploading. That closes the leak for
     everything, at the cost of keeping each blob until its message expires, rather than reaping it
     after settlement. Decide before phase 2 whether to apply it to queues too.
   - *Decided (2026-12-19):* before uploading, the API server schedules the blob's deletion at the
     message's expiry plus 24 hours. Settlement still schedules it as today, and because
     `BlobReaperActor.ScheduleDeletion` re-registers one reminder per blob, the later call replaces
     the earlier one. A blob whose item never commits is deleted when its message would have expired,
     and a settled blob still goes `BlobReapConfig`'s delay after settlement. Costs one reaper call per
     offloaded item.
4. **Batch size against transport limits.** A buffered dequeue with `count` > 1 can return up to
   `count` × `DAPRMQ_INLINE_DELIVERY_MAX_BYTES`. Should the server stop a batch early when the next
   item would pass a total response budget, as it does for expired-item sweeps (`ExpiredMore`)?
   - *Decided (2026-12-19):* yes. The actor stops adding items to a buffered dequeue when the next
     one would push the response past 12 MiB, and always returns at least one item. It counts inline
     `ItemJson` bytes, and a small allowance for an item returned as a claim token. The caller gets
     fewer items than it asked for, so no new flag or code is needed. 12 MiB sits under the 16 MiB
     sidecar and SDK limits (open question 6).
5. **Token lifetime and reap delay.** Both default to 24 hours, so a large blob stays in the Binary
   Store for a day after its item is settled. Shortening both (for example to 1 hour) cuts storage, but
   a consumer, or an HTTP sink endpoint, has less time to fetch after delivery.
   - *Recommendation:* keep 24 hours until storage cost shows up in practice.
6. **Revise the transport limits once offload is fully implemented.** Until then, inline items have no
   size threshold, so the limits were raised to 16 MiB to keep large inline items working (see
   `transport-limits`, measured with `TransportLimitTests` in the server and .NET SDK integration
   suites):
   - **Dapr sidecar body size:** `dapr.io/max-body-size: 16Mi` on the gateway and worker (Helm
     `dapr.maxBodySize`, default 16Mi; Dapr's own default is 4Mi). Dapr's 4Mi rejected a `QueueActor`
     saving a tail segment over 4 MiB, because every enqueue rewrites the whole segment.
   - **SDK gRPC receive size:** 16 MiB on the .NET SDK's own channel
     (`DaprMQClient.MaxReceiveMessageBytes`). gRPC's 4 MB default rejected a larger `Consume`
     delivery. Calling the gRPC API directly isn't supported, so only the SDKs need this.
   - **The other SDKs:** done in all four. Java (`DaprMQClient.MAX_RECEIVE_MESSAGE_BYTES`,
     `TransportLimitIT`), Go (`daprmq.MaxReceiveMessageBytes`,
     `TestTL01_Consume_Delivers_An_Item_At_The_Delivery_Cap`), Python (`MAX_RECEIVE_MESSAGE_BYTES`,
     `test_transport_limit.py`) and TypeScript (`MAX_RECEIVE_MESSAGE_BYTES`,
     `transportLimit.integration.test.ts`) each receive 16 MiB, with a `Consume` test for an item at
     the 4 MiB delivery cap, which passes gRPC's 4 MB default once framed.

   The "16 MB gRPC message limit" quoted elsewhere in this proposal is the API server's channel to its
   own sidecar, not a limit consumers see. Once offload caps inline items at `DAPRMQ_INLINE_MAX_BYTES`,
   recompute the largest segment save, actor response and delivery from that threshold, the delivery
   cap and the batch budget, and set both limits from the result, possibly back to the defaults.
   - *Decided (2026-12-21):* both stay at 16 MiB. The largest save is 15.25 MiB and the largest delivery
     13 MiB (table in [ARCHITECTURE.md](../../docs/ARCHITECTURE.md)), so the defaults of 4 MiB and 4 MB
     don't fit. Recomputing them showed the limits weren't being kept: the default JSON encoder made
     stored items up to six times their size, and a turn could move any number of inline items. Sizes are
     now measured as stored, `ItemJson` is written with minimal escaping, a turn moves at most 8 MiB of
     inline items, and startup refuses settings that don't fit.
7. **Done: `DequeueLocked`'s `ttlSeconds` is `lockTtlSeconds` in every SDK** (`lock_ttl_seconds` in
   Python, `LockTTL` in Go), matching the stream dequeue, so it can't be read as the message expiry
   (`expiryTtlSeconds`). Source-breaking for callers that passed it by name; the HTTP header
   (`ttl-seconds`) and the gRPC field are unchanged.