# The lock-expiry sweep spends its reads on locks that are already settled

**Status:** Resolved 2026-12-30 by [#177](https://github.com/olitomlinson/dapr-mq/pull/177). Under load on CI, the queue no longer slows down once locks start coming due (see [Results](#results)). This page first reported unbounded sweep reads, measured on 2026-10-17 and 2026-10-18, and was re-evaluated after actor reentrancy was turned off.

**Severity:** was High for a plain queue with a large, bursty backlog and many streams.

**Affects:** `SweepExpiredLocksAsync` on plain queues ([QueueActor.cs](../../../server/src/DaprMQ/QueueActor.cs)). It runs at the top of every `Dequeue` and `DequeueLocked`, so on every Consume-stream refill. Session actors prune their own index and aren't affected.

---

## What was fixed, and when

| Problem | State |
|---|---|
| The sweep's budget (`DAPRMQ_LOCK_SWEEP_BATCH_SIZE`, default 200) counted restored locks, not reads, so one sweep could read thousands of rows | Fixed 2026-10-18 (`10d952b9`): every read counts, and the next sweep resumes where the last stopped |
| A renewed lock's old index entry was read again on every sweep | Fixed 2026-10-18 (`164cadc4`) |
| Every call started with an empty state cache, because reentrancy was on | Fixed 2026-10-19 by turning reentrancy off ([ADR 0003](../../ADR/0003-disable-actor-reentrancy.md)), except for settled locks, below |
| Settled locks still cost a read each, used the budget, and grew the actor's cache | Fixed by the settled-lock set, below |

## The last problem: settled locks

`Acknowledge` leaves the bucket index alone, so that settling stays O(1). The sweep therefore meets the id of every settled lock once its bucket comes due, and looked each one up. With reentrancy off, that had three costs:

1. **A store read each.** `Dapr.Actors` evicts a removed key from the actor's cache when it saves, so the lookup always goes to the store.
2. **A cache entry that is never released.** The SDK caches the "not found" answer. The cache now lasts for the whole activation, and a busy queue never deactivates. Every save also walks the whole cache. Measured against the `Dapr.Actors` 1.19.0 state manager with a fake store that answers instantly:

   | Settled locks swept | Memory held | Time per save, before any store latency |
   |---|---|---|
   | 1,000 | under 1 MB | 0.2 ms |
   | 100,000 | about 30 MB | 1.2 ms |
   | 1,000,000 | about 280 MB | 22 ms |

3. **Budget.** One `DequeueLocked` can index 1,000 locks, but a sweep could clear only 200 entries. With refills averaging more than 200, the index would outgrow the sweep, and expired locks behind the settled ones would be redelivered late. This follows from the code; it wasn't observed.

## The fix

The actor keeps the ids of the locks it has settled in memory (`_settledLocks`). When the sweep meets one, it drops the index entry without a read and without using the budget.

- An id is added only **after** the save that removed its lock succeeds. The sweep drops these ids unchecked, so remembering a lock that still exists would strand its item.
- The set is lost when the actor deactivates. The sweep then falls back to reading those ids, within the budget.
- An id leaves the set when its index entry is dropped, so the set is bounded by the entries still in the index.

## What is left

- **Fallback reads still leave "not found" entries.** This covers ids settled before the last activation, and a lock with entries in more than one bucket because it was renewed: the first entry uses up the remembered id, and any later one is read.
- **Bursts still share buckets.** Expiry buckets are 5 seconds wide, so locks taken together land together.
- **A changed bucket is still rewritten whole.** Settled ids now go in one pass, which avoids most repeat rewrites. A large bucket of locks that really have expired is still rewritten on each sweep, 200 fewer at a time.

Throttling the sweep, adding jitter to lock TTLs and splitting buckets into chunks were suggested here originally. The results below show no need for any of them.

## Results

Both comparisons are `main` just before the fix (`a832d7dc`) against the fix (`0c4f9ce3`), on 2026-12-30. Every run handled all 100,000 messages.

### CI

`perf-extreme.yml` queue drain: 20 replicas requested (18 at peak), 10 handlers each, 200ms per item, 60-second lock TTL, three runs per version ([before](https://github.com/olitomlinson/dapr-mq/actions/runs/52782285925), [after](https://github.com/olitomlinson/dapr-mq/actions/runs/52782315635)).

| Mean of three | Before | After |
|---|---|---|
| Time to drain | 207s (199–221s) | 130s (127–132s) |
| Rate from 80s to the end | about 455 msg/s | 899 msg/s |
| Average queue actor call | 541ms | 30ms |

Before the fix, throughput peaked at about 850 msg/s, then fell to around 430 once locks taken early in the run came due. After it, throughput held at about 900 msg/s, the most that 180 handlers taking 200ms each can do.

The two versions ran on different shared runners, and the second was probably faster: session drains, which the fix doesn't touch, also took 34% less time (469s to 308s). So the 37% shorter drain isn't all due to the fix. The slowdown disappearing within each run is the stronger evidence.

### Local, with sweep logging

The test in [How to re-measure](#how-to-re-measure), two runs per version on an M5 Pro:

| | Before | After |
|---|---|---|
| Time to drain | 43s, 46s | 46s, 40s |
| Reads of settled locks | 19,625 and 6,544 | 0 and 0 |
| Total time sweeping | 5.3s and 1.4s | under 0.1s |
| Slowest sweep | 114ms and 71ms | 5ms and 9ms |
| Most entries in an actor's state cache | 19,633 and 6,552 | 1,846 and 1,944 |

The wasted reads are gone, but this machine is fast enough that they didn't affect drain time. The October collapse, where runs never drained, didn't recur on either version. Those runs were on an M1, so their timings aren't comparable with these.

## Original measurements

From a 100,000-message KEDA load test on a local kind cluster (81 workers × 1 handler, window 100, 1ms per item), **before all of the fixes above**. They don't describe current behaviour. From 603 sweeps that took at least 500ms:

| Per slow sweep | Minimum | Median | Maximum |
|---|---|---|---|
| Time taken | 0.5s | 13.0s | 118.0s |
| Index entries held by the due buckets | 0 | 557 | 6,565 |
| …whose lock row was already gone | 0 | 100 | 5,354 |
| …whose lock hadn't expired yet | 0 | 0 | 990 |
| Expired locks restored | 0 | 200 | 200 (the budget) |

Long sweeps delayed `AcknowledgeBatch` past the gateway's 10-second settle timeout. Those locks then expired, were redelivered, and made the next sweep longer. The run never drained. With 10 workers × 10 handlers it drained in about 4 minutes.

The slow turns also triggered [dapr/dapr#10835](https://github.com/dapr/dapr/issues/10835), since resolved: see [actor-turns-overlap-when-callers-cancel.md](actor-turns-overlap-when-callers-cancel.md).

## How to re-measure

1. On kind, run `examples/keda/test/load.sh --publishers 10 --messages 10000 --publish-mode batch --ramp-interval 0` with the examples worker at `autoscale.maxReplicaCount=100`, `workerMaxHandlers=1`, `workerBatchSize=100` and `workerItemDelayMs=1`.
2. Add temporary logging to `SweepExpiredLocksAsync`: a `Stopwatch`, counters for ids dropped from memory, read and gone, still live, and restored, and a warning at 500ms or more. Also time each call, from `OnPreActorMethodAsync` to `OnPostActorMethodAsync`.
3. Set the actor hosts to log at Warning, and stream their logs to a file with `kubectl logs -f` for the whole run. At default verbosity the kubelet rotates the logs away within minutes.
