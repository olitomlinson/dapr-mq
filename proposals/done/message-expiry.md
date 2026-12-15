# Message expiry

**Status:** implemented, except the pubsub component (phase 3) and the shared topic blob parts, which wait on
[large-payload-offload.md](../open/large-payload-offload.md). Needed by that proposal's topic design (open question 2).

## Context

A queued item lives until a consumer takes it. DaprMQ has TTLs on locks, session leases, idempotency
markers and claim tokens, but not on messages
([QueueActor.cs:78](../../server/src/DaprMQ/QueueActor.cs#L78) holds only `ItemJson`, `Sequence` and
`DeliveryCount`). That has two costs:

- **Producers can't say "worthless after X".** A price quote, a one-time code, or a notification that
  is stale after an hour sits in the queue, and is delivered, however late it is.
- **Nothing bounds how long a payload must be kept.** Large-payload offload needs that to share one
  blob between topic subscribers: if every subscriber's copy expires at the same moment, the blob can
  be deleted then, with no reference counting.

This proposal gives every message an expiry: the producer's time to live, or a broker-wide default
of one year when the producer doesn't set one.

## Proposal

The producer gives a time to live in seconds. The API server turns it into an absolute expiry time
once, when it receives the request: from now, or from `deliverAt` for a scheduled message (see
[Absolute expiry, stamped once](#absolute-expiry-stamped-once)). The expiry travels with the item
through every move: lock, restore, nack, dead-letter, topic fan-out and scheduled delivery. An item
past its expiry is never delivered. It is removed lazily, when a dequeue or sweep reaches it, as lock
expiry is today.

### API

| Transport | Field |
|---|---|
| HTTP `enqueue` | `expiryTtlSeconds` per item (beside `priority`, `idempotencyKey`, `sessionId`) |
| HTTP `enqueue-object` / `enqueue-stream` | `expiry-ttl-seconds` header |
| HTTP topic `publish` | `expiryTtlSeconds` per item |
| gRPC | `optional int32 expiry_ttl_seconds` on `EnqueueItem` (see below for the field number) |
| Dapr pubsub (`pubsub.daprmq`) | Dapr's standard `ttlInSeconds` publish metadata, mapped to `expiryTtlSeconds` |

- **Default:** omitted means the broker default, `DAPRMQ_DEFAULT_EXPIRY_TTL_SECONDS` (default
  31,536,000, which is 365 days). A per-queue or per-topic default can come later. Every message gets
  an expiry; there is no "never expires".
- **Validation (controller):** an integer from a broker-wide minimum up to 10 years (315,360,000
  seconds); anything outside that is rejected with 400 / `InvalidArgument`, not adjusted. The
  minimum is `DAPRMQ_MIN_EXPIRY_TTL_SECONDS`, default 600 (10 minutes). Clock skew between the node
  that stamps the expiry and the one that checks it is seconds at most, so a time to live shorter
  than a few minutes could expire, or nearly, from skew alone; the minimum keeps every time to live
  well clear of that. At startup, the minimum must be at least 1 and no more than 10 years, and
  `DAPRMQ_DEFAULT_EXPIRY_TTL_SECONDS` and `DAPRMQ_DEADLETTER_EXPIRY_TTL_SECONDS` must both lie between
  the minimum and 10 years, or startup fails.
- **Delivered items** gain `expiryAt` (Unix seconds) and `expiryTtlSeconds` on every dequeue
  response, consume delivery and HTTP sink post, so a consumer can tell how stale an item is. Items
  from a dead-letter queue also carry `originalExpiryTtlSeconds` (see
  [Dead-letter queue](#dead-letter-queue)).

**gRPC field numbers.** `EnqueueItem` uses fields 1 to 4 today, and
[scheduled-delivery.md](../open/scheduled-delivery.md) also adds a field to it (`deliver_at`). Whichever of
the two lands first takes field 5 and the other takes 6; both proposals say so. The delivered-item
messages gain new fields after their current last field:

| Message | New fields |
|---|---|
| `DequeueSuccess` (parallel arrays, last field 2) | `repeated double expiry_at = 3`, `repeated int32 expiry_ttl_seconds = 4`, `repeated int32 original_expiry_ttl_seconds = 5` |
| `DequeueLockedSuccess` (parallel arrays, last field 4) | `repeated double expiry_at = 5`, `repeated int32 expiry_ttl_seconds = 6`, `repeated int32 original_expiry_ttl_seconds = 7` |
| `ConsumeDelivered` (last field 5) | `optional double expiry_at = 6`, `optional int32 expiry_ttl_seconds = 7`, `optional int32 original_expiry_ttl_seconds = 8` |
| `SessionDelivered` (last field 4) | `optional double expiry_at = 5`, `optional int32 expiry_ttl_seconds = 6`, `optional int32 original_expiry_ttl_seconds = 7` |

The parallel arrays can't hold a missing value, so there 0 means "none" (an item with no expiry, or
one that was never dead-lettered). The singular messages use `optional`. Numbers are checked against
the proto when each proposal is implemented, in case another change claims them first.

**HTTP sink post.** Each element of the JSON array the sink posts gains `expiryAt`, `expiryTtlSeconds`
and, from a dead-letter queue, `originalExpiryTtlSeconds`, beside the existing `item`, `priority`,
`lockId` and `lockExpiresAt` ([HttpSinkActor.cs](../../server/src/DaprMQ/HttpSinkActor.cs)). They are
body fields, not headers, because one post carries many items.

**Every message-expiry name contains "expiry"** (`expiryTtlSeconds`, `expiryAt`, `ExpiryTtlSeconds`,
`ExpiryAt`, `expiry-ttl-seconds`, `DAPRMQ_*_EXPIRY_TTL_SECONDS`), so none can be mistaken for a lock's
TTL: the `ttl-seconds` dequeue header, `DequeueLockedRequest.TtlSeconds`, or `LockState.ExpiresAt`.

### Absolute expiry, stamped once

`EnqueueItem` gains `ExpiryTtlSeconds` and `ExpiryAt` (Unix seconds). The API server sets
`ExpiryTtlSeconds` to the producer's time to live, or the broker default when the producer gave
none, and computes `ExpiryAt` as *now + `ExpiryTtlSeconds`*, or *`deliverAt` + `ExpiryTtlSeconds`*
for a scheduled message. Actors never compute either or apply the
default. Both travel together: `ExpiryAt` is what is enforced, and `ExpiryTtlSeconds` keeps the
intended lifetime, so diagnostics can say both how long and until when, and an expiry can be
recomputed later (for example from the actual enqueue time, as Azure Service Bus does). **A
recomputed expiry may never move later than the item's `reapAt`,** if it has one: a shared topic
blob's deletion is fixed at publish from the original `ExpiryAt` (see
[Offloaded payloads](#offloaded-payloads)), so a later expiry would outlive its blob.

- **Topic fan-out shares one expiry.** `TopicActor` passes the item's `ExpiryAt` and
  `ExpiryTtlSeconds` to every subscriber's `Enqueue` unchanged. A subscriber reached late, after
  retries or a tripped circuit breaker, still gets the publish-time expiry, so every copy expires at
  the same moment. This is what the shared topic blob depends on.
- **Scheduled delivery** (proposed on `feature/scheduled-delivery`): `ExpiryAt` is *deliverAt +
  `ExpiryTtlSeconds`*, so a message can't expire before it is due. `ScheduleActor` stores the whole
  enqueue item and forwards both fields unchanged.
- **Clock skew:** the API server's clock sets the expiry and an actor's clock checks it. Skew between
  nodes is seconds at most, which is noise against the 10-minute minimum time to live. Anything that
  deletes data at expiry (the blob reaper) adds a grace period; see
  [Offloaded payloads](#offloaded-payloads).

### Storage

`QueueSegmentItem` and `LockState` gain `ExpiryAt` and `ExpiryTtlSeconds`, and
`OriginalExpiryTtlSeconds` for dead-lettered items (see [Dead-letter queue](#dead-letter-queue)).
`LockState` already has `ExpiresAt` for the lock itself; the "expiry" names keep them apart. Every
item enqueued through the API server has `ExpiryAt` and `ExpiryTtlSeconds`. The fields stay nullable,
and a null `ExpiryAt` means "never expires", only so that items already queued, and state planted by
tests, keep working. No migration (pre-v1).

### Where expiry is checked

Expiry applies to items **waiting in the queue**. Once an item is locked, the consumer holds it and
can acknowledge, extend, nack or dead-letter it normally, even past expiry, as Azure Service Bus
(ASB) does. Expiry is checked again whenever the item would go back into the queue.

| Path | Behaviour |
|---|---|
| `Dequeue` / `DequeueLocked` (and everything built on them: consume streams, HTTP sink) | While popping the head, an expired item is removed and the pop continues. |
| Lock expiry sweep ([QueueActor.cs:671](../../server/src/DaprMQ/QueueActor.cs#L671)) | An expired item is removed instead of restored. |
| `Nack` | An expired item is removed instead of restored. |
| Session lease lapse ([QueueActor.cs:837](../../server/src/DaprMQ/QueueActor.cs#L837)) | Expired items are removed instead of bulk-restored to the front. |
| `Acknowledge`, `ExtendLock`, `DeadLetter` | Unchanged. The consumer holds the item. |

Removal happens in the same actor turn as the dequeue, staged and saved with the turn's one
`SaveStateAsync`. An expired item doesn't count towards `MaxDeliveryCount`.

**Bounded work per turn.** A long run of expired items at the head could make one dequeue walk
thousands of items. Each turn removes at most `ExpirySweepBatchSize` expired items, set by
`DAPRMQ_EXPIRY_SWEEP_BATCH_SIZE` (default 200). It is its own setting rather than the lock sweep's
`DAPRMQ_LOCK_SWEEP_BATCH_SIZE`, so message expiry isn't tuned by a lock setting. If it reaches that
limit without finding a live item, it commits what it removed and returns a new `ExpiredMore` flag
with no items. The controller, gRPC service and consume loop call again straight away, each call a
new atomic turn, and the client sees an ordinary dequeue. `HttpSinkActor` calls `DequeueLocked`
itself rather than through those, so its poll does the same: on `ExpiredMore` it calls again within
the same reminder turn instead of treating the result as empty and waiting for its next poll. An
empty or locked result never sets the flag.

**What happens to a removed item.** A broker-wide setting decides,
`DAPRMQ_DEADLETTER_ON_EXPIRY` (default `false`, as ASB's `EnableDeadLetteringOnMessageExpiration`).
A per-queue override can come later.

- **Off (default):** the item is dropped, and the actor logs the count at Information level.
- **On:** the item is dead-lettered. Every expired item a turn removes goes to `{id}-deadletter` in
  one `Enqueue` call, made before the local commit, as dead-lettering does today
  ([QueueActor.cs:991](../../server/src/DaprMQ/QueueActor.cs#L991)). A failure leaves the items in
  place for the next turn, so an item may be dead-lettered twice but never lost. Each gets the
  dead-letter expiry described below, and a shared topic blob is copied as described there.
- **Never from a dead-letter queue.** An expired item in a dead-letter queue is always dropped,
  whatever the setting. See [Dead-letter queues never dead-letter](#dead-letter-queues-never-dead-letter).
- The same rule applies on every path in the table above: dequeue, lock sweep, nack and session lease
  lapse.

### Dead-letter queue

Dead-lettered items expire after a broker-wide period, `DAPRMQ_DEADLETTER_EXPIRY_TTL_SECONDS` (default
2,419,200, which is 28 days). A per-queue or per-topic override can come later.

- **Every dead-lettered item gets the same rule:** its `ExpiryAt` becomes *dead-letter time +
  28 days* and its `ExpiryTtlSeconds` the dead-letter period, replacing its original expiry, so the
  two fields always agree. That includes items dead-lettered because they expired.
- **The producer's time to live is kept** in a third field, `OriginalExpiryTtlSeconds`, set only when
  an item is dead-lettered (null on every other item, and null if the item had no expiry). Delivered
  items from a dead-letter queue carry it as `originalExpiryTtlSeconds`, and the admin console shows
  it, so the producer's intended lifetime isn't lost when the dead-letter period replaces it.
- **ASB differs.** It applies no time to live in the dead-letter queue and never cleans it up on its
  own ([docs](https://learn.microsoft.com/azure/service-bus-messaging/service-bus-dead-letter-queues)).
  A bounded default is deliberate, so dead-letter queues don't grow forever.
- The admin console shows the expiry on dead-lettered items.

**Shared topic blobs are copied on dead-letter.** The original blob is shared with other subscribers
and is deleted at its own `reapAt`, so the dead-lettered item gets its own copy:

1. Schedule the copy's deletion at the item's new expiry plus the grace period.
2. Copy the blob: `DownloadAsync` piped into `UploadAsync`, streamed, never buffered whole. The
   Binary Store has no copy operation.
3. Enqueue the item to the dead-letter queue, with an envelope pointing at the copy and `reapAt` set
   to the copy's deletion time.
4. Commit locally, as dead-lettering does today
   ([QueueActor.cs:991](../../server/src/DaprMQ/QueueActor.cs#L991)).

A crash at any step leaves at most a copy whose deletion is already scheduled, so nothing leaks. The
original blob is left alone and is deleted on its own schedule.

- **The copy runs inside the queue actor's turn,** in an explicit `DeadLetter`, a nack past
  `MaxDeliveryCount`, or a lock sweep. A large copy blocks that queue for its duration. Dead-lettering
  is rare, so this is accepted.
- **If the original blob is already gone,** which needs a consumer to hold the item more than 24
  hours past its expiry (see [Offloaded payloads](#offloaded-payloads)), the item is dead-lettered
  without its payload: the envelope is kept with a `PAYLOAD_EXPIRED` marker, so the dead-letter queue
  still shows what was lost.

### Dead-letter queues never dead-letter

An item in a dead-letter queue can't move to another dead-letter queue under any circumstances. Today
a dead-letter queue is an ordinary `QueueActor` whose id ends in `-deadletter`
([QueueActor.cs:192](../../server/src/DaprMQ/QueueActor.cs#L192)). Three paths can therefore create
`{id}-deadletter-deadletter`, and expiry would add a fourth. ASB doesn't allow dead-lettering from a
dead-letter queue either.

A `QueueActor` whose id ends in `DeadLetterActorIdSuffix` handles each path as follows. This includes
a session queue's dead-letter queue, `{queueId}-session-{sessionId}-deadletter`.

| Path | In a dead-letter queue |
|---|---|
| Expiry | The item is dropped, whatever `DAPRMQ_DEADLETTER_ON_EXPIRY` says. |
| Explicit `DeadLetter` (HTTP, gRPC, consume stream frame) | Rejected with a new error code, `DEADLETTER_NOT_ALLOWED`: HTTP 400, gRPC `FailedPrecondition`, a `ConsumeSettleFailed` frame on a consume stream. The lock is left as it was. |
| Lock sweep or nack past `MaxDeliveryCount` | The item is restored to its position as usual, and `MaxDeliveryCount` isn't applied. It still expires after 28 days. |

Dropping on `MaxDeliveryCount` was rejected: it would silently lose an item that someone is still
trying to process. Without the cap a poison item can be redelivered repeatedly, but only until its
28-day expiry.

### Offloaded payloads

How expiry interacts with [large-payload offload](../open/large-payload-offload.md):

- **Consumer-owned blobs** (plain queues, no `reapAt`): dropping an expired item schedules its blob's
  reap, the same as a plain dequeue does today. Otherwise the blob would leak.
- **Shared topic blobs** (`reapAt` on the envelope): `reapAt` is the message's expiry plus a grace
  period, `DAPRMQ_BLOB_EXPIRY_GRACE_SECONDS` (default 86,400, which is 24 hours). It covers clock skew,
  a consumer still working on a locked item after it expires, and a claim token redeemed late.
  Dropping an expired item schedules nothing; the blob's deletion was scheduled at publish.
- **Locks aren't capped at `reapAt`.** A consumer can extend a lock, and consume streams renew locks
  for as long as the stream is open, so an item can be held past `reapAt`. Most times to live are
  long, so an item still being worked on 24 hours after it expires is an
  [accepted risk](#accepted-risks).
- **Claim tokens** for an item with an expiry are issued to expire no later than `reapAt`, so a token
  never outlives its blob.
- **Every topic publish has an expiry,** because of the broker default, so every topic publish over
  the offload threshold can use a shared blob.
- **A shared blob is kept until its message expires,** even if every subscriber finished in seconds.
  With the one-year default, that's a year of blob storage per large topic message, an
  [accepted risk](#accepted-risks). A producer that wants the blob deleted sooner sets a shorter time
  to live.
- **Dead-letter on expiry copies the blob late.** An expired item is only dead-lettered when a dequeue
  reaches it. If that's more than 24 hours after it expired, the shared blob is gone and the item is
  dead-lettered with `PAYLOAD_EXPIRED`. This is an [accepted risk](#accepted-risks).

### Queue depth

`QueueMetadata.Count`, and so queue depth, the admin console and KEDA, includes expired items until a
dequeue reaches them. A queue whose items have all expired reports a depth until a consumer drains
it. KEDA scaling up a consumer for that is what clears them. The admin console marks expired items
in its message view.

**Decision: no background sweep.** Expiry is enforced only when a dequeue reaches an item, and
expired items count towards depth until then.
- **Depth corrects itself.** Under KEDA, a depth made of expired items scales up a consumer, and its
  first dequeue removes them. The cost is one wasted scale-up.
- **Storage is the only lasting cost,** and only for a queue nobody dequeues from again. Lock expiry
  makes the same trade-off.
- **There's no good trigger for a sweep.** Dapr deactivating an idle actor is the obvious signal,
  but `OnDeactivateAsync` isn't a reliable place to do work and save state. A reminder armed at
  enqueue for the earliest expiry would put scheduler load on every queue that uses a time to live,
  which is what lazy lock expiry was designed to avoid.

### Not changed

- Segment layout, `Sequence`, FIFO order and priority order. Expiry never reorders.
- Idempotency markers keep their own TTL.
- Session leases and lock TTLs.

## Limits and costs

- **Lazy removal.** Expired items take state store space until a dequeue reaches them. A queue nobody
  dequeues from never frees them. That matches lock expiry, which is also swept only on access; see
  [Queue depth](#queue-depth) for why there is no background sweep.
- **Per-item cost:** two nullable numbers (`ExpiryAt`, `ExpiryTtlSeconds`) in each segment item and
  lock, and a third (`OriginalExpiryTtlSeconds`) on dead-lettered items.
- **Behaviour change:** messages that today never expire will expire after a year by default.
- **Shared topic blob storage** lasts for the message's full time to live plus 24 hours, a year by
  default, regardless of how fast subscribers consume.
- **A deep run of expired items** costs one extra actor call per `ExpirySweepBatchSize` items removed.

## Tests (TDD order, per CLAUDE.md)

1. **Integration** (HTTP and gRPC):
   - An item enqueued with a short time to live (the test stack sets `DAPRMQ_MIN_EXPIRY_TTL_SECONDS`
     to 1), dequeued after it expires: 204 empty.
   - An item locked before expiry can be acknowledged after it.
   - A topic publish with a time to live reaches every subscriber with the same `expiryAt`.
   - Dequeued items carry `expiryAt` and `expiryTtlSeconds`; items dequeued from a dead-letter queue
     also carry `originalExpiryTtlSeconds`.
2. **Controller / gRPC service** (mocked actor):
   - `expiryTtlSeconds` below `DAPRMQ_MIN_EXPIRY_TTL_SECONDS` (default 600), negative, or over 10
     years: 400 / `InvalidArgument`. Exactly the minimum, and exactly 10 years, are accepted.
   - `ExpiryAt` and `ExpiryTtlSeconds` are stamped from the controller's clock; an omitted time to
     live uses `DAPRMQ_DEFAULT_EXPIRY_TTL_SECONDS`.
   - Startup fails if the minimum is below 1 or over 10 years, or if the default or dead-letter time
     to live is below the minimum or over 10 years.
   - An `ExpiredMore` result is retried until items, empty or locked come back.
   - `HttpSinkActor`'s poll retries `ExpiredMore` within the same turn, and posts the items it then
     finds; it doesn't fall back to its idle polling interval.
   - The HTTP sink post carries `expiryAt` and `expiryTtlSeconds` on each item.
   - `DEADLETTER_NOT_ALLOWED` maps to HTTP 400 and gRPC `FailedPrecondition`.
3. **Actor** (mocked state):
   - Dequeue skips and removes expired items at the head, in one save.
   - Removes at most `ExpirySweepBatchSize` expired items, then returns `ExpiredMore`.
   - Lock sweep, nack and session lease lapse drop expired items instead of restoring them.
   - An expired item doesn't increase `DeliveryCount`.
   - With `DAPRMQ_DEADLETTER_ON_EXPIRY` off, expired items are dropped; on, they are dead-lettered in
     one call per turn, before the local commit, and a failed call leaves them in place.
   - An expired item in a dead-letter queue is dropped even with the setting on.
   - In a dead-letter queue, `DeadLetter` returns `DEADLETTER_NOT_ALLOWED` and leaves the lock; a lock
     sweep or nack past `MaxDeliveryCount` restores the item instead of dead-lettering it. Also for a
     session queue's dead-letter queue.
   - No path ever enqueues to an id ending `-deadletter-deadletter`.
   - Dead-lettering sets `ExpiryAt` to dead-letter time + `DAPRMQ_DEADLETTER_EXPIRY_TTL_SECONDS`, and
     `ExpiryTtlSeconds` to that period, with or without an original expiry.
   - Dead-lettering copies the item's `ExpiryTtlSeconds` into `OriginalExpiryTtlSeconds` (null if it
     had none); items that were never dead-lettered have it null.
   - Dead-lettering a shared-blob item schedules the copy's deletion, then copies, then enqueues to
     the dead-letter queue, in that order; the original blob's schedule is untouched.
   - Dead-lettering a shared-blob item whose blob is gone records `PAYLOAD_EXPIRED`.
   - An item with a null `ExpiryAt` never expires.
4. **TopicActor:** fan-out passes the publish's `ExpiryAt` and `ExpiryTtlSeconds` to every subscriber
   unchanged.

## Phases

1. **Server:** models, actor checks, REST, gRPC, topic fan-out.
2. **SDKs:** all five expose a time to live on enqueue and publish, and `expiryAt`,
   `expiryTtlSeconds` and `originalExpiryTtlSeconds` on delivered items.
3. **Pubsub component:** map `ttlInSeconds` to `expiryTtlSeconds`, and declare
   `pubsub.FeatureMessageTTL` in the component's `Features()`. Without that declaration the Dapr
   runtime handles the time to live itself: `ApplyMetadata` stamps an `expiration` on the CloudEvent
   ([components-contrib `pubsub/envelope.go`](https://github.com/dapr/components-contrib/blob/main/pubsub/envelope.go))
   and the runtime drops the event on delivery once it has passed (`HasExpired`, in dapr
   `pkg/runtime/subscription`). Expiry would then be applied twice, once by Dapr on the CloudEvent and
   once by DaprMQ. A `ttlInSeconds` below `DAPRMQ_MIN_EXPIRY_TTL_SECONDS` fails the publish with the
   API's 400, which the component returns as a publish error.
4. **Docs:** [API_REFERENCE.md](../../docs/API_REFERENCE.md), [ARCHITECTURE.md](../../docs/ARCHITECTURE.md),
   and a line in `CLAUDE.md` Domain Knowledge.

## Decisions

1. **Dead-letter on expiry:** a broker-wide setting, `DAPRMQ_DEADLETTER_ON_EXPIRY`, off by default as
   in ASB. Per-queue overrides later.
2. **Default time to live:** a broker-wide default of one year,
   `DAPRMQ_DEFAULT_EXPIRY_TTL_SECONDS`, overridable per message up to 10 years. Per-queue and
   per-topic defaults later.
3. **Dead-lettered items expire** after `DAPRMQ_DEADLETTER_EXPIRY_TTL_SECONDS`, 28 days by default.
   Per-queue and per-topic overrides later.
4. **No background sweep;** see [Queue depth](#queue-depth).
5. **Dead-letter queue state storage is deferred.** Blobs in a dead-letter queue are deleted on
   schedule, but its expired items are removed only when a dequeue reaches them, and a dead-letter
   queue is often never dequeued. Its state store entries can stay past 28 days, never delivered but
   taking space and counting in its depth. This is the one case where a sweep might earn its cost; it
   will be decided once dead-letter queues are seen to grow.
6. **Dead-letter queues never dead-letter,** by any path; see
   [Dead-letter queues never dead-letter](#dead-letter-queues-never-dead-letter).
7. **Minimum time to live:** a broker-wide minimum, `DAPRMQ_MIN_EXPIRY_TTL_SECONDS`, 10 minutes by
   default, so clock skew between nodes can't expire a message early. Shorter values are rejected,
   not raised to the minimum. Per-queue overrides later.
8. **Dead-lettered items keep the producer's time to live** in `OriginalExpiryTtlSeconds`, while
   `ExpiryAt` and `ExpiryTtlSeconds` switch to the dead-letter period.

## Accepted risks

All three come from deleting a shared topic blob 24 hours after its message expires, rather than when
subscribers finish with it. The first two need an item to be held, or left in the queue, more than a
day past its expiry, which is expected to be rare because most times to live are long.

1. **A consumer holds an item more than 24 hours past its expiry.** Locks can be extended, and consume
   streams renew them for as long as the stream is open, so nothing stops this. The shared blob is
   deleted on schedule:
   - an offloaded item (`kind: "item"`) is unaffected, because its payload was put back inline when it
     was dequeued;
   - an object's claim token returns 404;
   - dead-lettering the item records `PAYLOAD_EXPIRED`.
2. **Late dead-lettering on expiry.** With `DAPRMQ_DEADLETTER_ON_EXPIRY` on, an expired item is
   dead-lettered only when a dequeue reaches it, because removal is lazy. If that is more than 24
   hours after it expired, its shared blob is already gone, and it is dead-lettered as
   `PAYLOAD_EXPIRED`: the dead-letter queue shows the item, but not its payload. A queue that's
   consumed regularly reaches its expired items well within 24 hours. A queue left idle for more than
   a day doesn't.
3. **Shared topic blobs are kept for the message's full time to live.** A shared blob is deleted 24
   hours after its message expires, however quickly subscribers consume it. Under the one-year
   default, that's a year of blob storage per large topic message. A producer that wants the blob
   cleaned up sooner sets a shorter time to live on the message, which brings its deletion forward.
