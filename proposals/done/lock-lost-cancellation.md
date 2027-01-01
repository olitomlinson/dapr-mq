# Cancel a handler when its message's lock is lost

**Status:** implemented (2026-12-31): the server in #176, .NET in #178, Go and TypeScript in #187, Python and Java in #189.
Revised 2026-12-27 after checking how the Azure Service Bus .NET SDK handles a lost lock
(see [How Service Bus does it](#how-service-bus-does-it)).

## Context

A handler has no way to know that its message's lock has gone.

- **`Consume` (queue).** The handler's cancellation token is `_handlerCts.Token`
  ([QueueConsumer.cs](../../sdks/dotnet/src/DaprMQ.Client/QueueConsumer.cs)). It's cancelled only on
  shutdown (`StopAsync`, or the drain timeout).
  - The server drops a lock from a stream in two places in `RenewDueLocksAsync`
    ([DaprMQGrpcService.cs](../../server/src/DaprMQ.ApiServer/Services/DaprMQGrpcService.cs)):
    - a lock it no longer renews has lapsed. Either `MaxAutoLockRenewalDuration` was reached, or the
      lock was never started under `RENEW_STARTED`.
    - an `ExtendLockBatch` outcome other than `EXTENDED`, such as `LOCK_NOT_FOUND` or `LOCK_EXPIRED`.
  - In both cases it only logs. Its own comment says the client "learns that when it tries to settle
    it", through a `settle_failed` frame after the work is done.
- **`ConsumeSession` (sessions).** `SessionLost` exists, but the SDKs read the stream in the
  delivery loop (`await foreach` in .NET). So the frame is only seen after the current handler
  returns.

Either way, the handler keeps working on a message whose result can't be acked, while another
consumer may already be processing it. The work is wasted and its side effects run twice. That gets
more likely now that renewal is capped at 5 minutes by default (`MaxAutoLockRenewalDuration`, #89),
and with session leases that lapse when renewals queue behind a busy coordinator.

## Proposal

**The server says when a lock is lost, and the SDKs cancel that message's handler.**

### Server

1. **A new non-terminal `Consume` frame:**

   ```proto
   message ConsumeResponse {
     oneof payload {
       ConsumeDelivered delivered = 1;
       ConsumeSettleFailed settle_failed = 2;
       ConsumeError error = 3;
       ConsumeLockLost lock_lost = 4;   // new
     }
   }

   // Not terminal. The item's lock is gone and it may be delivered again; its settle will fail.
   message ConsumeLockLost {
     string lock_id = 1;
     string reason = 2;   // RENEWAL_LIMIT, NOT_STARTED, LOCK_NOT_FOUND, LOCK_EXPIRED
   }
   ```

2. **Sent at the two places that already drop the lock** in `RenewDueLocksAsync`.
   - **A lapsed, unrenewed lock** is reported when it actually expires (`ExpiresAt <= now`), not when
     renewal stops. The lock is still valid until then, so the handler may still finish and ack.
   - **A failed renewal outcome** is reported straight away.
   - It goes through the stream's existing write lock.
3. **`ConsumeSession` needs no new frame.** `SessionLost` already means every lock in the session is
   gone.

### SDKs

1. **Per-message cancellation, in each language's own form,** linked to the consumer's shutdown. A
   handler that respects it stops when the lock goes. This is a deliberate break, made pre-v1: a
   handler that reads cancellation as shutdown now also sees it on lock loss, and the release notes
   say so.

   | SDK | What the handler gets | Lock loss | Cleanup that must still run |
   |---|---|---|---|
   | .NET | `CancellationToken ct`, as today | Cancels a per-message `CancellationTokenSource` linked to shutdown | Pass `CancellationToken.None` |
   | Go | `ctx context.Context`, as today | Cancels a per-message `context.WithCancel` | Use `context.WithoutCancel(ctx)` |
   | TypeScript | `signal: AbortSignal`, as today | Aborts a per-message `AbortController` linked to the stop signal | Don't pass the signal |
   | Java | New: `context.cancellation()`, with `isCancelled()`, `onCancel(Runnable)` and `lockLostReason()` | Cancels the token; **no thread interrupt** | Don't check the token |
   | Python | No token: the handler is an asyncio task, as today | `task.cancel()`, raising `CancelledError` at the next `await` | `asyncio.shield`, or `try/finally` |

   - **.NET, Go and TypeScript** already pass the standard type, which HTTP clients, drivers and gRPC
     accept, so passing it down stops the handler's own calls.
   - **Java** has no standard token, and JDBC, most HTTP clients and gRPC blocking stubs take none, so
     the SDK adds its own on the context. Lock loss doesn't interrupt the thread: an interrupt is
     ignored by most blocking calls, often swallowed, and closes an NIO channel it lands in, which
     can break a connection shared with other work. Shutdown keeps its interrupt after the drain
     timeout, as today. A handler blocked in a call that doesn't check the token isn't stopped by a
     lost lock.
   - **Python** cancels the task, as shutdown already does. That is asyncio's standard cancellation,
     and httpx, asyncpg and grpc.aio honour it. A token parameter would be one that no library takes.
     So Python is the one SDK where lock loss stops a handler without its cooperation.
2. **`Consume`:** a `lock_lost` frame cancels that message's token. This follows the same pattern as
   `settle_failed`: a callback on `ConsumeOptions` (`OnLockLost`, next to `OnSettleFailed`) that
   `QueueConsumer` maps from lock ID to token. A prefetched message whose lock is lost before its
   handler starts is dropped instead of started.
3. **Sessions:** the SDK reads the session stream on its own task, separate from the handler. On
   `SessionLost` it cancels every token in that session, then ends the slot's stream as today.
4. **Why it was cancelled:** the message context gets `LockLostReason` (`lock_lost_reason` in Python,
   `lockLostReason()` in Java; null while the lock is held), so a handler can tell "someone else has this message" from "we're shutting down", which it
   checks with the consumer's own stopping state.
5. **All five SDKs** (.NET, Python, TypeScript, Java, Go), in the same release as the server change.

### Not doing

- **Exactly-once.** The frame can arrive after the handler has already done its side effects, and a
  broken stream can't deliver it at all (see [surviving-disconnects.md](surviving-disconnects.md)). Handlers still need to be idempotent. This only cuts down
  wasted and duplicated work.
- **Forcing a handler to stop.** Cancellation is cooperative in every SDK but Python. CPU-bound code,
  or calls that don't take the token, keep running. In Python, code between two `await`s does.
- **Changing the settle path.** An ack after a lost lock still fails with `settle_failed`, exactly as
  today, which also covers the race where the lock lapses a moment before the frame arrives.
- **Cancelling before redelivery.** Expired locks are swept lazily, at the next dequeue, and the
  frame waits for the renewal loop's next tick. Another consumer can be handed the item before the
  first handler is cancelled. The proposal shortens the overlap; it doesn't remove it.
- **Non-streaming consumers.** `DequeueLocked` with a manual ack over HTTP, and the HTTP sinks, get
  no signal. They still learn of the loss when the settle fails.

### Trade-off: stopping partway

A handler cancelled halfway can leave a side effect half done, where today it would have finished
and only its ack would fail. For an idempotent handler this costs nothing, since the redelivery
finishes the work. Cleanup that must run after cancellation uses the last column of the SDK table
above.

## Alternatives considered

| Alternative | Why not |
|---|---|
| A separate lock-lost signal (an event or a second token), leaving the handler's token for shutdown only, as Azure Service Bus does ([below](#how-service-bus-does-it)) | Every handler would have to opt in, and one that doesn't keeps doing the wasted, duplicated work this proposal is for. Service Bus's reason, not changing what existing handlers see, doesn't apply before v1. A single token plus `LockLostReason` gives the same information. Revisit if users need to keep working after a lock loss more often than `CancellationToken.None` on cleanup calls covers. |
| The SDK works out lock loss locally, from `lock_expires_at` and the renewal cap | The client can't see server-side renewals or `ExtendLockBatch` outcomes, so it would cancel healthy handlers or miss real losses. |
| Report loss at the moment renewal stops, rather than at expiry | Cancels a handler that could still finish and ack inside the remaining lock TTL. |

## How Service Bus does it

From `Azure.Messaging.ServiceBus` on `main` (`ProcessMessageEventArgs.cs`, `ProcessSessionMessageEventArgs.cs`,
`ReceiverManager.cs`, `SessionReceiverManager.cs`), checked 2026-12-27. The events were added in 7.16.0
(2023-08).

- **The handler's `CancellationToken` is the processor's,** cancelled only by `StopProcessingAsync`.
  Lock loss doesn't touch it.
- **`MessageLockLostAsync`** on `ProcessMessageEventArgs` is raised from an internal per-message
  token, which is cancelled:
  - when `LockedUntil` passes, by a timer that each successful renewal resets;
  - on a non-transient renewal failure, straight away. Transient failures are retried.

  `MessageLockLostEventArgs` carries the message and `LockLostException`, null for plain expiry. It
  is registered only while the handler runs, skipped once the message is settled, and raised at most
  once.
- **At `MaxAutoLockRenewalDuration`** the renewal loop just stops. Nothing is raised then; the event
  fires when the last renewed lock expires. This proposal reports at the same moment.
- **`SessionLockLostAsync`** works the same way for the session lock, and carries
  `SessionLockedUntil`. The session handler's token is documented as cancelled on session lock loss,
  but in the code only indirectly: a later receive or settle has to throw `SessionLockLost` first.

So this proposal matches Service Bus on when a loss is reported, and differs on how: one token
instead of an opt-in event.

## Tests (TDD order, per CLAUDE.md)

1. **Integration (gRPC).**
   - Under `RENEW_STARTED` with a small `max_renewal_seconds`, a slow handler receives `lock_lost`
     (`RENEWAL_LIMIT`) once its lock expires.
   - A lock removed on the server (for example by dead-lettering it through another client) produces
     `lock_lost` (`LOCK_NOT_FOUND`) after the next renewal.
2. **Server unit tests (`RenewDueLocksAsync`, mocked invoker).**
   - A frame is sent for each dropped lock, with the right reason, through the write lock.
   - Nothing is sent for a lock that a settle removed first.
3. **.NET SDK.**
   - `QueueConsumer` cancels only the affected handler's token and sets `LockLostReason`.
   - Shutdown still cancels every handler.
   - A prefetched lost message isn't started.
   - `SessionQueueConsumer` cancels the running handlers on `SessionLost`.
4. **Other SDKs:** the same cases in each SDK's consumer tests, plus:
   - **Java:** lock loss cancels `context.cancellation()` and doesn't interrupt the handler thread;
     shutdown past the drain timeout still interrupts.
   - **Python:** lock loss cancels only the affected handler's task, and the consumer doesn't treat
     that `CancelledError` as its own shutdown.

## Open questions

1. **A token per message or per slot?** Per message is exact for `Consume`. For sessions, one token
   per stream covers it, because `SessionLost` affects the whole session.
2. **Should a lost prefetched message be reported to the application** (for example through
   `OnLockLost`), or only dropped? *Built:* the consumers only drop it. `OnLockLost` on a `Consume` stream reports
   every lost lock.
