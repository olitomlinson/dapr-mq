# Scheduled delivery

**Status:** implemented. Phase 0 (`SegmentedQueue<T>`) in PR #121, phase 1 (server) in PR #129, phase 2 (SDKs) in PR #130 and phase 4 (docs) in PR #131, both reaching `main` in PR #133 and released in `v0.0.0-alpha.8`. Phase 3 (pubsub component) is on the components-contrib fork's `feature/daprmq-pubsub` branch, documented in dapr/docs#5382. Design record: [docs/design/scheduled-delivery.md](../../docs/design/scheduled-delivery.md).
Deviations in phase 1:
- The synthesized idempotency key is `sched:{second}.{segment}.{random}`, without the session part. `QueueActor` caps keys at 128 characters, which a long session id would exceed, and dedup is per target actor, where a session already has its own.
- `UpdateInSegmentAsync(segment, match, update)` takes no range; the caller checks the segment lies within it. Builds on [single-session-enqueue.md](../done/single-session-enqueue.md) (merged in PR #119).

## Context

A producer sometimes needs a message to become available **no sooner than** a given time. Examples
are a reminder due tomorrow at 09:00, a retry after a back-off, or a payment-run trigger. Today the
only ways to do that are client-side timers, or consumers that dequeue, inspect and re-enqueue. Both
of these are fragile and waste work.

This proposal adds a `deliverAt` time to enqueue and publish, plus an API to cancel a scheduled
message before it is delivered.

## Proposal

Scheduled messages are held **outside** the target, in a new `ScheduleActor`, one per target actor:
the plain queue, each session of a queue, or a topic. At the due time, that actor calls the ordinary
enqueue path on its target: `QueueActor.Enqueue`, or `TopicActor.Publish` for a topic. From the
target's point of view, a scheduled message is just a message enqueued at its due time.

This is what keeps the change small and safe:

- **`QueueActor`'s behaviour is unchanged.** Dequeue, the lock sweep and segment logic don't learn
  about schedules, so the hot path takes no performance hit. (Its segment code is extracted into a
  shared unit, but without changing behaviour; see [Phases](#phases).)
- **Everything else works as for any enqueue:** sessions, priority, dedup, topic fan-out, HTTP
  sinks, Consume streams and KEDA depth. A scheduled session message is a session message enqueued
  later. A scheduled message counts towards queue depth only once it is delivered, which is correct
  because it isn't available before then.
- **The due message lands at the tail** of its priority at the due time, behind anything already
  waiting. This matches Azure Service Bus: a scheduled message "is appended to the queue as if it
  had been enqueued at the current instant", sessions included
  ([message sequencing](https://learn.microsoft.com/en-us/azure/service-bus-messaging/message-sequencing)).

### Semantics

- **`deliverAt` is an absolute UTC time,** set per item. If no item in a batch has a future
  `deliverAt`, the batch takes the normal immediate path (the API server decides using
  `TimeProvider`).
- **No sooner than, not exactly at.** An item is never forwarded before its `deliverAt`. Items are
  grouped by whole second and a second is delivered once it has fully passed, so an item is forwarded
  at most about 1 s after its `deliverAt`, plus reminder latency and one actor call.
- **Strict due-time order per target.** Items for one target (the plain queue, one session, or a
  topic) are delivered in due-time order to the second. Items due in the same second keep the order
  they were scheduled in. One actor delivers everything for a target, so a later second can never
  overtake an earlier one.
- **Targets are independent.** Each target has its own `ScheduleActor`, so a target whose enqueue
  keeps failing holds only its own items. Other sessions and the plain queue are delivered as normal.
- **A batch with any future `deliverAt` is scheduled as a whole.** Its items without a `deliverAt`,
  or with one in the past, are delivered on the `ScheduleActor`'s next turn, typically about 1 s
  later, rather than immediately. This keeps the batch one atomic call; see
  [Mixed batches](#mixed-batches). To avoid the delay, send immediate items in their own call.
- **Two clocks decide timing.** The API server's clock decides whether a batch is scheduled at all
  (any `deliverAt` in its future); the `ScheduleActor`'s clock picks the second and decides when it
  has passed. If they disagree, an item due a few hundred milliseconds from now can take the
  immediate path and be delivered up to that much early. This is accepted: routing on the actor's
  clock would mean calling the `ScheduleActor` for every enqueue.
- **There is no horizon cap.** Any future time is accepted. See [Limits and costs](#limits-and-costs).
- **Success means durable.** A `200` (or gRPC OK) for a scheduled item means the item is committed
  in its `ScheduleActor`, and a durable reminder is armed to deliver it. This is the same guarantee
  as an immediate enqueue (durable intent before commit).
- **Never dropped.** If the target keeps failing, delivery retries with exponential back-off until it
  succeeds. A scheduled item is removed only by delivery or cancel.
- **Cancellable** until it is delivered. Enqueue returns a `scheduleId` for each scheduled item.
  Cancelling an item that has already been delivered, was already cancelled, or never existed
  returns `SCHEDULE_NOT_FOUND`. Cancel and delivery are turns on the same actor, so they can't
  overlap: a successful cancel means the item will never be delivered. (Azure Service Bus doesn't
  lock these against each other, so a message being activated while it is cancelled still gets
  delivered.)
- **Delivery is at-least-once, deduplicated where the target dedups.** Each item is forwarded with
  `IdempotencyKey = <caller's key> ?? "sched:{scheduleId}"`.
  - The crash window to cover: the target has committed the item, but the `ScheduleActor` has not
    yet saved its removal.
  - In that window the item is re-forwarded, and the target's dedup drops the second copy.
  - Dedup is on by default, so a queue with dedup left on never sees a duplicate.
  - A topic subscriber queue that has opted out of dedup can receive a duplicate.
- **A caller's idempotency key** is applied at the target at delivery time, not at schedule time. A
  retried scheduled enqueue with the same key is stored twice, and the second copy is dropped when
  it is delivered.

### ScheduleActor

New actor in `server/src/DaprMQ/ScheduleActor.cs`.

**Identity: one actor per target actor**

```
ScheduleActor  queue:{queueId}                      → QueueActor {queueId}
ScheduleActor  queue:{queueId}-session-{sessionId}  → QueueActor {queueId}-session-{sessionId}
ScheduleActor  topic:{topicId}                      → TopicActor {topicId}
```

- The `ScheduleActor` id is `queue:` or `topic:` followed by the target actor id, using the same
  `{queueId}-session-{sessionId}` rule as `ResolveTargetActorId`
  ([QueueController.cs](../../server/src/DaprMQ.ApiServer/Controllers/QueueController.cs)). That rule
  moves to a shared helper in `DaprMQ.Interfaces`, so the endpoints and the actor use one copy.
- Since [single-session-enqueue.md](../done/single-session-enqueue.md), one enqueue has one target, so one
  scheduled enqueue is one `Schedule` call to one `ScheduleActor`.
- Delivery order only has to hold per target, and each target has exactly one actor delivering to
  it, so order is strict.
- Alternatives considered and rejected:
  - **One actor per time bucket:** each bucket has its own reminder, and those run independently, so
    bucket N+1 can deliver before bucket N even when nothing fails.
  - **One actor per queue, holding all its sessions:** a session whose enqueue keeps failing keeps
    its items at the head, and the 1,000-item read can then fill with that session's items on every
    turn, so the other sessions behind it are never delivered.

**Storage: per-second FIFO lists**

Each second that holds items has its own segmented list (100 items per segment), in the order the
items were scheduled. Every item in second `s` is due once `s` has fully passed, so delivery is a
plain FIFO read from the head. Only one segment is in memory at a time, and nothing is ever sorted.
The lists use the shared `SegmentedQueue<T>` (see [Shared segmented list](#shared-segmented-list)).

| Key | Contents |
|---|---|
| `metadata` | `Count`, `ArmedDueAt`, `ArmedPeriod`, `FailureCount` |
| `sched_hours` | sorted list of the hours (unix hour numbers) that hold items |
| `sched_hour_{hour}` | sorted map of second → that second's list record (head, tail, count) |
| `sched_{second}_seg_{n}` | list of `ScheduledItem { ScheduleId, DueAt, EnqueueItem? Item, Cancelled }` |

- **Each item is stored under second `floor(max(deliverAt, now))`,** in unix seconds, milliseconds
  rounded down. `dueAt` keeps the full requested time; the second only picks the list. `now` is the
  `ScheduleActor`'s own clock during the `Schedule` turn, not a time the API server computed, so an
  item that is held up on its way to the actor lands in the current second rather than one that may
  already have been delivered. An item with no `deliverAt` or a past one goes in the current second
  the same way. Rounding down never delivers early: a second is delivered only once it has fully
  passed.
- **The two-level index keeps every read bounded.** `sched_hours` has one entry per distinct hour in
  use, and a `sched_hour_{hour}` key holds at most 3,600 entries. Delivery walks the hours in order,
  then the seconds within each hour, and never reads an empty second.
- **Drained keys are removed.** A second's keys go once it is drained, an hour's key once all its
  seconds are drained, and every key once the actor is empty.

**Example state**

`ScheduleActor` `queue:orders-session-order-42`, at 2026-11-09 10:00:00 UTC (`1794218400`). It holds
155 items for session `order-42` of queue `orders`:

| Due (UTC) | Second | Hour | Items |
|---|---|---|---|
| 10:05:00 | `1794218700` | `498394` | 3, one enqueue |
| 10:05:30 | `1794218730` | `498394` | 1 |
| 11:20:00 | `1794223200` | `498395` | 150, one enqueue, so two segments |
| 2026-11-10 09:00:00 | `1794301200` | `498417` | 1 |

`metadata`: the next trigger is the end of second `1794218700`, 301 s from now.

```json
{
  "count": 155,
  "armedDueAt": 1794218701,
  "armedPeriod": 301,
  "failureCount": 0
}
```

`sched_hours`: one entry per hour that holds items, in order.

```json
[498394, 498395, 498417]
```

`sched_hour_498394`: one entry per second in that hour that holds items, each the record of that
second's segmented list (the `QueueMetadata` shape `SegmentedQueue<T>` already uses; the offloaded
fields stay null, since `ScheduleActor` doesn't offload).

```json
{
  "1794218700": { "headSegment": 0, "tailSegment": 0, "count": 3, "headOffloadedSegment": null, "tailOffloadedSegment": null },
  "1794218730": { "headSegment": 0, "tailSegment": 0, "count": 1, "headOffloadedSegment": null, "tailOffloadedSegment": null }
}
```

`sched_hour_498395` holds the 11:20:00 second, whose 150 items span segments 0 and 1:

```json
{
  "1794223200": { "headSegment": 0, "tailSegment": 1, "count": 150, "headOffloadedSegment": null, "tailOffloadedSegment": null }
}
```

`sched_1794218700_seg_0`: the three items due at 10:05:00, in the order they were scheduled. `dueAt`
keeps the requested time, to the millisecond; the second only decides which list an item is in. The
second item carries the caller's idempotency key, and the others get `sched:{scheduleId}` when
forwarded.

```json
[
  {
    "scheduleId": "1794218700.0.k3Jq9xZ2LmA.b3JkZXItNDI",
    "dueAt": 1794218700.2,
    "item": { "itemJson": "{\"orderId\":42,\"step\":\"remind\"}", "priority": 1, "idempotencyKey": null },
    "cancelled": false
  },
  {
    "scheduleId": "1794218700.0.Qw8vT1nRbXe.b3JkZXItNDI",
    "dueAt": 1794218700.4,
    "item": { "itemJson": "{\"orderId\":42,\"step\":\"invoice\"}", "priority": 0, "idempotencyKey": "invoice-981" },
    "cancelled": false
  },
  {
    "scheduleId": "1794218700.0.Zp4mH7cLsUa.b3JkZXItNDI",
    "dueAt": 1794218700.7,
    "item": { "itemJson": "{\"orderId\":42,\"step\":\"ship\"}", "priority": 1, "idempotencyKey": null },
    "cancelled": false
  }
]
```

If the `invoice` item is then cancelled, its entry stays in place as a tombstone, with the payload
cleared:

```json
{ "scheduleId": "1794218700.0.Qw8vT1nRbXe.b3JkZXItNDI", "dueAt": 1794218700.4, "item": null, "cancelled": true }
```

`sched_1794223200_seg_0` holds the first 100 of the 11:20:00 items and `sched_1794223200_seg_1` the
other 50. `sched_1794218730_seg_0` and `sched_1794301200_seg_0` hold one item each.

On the plain queue the actor would be `queue:orders` and its `scheduleId`s would have no fourth part.

After the 10:05:00 second is delivered (at 10:05:01):
- `sched_1794218700_seg_0` is removed, and `1794218700` is dropped from `sched_hour_498394`.
- `metadata` becomes `count` 152, and the reminder is re-registered for the end of `1794218730`:
  `armedDueAt` 1794218731, `armedPeriod` 30.

When 10:05:30 is delivered too, `sched_hour_498394` is empty, so the key is removed and `498394`
leaves `sched_hours`.

**`scheduleId`**

The id carries everything cancel needs to find the item: which actor, which segment, which entry.
The queue or topic id is already in the cancel URL, so the id adds the rest:

```
plain queue / topic:  {second}.{segment}.{random}
session:              {second}.{segment}.{random}.{base64url(sessionId)}

e.g.  1794223200.1.k3Jq9xZ2LmA.b3JkZXItNDI      (session "order-42", second segment of 11:20:00)
```

- `second` locates the per-second list and `segment` the segment the item was appended to, so cancel
  reads exactly one segment. `random` (11 characters, as lock ids use) identifies the item within it.
  The optional fourth part is the session id, base64url-encoded without padding.
- **Segment numbers never change.** Items leave a segment only by being popped from the head, and
  cancel marks an item in place rather than removing it (see `CancelScheduled`), so a segment number
  in an issued id stays valid until the item is delivered.
- `.` separates the parts. Base64url uses `-` and `_` but never `.`, and session ids can contain any
  characters, so this split is unambiguous and the id is safe in a URL path segment.
- About 32 characters without a session, and about 375 with the longest allowed session id (256
  characters).
- Documented as opaque: callers store it and send it back unchanged. Pre-v1, the format can change.
- Topic ids never carry the fourth part.
- Editing the session part to point at another session still requires a `random` that exists in
  that session's actor, so in practice cancelling requires having been given the id.

**`Schedule(ScheduleRequest)`**

1. Validate (business rules, in the actor): items are not empty, there are at most 10,000, and
   priority is ≥ 0.
2. Append each item to its second's list (see above), and add the second and hour to the index where
   they are new.
3. If the earliest due second now ends before `ArmedDueAt`, arm the reminder for the end of that
   second **before** `SaveStateAsync`. An actor with nothing armed (`ArmedDueAt` null) always arms.
   Every committed item then has a durable trigger. A reminder for
   an item whose commit then fails just fires and finds nothing. This follows
   `TryArmRegistrationBackstopAsync` in [QueueActor.cs](../../server/src/DaprMQ/QueueActor.cs). See
   [The reminder](#the-reminder).
4. One `SaveStateAsync`.

**Delivery (`ReceiveReminderAsync`)**

1. Read up to 1,000 entries from the head, walking the fully passed seconds in order. Tombstones
   (cancelled entries) count towards the 1,000, so a run of them can't make a turn unbounded.
2. Make one call to the target, `Enqueue` or `Publish`, carrying the live entries among them in
   order, with the idempotency key described above. Tombstones are not forwarded. If every entry
   read is a tombstone, no call is made.
3. **On success:** pop all the entries read, tombstones included, reset `FailureCount`, and re-arm:
   at the end of the next non-empty second, or in 1 s if due entries remain past the cap. If the
   actor is now empty, unregister.
4. **On failure:** remove nothing; the items stay at the head in order. Increment `FailureCount` and
   re-arm after an exponential back-off: 5 s, doubling, capped at 5 minutes. Log a warning each time
   the back-off grows. The items are never dropped.
5. One `SaveStateAsync` at the end of the turn.
6. A reminder that fires early delivers nothing and just re-arms. This is what preserves "no sooner
   than".

Calling another actor from inside this turn is safe: no actor ever calls back into a
`ScheduleActor`, and reentrancy is off. While a delivery turn runs, scheduled enqueues to the same
target wait. The 1,000-item cap, delivered as one call, keeps that wait short.

**`CancelScheduled(CancelScheduledRequest)`**

The endpoint parses the `scheduleId`, resolves the `ScheduleActor` from the URL's queue or topic id
plus the decoded session, and calls it. The actor:

1. Reads the one segment named in the `scheduleId` and finds the entry by `scheduleId`. If it isn't
   there, or is already a tombstone, returns `SCHEDULE_NOT_FOUND`: delivered, already cancelled, or
   never existed.
2. If the entry is a large-object envelope, schedules its blob for deletion (see
   [Large objects](#large-objects)), before its payload is cleared.
3. **Marks it as a tombstone in place:** `cancelled` set to true and `item` cleared, so the payload's
   bytes are freed. The segment keeps the same number of entries, so no segment ever becomes empty
   and no segment is renumbered. Delivery pops the tombstone with its second and doesn't forward it.
4. Decrements `metadata.count`, which counts live items only. A second's list record still counts
   every entry, tombstones included, since that is what its segments hold.
5. **If `count` is now 0, clears everything:** walks the index, removes every key, and unregisters
   the reminder. An actor holding only tombstones is treated as empty, so it doesn't keep state or a
   reminder only to clear them out later.
6. One `SaveStateAsync`.

**Why tombstones rather than removing the entry.** Removing an entry from the middle of a list can
empty a segment that isn't the head. `PopHeadAsync` relies on every segment from head to tail
holding at least one entry; meeting an empty one, it reports a count desync and the owner drops the
list's record, stranding everything after it. Closing the gap instead would renumber segments and
invalidate the segment number in issued `scheduleId`s. Marking in place avoids both: segments never
shrink except from the head.

Tombstones are not compacted. A tombstone is small (the `scheduleId`, `dueAt` and the flag) and goes
when its second is delivered, and an actor whose live count reaches 0 clears everything at once. If
tombstones ever become a measured problem, a segment can be rewritten without its tombstones under
the same number, keeping at least one entry so it never becomes empty. That keeps every issued
`scheduleId` valid. Renumbering the chain would not, so it is ruled out.

The actor takes `TimeProvider` by injection, as `TopicActor` does, so tests control the clock.

**The reminder**

Each `ScheduleActor` has one reminder, `schedule-due`. It is a **periodic** reminder, re-registered
with a new `dueTime` and `period`, as `TopicActor` re-arms its relay
([TopicActor.cs](../../server/src/DaprMQ/TopicActor.cs), `ArmRelayAsync`):

- **Earlier item scheduled:** re-register with `dueTime` = the end of that item's second.
- **After a delivery turn:** re-register with `dueTime` = `period` = the time until the end of the
  next non-empty second, 1 s if due items remain past the cap, or the current back-off after a
  failure.
- **Actor empty:** unregister, and clear `ArmedDueAt` and `ArmedPeriod`. Otherwise an empty actor
  would still believe a reminder is pending, and the next `Schedule` would not arm one.
- **`dueTime` is never negative.** It is raised to 0. If the clock steps backwards, an item can
  land in a second whose end has already passed; it is still found, because delivery always starts
  at the oldest second in the index.
- `ArmedDueAt` and `ArmedPeriod` in `metadata` record what is registered, so the actor knows whether
  a new item needs an earlier trigger.

Why periodic rather than one-shot:

- **A one-shot re-armed from its own callback would be safe.** In Dapr 1.19 daprd doesn't delete a
  fired actor reminder. The Scheduler's cron library (`go-etcd-cron` v0.12.10, `counter.tickNext`)
  deletes a finished job only if its revision is unchanged, so a job re-registered meanwhile
  survives. `SessionCoordinatorActor.ExpireLeaseAsync` already re-arms a one-shot this way.
- **But a failed re-arm would lose the trigger.** If the Scheduler is unavailable when a delivery
  turn re-registers a one-shot, the fired job is already gone. Nothing triggers that actor again
  until another `Schedule` call happens to arm it, so items due later could wait indefinitely.
- **A periodic reminder recovers on its own.** It stays registered until unregistered, so a failed
  re-arm leaves the previous `dueTime` and `period` in place. The reminder fires again on its old
  period: either an early, no-op turn that retries the re-arm, or a late delivery. Never a lost one.
  A failed unregister on an empty actor costs one empty turn per period, which retries the
  unregister.

**Recovering a lost reminder**

The `schedule-due` job can disappear from the Dapr Scheduler without the actor knowing: Scheduler
data loss, a bug, or someone deleting jobs. The actor still holds its items, and `ArmedDueAt` still
records the lost trigger, so a later item doesn't look earlier than what's armed and wouldn't re-arm
it. Two checks recover from this:

1. **On every turn,** before anything else (`Schedule`, `CancelScheduled`, and delivery), if the
   actor holds items and `ArmedDueAt` is more than 30 s in the past, the trigger was missed: a
   delivery turn would have moved it forward. The actor re-registers the reminder for the end of its
   oldest second and updates `ArmedDueAt`. `metadata` is read on every turn already, so this costs
   nothing until it is needed. A missed trigger found during a `Schedule` turn also delivers the
   stranded items within about a second, on the new trigger.
2. **On activation** (`OnActivateAsync`), if the actor holds items, it re-registers the reminder for
   the end of its oldest second. That covers restarts and moves to another worker.

Both only run when something calls or activates the actor. A target that receives no further calls
after its reminder is lost stays stranded until it does; see [Limits and costs](#limits-and-costs).

### API

**HTTP**

| Endpoint | Change |
|---|---|
| `POST /queue/{queueId}/enqueue` | `ApiEnqueueItem.deliverAt` (ISO 8601, optional) |
| `POST /queue/{queueId}/enqueue-object` | `deliver-at` header (ISO 8601, optional) |
| `POST /topic/{topicId}/publish` | `deliverAt` on items |
| `DELETE /queue/{queueId}/scheduled/{scheduleId}` | new: cancel |
| `DELETE /topic/{topicId}/scheduled/{scheduleId}` | new: cancel |

- **Enqueue responses** gain `itemsScheduled` and `scheduleIds`. `scheduleIds` is an array parallel
  to the request items. It is `null` when the batch took the immediate path. When the batch was
  scheduled, every item has an id, including items that are due at once.
- **Scheduled publish** returns `202` with `scheduleIds` and no `publishId` or `sequence`: the topic
  hasn't received the items yet, so they have none. An unscheduled publish is unchanged.
- **Cancel responses:**
  - `200` when the item was cancelled;
  - `404` for `SCHEDULE_NOT_FOUND`;
  - `400` for a malformed id: a missing or non-numeric second or segment, a missing random part,
    or a session part that doesn't decode or fails the session id rules;
  - delivery failures map through
    [DeliveryFailures.cs](../../server/src/DaprMQ.ApiServer/Services/DeliveryFailures.cs) as usual
    (`503`/`504`).

**gRPC** ([daprmq.proto](../../server/src/DaprMQ.ApiServer/Protos/daprmq.proto))

- `EnqueueItem.deliver_at`: `google.protobuf.Timestamp`, field 6. Message expiry (#125) took field 5
  for `expiry_ttl_seconds`.
- `EnqueueResponse.items_scheduled` and `schedule_ids`.
- `rpc CancelScheduled(CancelScheduledRequest { queue_id, schedule_id }) returns (CancelScheduledResponse)`.
- Topics are HTTP-only on the server today, so topic scheduling and topic cancel are HTTP-only too.

**Mixed batches**

Since [single-session-enqueue.md](../done/single-session-enqueue.md), every item in one enqueue shares one
`sessionId`, and the enqueue is a single actor call that commits as a whole. Scheduling keeps that:
**one enqueue is still exactly one actor call.**

- If no item has a future `deliverAt`, the batch goes to the target's `Enqueue`, as today.
- If any item has a future `deliverAt`, the **whole batch** goes in one `Schedule` call to the
  target's `ScheduleActor`. Items without a `deliverAt`, or with one in the past, are due at once and
  are delivered on that actor's next turn.

This trades a little latency on the immediate items of a mixed batch for keeping the batch atomic.
Splitting it into an `Enqueue` and a `Schedule` call would reintroduce the partial commit that
single-session enqueue removed. Rejecting mixed batches instead would make the outcome depend on
whether a `deliverAt` near now has passed by the time the server checks it.

### Large objects

`enqueue-object` is HTTP-only, and no SDK exposes it today.

- The blob uploads exactly as today. Only the small `BlobReferenceEnvelope` item goes to the
  `ScheduleActor`, and it is forwarded unchanged at the due time.
- From there, everything works as it does now: the claim token is issued on dequeue, and the blob is
  reaped on dequeue or acknowledge.
- While scheduled, the blob sits in the store and is not reaped. That is consistent with today: the
  store has no TTL, and reaping starts only when an item is delivered.
- **Cancel must reap the blob.** Otherwise a cancelled object's blob would stay in the store
  forever. So `CancelScheduled` calls `BlobReaperActor.ScheduleDeletion` (backstop delay) for an
  envelope item.
- To support that, `ScheduleBlobReapingIfNeeded` and `HashBlobReference` move out of
  [QueueActor.cs](../../server/src/DaprMQ/QueueActor.cs) into a shared helper that both actors use.

### Shared segmented list

`QueueActor` and `ScheduleActor` both store items as segmented lists, 100 per segment. Rather than
two implementations, `QueueActor`'s segment code was extracted into `SegmentedQueue<T>` first, in
PR #121 ([SegmentedQueue.cs](../../server/src/DaprMQ/SegmentedQueue.cs)):

- **Works against `IActorStateManager`**, with segments under a key prefix: `queue_{priority}` for
  `QueueActor`, `sched_{second}` for `ScheduleActor`.
- **Operations merged in PR #121** (what `QueueActor` uses): `AppendAsync`, `PopHeadAsync`,
  `MergeAtHeadAsync(range, items, key)` (the expired-lock restore merge, generic over the ordering
  key), and `OffloadAsync` / `LoadAsync` for far segments, which `QueueActor` uses and
  `ScheduleActor` leaves alone.
- **Operations added in phase 1** (what `ScheduleActor` also needs):
  - `PeekHeadAsync(range, max)`: reads up to `max` entries from the head without removing them.
    Delivery reads with it, and pops with `PopHeadAsync` only after the target call succeeds;
  - `UpdateInSegmentAsync(range, segment, match, update)`: replaces one entry in a named segment,
    rewriting only that segment, and reports whether it found one. Cancel uses it to write the
    tombstone. It never changes the number of entries.
- `AppendAsync` already reports the segment it appended to, as the returned range's `TailSegment`;
  `Schedule` puts that number in the `scheduleId`.
- **Stages only, never saves,** so each actor still commits its turn once.
- **Doesn't own a metadata key.** The caller passes in its head/tail/count/offload record and gets
  the updated one back. `QueueActor` keeps every priority's record inside its single `metadata` blob,
  read once per operation, and a separate key would add a state read to the hot path.
- **Reports problems to the caller.** A missing offloaded segment or a count mismatch comes back as
  a result, and `QueueActor` keeps its current handling (marking itself corrupted, or dropping the
  priority's record).

### Wiring

- **Models**, in [Models.cs](../../server/src/DaprMQ.Interfaces/Models.cs):
  - `ScheduleRequest` / `ScheduleResponse` (with `ScheduleIds`);
  - `CancelScheduledRequest` / `CancelScheduledResponse`;
  - `ScheduledItem`.
- **Interfaces**: `IScheduleActor` and `IScheduleActorInvoker`, the latter mirroring
  `IQueueActorInvoker`.
- **Shared helpers** in `DaprMQ.Interfaces`: target actor id resolution, and `scheduleId` formatting
  and parsing.
- **Method names**: `ActorMethodNames.Schedule` and `ActorMethodNames.CancelScheduled`
  ([ActorMethodNames.cs](../../server/src/DaprMQ.ApiServer/Constants/ActorMethodNames.cs)).
- **Registration**: the actor type and invoker are registered in
  [Program.cs](../../server/src/DaprMQ.ApiServer/Program.cs).
- **Callers**:
  - [QueueController.cs](../../server/src/DaprMQ.ApiServer/Controllers/QueueController.cs): enqueue,
    enqueue-object, cancel;
  - [TopicController.cs](../../server/src/DaprMQ.ApiServer/Controllers/TopicController.cs): publish,
    cancel;
  - [DaprMQGrpcService.cs](../../server/src/DaprMQ.ApiServer/Services/DaprMQGrpcService.cs):
    Enqueue, CancelScheduled.

### SDKs

All five SDKs (.NET, Go, Python, TypeScript, Java) get:

- an optional deliver-at on enqueue items, using the language's own time type;
- the schedule ids on the enqueue result;
- `cancelScheduled(queueId, scheduleId)`;
- deliver-at on topic publish, wherever the SDK exposes publish.

The protos are regenerated where they are generated (Go `generate.go`, TypeScript `proto/`), and
unit tests follow each SDK's existing style.

### Not changed

- `QueueActor`'s behaviour: Enqueue, Dequeue, DequeueLocked, the lock sweep, segments and the lock
  index.
- Queue depth, the KEDA scaler, the admin console and the session directory. These see a scheduled
  item only once it is delivered.

### Related proposals

**[message-expiry.md](../done/message-expiry.md)** gives every message a time to live. It is implemented
(#125), so scheduled delivery, landing second, does the joining work.

- **Expiry counts from `deliverAt`:** `ExpiryAt` = `deliverAt` + `ExpiryTtlSeconds`, so a message can't
  expire before it is due. The API server stamps it at enqueue through
  [MessageExpiryStamper.cs](../../server/src/DaprMQ.ApiServer/Services/MessageExpiryStamper.cs), which today
  computes *now* + `ExpiryTtlSeconds`. `Stamp` gains the time to count from: `deliverAt` for a
  scheduled batch's items that have a future `deliverAt`, now for everything else, including the
  immediate items of a scheduled batch. Its three callers pass it: `QueueController` (enqueue and
  enqueue-object), `TopicController` (publish) and `DaprMQGrpcService` (enqueue).
- **This differs slightly from Azure Service Bus,** which counts from when the message actually
  appears in the queue ("expires-at-utc is still enqueued time + time-to-live",
  [message expiration](https://learn.microsoft.com/en-us/azure/service-bus-messaging/message-expiration)).
  Normally the two are within a second. They drift apart only while a failing target is retried,
  which eats into the time to live; an item that expires before it is forwarded is still forwarded
  and handled by the expiry rules on arrival, so it is never delivered expired. A fixed expiry is
  needed because [large-payload-offload.md](../open/large-payload-offload.md) schedules a shared topic blob's
  deletion at publish, for expiry + 24 hours, which has to be known then.
- **The expiry fields are already on the enqueue item:** `ExpiryAt`, `ExpiryTtlSeconds` and, on
  dead-lettered items, `OriginalExpiryTtlSeconds`
  ([Models.cs](../../server/src/DaprMQ.Interfaces/Models.cs)).
- **An item that expires while waiting here is still forwarded.** `QueueActor.Enqueue` stores it with
  its `ExpiryAt`, and the next dequeue drops (or dead-letters) it like any other expired item, so it is
  never delivered expired.
- **Every message-expiry field has "expiry" in its name** (`ExpiryTtlSeconds`, `ExpiryAt`; on the
  wire `expiryTtlSeconds`, `expiryAt`), so none can be mistaken for a lock's `TtlSeconds` or
  `ExpiresAt`.
- **Nothing extra in `ScheduleActor`:** `ScheduledItem` stores the whole enqueue item and forwards it
  unchanged, so the expiry fields are kept and forwarded as they are.
- **Tests (this proposal's):** a scheduled item's `ExpiryAt` is `deliverAt` + `ExpiryTtlSeconds`, an
  immediate item in the same batch is stamped from now, and the fields reach the target unchanged.

**[large-payload-offload.md](../open/large-payload-offload.md)** (proposed, on `main`):

- **`enqueue-object` becomes `enqueue-stream`.** Whichever lands second moves the `deliver-at`
  header to `enqueue-stream`.
- **Ordinary enqueues can carry envelopes too,** once large items are offloaded transparently. The
  `ScheduleActor` forwards every envelope unchanged, and cancel reaps the blob of any envelope it
  cancels, not only `enqueue-object` items.
- **Shared topic blobs carry `reapAt`** and their deletion is already scheduled at publish. Cancel
  reaps through the shared `ScheduleBlobReapingIfNeeded`, which skips envelopes with `reapAt`, so
  cancelling a scheduled publish never deletes a blob early.

## Limits and costs

- **Per scheduled item:** one append at schedule time, and one forward plus one removal at delivery
  time. Items due together for one target cost one target call per 1,000.
- **A dedup marker per delivered item.** The synthesized `sched:{scheduleId}` key makes the target
  write an `idem_` marker for every scheduled item without a caller key, kept for the dedup TTL
  (default 24 h). That is one extra state entry per scheduled message at the target.
- **Reminders: one per target with pending items.** With the Dapr Scheduler that is one job per such
  target, so 10,000 sessions with something scheduled means 10,000 jobs.
  [drop-lease-reminders.md](../open/drop-lease-reminders.md) measured a registration at about 4 ms of
  Scheduler time. Here it is paid in the `ScheduleActor`'s own turn: once per scheduled enqueue that
  moves the earliest due time forward, and once per delivery turn.
- **Horizon:** the only state that grows with how far ahead items are scheduled is `sched_hours`, at
  one entry per distinct hour in use (a year of hourly schedules is about 8,760 entries). It is read
  when scheduling, delivering or cancelling, never when dequeuing. Each `sched_hour_{hour}` key is
  capped at 3,600 entries.
- **Throughput ceiling:** one actor per target takes every scheduled write and every delivery for
  that target, so scheduled enqueues to it wait while its delivery turn runs.
- **Lateness:** up to about 1 s after `deliverAt`, plus reminder latency. After a target failure, up
  to the current back-off (at most 5 minutes) after the target recovers.
- **Cancelled entries stay until their second is delivered.** Each is a tombstone of roughly 60 to
  400 bytes (mostly the `scheduleId`, which includes the session id), freed when delivery reaches its
  second, or at once if the actor's live count reaches 0. Cancelling many far-future items in a target
  that keeps other live items holds that much per cancellation until they come due.
- **A lost reminder on an idle target isn't recovered.** If the `schedule-due` job is deleted from the
  Dapr Scheduler and nothing calls or activates that `ScheduleActor` again, its items wait until
  something does. Recovering those too would need a registry of `ScheduleActor`s with pending items
  and a periodic sweep that doesn't use the Dapr Scheduler; that is not part of this proposal.

## Tests (TDD order, per CLAUDE.md)

0. **`SegmentedQueueTests`:** done in PR #121 for the merged operations. Phase 1 adds tests for
   `PeekHeadAsync` (across segments, up to `max`, removes nothing) and `UpdateInSegmentAsync` (one
   segment rewritten, entry count unchanged, not-found reported).
1. **Integration**: `server/tests/DaprMQ.IntegrationTests/Tests/ScheduledDeliveryTests.cs`
   - Enqueue with `deliverAt` about 3 s ahead: an immediate dequeue gets `204`, and a dequeue after
     the due time gets the item.
   - Items scheduled out of order (later due time sent first) are dequeued in due-time order.
   - A session item is offered by `AcceptSession` after the due time, and not before.
   - Two sessions scheduled for the same time are both delivered.
   - Topic publish with `deliverAt` returns `202` with `scheduleIds`, and reaches the subscriber queue
     after the due time.
   - Cancel → `200`. A second cancel → `404`. The item is never delivered. The same for a session
     item, cancelled with only the queue id and its `scheduleId`.
   - `enqueue-object` with `deliver-at`: `204` before the due time, then the item with a claim token
     that can be downloaded.
   - Cancelling a scheduled object makes its blob be reaped (in `LargeObjectTests` style).
2. **Controller and gRPC** (mock `IScheduleActorInvoker` and `IQueueActorInvoker`)
   - A batch with any future `deliverAt` makes exactly one `Schedule` call, to
     `queue:{queueId}` or `queue:{queueId}-session-{sessionId}`, carrying every item, and no
     `Enqueue` call. A batch with none makes exactly one `Enqueue` call.
   - `scheduleIds` lining up with the request items.
   - Items with a future `deliverAt` are stamped `ExpiryAt` = `deliverAt` + `ExpiryTtlSeconds`, the
     batch's other items from now, on REST enqueue, enqueue-object, publish and gRPC.
   - Cancel parses the id and calls the right `ScheduleActor`, with and without a session.
   - Status mapping: `SCHEDULE_NOT_FOUND` → 404; malformed ids (bad second, missing random part,
     undecodable or invalid session) → 400.
3. **`scheduleId` helper:** formats and parses round-trip, including session ids with `.`, `-`, `_`,
   `/` and non-ASCII characters, and the 256-character maximum.
4. **`ScheduleActorTests`** (mock `IActorStateManager` with `Dictionary<string, object>`, a fake
   `TimeProvider`, and a mocked invoker)
   - Items land in their second's list, segmented past 100, and the hour index stays sorted.
   - An item with no or a past `deliverAt`, or one that reaches the actor after its second has
     passed, lands in the current second of the actor's clock and is delivered on the next fire.
   - Milliseconds are rounded down when picking the second, and `dueAt` keeps them.
   - An actor that emptied and unregistered arms again on the next `Schedule`.
   - A `dueTime` that would be negative is registered as 0.
   - A turn that finds items and an `ArmedDueAt` more than 30 s in the past re-registers the reminder
     for the end of the oldest second, on `Schedule`, `CancelScheduled` and delivery alike. An
     `ArmedDueAt` within the grace period, or an empty actor, re-registers nothing.
   - Activation with items re-registers the reminder; activation when empty registers nothing.
   - The reminder is armed before the save, for the end of the earliest second, and re-registered
     only for an earlier time.
   - After a delivery turn the reminder is re-registered with `dueTime` = `period` = the next delay;
     an empty actor unregisters it.
   - A re-registration that throws leaves the turn's delivery committed, and the next fire (on the
     old period) retries it. An unregister that throws is retried by the next, empty fire.
   - Delivery takes only fully passed seconds, in second order, then scheduling order, capped at
     1,000, in one call with the synthesized idempotency key. An early fire delivers nothing.
   - A failed call removes nothing, and the back-off grows 5 s, 10 s, 20 s … up to 5 minutes, then
     resets after a success.
   - Drained seconds and hours remove their keys, and an empty actor removes every key.
   - Cancel reads only the segment named in the `scheduleId`, leaves a tombstone with the payload
     cleared, and decrements `count`. Cancelling a tombstone returns `SCHEDULE_NOT_FOUND`.
   - Delivery pops tombstones without forwarding them, counts them towards the 1,000 cap, and makes
     no target call when every entry read is a tombstone.
   - Cancelling the last live item removes every key and unregisters the reminder, even with
     tombstones still in the segments.
   - A `scheduleId` issued before other items in the same second were cancelled still finds its
     entry.
   - Cancel when found and when not found. Cancelling an envelope item calls `ScheduleDeletion`, and
     cancelling a plain item doesn't.
   - Exactly one `SaveStateAsync` per turn.

Run `dotnet test` in `server/tests/DaprMQ.Tests/` after each step, and `./build-and-test.sh` before
commit.

## Phases

0. ~~Extract `SegmentedQueue<T>` from `QueueActor`~~, done in PR #121, with no change in
   behaviour.
1. Server: `PeekHeadAsync`/`UpdateInSegmentAsync` on `SegmentedQueue<T>`, `MessageExpiryStamper`
   stamping from `deliverAt`, then `ScheduleActor`, REST, gRPC, tests.
2. SDKs: all five.
3. Pubsub component: the `pubsub.daprmq` component reads the `deliverAt` publish metadata key.
4. Docs: [API_REFERENCE.md](../../docs/API_REFERENCE.md), [ARCHITECTURE.md](../../docs/ARCHITECTURE.md), a
   new `docs/design/scheduled-delivery.md`, and a line in `CLAUDE.md` Domain Knowledge.

## Decisions

1. **One `ScheduleActor` per target actor.** Strict delivery order per target, and a failing target
   can't hold up any other. Per-time-bucket actors were rejected because they can deliver out of
   order, and one actor per queue because a failing session could starve the others.
2. **The session is encoded in the `scheduleId`,** so cancel needs only the queue id and the id.
3. **Order to the second.** Items are delivered in order of the second they are due in, then in the
   order they were scheduled. This keeps delivery a FIFO read with one segment in memory, instead of
   sorting whole buckets.
4. **Never drop, back off.** A failing target's items wait in order, retried with exponential
   back-off capped at 5 minutes.
5. **Not shown on the console.** A scheduled message is not active or ready, so the admin console
   doesn't list or count scheduled items. Its depth figures stay "available now".
6. **A subscriber with dedup off can receive a duplicate.** This is accepted and documented. The
   synthesized key does not bypass a subscriber's opt-out.
7. **Pubsub component key: `deliverAt`.** Apps that publish through Dapr's standard pubsub API
   (`PublishEvent`) rather than a DaprMQ SDK can pass only a metadata map. `pubsub.daprmq` reads the
   metadata key `deliverAt` (ISO 8601 UTC) and passes it through as the item's `deliverAt`. It uses
   the same name as the API field, for simplicity.
8. **Shared `SegmentedQueue<T>`.** One segmented-list implementation for both actors, extracted
   first.
9. **A periodic reminder, re-registered with the next delay.** It survives a failed re-arm, which a
   one-shot would not; see [The reminder](#the-reminder).
10. **A lost reminder is recovered on the actor's next turn or activation,** not by a sweep. An idle
    target with a lost reminder stays stranded until something calls it; see
    [Recovering a lost reminder](#the-reminder).
11. **Cancel leaves a tombstone in place.** Segments then never empty or get renumbered, so
    `PopHeadAsync` keeps its desync check and the segment number in a `scheduleId` stays valid.
    Tombstones are not compacted; if they ever need to be, only in place under the same segment
    number.
