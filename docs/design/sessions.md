# Implementation: Sessions for DaprMQ

## Context

DaprMQ Sessions add Azure Service Bus-style ordered sub-groups within a queue: a consumer calls `AcceptSession` to negotiate exclusive, time-boxed ownership of one session (either "any available" or a specific named session, for sticky routing), receives a lease it must heartbeat to keep, and loses it on heartbeat lapse (reclaimed for another consumer). Messages tagged with the same `SessionId` preserve strict relative order; different sessions on the same queue can be consumed in parallel.

**Why:** Give ordered sub-groups their own independent consumer without giving up per-group FIFO — the FIFO group/partition key use case, modeled on a leased-ownership pattern rather than a bare partition tag.

**Architecture:** Each session is a full, ordinary `QueueActor` instance, addressed by a derived id (`{queueId}-session-{sessionId}`). A separate, dedicated `SessionCoordinatorActor` type owns the session directory and lease issuance — it never stores queue items itself, mirroring how `TopicActor` delegates storage to sibling `QueueActor` instances rather than growing `QueueActor` (see [http-sinks.md](http-sinks.md) and [pubsub.md](pubsub.md) for the same coordinator-delegates-to-`QueueActor` shape applied elsewhere in this codebase).

## Architecture Overview

```
Enqueue (sessionId set) → routed by QueueController/DaprMQGrpcService →
                        QueueActor "{queueId}-session-{sessionId}" (plain QueueActor, unmodified)
                             │
                             │ after each method: Observe(hasWork), in-process
                             ▼
                        worker's SessionActivityReporter → ReportSessionChanges([sessionId, ...])
                          (sent at once, one call in flight     → SessionCoordinatorActor "{queueId}"
                           per queue; batches under load)          (SessionDirectory += sessionId)

AcceptSession(sessionId?, leaseSeconds) → SessionCoordinatorActor "{queueId}"
                             │
                             │ 1. SetSessionLease(leaseId, expiresAt) → session's QueueActor
                             │    (sync first - only on success does SessionCoordinatorActor commit)
                             ▼
                        SessionLockState written, "session-{sessionId}" reminder registered
                             │
                             ▼
                        200 { sessionId, leaseId, leaseExpiresAt }

Dequeue / DequeueLocked / Acknowledge / ExtendLock / DeadLetter (LeaseId set) → session's QueueActor
                             │
                             │ guard: ActiveSessionLeaseId must be unset, or match LeaseId
                             │        and ActiveSessionLeaseExpiresAt must not have passed
                             ▼
                        normal QueueActor logic (segments/priority/offload, unmodified)

ReleaseSession(sessionId, leaseId) → SessionCoordinatorActor "{queueId}"
                             │ 1. remove SessionLockState (frees the session immediately)
                             │ 2. best-effort ClearSessionLease → session's QueueActor
                             ▼
                        200 { success: true }  (idempotent - missing/already-released also 200)
```

### Sequence Diagram

The box diagram above shows the four independent flows; this shows one consumer's full life cycle against a single session, in call order, across the four participants (API is `QueueController`/`DaprMQGrpcService` - REST and gRPC unary go through the identical sequence).

```mermaid
sequenceDiagram
    participant Producer
    participant Consumer
    participant API as API<br/>(QueueController / DaprMQGrpcService)
    participant Coordinator as SessionCoordinatorActor
    participant SessionActor as Session QueueActor<br/>(derived id: queueId-session-sessionId)

    Producer->>API: Enqueue(item, sessionId)
    API->>SessionActor: Enqueue (routed to derived actor id)
    activate SessionActor
    Note right of SessionActor: Observe(hasWork) to the worker's reporter, in-process
    SessionActor-->>API: ok (doesn't wait on the coordinator)
    deactivate SessionActor
    Note over SessionActor,Coordinator: Reporter, straight away (one call in flight per queue)
    SessionActor->>Coordinator: ReportSessionChanges([sessionId, ...])

    Consumer->>API: AcceptSession(sessionId?, leaseSeconds)
    API->>Coordinator: AcceptSession
    activate Coordinator
    Coordinator->>SessionActor: SetSessionLease(leaseId, expiresAt)
    Note over Coordinator,SessionActor: Synced first - Coordinator only commits<br/>its own state if this succeeds
    SessionActor-->>Coordinator: ok
    Coordinator->>Coordinator: write SessionLockState,<br/>register "session-{id}" reminder
    Coordinator-->>API: { sessionId, leaseId, leaseExpiresAt }
    deactivate Coordinator
    API-->>Consumer: 200 lease

    Consumer->>API: Dequeue(leaseId)
    API->>SessionActor: Dequeue(LeaseId)
    Note right of SessionActor: guard: LeaseId must match<br/>ActiveSessionLeaseId, not expired
    SessionActor-->>API: item
    API-->>Consumer: item

    Consumer->>API: Acknowledge(lockId, leaseId)
    API->>SessionActor: Acknowledge(LeaseId)
    SessionActor-->>API: ok
    API-->>Consumer: 200

    Consumer->>API: ReleaseSession(sessionId, leaseId)
    API->>Coordinator: ReleaseSession
    activate Coordinator
    Coordinator->>Coordinator: remove SessionLockState<br/>(frees the session immediately)
    Coordinator->>SessionActor: ClearSessionLease() (best-effort)
    Coordinator-->>API: { success: true }
    deactivate Coordinator
    API-->>Consumer: 200 (idempotent)
```

## Key Design Decisions

1. **Each session is a plain `QueueActor` instance, not a nested structure inside one actor.** An earlier draft proposed `ActorMetadata.Sessions: Dictionary<string, Dictionary<int, QueueMetadata>>` with a `QueueScope` threaded through every segment/priority/offload method. Rejected: no real parallelism (still one actor's single-threaded turn queue), duplicated logic via refactor rather than reuse, and a widened corruption blast radius (one session's corrupted segment would flag the whole actor via `ActorMetadata.ErrorMessage`). The chosen shape reuses 100% of the existing segment/priority/offload machinery unmodified — a session actor's `Enqueue`/`Dequeue`/`DequeueLocked`/`Acknowledge`/`ExtendLock`/`DeadLetter` are the exact same code paths ungrouped queues already use.
2. **`SessionCoordinatorActor` is a separate actor type, not bolted onto `QueueActor`.** A first implementation pass put the directory and lease issuance on the queue's own `QueueActor` instance; rejected once implemented, since every `QueueActor` instance — including ordinary, session-free ones — ended up carrying directory/lease fields it would never use. Enforcement (the lease guard) stays on `QueueActor` because it's inherently inline, per-instance state; coordination (which sessions exist, who holds a claim) is fleet-level bookkeeping with nothing to do with queue storage, so it moved to its own type, addressed by the same id string as its `QueueActor` but as a different Dapr actor type (`(type, id)` identity means no collision).
3. **Enqueue routing is a controller/gRPC-layer concern, not actor-to-actor forwarding.** `QueueController`/`DaprMQGrpcService` resolve `new ActorId(sessionId != null ? $"{queueId}-session-{sessionId}" : queueId)` before calling `Enqueue`. One enqueue targets exactly one actor: a request whose items carry different session ids (or mix session and no-session items) is rejected with `400` / `InvalidArgument`, so an enqueue always commits as one transaction. An actor-forwarding design (the queue actor's own `Enqueue` inspecting a `SessionId` on each item and forwarding) was rejected: it would add an unbounded, avoidable hop on every session-tagged enqueue forever, not just the first one.
4. **Session directory population is lazy self-registration, not eager.** `AcceptSession`'s "any available" mode needs some directory of known session ids, but controller-level routing has no memory across calls to build one. A session `QueueActor` instance instead self-registers with its `SessionCoordinatorActor`'s directory once, lazily, on its own first activation (`OnActivateAsync`) — persisted via `HasRegisteredSession` so it's attempted at most once, ever, even across reactivation after idle timeout. Registration cost is O(distinct sessions ever created), not O(enqueues): the first message to a new session pays one extra activation-time hop, the 10,000th pays zero. Best-effort — a failure is logged and retried on the next activation, never blocking the triggering `Enqueue`/`Dequeue` call.

## Storage Model

Actor-id convention: `{queueId}-session-{sessionId}` — the same family as `{queueId}-deadletter`/`{queueId}-sink`. A session actor's own segments are plain `queue_{priority}_seg_{n}`, identical to any other `QueueActor`, because it *is* one; `SessionCoordinatorActor` never touches segment/priority state at all.

`SessionDirectory` is a directory of session ids that have ever registered, **not** a live "has unconsumed items" index — `SessionCoordinatorActor` has no cheap way to know whether a session actor is currently empty without asking it. This is a deliberate, accepted limitation: `AcceptSession` in "any available" mode may hand out a lease to a session whose `QueueActor` turns out to be empty; the normal client flow (claim → dequeue → 204 → release → retry) already handles this as an ordinary fast-path case. Directory entries are never removed (a concern only for very high-cardinality session-key use cases, e.g. per-order-id keys — not addressed here).

## Leasing & Enforcement

State key `session-lock_{sessionId}`, held on `SessionCoordinatorActor` only:

```csharp
public record SessionLockState
{
    public required string SessionId { get; init; }
    public required string LeaseId { get; init; }
    public required double CreatedAt { get; init; }
    public required double ExpiresAt { get; init; }
}
```

Reuses the existing lock TTL clamp (1–300s, 30s default) and the existing reminder pattern item locks already use (`IRemindable`, reminder prefix `session-`); on fire, deletes the lock state and saves — simpler than `QueueActor`'s item-lock reminder branch since a session lease never holds item payload to requeue.

Enforcement lives on the session's own `QueueActor` instance — two fields, meaningful only on a session-scoped instance:

```csharp
public string? ActiveSessionLeaseId { get; init; }
public double? ActiveSessionLeaseExpiresAt { get; init; }
```

...and two internal, actor-to-actor-only methods (`SetSessionLease`/`ClearSessionLease`, invoked only by `SessionCoordinatorActor`, never exposed through `QueueController`/gRPC — same trust tier as `BlobReaperActor`'s schedule/postpone-deletion methods). `DequeueRequest`/`DequeueLockedRequest`/`AcknowledgeRequest`/`ExtendLockRequest`/`DeadLetterRequest` each carry an optional `LeaseId`; a guard at the top of each of the five corresponding `QueueActor` methods rejects the call (`SESSION_LEASE_EXPIRED`/`INVALID_LEASE_ID`) if `ActiveSessionLeaseId` is set and the incoming `LeaseId` doesn't match or the lease has expired. On a plain (non-session) queue actor, `ActiveSessionLeaseId` is always null, so the guard is a no-op — existing behavior is untouched. This closes the gap that a deterministic, guessable session actor id would otherwise leave open: without it, anyone who can compute the id could dequeue a session's queue without ever calling `AcceptSession`. **`LeaseId` is a bearer token** — knowing `sessionId` alone is not sufficient once a lease is active.

**Sync ordering is load-bearing:**
- `AcceptSession`: sync `SetSessionLease` onto the target session's `QueueActor` **first**. Only on success does `SessionCoordinatorActor` write its own lease state and register the reminder — if the sync fails, its state is untouched and the session remains genuinely unclaimed (`SESSION_ACTOR_UNAVAILABLE`), safe to retry.
- `RenewSessionLease`: same order — sync the session actor first, then extend `SessionLockState.ExpiresAt` and re-register the reminder.
- `ReleaseSession`: reverse order is fine — remove `SessionCoordinatorActor`'s own lock state first (frees the session immediately), then best-effort `ClearSessionLease` on the session actor. A failed best-effort call self-heals at the session actor's own cached `ActiveSessionLeaseExpiresAt`.

## Transport

REST + gRPC unary for `AcceptSession`/`RenewSessionLease`/`ReleaseSession` (admin/manual operations, matching the existing dual-surface convention), plus a gRPC bidirectional streaming RPC, `ConsumeSession`, for the managed consume loop. `DaprMQGrpcService.ConsumeSession` is a stateless orchestrator (Dapr actors can't hold a stream open across turns) that calls `AcceptSession` server-side, then runs a poll loop against the derived session actor and a lease-renewal check at roughly `lease_seconds/2`, using the stream's own liveness as the heartbeat. When the client closes the stream, the server releases the session immediately, materially faster than waiting out the lease TTL. See [API_REFERENCE.md](../API_REFERENCE.md#sessions) for the wire format.

### Resuming on another stream

A stream that breaks, or whose gateway is shutting down, leaves the lease to run, and the client can resume the session on another stream ([proposal](../../proposals/done/surviving-disconnects.md)). `SessionCoordinatorActor.ResumeSession` does it in one turn:

- **It issues a new lease id.** The old gateway may not have noticed the break, and would go on renewing, dequeuing and releasing. With the old lease id, all of that is refused.
- **The resume token is the lease id the session was claimed with** (`SessionLockState.ClaimedLeaseId`), and doesn't change. If the reply to a resume is lost, the client can try again with the same token.
- **It passes the locks the client holds to the session's `QueueActor`** (`SetSessionLeaseRequest.HeldLockIds`), which returns the session's other locks to the front, uncounted. Session locks don't expire while the lease is live, so an item lost on its way to the client would otherwise be stuck for as long as the session was held.

Each renewal on a stream adds only the time that has passed, so the lease always ends one `lease_seconds` after the last renewal. That bounds how long a crashed consumer's session waits.

## Idle-Drain and Selection Order

Two follow-on gaps. This feature is explicitly modeled on Azure Service Bus (ASB) sessions (see
Context above), so each is checked against ASB's own behavior rather than assumed.

### 1. Idle-drain (`ConsumeSession` only)

**Problem:** `ConsumeSession`'s poll loop used to run forever on an empty session — `DequeueLocked`
returning zero items just triggered another 200ms delay and another poll, while the lease kept
renewing on its own schedule regardless of whether any work had arrived. A consumer genuinely held
an idle stream, and its lease, indefinitely.

**Fix:** the loop tracks how long it's been continuously empty (`DequeueLocked` returned nothing
*and* nothing is outstanding/unacked). Once that exceeds `session_idle_timeout_seconds` (new
`ConsumeSessionStart` field; 0/unset defaults to `lease_seconds`), the server writes a
`SessionDrained` frame and ends the stream normally — not an error. The release then goes through
the gateway's `SessionReleaseHandoff`: the lease is parked for up to `DAPRMQ_SESSION_RELEASE_HANDOFF_MS`
(default 500ms, 0 turns it off). If the consumer's next any-available stream for that queue starts on the
same gateway within that time, its claim and this release run as one coordinator turn
(`ReleaseAndAcceptSession`). If no stream arrives, the lease is released on its own, as on any other
stream end. Targeted streams, and streams the client closes, release straight away.
Client SDKs don't need special handling: `SessionQueueConsumer`/`sessionQueueConsumer.ts` already
treat a clean stream end as "claim another" (the doc comment on `SessionQueueConsumer` already
promised this before it was actually implemented).

**Prior art — near-exact match:** ASB's `ServiceBusSessionProcessorOptions.SessionIdleTimeout`:
*"the maximum amount of time to wait for a message to be received for the currently active
session. After this time has elapsed, the processor will close the session and attempt to process
another session. If not specified, the TryTimeout will be used."* Same trigger, same action, same
default-to-an-existing-timeout convention (`lease_seconds` here plays the role of their
`TryTimeout`).

**Scope:** only the managed `ConsumeSession` streaming path. Manual `AcceptSession` + `Dequeue` +
`RenewSessionLease` callers are unaffected — already bounded by the existing lease TTL (max 300s)
and responsible for their own release; that contract is unrelated and unchanged.

### 2. Any-available selection order — left backlog-blind, on purpose

**Problem:** `AcceptSession`'s any-available scan (first unlocked `SessionDirectory` entry, in
registration order) has no idea which sessions have pending messages.

**Decision: no change.** A backlog-aware pick — even a cheap boolean flag rather than a live count
— would require the session's `QueueActor` to report every 0↔nonzero transition back to
`SessionCoordinatorActor`. Under bursty drain/refill traffic this means frequent cross-actor calls
concentrated on one actor id, and Dapr actors execute one turn at a time per actor id — exactly the
contention shape to avoid, multiplied across every session-bearing `QueueActor` in the system. Fix
1 above bounds the cost of a backlog-blind pick instead: a consumer handed an empty session now
gives it up quickly (one idle-timeout window) rather than sitting on it indefinitely.

**Confirmed divergence from ASB, not parity:** `AcceptNextSessionAsync` "accepts the next unlocked
session that contains Active messages" — the broker only ever offers sessions with a pending
backlog; a session isn't even eligible for accept-next unless it has messages, because ASB's index
is keyed off live backlog in the first place. This implementation's `SessionDirectory` is
explicitly not that (see "Storage Model" above) — trading that guarantee away for actor-contention
avoidance is a deliberate, accepted gap against the system this feature is modeled on.

**Rejected: consumer-fairness / anti-monopoly heuristic.** No consumer-fairness mechanism is
implemented. There is no `consumerId` concept anywhere in the wire protocol — only an anonymous
bearer `LeaseId` — so nothing stops one consumer from claiming every session while others sit idle.
An opt-in anti-monopoly heuristic was designed and fully implemented (tallying per-consumer active
session counts during `AcceptSession`'s existing scan, declining a claim when a less-loaded
consumer is visibly active), then deliberately reverted end-to-end at the requester's request
before merge — not abandoned due to a defect found during implementation or testing. Should this be
revisited, the reverted design is preserved in this file's git history.
Matches ASB parity here: ASB itself has no built-in cross-receiver fairness mechanism either — its
fairness is purely emergent (busy receivers don't ask for more, idle ones do; the exclusive session
lock is the only enforcement), and `MaxConcurrentSessions` is a per-process concurrency cap only,
with no cross-process coordination.

## State Keys (additions)

| State key | Type | Actor type / role |
|---|---|---|
| `metadata` | `ActorMetadata` (extended: `HasRegisteredSession`, `ActiveSessionLeaseId`, `ActiveSessionLeaseExpiresAt`) | `QueueActor`, both roles (fields meaningful only on a session-scoped instance) |
| `dir_{n}`, n = 0…63 | `Dictionary<string, SessionEntry>`: the entries of the sessions whose FNV-1a hash mod 64 is n | `SessionCoordinatorActor` |
| `ready_{k}`, `ready_meta` | `List<ReadyItem>` segments of up to 100 `(SessionId, Seq)` items, and their head/tail pointers: the ReadyQueue. An item is live only while its entry's `ReadySeq` matches | `SessionCoordinatorActor` |
| `dir_summary` | `DirectorySummary` (`TotalCount`, `ActiveCount`; what the KEDA scaler reads) | `SessionCoordinatorActor` |
| `session-lock_{sessionId}` | `SessionLockState` | `SessionCoordinatorActor` only |
