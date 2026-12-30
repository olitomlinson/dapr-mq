# Cancel handlers when their stream breaks

**Status:** proposed (2026-12-30). Follows [lock-lost-cancellation.md](lock-lost-cancellation.md), which cancels a
handler when the server reports its lock lost, and reuses its per-message cancellation.

## Context

A consumer settles a message on the stream that delivered it. If that stream breaks (a gateway restarts, or the
connection drops), nothing it delivered can be settled any more:

- The server nacks every unsettled item as soon as it sees the stream end, so each can go to another consumer straight
  away. A session is released the same way.
- The client's settle fails, because its stream has gone.

This is the same situation as a lost lock, but no `LockLost` frame can report it: the stream that would carry the frame
is what broke. The SDK does see the read fail, and today only uses that to reconnect. That has two costs:

1. **Wasted, duplicated work.** Every handler on the stream runs to the end for a result it can't ack, while its
   message is handled again elsewhere. This includes sessions. The server still gives the session to one consumer at a
   time, but it can't stop the previous holder's handler, whose side effects can then interleave with the new holder's.
2. **The consumer stops.** All five `QueueConsumer`s wait for every running handler to return before they reopen the
   stream. With ten handlers, nine finished and one with 20 minutes to go, the consumer takes no messages for
   20 minutes. `MaxAutoLockRenewalDuration` doesn't help, since it only limits lock renewal.

A gateway rollout does this to every stream on each gateway it replaces.

## Proposal

**When a stream ends before the consumer closed it, cancel every handler running on it, with the reason
`STREAM_LOST`.**

This is an SDK change only. The server and the proto stay as they are.

1. **Queues.** When reading the stream fails or ends, `QueueConsumer` marks each running message lost, exactly as if a
   `LockLost` frame had named it:
   - its handler is cancelled in that language's form (see the table in
     [lock-lost-cancellation.md](lock-lost-cancellation.md#sdks));
   - `LockLostReason` is `STREAM_LOST`;
   - the message isn't settled, and `OnHandlerError` doesn't apply.
2. **Sessions.** `SessionQueueConsumer` does the same for the handler running on that session. `SESSION_LOST` still
   means the server reported the lease lost.
3. **Reconnecting is unchanged.** The consumer still waits for its handlers before it reopens the stream, then backs
   off. Handlers that respect cancellation return quickly, so that wait becomes short.
4. **Shutdown.** Closing the stream in `StopAsync` is not a loss: by then its handlers have settled. If the stream
   breaks during the drain, the handlers still running are cancelled, since they can't settle either.
5. **A session that drains** ends its stream normally. The server only does that with nothing unsettled, so there is no
   handler to cancel.

Code that calls `ConsumeAsync` or `ConsumeSessionAsync` directly needs nothing new. The loop already ends with the
error, and that code decides what to do with its own work.

### Trade-off

A handler that is nearly done is now stopped, where today it would finish. Its message is redelivered either way, so
finishing never saved the second run. What changes is that the first run may stop partway, as described in
[lock-lost-cancellation.md](lock-lost-cancellation.md#trade-off-stopping-partway). A rollout makes this happen to many
handlers at once, so the release notes should say so.

### Not doing

- **Stopping a handler that ignores cancellation.** It still holds up the reconnect, as today. See open question 1.
- **Saving the message for the handler that has it.** The server returns it when the stream ends. Keeping it locked for a
  reconnecting client would be a different protocol.
- **Changing the delivery count.** Returning an item counts as a delivery, so enough breaks can dead-letter a message
  whose handler never failed. That is true today, and this neither fixes it nor makes it worse.

## Alternatives considered

| Alternative | Why not |
|---|---|
| Reconnect straight away and leave the old handlers running | Fixes the stall but not the duplicated work, and one consumer could then run a message alongside its own redelivery. |
| Settle over HTTP after a break, using the lock id | The server has normally nacked the item already, so the settle fails. When it hasn't, the result depends on which gets there first. |
| Report breaks through `OnLockLost` on `ConsumeAsync` | The caller already gets the error from the stream itself. |

## Tests (TDD order, per CLAUDE.md)

1. **SDK unit tests.**
   - A stream that breaks cancels every handler running on it, with `STREAM_LOST`, and none of their messages is settled.
   - The consumer reopens the stream once those handlers return, and handles messages from the new one.
   - Stopping doesn't cancel a handler that finishes within the drain timeout.
   - A stream that breaks during the drain cancels the handlers still running.
   - The same for sessions, and a session that drains normally cancels nothing.
2. **SDK integration test (QC-08).** Using QC-06's TCP proxy, break the connection under a handler that would otherwise
   never return. It is cancelled with `STREAM_LOST`, and the message is redelivered and acked after the reconnect.

## Phases

1. **.NET,** once its lock-lost change merges (#178).
2. **Go, TypeScript, Python and Java,** each in the same PR as that SDK's lock-lost change. Both need the same per-message
   cancellation, and users then see one behaviour change rather than two.

## Open questions

1. **Should the consumer reconnect without waiting for handlers that ignore cancellation?** They would have to keep
   counting towards `MaxConcurrentHandlers`, and `StrictOrder` would still have to wait.
   - *Recommendation:* not in this change. See whether it is still a problem once handlers are cancelled.
2. **Should the SDKs send gRPC keepalive pings?** None of them does. If a connection goes silent without closing, for
   example when a node is lost, the client may not notice for a long time, and handlers aren't cancelled until it does.
   - *Recommendation:* yes, but as its own change, because it affects every stream and needs its timings checked against
     the server and any proxy in between.
