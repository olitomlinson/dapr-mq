# Size-based segments

**Status:** implemented (2026-12-21): the topic relay cap in #157, the rest in #158. Builds on the transport limits in #154 and the size refusals in #155. Mostly for deployments that
run with large payload offload turned off ([large-payload-offload.md](large-payload-offload.md)).

## Context

A queue stores its items in segments of 100, one state key each. Every enqueue rewrites the tail segment and every
dequeue rewrites the head one, and each write goes through the Dapr sidecar, which refuses a body over
`dapr.io/max-body-size` (16 MiB in our Helm chart).

With offload on, an inline item is at most 64 KiB, so a segment is at most 6.25 MiB. Not every user can run a Binary Store,
though, and with offload off (`DAPRMQ_INLINE_MAX_BYTES=0`) an item can be any size while a segment still holds 100 of them.
At a 16 MiB limit:

| Item size | Items before the tail segment is too large to rewrite |
|---|---|
| 200 KB | about 80 |
| 1 MB | about 16 |
| 9 MB | 1 |

- **Enqueue** is refused with a 413 until consumers take some of the waiting items. Whether an item is accepted depends on what
  is already queued, which a producer can't see or plan for.
- **Lapsed locks** are merged into the head segment. If that makes it too large, the save fails on every later dequeue, and the
  queue is stuck until an operator raises the limit.
- **Topic relay** sends a subscriber up to 100 items in one call, whatever their size (`RelayBatchSize`). Over the limit
  it fails on every tick, and after an hour of failures the subscriber is blacklisted
  (`CircuitBreakerBlacklistAfterSeconds`).

Raising `dapr.maxBodySize` moves these points but doesn't remove them.

There is also a cost with offload on. A segment filling up with 64 KiB items is rewritten on every enqueue, at about 3 MiB on
average, to add 64 KiB.

## Proposal

Close a segment when it reaches 100 items **or** `SegmentMaxBytes` of inline item JSON, measured as stored
(`ItemJsonConverter.StoredSize`). An item larger than `SegmentMaxBytes` gets a segment to itself.

`SegmentMaxBytes` defaults to 2 MiB (`DAPRMQ_SEGMENT_MAX_BYTES`, Helm `segmentMaxBytes`). Items under about 20 KB still
reach 100 first, so nothing changes for them. A tail full of 64 KiB items is rewritten at about 1 MiB on average, not 3 MiB.

### What it guarantees

With a sidecar limit `L`, `S` = `SegmentMaxBytes` and 1 MiB (`E`) for everything besides payloads:

| Save | Largest size | At the defaults |
|---|---|---|
| Enqueue | request + `S` + `E` | request up to 13 MiB |
| Locked dequeue, lapsed locks | 8 MiB moved (`TurnInlineMaxBytes`), or one larger item, + `S` + `E` | 11 MiB, or 13 MiB item + 3 MiB |

So the largest item is `L - S - E`: 13 MiB at the default limit. Any item up to that size is accepted however full the queue is,
and every item accepted can later be locked, restored and dequeued. The 413 no longer depends on the queue's contents, so
its "retry once consumers have taken the waiting items" advice goes away.

### Changes

- **`SegmentedQueue.AppendAsync`** starts a new segment when the tail holds 100 items, or when it isn't empty and adding the
  item would pass `SegmentMaxBytes`.
- **`QueueMetadata.TailBytes`** (nullable) records the tail's size, so an enqueue doesn't measure the whole tail each time.
  When it is missing, the tail is measured once.
- **`SegmentedQueue.MergeAtHeadAsync`** splits the merged items by both limits. It rewrites the existing head segment only
  when they fit in it or fall between its items; otherwise they go in new segments in front of it. Without this, restoring items
  in front of a 13 MiB item would rewrite that item too.
- **An extra save for two very large items.** When competing consumers return items A and then B, B belongs behind A, so A has to
  move to a lower segment. If A is over `SegmentMaxBytes`, one save might not hold both, so A's copy is saved first. Nothing
  refers to that copy until the final save, so the turn is still all or nothing.
- **`SegmentedQueue.OffloadAsync`** (unloading segments from memory) currently skips a segment that doesn't hold exactly 100 items.
  Any segment that isn't the tail is closed, so that check goes.
- **`ScheduleActor`** uses the same limits. A schedule id contains its segment number, which `NextSegmentAsync` works out
  separately from `AppendAsync`; the two must share one rule.
- **Topic relay** stops a subscriber's batch at `TurnInlineMaxBytes` as well as at 100 items. Scheduled delivery and the
  expiry sweep stop before passing it; today they stop one item after.
- **`DequeueLockedResponse`** stops serializing its deprecated `ItemJson`, which sends the first item twice. With a gateway,
  that halves the largest item a locked dequeue can return.
- **`SaveLimit`** checks the request plus `S`, not the current tail, and refuses any single item over the maximum. A request
  over many priorities or delivery times rewrites a tail for each, so those are still measured as well.
- **`PayloadStoreConfig.Validate`** uses `S` in place of 100 x `InlineMaxBytes`, so raising `blobStore.inlineMaxBytes` no longer
  requires raising `dapr.maxBodySize` as well.

### Upgrades

No migration. Readers walk segments by number and take whatever each one holds. A segment that is already over the limit stays
as it is until it is dequeued; the next enqueue starts a new one after it. During a rolling upgrade an old worker may
append to a segment a new one had closed, which is only as large as today. It also drops `TailBytes`, which is then
measured again.

## What it doesn't solve

- **An item over the maximum** still needs a higher `dapr.maxBodySize`, or offload.
- **The SDKs' 16 MiB receive limit** for `Consume` is separate and unchanged.
- **Large requests.** A request over about 13 MiB is still refused. It could be saved in several commits, but then an
  enqueue would no longer be all or nothing.

## Alternatives considered

- **Raise `dapr.maxBodySize` only.** What we document today. It costs memory in every sidecar and worker, and the queue can still
  reach the new limit.
- **One state key per item.** No segment to outgrow, but a dequeue of 100 small items becomes 100 reads and deletes. Segments exist
  to avoid that.
- **A lower item count.** 10 items per segment would allow 1 MB items, and cost every queue of small items ten times
  the keys.

## Open questions

1. **Is 2 MiB the right default?** It should cut write volume for 10 to 64 KiB items at the cost of more keys. Measure with
   the perf suite at 1, 2 and 4 MiB to confirm it.
   - *Resolved:* yes, the perf comparison confirmed 2 MiB. At 1 MiB an ordinary 10 KB message would already close segments
     early. [TUNING.md](../../docs/TUNING.md#segmentmaxbytes) says when to change it.
2. **Can the default sidecar limit come down?** The 8 MiB `TurnInlineMaxBytes` becomes the largest part of a save. Lowering
   that as well could bring us close to Dapr's own 4 MiB default, with smaller dequeue batches.
   - *Recommendation:* leave it until this has been measured.
3. **Should the relay fix go first?** It is small, independent of segments, and can blacklist a healthy subscriber.
   - *Resolved:* yes, in #157.

## Phases

Tests first in each, on a stack with offload turned off as well as the default one.

1. **Topic relay byte cap.** 100 published items of 200 KB reach every subscriber.
2. **Byte-limited segments** in `SegmentedQueue`, for `QueueActor` and `ScheduleActor`. A queue of 1,000 items of 200 KB
   is enqueued, locked, left to lapse and drained in order. Two 12 MiB items do the same.
3. **`SaveLimit`, `Validate`, Helm and docs** move to the new maximums.
4. **Perf run** to settle question 1.
