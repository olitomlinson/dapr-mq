# Sessions end to end: fairness and correctness

An analysis of how sessions move from enqueue to claim to lease end, judged on two properties: **fairness** (a session that has waited longer with work is claimed before a newer one) and **correctness** (a session with work is never missed). Companion to [sessions.md](sessions.md). Written against `main` at the time of writing; line links may drift.

## 1. High-level summary

Actors involved:
- **Session actor**: a `QueueActor` with id `{queueId}-session-{sessionId}`. It holds the items and the lock state, and it enforces the lease.
- **SessionCoordinatorActor** (same id as the queue): holds the directory (64 hash buckets `dir_{n}` of `SessionEntry`), the **ReadyQueue** (a FIFO of `ReadyItem(sessionId, seq)` in segments `ready_{n}`), the leases (`session-lock_{id}`) and `dir_summary`.
- **SessionActivityReporter**: an in-memory service on each worker. It runs outside actor turns and is the only path that registers a session.

Sequences:
1. **Enqueue**: the API routes to the session actor. The actor arms a registration backstop reminder if needed, then saves. After the turn it calls `Observe(hasWork=true)`.
2. **Registration (async)**: the reporter sends `ReportSessionChanges(Active)`, and the coordinator marks the entry Active and appends it to the ReadyQueue tail.
3. **Claim**: `AcceptSession` (any-available) pops the ReadyQueue head, skipping stale, Idle or leased entries. `SetSessionLease` goes to the session actor, and the coordinator then saves the lease and arms the lease reminder.
4. **Consume**: `DequeueLocked`/Ack/Nack run on the session actor and are gated by the lease. The stream renews via `RenewSessionLease` at half the lease length.
5. **Lease end**: Release (`ClearSessionLease` returns the remaining count) or expiry (a reminder, plus a state read). Then `ApplyLeaseEnd` re-appends the session to the ReadyQueue tail if it has work, or marks it Idle.
6. **Going empty**: the reporter debounces 30 s, then sends Empty. The coordinator applies it (or defers it inside the 30 s deferral window) and marks the entry Idle.
7. **Eviction pass** (a 30 s reminder): repairs lapsed leases, reads due entries, evicts Idle+empty entries, promotes lost Actives, demotes lost Empties, and backs off live ones.

The catalog maintained outside the enqueue and dequeue transactions is steps 2, 6 and 7. The session actor's enqueue/dequeue turn never touches the coordinator. The directory converges afterwards through the reporter, with the backstop reminder and the eviction pass as safety nets.

## 2. Step-by-step detail

### Step 1: Enqueue ([QueueController.cs:116-161](../../server/src/DaprMQ.ApiServer/Controllers/QueueController.cs#L116-L161), [QueueActor.cs:1371](../../server/src/DaprMQ/QueueActor.cs#L1371))
- All items in a request must share one `sessionId`, so the request is a single-actor transaction. If any item has a future `deliverAt`, the whole request goes to `ScheduleActor`, which enqueues it later through this same path.
- Before staging anything, `TryArmRegistrationBackstopAsync` ([QueueActor.cs:519](../../server/src/DaprMQ/QueueActor.cs#L519)) runs. Unless this worker's reporter already has `LastSent == true` (and the lease has not lapsed), it registers a one-shot durable reminder `session-registration` (30 s). If it cannot arm it, the enqueue fails with `UNAVAILABLE`. **This is the key correctness anchor: no enqueue succeeds without either a known-Active registration or a durable reminder.**
- After the turn commits, `OnPostActorMethodAsync` → `AfterActorMethodAsync` ([QueueActor.cs:592](../../server/src/DaprMQ/QueueActor.cs#L592)) calls `Observe(hasWork = queued + locked > 0)` in memory.

### Step 2: Registration ([SessionActivityReporter.cs](../../server/src/DaprMQ.ApiServer/Services/SessionActivityReporter.cs), [SessionCoordinatorActor.cs:144](../../server/src/DaprMQ/SessionCoordinatorActor.cs#L144))
- When `Observe(hasWork)` sees a session not yet sent as Active, it kicks that queue's sender immediately. Each queue has one sender with at most one call in flight, batches of up to 500, a 5 s timeout, and backoff from 100 ms to 5 s.
- A change is marked sent only on success. A deferred change goes back to unknown (`LastSent = null`), and retries carry the *current* state, not the original one.
- On the coordinator, `ApplyChangesAsync` handles `HasWork=true` as follows. It sets `_lastActiveAt` (in memory). If the entry is already Active it does nothing. Otherwise it runs `MarkActiveAsync`, which **appends to the ReadyQueue tail** if the entry is not queued and not leased. The lease read is skipped for brand-new entries. The turn ends with one save.
- The backstop reminder ([QueueActor.cs:557](../../server/src/DaprMQ/QueueActor.cs#L557)) fires after 30 s, possibly on a new worker. If the session still has work, it calls `Observe(true)`, and it re-arms until the reporter confirms.
- A targeted `AcceptSession` for an unregistered session also self-registers it via `TryAddFromSessionStateAsync` ([SessionCoordinatorActor.cs:266](../../server/src/DaprMQ/SessionCoordinatorActor.cs#L266)). That path marks it Active but **not queued**.

### Step 3: Claim ([SessionCoordinatorActor.cs:301-422](../../server/src/DaprMQ/SessionCoordinatorActor.cs#L301-L422))
- **Any-available** works through the ReadyQueue head like this:
  - It peeks the head. If the item is stale (`entry.ReadySeq != item.Seq`), it pops it without counting an attempt (at most 500 per call).
  - If the entry is live but Idle or leased, it pops it and clears `ReadySeq`.
  - Otherwise it runs `ClaimAsync`, which calls `SetSessionLease` on the session actor *before* staging anything. That call first sweeps a lapsed lease's locks back to the front, then caches the lease. On success the coordinator stages `session-lock_{id}`, pops the head, and registers the reminder `session-{id}` (one-shot, for the lease length).
  - If the session actor is unreachable, the coordinator moves the item to the tail, carries on, and returns `SESSION_ACTOR_UNAVAILABLE` (502) if nothing was claimed.
  - It stops after 16 attempts, or when it reaches a session it already tried in this call. If nothing is claimable it returns `NO_SESSIONS_AVAILABLE` (204).
  - The whole thing is one coordinator turn with one save.
- **Targeted**: it checks the entry exists (or self-registers), then checks the session is not leased, then claims. The ReadyQueue item stays where it is and is later dropped as "leased" when it reaches the head.
- `ReleaseAndAcceptSession` runs release and then accept in one turn, for the gRPC handoff in [SessionReleaseHandoff.cs](../../server/src/DaprMQ.ApiServer/Services/SessionReleaseHandoff.cs).

### Step 4: Consume ([DaprMQGrpcService.cs:934-1290](../../server/src/DaprMQ.ApiServer/Services/DaprMQGrpcService.cs#L934-L1290))
- `DequeueLocked`, Ack, Nack and DeadLetter all go to the session actor and are checked by `TryAuthorizeSessionLease` ([QueueActor.cs:404](../../server/src/DaprMQ/QueueActor.cs#L404)). The coordinator is not involved.
- Each item lock's expiry equals the lease expiry. Locks are reclaimed in bulk, and to the front, only when the lease lapses ([QueueActor.cs:895](../../server/src/DaprMQ/QueueActor.cs#L895)).
- The stream renews every `lease/2` via the coordinator's `RenewSessionLease`, which re-syncs the lease to the session actor. The reminder is not moved; when it fires it re-arms for the time that is left.
- Idle drain: when nothing has been delivered and nothing is in flight for `sessionIdleTimeoutSeconds`, the stream sends `SessionDrained`. Its lease is then parked for the handoff, or released.

### Step 5: Lease end ([SessionCoordinatorActor.cs:501-671](../../server/src/DaprMQ/SessionCoordinatorActor.cs#L501-L671))
- **Release**: the coordinator removes the lease record and unregisters the reminder. It then calls `ClearSessionLease` (2 s timeout), which returns `Remaining`. If that call fails, `remaining=null` and the session is treated as having work.
- **Expiry**: the reminder fires. If the lease was renewed, it re-arms. Otherwise it removes the record, reads the session's state directly (2 s timeout, no activation), and on failure treats the session as having work. It does **not** tell the session actor; the actor finds the lapse on its next call.
- `ApplyLeaseEndAsync`:
  - `remaining == 0` → `MarkIdle`.
  - otherwise → `MarkActiveAsync`, which **re-appends to the ReadyQueue tail**.
- The session actor's reporter record is reconciled afterwards. `ClearSessionLease` observes with `reported: true`. A lapsed lease is seen by the next call, which triggers `ResetReported`.

### Step 6: Going empty
- The reporter sends Empty only on the 10 s tick, and only after the session has stayed empty for 30 s (`EmptyDebounce`). A deactivating session skips the debounce.
- The coordinator defers an Empty that arrives within 30 s of the last Active mark (`DeferralWindow`). This guards against an older Empty from worker A overtaking a newer Active from worker B. Because the window lives in memory, after activation every Active entry counts as marked at `_activatedAt`.
- `MarkIdle` leaves `ReadySeq` alone, so an Idle session's item is dropped at the head.

### Step 7: Eviction pass ([SessionCoordinatorActor.cs:679](../../server/src/DaprMQ/SessionCoordinatorActor.cs#L679))
The pass runs every 30 s while `TotalCount > 0`, and each run is capped at 250 ms and 64 reads.
1. **Repair**: any entry that is Active, not queued and not leased is pushed to the tail without a read. This catches lost lease reminders and targeted self-registrations.
2. **Due entries** (`NextCheckAt <= now`, oldest first), when not leased, are read directly from the store:
   - Idle and empty: removed from the directory.
   - Idle with work: promoted (a lost Active report).
   - Active and empty: demoted (a lost Empty report).
   - Active with work: backed off 2 h → 4 h → … → 24 h, and enqueued if not queued.
3. If the pass stopped early, a catch-up reminder runs 2 s later.

## 3. Fairness assessment

**What the ReadyQueue orders by.** It orders by *when the coordinator last marked the session claimable*: its registration, or the end of its last lease. It does not order by the age of a session's oldest message. After a lease ends with work left, the session goes to the **tail**. The scheme is therefore FIFO-of-arrival plus round-robin: a session that has just been served waits behind every session that became ready while it was leased. Under that definition the head is always the longest-waiting claimable session. "Oldest message first" across sessions is not implemented.

Cases where a session is claimed later than its arrival order implies:

| # | Case | Delay | Where |
|---|---|---|---|
| F1 | Sessions whose Active reports go in one batch are appended in `Dictionary` iteration order, not enqueue order. Reports from several workers append in arrival order. | about one report round trip | [SessionActivityReporter.cs:241](../../server/src/DaprMQ.ApiServer/Services/SessionActivityReporter.cs#L241) |
| F2 | A lost report (worker crash, coordinator unreachable) is registered by the backstop. The session queues behind everything registered in the meantime. | 30 s+ | [QueueActor.cs:557](../../server/src/DaprMQ/QueueActor.cs#L557) |
| F3 | Enqueue races an in-flight Empty report: `Observe(true)` sees `LastSent==true` and doesn't kick. The Empty then lands with `LastSent=false`, so Active is sent only on the next tick. The backstop wasn't armed, because `IsReportedActive` was true at enqueue time. | up to 10 s (the tick) | [SessionActivityReporter.cs:85](../../server/src/DaprMQ.ApiServer/Services/SessionActivityReporter.cs#L85) |
| F4 | Targeted accept of an unregistered session (`TryAddFromSessionStateAsync`) marks it Active but **not queued**, and the entry is saved even if the claim then fails (`SESSION_ACTOR_UNAVAILABLE`). Later Active reports are no-ops because the entry is already Active. It reaches the ReadyQueue only through the eviction repair. If the claim succeeds there's no gap: the lease end re-queues it. | up to 30 s | [SessionCoordinatorActor.cs:288](../../server/src/DaprMQ/SessionCoordinatorActor.cs#L288), [:162](../../server/src/DaprMQ/SessionCoordinatorActor.cs#L162) |
| F5 | A session whose actor can't be reached at claim time is moved to the tail and loses its place. | a full ReadyQueue cycle | [SessionCoordinatorActor.cs:348](../../server/src/DaprMQ/SessionCoordinatorActor.cs#L348) |
| F6 | A lapsed lease whose reminder didn't fire is re-queued only by the eviction repair. | up to 30 s | [SessionCoordinatorActor.cs:706](../../server/src/DaprMQ/SessionCoordinatorActor.cs#L706) |
| F7 | A parked handoff lease (a drained session) holds the session for the handoff window. Harmless, because it was empty. | window | [SessionReleaseHandoff.cs](../../server/src/DaprMQ.ApiServer/Services/SessionReleaseHandoff.cs) |
| F8 | A claim can return 204 while claimable sessions exist deeper in the queue: 16 Idle or leased live items at the head, or 500 stale items. Each call pops what it skips, so the queue makes progress. The cost is consumer poll latency, not a skipped session. | one consumer poll | [SessionCoordinatorActor.cs:308-325](../../server/src/DaprMQ/SessionCoordinatorActor.cs#L308-L325) |

F1 and F5 are inherent to the design. **F3 is the most notable** (F4 is rarer), because they are avoidable gaps: a newer session can overtake an older one by 10–30 s.

## 4. Correctness assessment: can a session with work be missed?

**Invariant (as designed).** Every session with work eventually becomes an Active, queued, unleased entry. These four mechanisms enforce it, in order of how fast they act:
1. A reporter Active send right after the turn (milliseconds).
2. The durable backstop reminder, armed *before* any enqueue commits unless the coordinator already has the session as Active. If it can't be armed, the enqueue fails.
3. Lease end, which treats any unknown outcome (a failed `ClearSessionLease` or state read) as "has work" → re-queue.
4. The eviction pass: repair, which queues Active+unqueued+unleased entries; and due reads, which promote Idle entries that have work (within the 10-min `Grace`).

Each failure mode, and what covers it:

| Failure | Covered by | Verdict |
|---|---|---|
| Worker dies after the enqueue commits, before the report | Backstop reminder (durable, 30 s) | ✅ |
| Report fails or times out | Sender retries with the *current* state | ✅ |
| Old Empty from worker A overtakes new Active from worker B | 30 s `DeferralWindow`; `ReportCallTimeout` (5 s) < window | ✅ as long as timeouts hold. The window is memory-only, but after activation everything counts as marked at activation |
| Empty applied, then enqueue (`LastSent=false`) | `IsReportedActive` false → backstop + kick | ✅ |
| Enqueue while Empty in flight (F3) | Next tick resends; eviction `Grace` read as a last resort | ✅ late, ≤10 s |
| Lease reminder never fires (scheduler down) | Eviction repair: Active+unqueued+unleased → tail | ✅ ≤30 s |
| `ClearSessionLease` or post-expiry read fails | `remaining=null` → treated as work → re-queued | ✅ fails safe; may queue an empty session, which a claim then drains |
| `SetSessionLease` OK but the coordinator save fails | No lease record and the head is still in place, so the next claim overwrites the actor's cached lease | ✅ |
| Session actor has a lapsed lease with locked items | Next `SetSessionLease` sweeps the locks to the front first; `LockCount` counts as work | ✅ |
| Eviction deadline hit | Unread entries left as they were; 2 s catch-up | ✅ |
| Session dead-letter queues | Excluded from registration (`TryGetSessionIdentity`) | ✅ intended |

**Residual risks** (none loses data; they delay or depend on assumptions):
- **R1. The reporter's `LastSent=true` goes stale after a coordinator-side demotion.** An eviction read can demote a session to Idle while its worker still has `LastSent=true`. This happens when the read lands during the 30 s Empty debounce, or while the worker's Empty send keeps failing. If an enqueue happens then, `TryArmRegistrationBackstopAsync` sees `IsReportedActive` and arms no backstop, and `Observe(true)` sends nothing because `LastSent` is already true. The outcome depends on what happens next:
  - **Normal case:** the Idle entry's `Grace` read (10 min) finds the work and promotes it. The session is late by up to 10 min, not lost.
  - **Stranding case:** the worker's Empty never lands, so `LastSent` stays true. The Grace read happens *before* the enqueue, finds the session empty and removes the entry. A later enqueue then creates nothing on the coordinator, and nothing re-registers the session until its actor deactivates and is reactivated by a new enqueue. This needs that worker unable to reach the coordinator for more than about 10 min while the coordinator's eviction pass keeps running, which is a partition-like condition. It is rare, but it is the one path found that can strand a session.
  - **Suggested test:** demote a session via an eviction read while its reporter has `LastSent=true`, then enqueue, and assert the session becomes claimable. **Suggested fix:** have the coordinator's demote and evict invalidate the worker's belief. Or arm the backstop when the session goes from empty to non-empty even if `IsReportedActive`, since that transition costs one reminder.
- **R2. Clock reliance.** Lease checks compare wall clocks across coordinator, session actor and gateway (`ToUnixTimeSeconds` on the actor rounds down to whole seconds). Skew narrows or widens the lease guard, but the claim ordering (SetSessionLease before commit) keeps exclusivity on the session actor itself.
- **R3. Scaling, not correctness.** Every eviction pass walks all 64 buckets and lease-checks each Active+unqueued entry. Bounded by 250 ms; under very large directories, due reads can be starved by the repair loop hitting the deadline.

## 5. The out-of-transaction catalog mechanism

**Design.** The session actor's enqueue/dequeue turn is atomic and never calls the coordinator. The directory and ReadyQueue are a *derived, eventually consistent index* over the session actors' state. The coordinator's own turns are atomic too, with one save per turn. So the two sides are separate transactions, joined by messages that may be lost, delayed or reordered.

**How divergence is bounded:**

| Belief → reality | Converges via | Worst-case lag |
|---|---|---|
| Coordinator thinks empty, session has work | Reporter Active (immediate); backstop (30 s); Grace read (10 min) | ms → 30 s; 10 min under R1 |
| Coordinator thinks has work, session empty | Reporter Empty (debounce 30 s + tick 10 s); lease end `remaining=0`; backstop read (1 h, doubling to 24 h) | 40 s → 24 h. Harmless: the cost is a wasted claim and an inflated `ActiveCount` for KEDA |
| Lease lapsed, not re-queued | Lease reminder; eviction repair | lease length → +30 s |
| Session actor holds a lapsed lease | Sweep at the next claim or call (the actor decides itself) | until the next touch |

**Asymmetry by design.** The system fails *towards* "has work": unknown outcomes re-queue, and the deferral rule holds back Empty, not Active. False positives cost a wasted claim. False negatives cost a missed session, and those are guarded by the durable backstop. That is the right bias.

**Weak spots:**
1. **The `LastSent` cache is the only gate on the backstop** (R1). The coordinator can change its belief through an eviction read without telling the worker. Lease expiry has `ResetReported` for exactly this reason; demotion and eviction have no equivalent.
2. **Ordering in the ReadyQueue is set by report arrival**, not by enqueue commit (F1–F4). For strict "oldest first", the ReadyQueue would need ordering by a timestamp from the session actor, e.g. the oldest item's enqueue time carried in `SessionChange`, rather than append order.
3. **`_lastActiveAt` is memory-only.** It is safe because activation conservatively defers all Empties for one window, but a coordinator that is rebalanced often keeps deferring Empties, which inflates `ActiveCount`.
4. **Single coordinator per queue**: all registration, claim and renew traffic serialises through one actor. That is a throughput limit, not a correctness one; see [session-lease-on-session-actor.md](../../proposals/open/session-lease-on-session-actor.md) and [session-coordinator-sharding.md](../../proposals/done/session-coordinator-sharding.md) (phase 2, actual sharding, not built).

## 6. Bottom line
- **Correctness:** sound by construction for crashes, lost reports and scheduler outages, with one narrow stranding path (R1) that deserves a test.
- **Fairness:** round-robin FIFO by readiness time, with delays of 10–30 s around report races (F3, F4) and unreachable actors (F5). It is not "oldest message first".
