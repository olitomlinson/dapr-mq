# Exactly-once topic relay: a high-water mark on subscriber queues

**Status:** implemented (2026-12-22), branch `relay-high-water-mark`. **Depends on topic delete deleting its
subscriber queues** (see [Depends on](#depends-on)).

## Context

The topic relay can deliver a batch to a subscriber twice. The scheduled integration run on
2026-12-22 ([run 51027538559](https://github.com/olitomlinson/dapr-mq/actions/runs/51027538559))
failed `TopicBacklogOverTheLimit_ReachesASubscriberInOrder` with items 0–40 delivered, then 0, 1,
2… again. The same commit passed on push the day before.

What happens:

1. `EnqueueWithTimeoutAsync` stops waiting after `RelayTickTimeoutSeconds` (2 s), but the enqueue
   is not cancelled and can still commit ([TopicActor.cs:567-587](../../server/src/DaprMQ/TopicActor.cs#L567-L587)).
2. The relay counts the timeout as a failure and leaves the cursor where it was
   ([TopicActor.cs:687-692](../../server/src/DaprMQ/TopicActor.cs#L687-L692)).
3. The next tick sends the same items again. Nothing on the subscriber queue recognises them unless
   the publisher supplied an `IdempotencyKey`.

Before #157, relay batches were small and finished well inside 2 s. Since #157 a batch can be
8 MiB, which a slow runner, or a busy Postgres, can take longer than 2 s to commit.

A relay call carries up to `RelayBatchSize` (100) items, stopping before `TurnInlineMaxBytes`
(8 MiB) of inline JSON ([TopicActor.cs:634-661](../../server/src/DaprMQ/TopicActor.cs#L634-L661)).
In the failing test the items are about 200 KB each, so a call carried 41 of them.

## Proposal

**Each subscriber queue records the highest topic sequence it has accepted, and skips any relayed
item at or below it.** A resent batch is then harmless, so a timeout can no longer duplicate
anything. The relay timeout stays as it is (see [Timeouts](#timeouts)).

### High-water mark

Topic sequences only go up for the life of a topic, and the relay sends them to each subscriber
in order. One number per subscriber queue is enough to recognise a resend.

**Contract.** `EnqueueItem` gains `long? RelaySequence`
([Models.cs:18](../../server/src/DaprMQ.Interfaces/Models.cs#L18)):
- Only `TopicActor` sets it. The API server never maps it from a client request.
- It is not stored with the item. Segments, locks and dead-letter moves don't carry it.

**Relay.** Each item sent is stamped with its topic sequence:
`topicItem.Item with { RelaySequence = advanced }`
([TopicActor.cs:656](../../server/src/DaprMQ/TopicActor.cs#L656)). Nothing else in the relay
changes.

**Queue.** `QueueMetadata` gains `long? RelayedThroughSequence`. In `Enqueue`:
- An item with `RelaySequence <= RelayedThroughSequence` is skipped and counted in
  `ItemsDeduplicated`.
- Otherwise `RelayedThroughSequence` becomes the highest `RelaySequence` in the batch.
- Both are staged and committed by the turn's single `SaveStateAsync`, with the items.
- Independent of `DedupEnabled` and `IdempotencyKey`. A subscriber that turned dedup off is still
  protected, and an item with both a key and a sequence is checked against both.
- Items without a `RelaySequence`, such as a client enqueueing directly into a subscriber queue,
  are not affected.

**Why it holds**
- **Atomic.** If the timed-out call committed, the mark committed with it, and the resend is
  skipped. If it didn't commit, neither did the mark, and the resend goes in.
- **Ordered.** Actor reentrancy is off ([Program.cs:342](../../server/src/DaprMQ.ApiServer/Program.cs#L342)),
  so the subscriber queue runs the resend only after the slow call has finished. The resend sees
  whatever the slow call committed.
- **Per item, not per batch.** A resend can cover a different range from the first attempt, for
  example when more has been published in between. Comparing each item handles a partial overlap.
- **Resubscribe.** `Unsubscribe` then `Subscribe` reuses the queue `{topicId}-sub-{subscriberId}`.
  The new cursor is the topic's `NextSequence`
  ([TopicActor.cs:226-229](../../server/src/DaprMQ/TopicActor.cs#L226-L229)), which is above
  anything relayed before, so the mark needs no reset.

**Cost.** `Enqueue` already reads and writes `metadata`, so the mark adds no state reads or writes
([state-reads-breakdown.md](../../docs/performance/state-reads-breakdown.md)). The key-based
alternatives below add one read and one write per item, per subscriber.

### Timeouts

`RelayTickTimeoutSeconds` (2 s) is unchanged. With the mark, a slow subscriber still receives every
item, once:

1. A tick sends a batch. The relay stops waiting after 2 s, but the subscriber queue commits it.
2. After the backoff (2 s), the next tick resends it. Every item is at or below the mark, so all are
   skipped. The call is quick, the cursor moves on, and the circuit-breaker streak is cleared.

The streak clears every second attempt, so a slow but working subscriber is never blacklisted.
What a timeout still costs is a resend of up to 8 MiB that is thrown away, a backoff of about 2 s
per slow batch (roughly half the throughput while there is a backlog), and a warning in the log.
If that shows up in practice, see the timeout alternatives below.

## Depends on

**Correctness depends on topic delete deleting the topic's subscriber queues.** There is no topic
delete today, and this is a requirement on its design.

The mark relies on topic sequences never going back. A topic that is deleted and recreated under
the same id starts again at sequence 0. If its old subscriber queues survived, they would hold a
mark above every new item and silently drop them. Deleting the subscriber queues with the topic
removes their marks too, so a recreated topic starts with empty queues and no mark.

A broken dependency shows up as silent drops, not an error: the relay reports success and the
subscriber never sees the items. That is why topic delete must remove the subscriber queues, rather
than leave them for the user to clean up.

Until topic delete exists, a topic's sequences can only restart if someone deletes its state from
the store directly. That is outside what DaprMQ supports.

## Not changed

- **Publisher idempotency keys.** Still passed through and honoured, as today.
- **Cursor, reaper and generation logic.** The cursor still moves only after a successful enqueue.
- **HTTP sink subscribers.** The sink reads from the subscriber queue, after the dedup.
- **The relay's 8 MiB per-call cap** from #157.

## Alternatives considered

- **Relay-generated idempotency keys** (`relay:{seq}` when the publisher gave none). It reuses
  existing dedup but costs one `idem_*` read and one write per item, per subscriber: a 100-item
  relay call goes from 2 reads and 2 writes to 102 of each. The reads are sequential, which makes
  the timeout more likely. It also leaves one row per item per subscriber for the key TTL (24 h by
  default), shares a key space with publisher keys, and doesn't protect subscribers with
  `DedupEnabled=false`.
- **Keys generated in the SDKs.** This fixes a different retry, the client's own after a
  `DELIVERY_UNKNOWN`, and is worth its own proposal. It would leave the relay correct only for
  publishers using an SDK, at the same per-item cost.
- **A higher fixed timeout.** On its own it makes the duplicate rarer without removing it. With the
  mark it isn't needed, and every slow tick would stall publishes to the topic for longer, since the
  topic actor can't take a `Publish` until the relay's reminder turn ends.

Timeout alternatives. None is needed for correctness once the mark exists. They only reduce the
cost described in [Timeouts](#timeouts).

- **Adaptive timeout:** double a subscriber's timeout on each timeout, reset on success. It
  oscillates: the success that resets it is the quick resend whose items are all skipped, so the next
  full batch meets the baseline timeout again and times out.
- **Shrinking the batch:** halve the batch's byte cap on each timeout, restore it on success. It
  oscillates the same way. It also only helps when the slowness comes from size; a busy Postgres,
  an actor activation, or a subscriber queue busy with another turn is slow at any batch size.
- **A timeout scaled by batch bytes.** It needs a throughput figure that differs between deployments.
- **No backoff after a timeout** (keep it for other failures). The timed-out call most likely
  committed, so the resend is quick and can go on the next tick. It removes the backoff cost and
  keeps the 2 s cap on the relay turn. This is the cheapest of these if the cost matters.

## Tests (TDD order, per CLAUDE.md)

**Actor (`QueueActorTests`)**
1. Items with `RelaySequence` at or below `RelayedThroughSequence` are skipped and counted in
   `ItemsDeduplicated`.
2. A batch that overlaps the mark keeps only the items above it, in order.
3. Skipping happens with `DedupEnabled=false`.
4. The mark is staged and committed in the turn's one save, alongside the items.
5. Items without `RelaySequence` are not affected, and don't move the mark.

**Actor (`TopicActorTests`)**
6. Every relayed item carries its topic sequence as `RelaySequence`.

**Integration**
7. The existing `TopicBacklogOverTheLimit_ReachesASubscriberInOrder` covers the end-to-end case.
   A timeout can't be forced reliably from outside, so the actor tests do the proving.

## Open questions

1. **Topic delete.** It needs its own proposal. This one only needs it to delete the subscriber
   queues with the topic.
