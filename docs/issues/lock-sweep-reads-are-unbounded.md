# The lock-expiry sweep spends its reads on locks that are already settled

**Status:** Fixed in code, not yet re-measured under load. This page first reported unbounded sweep reads, measured on 2026-10-17 and 2026-10-18. It was re-evaluated on 2026-12-30, after actor reentrancy was turned off. It stays open until the load test below is rerun.

**Severity:** Medium until re-measured (originally High for a plain queue with a large, bursty backlog and many streams).

**Affects:** `SweepExpiredLocksAsync` on plain queues ([QueueActor.cs](../../server/src/DaprMQ/QueueActor.cs)). It runs at the top of every `Dequeue` and `DequeueLocked`, so on every Consume-stream refill. Session actors prune their own index and aren't affected.

---

## What was fixed, and when

| Problem | State |
|---|---|
| The sweep's budget (`DAPRMQ_LOCK_SWEEP_BATCH_SIZE`, default 200) counted restored locks, not reads, so one sweep could read thousands of rows | Fixed 2026-10-18 (`10d952b9`): every read counts, and the next sweep resumes where the last stopped |
| A renewed lock's old index entry was read again on every sweep | Fixed 2026-10-18 (`164cadc4`) |
| Every call started with an empty state cache, because reentrancy was on | Fixed 2026-10-19 by turning reentrancy off ([ADR 0003](../ADR/0003-disable-actor-reentrancy.md)), except for settled locks, below |
| Settled locks still cost a read each, used the budget, and grew the actor's cache | Fixed by the settled-lock set, below |

## The remaining problem: settled locks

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

Throttling the sweep, adding jitter to lock TTLs and splitting buckets into chunks were suggested here originally. None is worth doing unless the load test shows a need.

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

The slow turns also triggered [dapr/dapr#10835](https://github.com/dapr/dapr/issues/10835), since resolved: see [actor-turns-overlap-when-callers-cancel.md](resolved/actor-turns-overlap-when-callers-cancel.md).

## How to re-measure

1. On kind, run `examples/keda/test/load.sh --publishers 10 --messages 10000 --publish-mode batch --ramp-interval 0` with the examples worker at `autoscale.maxReplicaCount=100`, `workerMaxHandlers=1`, `workerBatchSize=100` and `workerItemDelayMs=1`.
2. Add temporary logging to `SweepExpiredLocksAsync`: a `Stopwatch`, counters for ids dropped from memory, read and gone, still live, and restored, and a warning at 500ms or more. Also time each call, from `OnPreActorMethodAsync` to `OnPostActorMethodAsync`.
3. Set the actor hosts to log at Warning, and stream their logs to a file with `kubectl logs -f` for the whole run. At default verbosity the kubelet rotates the logs away within minutes.

Move this page to `resolved/` if sweeps stay short and the run drains.
