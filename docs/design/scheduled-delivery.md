# Scheduled delivery

Status: implemented as `ScheduleActor`. This is the design record; the full proposal, with the rejected
alternatives, is [proposals/done/scheduled-delivery.md](../../proposals/done/scheduled-delivery.md). Where they and
the code differ, the code is authoritative.

The API is in [API_REFERENCE.md](../API_REFERENCE.md#scheduled-delivery).

## Shape

A scheduled item is held **outside** its target, in a `ScheduleActor`, and at its due time that actor calls the
ordinary enqueue path: `QueueActor.Enqueue`, or `TopicActor.Publish` for a topic. To the target, a scheduled item is
an item enqueued at its due time, landing at the tail of its priority.

- **`QueueActor` is unchanged.** Dequeue, the lock sweep and segments know nothing about schedules, so the hot path
  pays nothing.
- **Everything else comes free:** sessions, priority, dedup, topic fan-out, sinks, Consume streams and KEDA depth. A
  scheduled item counts towards depth only once delivered, which is right, since it isn't available before.

## Identity: one `ScheduleActor` per target actor

```
ScheduleActor  queue:{queueId}                      → QueueActor {queueId}
ScheduleActor  queue:{queueId}-session-{sessionId}  → QueueActor {queueId}-session-{sessionId}
ScheduleActor  topic:{topicId}                      → TopicActor {topicId}
```

One enqueue has one target (single-session enqueue), so a scheduled enqueue is one `Schedule` call to one actor.
One actor delivering everything for a target makes delivery order strict, and a target whose enqueue keeps failing
holds up only its own items.

## Routing

The API server decides, on its own clock: if no item in a request has a future `deliverAt`, the request goes to
`Enqueue` as before. Otherwise the **whole** request goes in one `Schedule` call, so it still commits as one; its
immediate items are delivered on the actor's next turn, about a second later. Splitting the request would bring back
the partial commit single-session enqueue removed.

`MessageExpiryStamper` stamps a scheduled item's expiry from its `deliverAt` (`ExpiryAt = deliverAt +
ExpiryTtlSeconds`), so it can't expire before it is due; immediate items, including those in a scheduled request,
are stamped from now. `ScheduleActor` forwards the stamped item unchanged.

## Storage: per-second FIFO lists

Each second that holds items has its own segmented list (`SegmentedQueue<T>`, 100 per segment) in scheduling order.
Everything in second `s` is due once `s` has fully passed, so delivery is a FIFO read from the head with one segment
in memory, and nothing is sorted.

| Key | Contents |
|---|---|
| `metadata` | `Count` (live items), `ArmedDueAt`, `ArmedPeriod`, `FailureCount` |
| `sched_hours` | sorted list of the unix hours that hold items |
| `sched_hour_{hour}` | sorted map of second → that second's list record (head, tail, count) |
| `sched_{second}_seg_{n}` | `ScheduledItem { ScheduleId, DueAt, Item, Cancelled }` |

- An item goes under second `floor(max(deliverAt, now))` on the **actor's** clock, so an item that arrives late lands
  in the current second rather than one already delivered. `DueAt` keeps the full requested time.
- The two-level index keeps every read bounded: `sched_hours` has one entry per hour in use, and an hour key at most
  3,600. Delivery never reads an empty second.
- Drained seconds, hours and, once the actor is empty, every key are removed.

## `scheduleId`

```
plain queue / topic:  {second}.{segment}.{random}
session:              {second}.{segment}.{random}.{base64url(sessionId)}
```

It carries everything cancel needs: the session picks the actor, the second and segment the one segment to read, and
`random` (11 characters) the entry. Base64url never contains `.`, so the split is unambiguous. Segment numbers never
change (see tombstones below), so an issued id stays valid until delivery. Callers treat it as opaque.

## Turns

Every turn stages its changes and commits them with one `SaveStateAsync`.

- **`Schedule`:** validate (1–10,000 items, priority ≥ 0), append each item to its second, index new seconds and
  hours, and if the earliest second now ends before `ArmedDueAt`, arm the reminder **before** the save, so every
  committed item has a durable trigger.
- **Delivery (the `schedule-due` reminder):** read up to 1,000 entries from the head across fully passed seconds,
  tombstones included, and make one target call with the live ones. On success pop them all, reset `FailureCount` and
  re-arm for the end of the next second (1 s if due entries remain). On failure remove nothing and re-arm after a
  back-off of 5 s doubling to 5 minutes; items are never dropped. A reminder that fires early delivers nothing.
- **`CancelScheduled`:** read the one segment named in the id. If the entry is missing or already a tombstone, return
  `SCHEDULE_NOT_FOUND`. Otherwise reap its blob if it is a large-object envelope, mark it a tombstone in place
  (`Cancelled`, payload cleared) and decrement `Count`; at 0, clear every key and unregister the reminder. Cancel and
  delivery are turns on one actor, so a successful cancel means the item is never delivered.

Delivering from inside a turn is safe: nothing calls back into a `ScheduleActor`, and reentrancy is off.

**Tombstones, not removal.** Removing an entry mid-list could empty a non-head segment, which `PopHeadAsync` treats as
a count desync; closing the gap would renumber segments and break issued ids. Tombstones are small, go when their
second is delivered, and are not compacted.

**Dedup.** Each item is forwarded with `IdempotencyKey = <caller's key> ?? "sched:{second}.{segment}.{random}"`. That
covers the crash window where the target committed but the actor hadn't saved the pop: the re-forward is dropped by
the target's dedup. The session part is left out of the synthesized key because keys are capped at 128 characters,
and dedup is per target actor, which already is the session. A subscriber queue with dedup off can see a duplicate.

## The reminder

One **periodic** reminder per actor, `schedule-due`, re-registered with `dueTime` = `period` = the next delay
(`dueTime` raised to 0 if negative), and unregistered when the actor is empty. Periodic rather than one-shot because a
failed re-arm then leaves the old registration firing, so the trigger is late at worst, never lost.

**A lost reminder** (Scheduler data loss, a deleted job) is recovered two ways: on every turn, an actor holding items
whose `ArmedDueAt` is more than 30 s past re-arms for the end of its oldest second; and on activation, an actor holding
items re-arms. A target that is never called or activated again stays stranded until it is.

## Large objects

`enqueue-object` uploads the blob as today and schedules only the small reference envelope, forwarded unchanged. The
blob isn't reaped while scheduled. Cancelling an envelope schedules its blob's deletion through the shared reaping
helper.

## Pubsub component

Apps publishing through Dapr's pubsub API pass `deliverAt` (RFC 3339) as publish metadata; the `pubsub.daprmq`
components set it as the item's `deliverAt`.

## Limits and costs

- Per item: one append when scheduled; one forward and one pop when delivered, batched up to 1,000 per target call.
- One `idem_` marker per item delivered without a caller key, kept for the dedup TTL.
- One Dapr Scheduler job per target with pending items.
- Lateness: up to about 1 s after `deliverAt` plus reminder latency; after a target failure, up to the current
  back-off once it recovers.
- One actor takes every scheduled write and delivery for its target, so scheduled enqueues wait while a delivery turn
  runs.
- No horizon cap. Only `sched_hours` grows with how far ahead items are scheduled (about 8,760 entries for a year of
  hourly schedules), and it is never read by a dequeue.
