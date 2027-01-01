# Architecture Overview

Understanding how QueueActor works under the hood.

## Core Concepts

### Dapr Actors

QueueActor is built on Dapr's Virtual Actor pattern:

- **Virtual Actors**: Actors are automatically activated on first use, deactivated when idle
- **Single-Threaded**: Each actor instance processes one operation at a time (no race conditions)
- **Location Transparent**: Actors can be on any node in the cluster
- **Persistent State**: Actor state survives restarts and migrations

### Actor Identity

Each actor instance is uniquely identified by:
- **Actor Type**: `"QueueActor"`
- **Actor ID**: User-defined string (e.g., `"user-123-tasks"`, `"email-queue"`)

Example: Two queues with different IDs are completely independent:
```csharp
var queue1 = ActorProxy.Create<IQueueActor>(new ActorId("queue-1"), "QueueActor");
var queue2 = ActorProxy.Create<IQueueActor>(new ActorId("queue-2"), "QueueActor");
```

**Derived/suffixed actor IDs**: several features address a plain `QueueActor` instance under an id derived from another actor's id rather than a user-chosen one — `{id}-deadletter` (dead-letter queue), `{id}-sink` (HTTP sink), `{topicId}-sub-{subscriberId}` (topic subscriber), `{queueId}-session-{sessionId}` (session, see [design/sessions.md](design/sessions.md)). All are still ordinary `QueueActor` instances addressed like any other — the suffix is just a naming convention for predictable discovery, not a different actor type.

**`ScheduleActor`** holds scheduled items for one target actor, under the id `queue:{targetActorId}` or `topic:{topicId}`, and enqueues them on that target when due. See [Scheduled delivery](#scheduled-delivery).

## State Management

### State Store

Actor state is persisted in a Dapr state store component:

```
┌─────────────────┐
│  QueueActor   │
│  (actor-123)    │
└────────┬────────┘
         │
         │ save_state()
         ▼
┌─────────────────┐
│  State Manager  │
└────────┬────────┘
         │
         ▼
┌─────────────────┐
│  State Store    │
│  (PostgreSQL)   │
└─────────────────┘
```

### State Schema

Each actor uses a **segmented queue architecture** where priority queues are split into segments. A segment closes at 100 items or `DAPRMQ_SEGMENT_MAX_BYTES` (2 MiB) of inline items, whichever comes first; an item over that has a segment to itself:

**Segment Keys**: `queue_0_seg_0`, `queue_0_seg_1`, `queue_1_seg_0`, etc.
**Value**: JSON array of strings (max 100 JSON items per segment)

**Metadata Key**: `metadata`
**Value**: JSON object with config and queue metadata including segment pointers

Example state for actor "my-queue" with 250 items in priority 0:

```json
// queue_0_seg_0 (first segment, being dequeued from)
[
  {"task": "urgent_email", "user_id": 123},
  {"task": "critical_alert", "severity": "high"},
  ... // 98 more items
]

// queue_0_seg_1 (second segment, full)
[
  {"task": "process_data", "id": 101},
  ... // 99 more items
]

// queue_0_seg_2 (third segment, being enqueued to)
[
  {"task": "final_item", "id": 250}
]

// metadata
{
  "config": {
    "segment_size": 100,
    "buffer_segments": 1
  },
  "queues": {
    "queue_0": {
      "metadata": {
        "count": 250,
        "head_segment": 0,
        "tail_segment": 2
      }
    }
  }
}
```

**Segment Pointers**:
- `head_segment`: Segment to dequeue from (oldest items)
- `tail_segment`: Segment to enqueue to (newest items)
- `count`: Total items across all segments
- `head_offloaded_segment` (optional): First segment number in offloaded range (v4.1+)
- `tail_offloaded_segment` (optional): Last segment number in offloaded range (v4.1+)

### State Operations

**Enqueue Operation:**
1. Validate items array (1-1000 items, a non-empty payload, priority >= 0 for each)
2. Group items by priority
3. For each priority group, load metadata and get tail segment number
4. For each item in group:
   - Load tail segment (e.g., `queue_0_seg_2`) from state store
   - If the segment has no room (100 items, or 2 MiB with this item), allocate new segment (increment tail pointer)
   - Append item to tail segment
5. Update metadata (count, tail pointer) for each priority
6. Save all segments and metadata atomically with single SaveStateAsync()

**Dequeue Operation:**
1. Load metadata to determine which priorities have items
2. Sort priority keys numerically (0, 1, 2, ...)
3. For each priority in order, load head segment (e.g., `queue_0_seg_0`)
4. Dequeue single item from front of segment
5. If segment becomes empty:
   - If more segments exist: increment head pointer, don't save empty segment
   - If last segment: delete queue metadata
6. Save updated segment (if not empty) and metadata

**Benefits of Segmentation:**
- **Memory**: Load max 100 items per operation instead of entire queue
- **Network**: Serialize max 100 items instead of N items per save
- **Performance**: Dequeue becomes O(1) instead of O(N) for list slicing

### Segment Offloading (v4.1+)

**Segment Offloading** is a memory optimization that unloads "middle" closed segments from the actor's in-memory cache while keeping them in the permanent state store. This reduces active memory footprint while maintaining FIFO guarantees and performance.

**Architecture:**

```
┌─────────────────────────────────────────────────────────┐
│        Actor In-Memory Cache (StateManager)             │
├─────────────────────────────────────────────────────────┤
│  queue_0_seg_0 (head - active)        [100 items]      │
│  queue_0_seg_1 (buffer)               [100 items]      │
│  queue_0_seg_49 (tail - active)       [50 items]       │
└─────────────────────────────────────────────────────────┘
                         │
                         │ unload/load (UnloadStateAsync)
                         ▼
┌─────────────────────────────────────────────────────────┐
│    Permanent State Store (PostgreSQL, Redis, etc.)      │
├─────────────────────────────────────────────────────────┤
│  queue_0_seg_0        [100 items]  ← Always present     │
│  queue_0_seg_1        [100 items]  ← Always present     │
│  queue_0_seg_2        [100 items]  ← Unloaded from cache│
│  queue_0_seg_3        [100 items]  ← Unloaded from cache│
│  ...                                                     │
│  queue_0_seg_48       [100 items]  ← Unloaded from cache│
│  queue_0_seg_49       [50 items]   ← Always present     │
└─────────────────────────────────────────────────────────┘

Memory Usage: ~250 items instead of ~4,950 items (95% reduction)
```

**Key Insight:** Segments stay at their regular keys (`queue_{priority}_seg_{segmentNum}`). The `UnloadStateAsync()` method removes them from the actor's in-memory tracking/cache but leaves them in the permanent store. Dapr automatically loads them back when accessed via `TryGetStateAsync()`.

**When Segments Are Offloaded:**

A segment is eligible for offload when:
1. Segment is closed (any segment but the tail is)
2. `segment_num > head_segment + buffer_segments`
3. `segment_num < tail_segment`

**Configuration:**
- `buffer_segments` (default: 1): Number of full segments to keep in memory between head and offloaded segments
  - Higher values = more memory, less latency
  - Lower values = less memory, occasional load latency

**Offload Flow** (during Enqueue):
1. After successful enqueue, check if any segments are eligible
2. For each eligible segment:
   - Call `StateManager.UnloadStateAsync(segmentKey)` to unload from memory
   - Extend offloaded range (`head_offloaded_segment`/`tail_offloaded_segment`) in metadata
3. Continue (non-blocking on failure)

**Note**: Offloaded segments are always contiguous, so they're stored as a range (min/max) in metadata rather than a list, preventing unbounded metadata growth.

**Load Flow** (during Dequeue):
1. Before accessing head segment, check if any offloaded segments need loading
2. Load segments where `segment_num <= head_segment + buffer_segments`
3. For each segment to load:
   - Call `StateManager.TryGetStateAsync(segmentKey)` - Dapr hydrates from permanent store automatically
   - Shrink offloaded range (increment `head_offloaded_segment`) in metadata

**Benefits:**
- **Memory**: Reduces from O(N items) to O(buffer_segments × 100)
- **Example**: 10,000 item queue uses ~300 items in memory (97% reduction)
- **Transparent**: No API changes - offloading happens automatically
- **Simplicity**: Single state key namespace, no manual cleanup needed
- **Graceful**: Failures degrade to full memory mode (non-blocking)

**Trade-offs:**
- **Latency**: Loading segments from state store adds ~10-50ms per load
- **Frequency**: Load happens once per 100 dequeues when entering buffer zone
- **Tunable**: Increase `buffer_segments` to reduce load frequency

## Actor Lifecycle

### Activation

When an actor is first accessed, metadata is initialized automatically through the `GetMetadataAsync()` helper:

```csharp
private async Task<Dictionary<string, object>> GetMetadataAsync()
{
    var result = await StateManager.TryGetStateAsync<Dictionary<string, object>>("metadata");
    if (result.HasValue)
    {
        return result.Value;
    }

    return new Dictionary<string, object>
    {
        ["config"] = new Dictionary<string, object>
        {
            ["segment_size"] = MaxSegmentSize,
            ["buffer_segments"] = 1
        },
        ["queues"] = new Dictionary<string, object>()
    };
}
```

### Deactivation

Dapr automatically deactivates idle actors based on `actorIdleTimeout` (default: 1 hour).

When reactivated, state is loaded from state store automatically.

## Concurrency Model

### Single-Threaded Actor

Each actor instance processes one request at a time:

```
Request 1 → Enqueue()  ──▶ [Processing...] ──▶ Response
Request 2 → Dequeue()  ──▶ [Queued...]     ──▶ [Processing...] ──▶ Response
Request 3 → Enqueue()  ──▶ [Queued...]                ──▶ [Processing...] ──▶ Response
```

This eliminates race conditions - no locks needed!

### Multiple Actor Instances

Different actor IDs run in parallel:

```
Actor "queue-1" → Enqueue()  ─┬─▶ [Processing independently]
Actor "queue-2" → Dequeue()  ─┼─▶ [Processing independently]
Actor "queue-3" → Enqueue()  ─┴─▶ [Processing independently]
```

## Locks and Competing Consumers

### Locked dequeue

`DequeueLocked` (`daprmq-require-ack: true` over REST) takes items off the queue and parks each in its own lock, `{lockId}-lock`,
which holds the item itself (`LockState`, with its payload). A locked item no longer counts toward the queue's `Count`;
`ActorMetadata.LockCount` tracks how many are in flight. `Acknowledge` deletes the lock, `ExtendLock` pushes its expiry
out, and `DeadLetter` moves the item to `{queueId}-deadletter`.

### Expiry

There are no reminders or timers. Locks are swept lazily at the top of Dequeue/DequeueLocked/SetSessionLease and on
activation, found through the `locks_exp_{bucket}` index (`ActorMetadata.LockExpiryBuckets`). Each sweep reads at most
`DAPRMQ_LOCK_SWEEP_BATCH_SIZE` (default 200) lock rows, and the next one resumes where it stopped. Locks settled
since the actor activated are remembered in memory and dropped from the index without a read. An expired item is
restored to the **position it was taken from**, not the tail: every item carries a monotonic `Sequence` stamped at
enqueue, and the sweep merges reclaimed items back into the head segment in `Sequence` order. Each expiry increments the
item's `DeliveryCount`; past `MaxDeliveryCount` (`DAPRMQ_MAX_DELIVERY_COUNT`, default 10) it is dead-lettered instead.
Lock TTL is clamped to 1–300 seconds. An item whose *message* has expired (see [Message expiry](#message-expiry)) is
removed instead of restored, without counting a delivery.

### Dead-letter queues

`{queueId}-deadletter` is an ordinary `QueueActor`, recognised by its id suffix (`DeadLetterActorIdSuffix`), and it never
dead-letters: `DeadLetter` returns `DEADLETTER_NOT_ALLOWED` and leaves the lock, `MaxDeliveryCount` isn't applied (a nack
or lapse always restores the item), and its expired items are always dropped. Dead-lettering replaces an item's expiry
with the dead-letter period from that moment and keeps the producer's time to live in `OriginalExpiryTtlSeconds`.

## Message expiry

Every message expires (proposals/done/message-expiry.md). The API server validates the producer's time to live and stamps
`ExpiryAt` (Unix seconds) and `ExpiryTtlSeconds` on the `EnqueueItem` once, using `DAPRMQ_DEFAULT_EXPIRY_TTL_SECONDS` (one
year) when none is given; actors never compute either. Both are stored on the segment item and the lock, so they survive
lock, restore, nack and dead-letter, and `TopicActor` forwards them unchanged so every subscriber's copy expires together.
A null `ExpiryAt` (items planted by tests) never expires.

- **Checked while waiting, and on the way back.** Dequeue/DequeueLocked pop expired items off the head and drop them in
  the same turn and the same save. Each turn removes at most `DAPRMQ_EXPIRY_SWEEP_BATCH_SIZE` (200); if it runs out of
  budget before finding a live item it commits and returns `ExpiredMore`, and the controller, gRPC service, consume
  streams and `HttpSinkActor` call again at once. A locked item is the consumer's until it would go back into the queue:
  the lock sweep, `Nack` and a session lease lapse drop an expired item instead of restoring it.
- **Dropped or dead-lettered.** Dropped and logged by default. With `DAPRMQ_DEADLETTER_ON_EXPIRY`, a turn's expired
  items go to `{id}-deadletter` in one `Enqueue` call before the commit. If that fails, a dequeue clears the turn's
  staged state and returns `UNAVAILABLE` (nothing dequeued, retryable); the sweep and session lapse leave the locks for
  a later pass.
- **Lazy, no sweep.** Expired items count towards depth (and so KEDA) until a dequeue reaches them; a queue nobody
  dequeues from keeps them.

## Large payloads

One storage rule, and the consumer's call decides how a payload comes back ([proposal](../proposals/done/large-payload-offload.md),
[typed items](../proposals/done/typed-items.md), [API reference](API_REFERENCE.md#large-payloads)).

- **Typed items.** An item's payload is text (`Payload`) or base64 bytes (`PayloadBase64`), exactly one, with a
  `ContentType` (null in state for `application/json`). Every item record implements `ITypedPayload`; the form is never
  worked out from the content type. gRPC carries `payload` or raw `payload_raw`, stored as base64.
- **Storage rule.** The API server keeps a payload inline in the segment when its stored size (`PayloadStore.InlineSize`:
  text escaped, base64 as is) is at most `DAPRMQ_INLINE_MAX_BYTES` (64 KiB), and otherwise uploads its raw bytes to the
  Dapr Binary Store (`blobStore.storeName`) before the actor call. The item then carries a `BlobRef(Key, Size, IsText, Shared)`
  in `Blob`, with neither payload field set; `IsText` remembers the form for inline delivery. `enqueue-stream` and
  `publish-stream` follow the same rule, reading ahead at most the limit + 1 byte (nothing when `Content-Length` is over it).
  Only the API server sets `Blob`: the API's request types have no such field, so a producer can't forge a reference.
  Every move (lock, nack, lock expiry, session restore, dead-letter, `ScheduleActor`) carries `Blob` with the item. Any
  enqueue is capped at `DAPRMQ_OBJECT_MAX_BYTES` (1 GiB).
- **Delivery rule.** Streaming calls (`dequeue-stream`) return the raw bytes. Buffered calls (`dequeue`, `Dequeue`,
  `DequeueLocked`, `Consume`, `ConsumeSession`, HTTP sinks) return a payload of at most `DAPRMQ_INLINE_DELIVERY_MAX_BYTES`
  (4 MiB) inline, in the form it was sent and read back from the store if it was offloaded. Anything larger comes back
  with neither payload field and a signed claim token, `payloadSize`, `contentType` and `payloadIsText` (the form it was sent in, from `BlobRef.IsText`). A buffered dequeue stops adding items once the response would pass 12 MiB, and
  always returns at least one.
- **Claim tokens.** An HMAC-signed JWT (`DAPRMQ_OBJECT_CLAIM_SIGNING_KEY`) carrying the blob reference and queue id,
  valid for `DAPRMQ_OBJECT_CLAIM_TOKEN_TTL_SECONDS` (24 hours). Any API server pod redeems it with `GET /object/{token}`
  or gRPC `GetObject`, without an actor call and without checking the lock. It is signed, not encrypted.
- **Streaming.** `enqueue-stream` and `dequeue-stream` move the payload in chunks between the client and the Binary Store,
  so API server memory per call depends on the chunk size, not the payload size. The lock on a streamed item starts when
  the headers are sent, so reading counts against it.
- **Reaping.** Before uploading, the API server schedules the blob's deletion at the message's expiry plus 24 hours, so
  a blob whose item never commits is still deleted. Settlement (acknowledge, plain dequeue) reschedules it for
  `BlobReapConfig`'s delay (24 hours, at least the token lifetime), replacing the first reminder. `BlobReaperActor` holds
  one reminder per blob.
- **Transport limits.** Everything an actor saves or returns crosses a sidecar, which accepts bodies up to
  `dapr.io/max-body-size` (Helm `dapr.maxBodySize`, 16 MiB), and the SDKs receive up to 16 MiB. Sizes are measured as
  stored: a text `Payload` is a JSON string inside actor state, so its quotes are escaped (`PayloadConverter` writes only the
  escaping JSON needs), and a `PayloadBase64` counts its base64 length. One save or call moves at most `TurnInlineMaxBytes` (8 MiB) of inline items, whether dequeued,
  locked, restored from lapsed locks, dead-lettered or delivered from a schedule. Restoring more lapsed locks than that
  takes several saves in the same turn, newest items first so that each batch goes in front of the last. Returning an
  item behind a very large head item (over a segment's limit) also takes an extra save: the head item is first copied to
  the lower segment it moves to, which nothing refers to until the final save (`SegmentedQueue.MergeAtHeadAsync`).

  | Largest | Made of | Size |
  |---|---|---|
  | Save on enqueue | a 13 MiB request + one segment + 1 MiB for other fields | 16 MiB |
  | Save on any other turn | 8 MiB moved, or one larger item, + one segment + 1 MiB | 11 MiB, or 16 MiB for a 13 MiB item |
  | Actor response | 8 MiB of inline items, or one larger item, + 1 MiB | 9 MiB, or 14 MiB |
  | Delivery to a client | 12 MiB batch budget + 1 MiB | 13 MiB |

  The API server refuses to start when `DAPRMQ_SEGMENT_MAX_BYTES`, `DAPRMQ_INLINE_MAX_BYTES` or `DAPRMQ_INLINE_DELIVERY_MAX_BYTES` makes one of these
  too large. What a caller sends isn't bounded by these, so it is checked: an enqueue, publish or schedule whose inline
  items are over 13 MiB (`PayloadStoreConfig.RequestMaxBytes`) is refused before anything is stored (`SaveLimit`), with
  413 `PAYLOAD_TOO_LARGE` and a message, also logged, saying why and what to change. That leaves room for the segment
  rewritten with it, so the answer doesn't depend on what is queued. A request over many priorities or delivery times
  rewrites a segment for each, so those are measured too. An item accepted can always be locked, returned
  and delivered, with offload off (`DAPRMQ_INLINE_MAX_BYTES=0`) as well. See
  [Running without a Binary Store](../helm/README.md#running-without-a-binary-store).
- **Topic publish.** A large published payload is uploaded once, under the `topic_{topicId}` prefix, and its
  `BlobRef` is marked `Shared`: every subscriber's copy references the one blob. Settling a copy doesn't reschedule a
  shared blob's deletion, so it is deleted only at the message's expiry plus 24 hours, as scheduled before the upload.
  Dead-lettering only ever postpones that deletion.

## Scheduled delivery

An item with a future `deliverAt` is held outside its queue, in a `ScheduleActor` (one per target: the plain queue,
each session, or a topic), and enqueued on the target by the ordinary `Enqueue`/`Publish` path once due, at the tail
of its priority. `QueueActor` is unchanged and never sees an item before it is due, so depth, KEDA and the console
count it only then. The API server routes a request with any future `deliverAt` to the `ScheduleActor` as a whole,
and stamps its expiry from `deliverAt`.

- **Storage.** Per-second segmented lists (`sched_{second}_seg_{n}`) indexed by hour (`sched_hours`,
  `sched_hour_{hour}`), so delivery is a FIFO read in due-time order to the second.
- **Trigger.** One periodic reminder, `schedule-due`, re-registered with the next delay. A failing target is retried
  with back-off up to 5 minutes, and items are never dropped. A lost reminder is re-armed on the actor's next turn or
  activation.
- **Cancel** leaves a tombstone in place, so segments are never renumbered and a `scheduleId`
  (`{second}.{segment}.{random}[.{base64url(sessionId)}]`) stays valid until delivery.
- **At least once.** Each item is forwarded with its idempotency key or a generated `sched:` one, so the target's
  dedup drops a re-forward after a crash.

See [design/scheduled-delivery.md](design/scheduled-delivery.md).

### Single-consumer vs. competing consumers

| | Default (single consumer) | `daprmq-allow-competing-consumers: true` |
|---|---|---|
| While any lock is outstanding | further locked dequeues get `423 Locked` | each caller gets its own locks |
| Ordering | strict FIFO processing - one batch in flight at a time | FIFO hand-out, but processing order across consumers is best-effort |
| Use when | one consumer, or order of processing matters | several consumers/replicas share the queue (e.g. scaled by KEDA) |

The default doesn't mean one *item* at a time - a single call with `count: 10` takes 10 locks; it's the *next* caller
that is blocked until they're all resolved. Every SDK exposes the flag (`allowCompetingConsumers` /
`allow_competing_consumers`; see each SDK's `docs/CLIENT_SDK.md`); the gRPC `DequeueLocked` has `allow_competing_consumers`.

### MaxConcurrency (sinks only)

`DequeueLockedRequest.MaxConcurrency` caps the queue's **total** in-flight locks: a call receives at most
`MaxConcurrency - LockCount` items, and gets `MaxConcurrencyReached` (not `Locked`) at zero. It is not a public dequeue
parameter - it is set only through an HTTP sink's `maxConcurrency` (1–100), and the sink always dequeues in competing
mode, so the cap bounds how many concurrent webhook deliveries it makes. Because the cap counts every lock on the queue,
a sink sharing a queue with other consumers is throttled by their locks too.

## Scalability

### Horizontal Scaling

Actors are distributed across app instances using consistent hashing:

```
┌──────────────┐  ┌──────────────┐  ┌──────────────┐
│   App Pod 1  │  │   App Pod 2  │  │   App Pod 3  │
├──────────────┤  ├──────────────┤  ├──────────────┤
│ Actor A, D   │  │ Actor B, E   │  │ Actor C, F   │
└──────────────┘  └──────────────┘  └──────────────┘
       ▲                 ▲                 ▲
       └─────────────────┼─────────────────┘
                         │
                  ┌──────┴──────┐
                  │  Placement  │
                  │   Service   │
                  └─────────────┘
```

### Placement Service

Dapr's placement service:
- Tracks which actors are on which app instances
- Routes requests to correct instance
- Handles actor migration during scaling/failures

### Autoscaling consumers with KEDA

`DaprMQ.Operator` (Helm `operator.enabled`) implements KEDA's
[external scaler](https://keda.sh/docs/latest/scalers/external/) gRPC contract so consumer workloads scale on queue depth.

```
KEDA ──gRPC (externalscaler.proto)──▶ DaprMQ.Operator   (app-id {release}-daprmq-operator)
                                         │ Dapr service invocation
                                         ▼
                                      workers ──▶ POST /internal/queue-depth
                                         │ sidecar actor-state GET (no activation)
                                         ▼
                                      state store
```

**Why depth is read on the workers.** Dapr keys actor state by the *calling* sidecar's app-id
(`{appId}||{actorType}||{actorId}||{key}`), so a `GET /v1.0/actors/{type}/{id}/state/metadata` from any other app-id
silently returns empty (204). The read has no "hosted here" check, though, so any worker can read any queue, and it never
activates the actor - polling doesn't keep idle queues alive. The workers expose that read as an internal endpoint
(`QueueDepthEndpoint`, mapped whenever actors are registered), and the operator calls it.

**Metric.** Messages mode: ready + locked items (+ `{queueId}-deadletter` with `includeDeadLetter: "true"`), summed
across priorities. Locked items always count: they are out of the queue's `Count`, and lock expiry is swept lazily by
the next dequeue, so scaling consumers to zero over a fully locked queue would strand any lock a scaled-in pod left
behind. Sessions mode: the number of the queue's sessions holding any ready or locked items, read as one key
(`dir_summary.activeCount`) that the SessionCoordinatorActor keeps up to date from worker reports
([proposals/done/session-directory.md](../proposals/done/session-directory.md)); no session is read.

**Failure.** A failed read is gRPC `Unavailable`, never 0 - reporting 0 would scale consumers to zero during a DaprMQ
outage. Configure the ScaledObject's `fallback` for what should happen instead.

**Scaling registry.** KEDA tells a scaler a ScaledObject's name, namespace and trigger metadata, never its replica
counts. The scaler records each ScaledObject it is asked about and reports new or changed ones, plus a heartbeat once a
minute, to the workers' `POST /internal/scaling/registrations`, which writes them to a `ScalingRegistryActor` (id
`keda`, one `registrations` key). Every operator pod reports, since each sees only the ScaledObjects KEDA asks it about.
An entry not reported for an hour (its ScaledObject was deleted) is dropped. The admin console's Scaling page reads the
registry with `GET /internal/admin/scaling`, from committed state like the catalog, so its sampling never activates the
actor ([CONSOLE.md](CONSOLE.md#scaling)).

Trigger fields and a full example: [examples/keda/consumer-scaledobject.yaml](../examples/keda/consumer-scaledobject.yaml).

## Catalog

Queues are virtual actors that exist only by id, and Dapr actor state has no key enumeration, so nothing could list
them. The catalog is a registry of queues, DLQs, topics and HTTP sinks, read by the admin console
([proposals/done/admin-console.md](../proposals/done/admin-console.md)).

- **Shards.** 64 `CatalogActor` instances, `catalog-{n}`, where n is a stable FNV-1a hash of the entity id
  (`CatalogShards`). Each holds its entries in one `entries` key. It isn't segmented: nothing consumes from a head,
  sharding bounds the blob, and it's only rewritten when a shard sees a new id.

  For example, shard 28's `entries` key holds one entry for each id that hashes to 28. Its state-store key is
  `{appId}||CatalogActor||catalog-28||entries`:

  ```json
  {
    "account-changes":     { "id": "account-changes",     "kind": "Topic",      "registeredAt": "2026-10-12T09:14:03.117+00:00" },
    "billing":             { "id": "billing",             "kind": "Queue",      "registeredAt": "2026-10-12T09:14:02.481+00:00" },
    "emails":              { "id": "emails",              "kind": "Queue",      "registeredAt": "2026-10-12T09:13:58.902+00:00" },
    "orders-sink":         { "id": "orders-sink",         "kind": "Sink",       "parentId": "orders",   "registeredAt": "2026-10-12T09:15:40.226+00:00" },
    "webhooks-deadletter": { "id": "webhooks-deadletter", "kind": "DeadLetter", "parentId": "webhooks", "registeredAt": "2026-10-12T10:02:11.650+00:00" }
  }
  ```

  - **Keys are entity ids.** The map is keyed by entity id, which makes a duplicate registration a lookup rather than
    a write.
  - **Parents live in other shards.** A DLQ's or sink's parent queue is usually in a different shard (`orders` hashes
    to 44, `webhooks` to 15).
  - **Serialisation.** Properties are camelCase, `kind` is a string, and `parentId` is omitted when null.
  - **The whole map is rewritten** whenever the shard gains an id. That is why its size, about 1.6k entries per shard
    at 100k entities, matters.
- **Registration, off the actor's turn.** `QueueActor` and `TopicActor` register on every activation, and
  `HttpSinkActor` on `InitializeHttpSink`, by a non-blocking write to the worker's `CatalogRegistrar`. The registrar
  drops ids it has already sent in this process, then batches by shard, at most one call per shard per second. Nothing
  is persisted: an id whose send fails registers again on the actor's next activation.
- **Kinds.** `{id}-deadletter` registers as `DeadLetter` with its queue as `ParentId`; a sink's `ParentId` is its
  queue. Per-session actors are skipped (sessions are listed from the SessionCoordinatorActor directory), and topic
  subscriptions come from each topic's `SubscriberIds`.
- **Reads.** `GET /internal/admin/catalog?kind=&cursor=&limit=` on workers reads all shards through the actor-state API
  (never calling or activating them, as with queue depth above), merges them sorted by id and pages with the last id
  as the cursor. `limit` defaults to 100, max 1000.
- **Session-only queues.** A queue that only receives session enqueues never activates its own `QueueActor`, so its
  `SessionCoordinatorActor` (same id) registers it.
- **Eventually consistent.** A queue appears about a second after it first activates. Queues that existed before the
  catalog appear the next time they activate. There is no deregistration, because queues are never deleted.

The workers serve the console's other reads the same way, from committed state and never through the actor
(`AdminReadEndpoints` / `AdminReadService`): queue detail, ready messages (walking `queue_{p}_seg_{n}` head to tail,
including offloaded segments, which keep their key), locks (through the expiry-bucket or session lock index), sessions,
topics, and blob payloads resolved from a named message or lock. Browsing loads whole segments, so it is paged (≤ 100)
and never polled. See [proposals/done/admin-console.md](../proposals/done/admin-console.md#2-worker-read-only-admin-endpoints)
for the routes. The operator serves them to the browser as the admin console ([CONSOLE.md](CONSOLE.md)).

## Client surface

Which operations each transport serves, and which the SDKs wrap. The SDK column shows which SDKs have the
operation and the transport they call. The five SDKs (.NET, Go, Java, Python, TypeScript) are the supported clients.
The gRPC service exists for them: calling it directly isn't supported, and the proto can change without notice.

| Operation | HTTP | gRPC (`DaprMQ` service) | SDK |
|---|---|---|---|
| Enqueue | `POST /queue/{id}/enqueue` | `Enqueue` | All (HTTP) |
| Enqueue a streamed payload | `POST /queue/{id}/enqueue-stream` | – | All (HTTP) |
| Cancel a scheduled queue item | `DELETE /queue/{id}/scheduled/{scheduleId}` | `CancelScheduled` | All (HTTP) |
| Dequeue (no lock) | `POST /queue/{id}/dequeue` | `Dequeue` | – |
| Dequeue under a lock | `POST /queue/{id}/dequeue` + `daprmq-require-ack: true` | `DequeueLocked` | All (HTTP) |
| Dequeue a streamed payload | `POST /queue/{id}/dequeue-stream` | – | All (HTTP) |
| Redeem a claim token | `GET /object/{token}` | `GetObject` | All (HTTP) |
| Acknowledge | `POST /queue/{id}/acknowledge` | `Acknowledge` | All (HTTP) |
| Acknowledge a batch | `POST /queue/{id}/acknowledge-batch` | `AcknowledgeBatch` | All (HTTP) |
| Nack | `POST /queue/{id}/nack` | `Nack` | All (HTTP) |
| Extend a lock | `POST /queue/{id}/extend-lock` | `ExtendLock` | All (HTTP) |
| Dead-letter | `POST /queue/{id}/deadletter` | `DeadLetter` | All (HTTP) |
| Consume (managed stream) | – | `Consume` | All (gRPC) |
| Accept a session | `POST /queue/{id}/sessions/accept` | `AcceptSession` | All (HTTP) |
| Renew a session lease | `POST /queue/{id}/sessions/{sessionId}/renew` | `RenewSessionLease` | All (HTTP) |
| Release a session | `POST /queue/{id}/sessions/{sessionId}/release` | `ReleaseSession` | All (HTTP) |
| Consume a session (managed stream) | – | `ConsumeSession` | All (gRPC) |
| Register / unregister an HTTP sink | `POST /queue/{id}/sink/http/register`, `.../unregister` | – | – |
| Publish to a topic | `POST /topic/{id}/publish` | – | Go (HTTP) |
| Subscribe to a topic | `POST /topic/{id}/subscribers/{subscriberId}` | – | Go (HTTP) |
| Unsubscribe | `DELETE /topic/{id}/subscribers/{subscriberId}` | – | – |
| List subscribers | `GET /topic/{id}/subscribers` | – | – |
| Publish status | `GET /topic/{id}/publish/{publishId}` | – | – |
| Cancel a scheduled publish | `DELETE /topic/{id}/scheduled/{scheduleId}` | – | – |
| Subscriber circuit breaker (read / reset) | `GET .../subscribers/{subscriberId}/circuit-breaker`, `POST .../reset-circuit-breaker` | – | – |
| Readiness | `GET /health/ready`, `GET /health/operations` | `grpc.health.v1.Health` | All (`WaitForReady`, gRPC) |

Every SDK also builds a `QueueConsumer` and a `SessionQueueConsumer` on top of these calls. The `/internal/*` routes
(admin reads, queue depth, scaling registry) are for the operator and the KEDA scaler. `test-unsafe-unload` is a
test hook. Neither is part of the client API.

## Integration Patterns

### 1. Direct Actor Invocation

There are two ways to invoke actors directly: **remoting** (interface-based) and **nonremoting** (method name strings).

#### Remoting (Interface-Based)

```csharp
using Dapr.Actors.Client;
using DaprMQ.Interfaces;

var proxy = ActorProxy.Create<IQueueActor>(new ActorId("my-queue"), "QueueActor");
await proxy.Enqueue(new EnqueueRequest
{
    Items = new List<EnqueueItem>
    {
        new EnqueueItem { Payload = payloadJson, Priority = 0 }
    }
});
```

**Pros:**
- Type-safe with compile-time checking
- IntelliSense support
- Refactoring-friendly

**Cons:**
- Requires shared interface definitions
- Tight coupling between client and actor
- Recompilation needed when interfaces change

#### Nonremoting (Method Name Strings)

```csharp
using Dapr.Actors.Client;
using DaprMQ.Interfaces;  // Only for request/response models

var proxy = ActorProxy.Create(new ActorId("my-queue"), "QueueActor");
var result = await proxy.InvokeMethodAsync<EnqueueRequest, EnqueueResponse>(
    "Enqueue",
    new EnqueueRequest
    {
        Items = new List<EnqueueItem>
        {
            new EnqueueItem { Payload = payloadJson, Priority = 0 }
        }
    }
);
```

**Pros:**
- Decoupled from actor interface
- Enables cross-language scenarios
- Aligns with Dapr's HTTP-based actor protocol
- No need to share compiled interfaces

**Cons:**
- Method names are strings (typo risk - mitigated by constants)
- No IntelliSense for method names
- Generic type parameters required for type safety

**Note**: The included API server (DaprMQ.ApiServer) uses the nonremoting approach with method name constants for better maintainability

### 2. REST API

```bash
curl -X POST http://localhost:8002/queue/queue-1/enqueue
```

**Pros:**
- Language-agnostic
- Simple HTTP interface
- Easy to test with curl

**Cons:**
- HTTP overhead
- Requires API server

## Topics (Pub/Sub)

`TopicActor` adds fan-out on top of `QueueActor` delegation: publishing to a topic makes an item
available to every subscriber, and each subscriber is backed by its own independent `QueueActor`
instance - so every consumer group gets full FIFO/lock/DLQ semantics for free, with no new
queue-storage logic. Delivery is both:

- **Pull** - consumers call the existing Dequeue/DequeueLocked/Acknowledge/ExtendLock API against their
  subscriber queue, unchanged.
- **Push** - a subscription's provisioned queue can optionally have an HTTP sink
  registered on it via the existing sink endpoints, reused as-is.

**Storage model**: each published item is written once, keyed by a monotonic sequence number, in
the topic's own state (a shared item log, not a per-subscriber copy). Each subscriber owns only a
cursor into that log. Subscriber-set membership is versioned by generation rather than stamped
onto every item, so a subscription change costs one new generation snapshot, not a rewrite of
every published item.

**Relay**: a single `relay` reminder per topic (never one per subscriber) reads each eligible
subscriber's next batch and enqueues them concurrently via `Task.WhenAll`, so one slow or
unreachable subscriber cannot delay delivery to any other. A per-subscriber circuit breaker
(exponential backoff, then blacklist after a sustained failure streak) keeps a permanently-broken
subscriber from consuming relay resources; recovery is manual only, via `ResetCircuitBreaker`. A batch
stops at 100 items or `TurnInlineMaxBytes` (8 MiB) of inline items, so one call stays under the sidecar's body
limit; the rest goes on the next tick. A call that times out (`DAPRMQ_TOPIC_RELAY_TIMEOUT_MS`, default
2000) may still have committed, so it is resent from the same cursor. Each relayed item carries its
topic sequence, and the subscriber queue skips any at or below the highest it has accepted
(`RelayedThroughSequence` in its `metadata`), whatever its dedup setting
([relay-high-water-mark.md](../proposals/done/relay-high-water-mark.md)). That relies on a topic's
sequences never going back, so deleting a topic must delete its subscriber queues.

**Cleanup**: a `reap-items` reminder deletes items once every subscriber's cursor has passed them;
a per-generation `reap-generation-{id}` reminder deletes a superseded subscriber-set snapshot after
a retention window. Both are bounded by subscriber/generation count, never by total items
published.

See [design/pubsub.md](design/pubsub.md) for the full design rationale, including alternatives that
were considered and rejected.

## Failure Handling

### State Store Failures

If state store is unavailable:
- Enqueue/Dequeue operations fail and return error
- Actor state manager retries internally
- Caller receives exception after retries exhausted

### Actor Migration

When app instance fails:
1. Placement service detects failure
2. Actor is re-activated on healthy instance
3. State is loaded from state store
4. Operations continue with no data loss

If only the instance's sidecar dies, its actors move the same way, but the app still holds them in memory with their
cached state, and placement can move them back. A starting sidecar fetches `/dapr/config` before it sends any actor
call, so the app counts those fetches, and an actor from before the latest one drops its memory and activates again
before its next turn ([DaprMQActor.cs](../server/src/DaprMQ/DaprMQActor.cs)). Otherwise its stale cache would overwrite
what the other instances saved.

### Exactly-Once Semantics

Dapr actors provide **at-least-once** delivery:
- Operations may be retried on failure
- Implement idempotency in consumers if needed

## Configuration

### Actor Runtime Config

```yaml
actorIdleTimeout: "1h"        # Deactivate after 1 hour of inactivity
actorScanInterval: "30s"      # Check for idle actors every 30s
drainOngoingCallTimeout: "30s"  # Wait 30s for calls during shutdown
drainRebalancedActors: true   # Move actors gracefully during rebalance
```

### State Store Config

```yaml
type: state.postgresql
metadata:
- name: actorStateStore
  value: "true"              # Required for actor state
- name: connectionString
  value: "host=..."          # Database connection
```

### Placement Service

- Runs as separate service (not per-instance)
- Maintains consistent hash ring
- Handles actor distribution and rebalancing

## Comparison to Alternatives

### vs. Redis Queue

**QueueActor:**
- ✅ Automatic distribution across nodes
- ✅ No Redis dependency (use any Dapr state store)
- ✅ Type-safe interface
- ✅ Memory optimized (segment offloading reduces memory by 95%+)
- ❌ More overhead (actor framework)

**Redis Queue:**
- ✅ Lower overhead
- ✅ Battle-tested
- ❌ Manual distribution/sharding
- ❌ Requires Redis

### vs. Message Queue (RabbitMQ, Kafka)

**QueueActor:**
- ✅ Simpler setup
- ✅ Embedded in app (no separate broker)
- ❌ Not designed for high throughput
- ❌ Limited routing/filtering

**Message Queue:**
- ✅ High throughput
- ✅ Advanced routing
- ❌ Complex setup
- ❌ Separate infrastructure

### vs. Cloud Queues (SQS, Azure Queue)

**QueueActor:**
- ✅ Cloud-agnostic
- ✅ Run locally for dev
- ❌ Self-managed state store

**Cloud Queue:**
- ✅ Fully managed
- ✅ Proven scalability
- ❌ Cloud vendor lock-in
- ❌ Costs scale with usage

## Best Practices

1. **Use Descriptive Actor IDs**: `user-{userId}-tasks` not `queue-123`
2. **Leverage Segment Offloading**: Default configuration (buffer_segments=1) provides excellent memory savings for large queues
3. **Tune Buffer Segments**: Increase `buffer_segments` (2-5) for latency-sensitive applications
4. **Monitor State Store**: Watch state store size - all segments persist there even when unloaded from memory
5. **Dequeue Regularly**: While offloading handles large queues, regular consumption prevents unbounded growth
6. **Handle Empty Queue**: Dequeue returns empty list, not error
7. **Idempotent Consumers**: Operations may be retried on failure
8. **Use JsonSerializer**: Leverage System.Text.Json for consistent JSON serialization

## Limitations

- **Not a Full Message Broker**: No content-based routing or topic exchanges - fan-out is one topic to N subscriber queues (see [Topics](#topics-pubsub)); dead-letter queues are supported via `DeadLetter`
- **Segmented Storage**: Max 100 items per segment (hardcoded in MaxSegmentSize constant), or 2 MiB (`DAPRMQ_SEGMENT_MAX_BYTES`)
- **Memory Optimization**: With offloading enabled (v4.1+), only head, buffer, and tail segments kept in memory
- **Priority-Based Ordering**: Items are FIFO within each priority level (0 = highest priority)
- **Lazy Expiry**: Expired messages are removed only when a dequeue reaches them, so they count towards queue depth until then
- **Shared Topic Blobs Live Until Expiry**: A large published payload is stored once for all subscribers and kept until the message expires (plus 24 hours), even after every subscriber has settled it
- **No Transactions**: Enqueue/Dequeue are separate operations
- **State Store Dependency**: Requires configured Dapr state store
- **Language**: C# implementation only (.NET 10.0+)

## Further Reading

- [design/sessions.md](design/sessions.md) - Session-based ordered sub-queues (SessionCoordinatorActor, leasing, enforcement)
- [design/scheduled-delivery.md](design/scheduled-delivery.md) - Delayed delivery and cancel (ScheduleActor)
- [large-payload-offload.md](../proposals/done/large-payload-offload.md) - Large payloads: offload to the Binary Store, claim tokens, streaming
- [Dapr Actors Documentation](https://docs.dapr.io/developing-applications/building-blocks/actors/)
- [Virtual Actor Pattern (Orleans)](https://www.microsoft.com/en-us/research/project/orleans-virtual-actors/)
- [Actor Model (Wikipedia)](https://en.wikipedia.org/wiki/Actor_model)
