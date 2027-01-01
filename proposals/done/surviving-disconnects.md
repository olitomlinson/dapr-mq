# Surviving disconnects and rollouts

**Status:** implemented (2027-01-01): phase 1 in #180 and #183, phase 2 in #184, phase 3 in #187, #189 and #190, and phase 4
in #191 to #195. Still to measure: the ping settings under load, and many clients reconnecting at once (open questions
2 and 3). Builds on [lock-lost-cancellation.md](lock-lost-cancellation.md).

## Context

A consumer settles a message on the stream that delivered it, and the server returns every unsettled message as soon as
that stream ends, for whatever reason. So a dropped connection or a gateway restart has the same effect as a crash:

- **The work is lost.** Handlers carry on, but can't ack. Their messages are redelivered, and the side effects run twice.
- **The consumer stalls.** All five `QueueConsumer`s wait for every running handler before they reopen the stream. One
  handler with 20 minutes left means 20 minutes without new messages.
- **Healthy messages move towards the dead-letter queue.** Each return counts as a delivery, so enough rollouts can
  dead-letter a message whose handler never failed.

Neither side has a complete shutdown process:

| | Today | Gap |
|---|---|---|
| **Consumer** | `StopAsync` starts no more handlers, and waits up to `DrainTimeout` for the running ones to settle | The server isn't told. It keeps delivering, and messages no handler will start stay locked until the last handler ends |
| **Gateway** | Nothing for streams | It never tells its clients. Streams keep running, and taking new messages, until the host cuts them off |

## Proposal

**A lock belongs to the consumer, not to the connection. A broken stream leaves its locks alone, the consumer reconnects
and reclaims them, and both sides announce a planned shutdown.**

### 1. Closing and breaking are different

- **The client closes the stream** (half-close): the server returns what's unsettled straight away, as today.
- **The stream breaks:** the server returns nothing. Each lock runs until its expiry, as if nothing had happened.

### 2. The consumer reconnects and reclaims

When a stream breaks, the SDK reopens it at once, without waiting for handlers. Its `Start` frame lists the locks it
still holds, whether their handlers are running or waiting:

```proto
message ConsumeStart {
  // ...
  // Locks this consumer still holds from a stream that ended. Checked and renewed before anything is delivered.
  repeated ConsumeHeldLock held_locks = 8;
}

message ConsumeHeldLock {
  string lock_id = 1;
  // How long ago its handler started, so max_renewal_seconds still counts from there. Unset if it hasn't.
  optional int32 started_seconds_ago = 2;
}
```

- The server passes them to `ExtendLockBatch`. Each lock that is still held joins the new stream: it is renewed, it counts
  against `prefetch_count`, and it is settled there.
- Each lock that is gone gets a `LockLost` frame, which cancels its handler as it does today.
- An ack made while disconnected waits for the new stream. An ack that was sent just before the break may or may not
  have been applied, so the SDK sends it again. `LOCK_NOT_FOUND` then most likely means the first one worked.
- If the SDK can't reconnect within `LockTtl` of the break, every lock has expired. It cancels those handlers with the
  reason `STREAM_LOST`, and keeps trying to reconnect.

Reclaiming doesn't count as a delivery. With `StrictOrder` or no competing consumers, order holds, because the lock is
never released and so nobody else can take a message in between.

**How long there is to reconnect.** Locks are renewed 10 seconds before they expire, so at the default 60-second
`LockTtl` a running handler's lock has between 10 and 60 seconds left at the moment of the break.

### 3. Graceful termination: the gateway

When a gateway is told to stop, it hands its streams over while it is still running:

1. It stops accepting connections, which fails its readiness probe, and refuses new streams.
2. It stops dequeuing and sends a new `Draining` frame on every stream. It keeps renewing locks and applying settles.
3. The SDK closes the stream, which waits for the settles sent on it to be applied. It then opens another, which
   reaches another gateway, and reclaims its locks there. Settles made in between wait for the new stream.
4. The gateway exits once its streams have closed, or when its shutdown timeout runs out.

After sending `Draining`, a gateway returns nothing when that stream ends, even if the client closes it: those locks
may already be on the new stream. No handler notices any of this. If the handover doesn't finish in time, the stream
breaks and section 2 applies.

The Helm chart needs a termination grace period longer than the gateway's shutdown timeout. The Dapr sidecar must also
outlive the gateway, because settling and renewing both go through it (`dapr.io/block-shutdown-duration`).

### 4. Graceful termination: the consumer

`StopAsync` keeps its meaning, and now tells the server first with a new `Stopping` frame:

1. The frame lists the locks still to be settled. The server stops delivering, and at once returns every other message.
   This isn't counted as a delivery.
2. Running handlers finish and settle, for up to `DrainTimeout`. The server keeps renewing their locks.
3. The SDK closes the stream. Handlers still running after `DrainTimeout` are cancelled, and their messages returned.

If the gateway goes away while a consumer is stopping, the consumer still reconnects and reclaims, then sends
`Stopping` on the new stream, so a rollout of both at once loses no work.

An application has to call `StopAsync` when it gets `SIGTERM`. `DrainTimeout` must also be shorter than the pod's
termination grace period: both default to 30 seconds, so the SDK docs should say to raise the second.

### 5. Sessions

The same applies, with the lease in place of the locks. The lease is held by the coordinator actor and not by the
connection, so another gateway can take it over. `SessionAssigned` gains a resume token, and `ConsumeSessionStart` sends
it back with the held locks. If the lease has lapsed, the server answers `SessionLost`, as today.

Four things differ from queues:

- **Resuming gives the session a new lease id,** so the old stream can't go on using it if its gateway hasn't noticed the
  break. The resume token doesn't change.
- **The server returns items the consumer doesn't list.** Session locks last as long as the lease, so an item lost on its
  way to the consumer would otherwise be stuck behind the lease.
- **Renewals no longer lengthen the lease.** Each one used to add a full lease length at the halfway point, so a stream
  open for an hour left a lease about an hour long. That didn't matter while a break released the session.
- **A rejected settle names its lock** (`SessionError.lock_id`) and doesn't end the stream, because a settle sent again
  after a break may be rejected for having arrived the first time.

### 6. Noticing a dead connection

A break has to be noticed before anyone can act on it, and neither side sends keepalive pings today. Both will:

- **The gateway** pings each gRPC connection every 10 seconds, and closes it if no answer comes within 10 more. Its
  streams then end as breaks, so it stops renewing their locks and stops dequeuing for them.
- **The SDKs** do the same, so a consumer starts to reconnect within about 20 seconds.

A proxy between the two may answer pings itself, and so hide a dead client from the gateway. The integration tests need
to cover the proxies we document.

## The cost: crashes take longer to recover from

The server can't tell a crashed consumer from a dropped connection. Today a crashed consumer's messages are
redelivered at once. With this change they wait for their locks to expire, up to `LockTtl` (60 seconds by default). On a
queue without competing consumers, everyone waits.

If the consumer's connection dies silently, the gateway needs up to 20 seconds to notice, so the wait is up to about 80
seconds at the defaults.

A message on its way to a consumer when the connection breaks waits the same way, even if the consumer is healthy: the
consumer can't reclaim a lock it never heard of. After a silent break that covers whatever the gateway sends before it
notices.

A consumer that shuts down properly is not affected, which is why sections 3 and 4 belong with section 2. Crashes should
be rare, and rollouts are not. Azure Service Bus has the same cost ([below](#how-service-bus-does-it)). A user who needs
faster recovery can lower `LockTtl`, which also leaves less time to reconnect.

## How Service Bus does it

Compared with `Azure.Messaging.ServiceBus` on `main` and Microsoft's documentation, checked 2026-12-30.

| Situation | Service Bus today | DaprMQ today | DaprMQ as proposed |
|---|---|---|---|
| **Queue: connection drops under a handler** | The lock stands. The SDK reconnects, keeps renewing it and can still settle (see the note below) | The message is returned at once, and the handler's ack fails | The lock stands. The consumer reclaims it on a new stream |
| **Queue: other handlers meanwhile** | Each handler slot receives for itself, so the others carry on | None start until every running handler has finished | The stream reopens at once |
| **Session: connection drops** | The session is lost and can't be settled. The handler hears at the next renewal, or when the lock expires | The session is released at once. The handler isn't told | The consumer resumes the session on a new stream |
| **Handing a session to another receiver** | In an unreleased version: a receiver can pass on a session by its lock token. The processor can't use it | No | Same idea: a resume token from `SessionAssigned` |
| **Lock really lost** | An event, `MessageLockLostAsync`. The handler's token isn't cancelled | .NET cancels the handler's token | Unchanged |
| **Consumer stops** | The handler's token is cancelled at once. Then it waits for handlers, with no time limit | Handlers get `DrainTimeout` to finish, and only then are cancelled | Unchanged for handlers. The server is told, and stops delivering |
| **Messages waiting for a handler when a consumer stops** | Once the receiver closes, they stay locked until the lock expires, which counts as a delivery | Returned when the last handler finishes, which counts as a delivery | Returned at once, not counted |
| **Consumer crashes** | Its messages wait for their locks to expire | Returned at once | They wait for their locks to expire |
| **Service restarts or upgrades** | The client gets transient errors, and retries. We found no advance notice to clients | The stream breaks | `Draining` gives notice, and locks move before the gateway exits |
| **Silent connections** | The SDK sets a 60-second AMQP idle timeout by default | No keepalive on either side | Keepalive pings on both sides |

**The sources disagree about settling after a reconnect.** The
[documentation](https://learn.microsoft.com/en-us/azure/service-bus-messaging/message-transfers-locks-settlement) and the
SDK's [troubleshooting guide](https://github.com/Azure/azure-sdk-for-net/blob/main/sdk/servicebus/Azure.Messaging.ServiceBus/TROUBLESHOOTING.md)
say that a message can't be settled once its link has dropped. The SDK's own live tests drop the connection and then
settle: `CanCompleteAfterLinkReconnect` in `ReceiverLiveTests.cs`, and the same for abandon, defer and dead-letter.
`MessageLockLostEventNotRaisedAfterConnectionDropped` in `ProcessorLiveTests.cs` also shows renewal continuing. The table
follows the tests. We haven't run them, and the documentation doesn't promise this behaviour.

**What we take from it**

- **Queues: the same model.** The lock is separate from the connection, and a crash costs a wait for the lock to expire.
  Service Bus settles and renews over a second, shared link. We reclaim locks on the new stream, because our stream also
  carries the prefetch window and `LockLost`.
- **Sessions: we go further.** Service Bus's session processor loses the session with the connection. Its unreleased
  takeover by token suggests the approach is sound.
- **Shutdown: we go further.** We found no equivalent of `Draining` or `Stopping`. Service Bus relies on locks expiring and
  on retries.
- **Stopping stays different on purpose.** Service Bus cancels handlers as soon as the processor stops. We let them finish
  first, because the point is to lose no work in a rollout.

### Where Service Bus is ahead, and whether this closes the gap

The first two come from who renews a lock. In Service Bus the client does, so renewal stops when the client does. In
DaprMQ the gateway does, for as long as it believes the stream is open.

| Gap | Closed? | How, or why not |
|---|---|---|
| **A client that dies silently** (a lost node, a cut network) keeps its locks. The gateway doesn't notice, so it goes on renewing them until the renewal limit: about 6 minutes by default, and with no limit until the connection itself times out. It also goes on dequeuing into the dead stream until the window is full | **Yes, phase 1** | The gateway pings each connection and ends its streams when no answer comes ([section 6](#6-noticing-a-dead-connection)) |
| **A client that is frozen but still connected** keeps its locks until the renewal limit | **No** | Its connection still answers pings. `MaxAutoLockRenewalDuration` (5 minutes by default) already bounds it. Closing it fully means moving renewal into all five SDKs |
| **Settling while the stream is down.** Service Bus settles over a separate link. Here an ack made while disconnected waits for the new stream | **No** | The new stream is opened at once, so the wait should be short. If it proves too long, the SDKs can fall back to the HTTP acknowledge, which already exists |

## Not doing

- **Exactly-once.** A consumer that is away for longer than its locks last still overlaps with the next one. Handlers
  still need to be idempotent.
- **Resuming after the consumer process restarts.** The handlers are gone, so there is nothing to resume.
- **Worker rollouts.** Streams end at the gateway. Calls to an actor that is moving are already retried.
- **Moving lock renewal into the SDKs.** It would also cover frozen clients, but every SDK would need its own renewal
  loop.

## Alternatives considered

| Alternative | Why not |
|---|---|
| Cancel handlers as soon as the stream breaks (the first version of this proposal) | Stops the wasted work, but still loses it, and still redelivers on every rollout. |
| Settle over HTTP after a break | Acks would work, but nothing would renew the locks, report them lost or count them against the window. |
| Only the gateway handover, with breaks handled as today | Covers planned rollouts, but not a dropped connection, a lost node or a proxy that restarts. |

## Tests (TDD order, per CLAUDE.md)

1. **Integration (gRPC).**
   - Break a connection under an unsettled item. It isn't redelivered; a new stream reclaims it and acks it.
   - Reclaiming doesn't raise `delivery_count`. A lock that has expired gets `LockLost`.
   - Half-closing still returns items at once.
   - Cut a connection without closing it. The gateway stops renewing within the ping limits, and the item is redelivered
     once its lock expires.
   - After `Stopping`, items not started are back in the queue at once with the same `delivery_count`.
   - Stop one of two gateways with a handler running. Its message is handled once, and acked through the other.
2. **SDK unit tests.**
   - The consumer reconnects while handlers run, and reclaims exactly the locks it hasn't settled.
   - An ack made while disconnected is sent on the new stream.
   - After `LockTtl` without a connection, handlers are cancelled with `STREAM_LOST`.
   - `Draining` closes the stream, and the next one reclaims the locks at once.
3. **SDK integration tests.** QC-06 gets stricter: with a brief break, every message is handled exactly once. Add one
   test for a gateway rollout and one for a consumer stopping during it.

## Phases

1. **Server and .NET, queues: reclaim** (sections 1, 2 and 6). A consumer asks for it in `Start`. Without that, a break
   returns its items as today, so the SDKs that can't reclaim yet don't wait out locks for nothing.
2. **Server, Helm and .NET: graceful termination** (sections 3 and 4).
3. **Go, TypeScript, Python and Java,** one PR each, with that SDK's lock-lost change. Then reclaiming becomes the only
   behaviour, and the setting in `Start` goes.
4. **Sessions** (section 5): the server and .NET first, then the other SDKs, one PR each.

## Open questions

1. **Does a crash need a shorter wait than `LockTtl`?** The gateway could shorten the locks when a stream breaks, to 15
   seconds for example.
   - *Decided (2026-12-30):* no. Waiting up to `LockTtl` after a crash is acceptable, and so is about 80 seconds after
     a silent one. A shorter wait would also cut the time a healthy consumer has to reconnect.
2. **Are 10 seconds and 10 seconds the right ping settings?** Shorter ones notice a dead client sooner, but cost traffic on
   idle connections and can drop a client that is only slow.
   - *Agreed (2026-12-30):* start there, make both configurable on the gateway, and check them under load. *Both are
     configurable; they haven't been checked under load.*
3. **How many clients reconnect at once?** A gateway that stops moves all its streams together.
   - *Agreed (2026-12-30):* a short random delay before each reconnect, and measure it with the KEDA load test. *The
     delay is up to half a second in every SDK; it hasn't been measured.*
4. **Does a new stream always reach another gateway?** An SDK that reuses its connection would come back to the gateway
   that is stopping. *They all do: the stopping gateway ends the HTTP/2 connection (QC-09).*
   - *Agreed (2026-12-30):* test it for each SDK before phase 2. One that does reuse its connection opens a new one for the
     handover.
