# daprmq (Go)

A Go client for DaprMQ's HTTP/gRPC API: `Client` for direct queue and session operations, plus `SessionQueueConsumer`, a managed multi-session consume loop built on the `ConsumeSession` streaming RPC. Lives at `sdks/go/` (module `github.com/olitomlinson/dapr-mq/sdks/go`, package `daprmq`). Built on `net/http` (REST) and `grpc-go` (streaming and health). Requires Go 1.24+.

The API follows the conventions of the Azure SDK for Go (`azservicebus`): every method takes a `context.Context` first and, where it has options, a nil-able `*XxxOptions` struct last; failures are one error type, `*daprmq.Error`, with a `Code` you check through `errors.As`.

## Install / Reference

Not yet tagged for release. Reference it from a local checkout with a `replace` directive:

```bash
go mod edit -require=github.com/olitomlinson/dapr-mq/sdks/go@v0.0.0 \
            -replace=github.com/olitomlinson/dapr-mq/sdks/go=../path/to/dapr-mq/sdks/go
```

The gRPC stubs under `internal/pb/` are generated from the shared proto contract (`server/src/DaprMQ.ApiServer/Protos/daprmq.proto`, the same source the other SDKs use) and checked in. Run `go generate` in `sdks/go/` after the proto changes (needs `protoc`, `protoc-gen-go` and `protoc-gen-go-grpc`).

## Constructing a client

```go
import daprmq "github.com/olitomlinson/dapr-mq/sdks/go"

client, err := daprmq.NewClient("http://localhost:8002", "localhost:8003", nil)
if err != nil {
    return err
}
defer client.Close()
```

`NewClient` doesn't connect; the first call does. Pass `&daprmq.ClientOptions{...}` to change the defaults:

| Field | Default | Notes |
| --- | --- | --- |
| `HTTPClient` | an `*http.Client` with a 100 s timeout | Your own client keeps its own timeout and transport (useful for tests: a custom `RoundTripper`) |
| `GRPCDialOptions` | plaintext | Applied after the default, so `grpc.WithTransportCredentials(...)` switches to TLS |
| `Retry` | see below | `daprmq.RetryOptions` |

`Client` is REST-backed for every operation except `ConsumeSession` and `WaitForReady`, which use gRPC. The gRPC connection accepts messages up to `daprmq.MaxReceiveMessageBytes` (16 MiB), so a `Consume` delivery at the server's inline cap fits; a `grpc.WithDefaultCallOptions` in `GRPCDialOptions` overrides it. It also sends keepalive pings, so a consumer notices a connection that died silently within about 20 seconds, and waits at most 5 seconds between attempts to reconnect; `grpc.WithKeepaliveParams` and `grpc.WithConnectParams` override those. It is safe for concurrent use; share one per process. `Close()` releases the gRPC connection (ending any open streams) and is safe to call more than once.

### Errors

Every DaprMQ failure is a `*daprmq.Error`:

```go
err := client.Acknowledge(ctx, queueID, lockID, nil)
var mqErr *daprmq.Error
if errors.As(err, &mqErr) && mqErr.Code == daprmq.CodeLockNotFound {
    // already settled, or the lock expired
}
```

Codes: `CodeLockNotFound`, `CodeLockExpired`, `CodeValidation`, `CodeNotFound`, `CodeSessionNotFound`, `CodeSessionLocked`, `CodeSessionLeaseExpired`, `CodeInvalidLeaseID`, `CodeSessionActorUnavailable`, `CodeNoSessionsAvailable`, `CodeSessionLost`, `CodeUnavailable`, `CodeDeliveryUnknown`, and for large payloads `CodePayloadTooLarge`, `CodeObjectStoreFull`, `CodeObjectClaimExpired`, `CodeObjectNotFound`. A code the server sends that isn't in that list comes through unchanged as a `Code` string. `StatusCode` holds the HTTP status when there was one.

Not errors: an empty queue (`DequeueLocked` returns a result with no `Items`), a locked queue (`Locked: true`), and no session available (`AcceptSession` returns `nil, nil`).

## Retries, failures and waiting for a server

Calls ride out a DaprMQ that briefly can't serve them, such as a worker restarting, under the shared contract in [RETRIES_AND_READINESS.md](../../testing/RETRIES_AND_READINESS.md). [docs/TIMEOUTS_AND_RETRIES.md](../../../docs/TIMEOUTS_AND_RETRIES.md) covers what to program for, across all SDKs:

```go
client, err := daprmq.NewClient(httpURL, grpcAddress, &daprmq.ClientOptions{
    Retry: daprmq.RetryOptions{
        Timeout:             30 * time.Second, // the default (0 also means 30 s); daprmq.NoRetries turns retries off
        AutoIdempotencyKeys: true,             // optional: makes every enqueue safe to retry
    },
})
```

- **Slow is not failed.** A call that reached a busy queue waits its turn for as long as it takes, up to your context and the 100 s per-call limit. The retry timeout never cuts it short.
- **Certainly not performed** (the server reports it couldn't serve the call, or the connection was refused): retried until `Timeout`, then `CodeUnavailable`. Always safe to repeat later.
- **Outcome unknown** (the connection broke after sending, or no response arrived in time): an `Enqueue` whose items all have an `IdempotencyKey`, and `AcknowledgeBatch`, are retried; anything else returns `CodeDeliveryUnknown` straight away. The error carries `Operation`, `QueueID` and, for `Enqueue`, `IdempotencyKeys`. What to do next:
  - **Enqueue without keys:** re-send and accept a possible duplicate.
  - **`DequeueLocked`:** don't re-send. If it ran, the items come back when their locks expire.
  - **Acknowledge / ExtendLock / DeadLetter / Nack:** re-sending is safe in effect. `CodeLockNotFound` then means the first attempt worked.
- **Cancelling the context** stops retrying and returns `context.Canceled` or `context.DeadlineExceeded`, never a `*daprmq.Error`.

`client.WaitForReady(ctx, nil)` waits until queue operations can be served (gRPC health service `daprmq.DaprMQ.operations`), without writing anything. It has no limit of its own, so bound it with `context.WithTimeout`. Pass `&daprmq.WaitForReadyOptions{Service: "daprmq.DaprMQ"}` to wait only for the server instance itself. It returns an error wrapping `errors.ErrUnsupported` if the server has no health service.

## Basic queue operations

```go
task, err := daprmq.JSONItem(map[string]string{"task": "send_email"})
if err != nil {
    return err
}
_, err = client.Enqueue(ctx, "my-queue", []daprmq.EnqueueItem{
    task,
    {Text: "Order 42 shipped", ContentType: "text/plain", Priority: daprmq.Ptr(daprmq.PriorityFastLane)},
    {Bytes: pngBytes, ContentType: "image/png"},
}, nil)

result, err := client.DequeueLocked(ctx, "my-queue", &daprmq.DequeueLockedOptions{LockTTL: 60 * time.Second})
if err != nil {
    return err
}
for _, item := range result.Items {
    var task Task
    _ = item.DecodeJSON(&task) // or item.Text / item.Bytes, in the form it was sent, with item.ContentType
    // ... process ...
    if err := client.Acknowledge(ctx, "my-queue", item.LockID, nil); err != nil {
        return err
    }
}
```

An item's payload is `Text` or `Bytes`, exactly one, with a `ContentType` (application/json when empty). `JSONItem(v)` marshals `v` into `Text`. A delivery comes back in the form it was sent: `Text` or `Bytes`, with `ContentType`; `Payload()` returns the bytes of either and `DecodeJSON(&v)` parses either. These come from the embedded `Body`, as do the claim-token fields below. `Priority` is a `*int` because 0 is a real lane (the fast lane): leave it nil for the normal lane (1).

**Message expiry.** Every message expires. Set `ExpiryTTL` on an `EnqueueItem` (also used by `Publish`) to give it a time to live; zero uses the server's default (one year unless configured). The server rejects values below its minimum (10 minutes by default) or over 10 years with `CodeValidation`. An item still waiting in the queue past its expiry is never delivered. One already locked can still be acknowledged, nacked or dead-lettered. Every delivered type (`DequeueLockedItem`, `QueueDelivery`, `SessionDelivery`, `QueueMessage`, `SessionMessage`) embeds `MessageExpiry{ExpiryAt, ExpiryTTL, OriginalExpiryTTL}`, zero when absent. Items from a dead-letter queue get the dead-letter period (28 days by default) as their expiry, with the producer's time to live in `OriginalExpiryTTL`.

**Scheduled delivery.** Set `DeliverAt` on an `EnqueueItem` to deliver it no sooner than that time. If any item in a call has a future `DeliverAt`, the whole call is scheduled: `EnqueueResult.ItemsScheduled` counts the items and `ScheduleIDs` has one id per item (on `Publish`, `PublishResult.ScheduleIDs`, with no `PublishID` yet). `CancelScheduled(ctx, queueID, scheduleID)` cancels one before it is delivered; once it has been delivered or cancelled it fails with `CodeScheduleNotFound`. A scheduled item's expiry counts from its `DeliverAt`.

**Competing consumers.** By default a queue serves one lock at a time: while any item is locked, further locked dequeues come back `Locked`. When several consumers share a queue (for example replicas scaled out by KEDA), set `AllowCompetingConsumers: true` so each can hold its own locks.

**Settling.** Each lock call takes `*daprmq.LockOptions` (`LeaseID` on a session queue, else nil):

- `Acknowledge(ctx, queueID, lockID, opts)` removes the item.
- `AcknowledgeBatch(ctx, queueID, lockIDs, opts)` settles up to 1,000 locks in one call (one actor turn, one state save), typically everything a bulk `DequeueLocked` (`Count: n`) returned. It returns `AcknowledgeBatchResult{ItemsAcknowledged, Results}` with one `LockAcknowledgeResult{LockID, Outcome}` per lock in request order; `Outcome` is one of `AcknowledgeOutcomeAcknowledged`, `AcknowledgeOutcomeLockNotFound`, `AcknowledgeOutcomeLockExpired`, `AcknowledgeOutcomeInvalidLockID`. A lock that can't be settled never fails the others; only a whole-call problem is an error (`CodeSessionLeaseExpired`, `CodeInvalidLeaseID`, `CodeValidation` for an empty list, more than 1,000 ids or duplicates). An unknown outcome is retried automatically, so after a retry `LOCK_NOT_FOUND` can mean the first attempt already settled that lock.
- `Nack(ctx, queueID, lockID, opts)` returns the item to its original position and returns `NackResult{DeadLettered, DeliveryCount, DLQID}`.
- `ExtendLock(ctx, queueID, lockID, additional, opts)` adds time to the lock.
- `DeadLetter(ctx, queueID, lockID, opts)` moves the item to `{queueID}-deadletter`.

Durations sent to the server (`TTL`, `LeaseDuration`, `ExtendLock`'s `additional`, `ExpiryTTL`) are whole seconds, rounded up.

## Large payloads

Items of any size need nothing special to enqueue. How a large one comes back depends on the call:

- **Streaming calls** (`EnqueueStream`, `DequeueStream`) carry the payload as bytes, of any content type, up to the server's object limit (1 GiB by default). Neither the SDK nor the server holds it in memory.
- **Buffered calls** (`DequeueLocked`, `Consume`, `ConsumeSession`, `QueueConsumer`, `SessionQueueConsumer`) deliver a payload of up to 4 MiB inline in `Text` or `Bytes`. A larger one arrives with neither, and `ObjectClaimToken`, `PayloadSize` and `PayloadIsText` (whether it was sent as text) set (with `ContentType`, on the embedded `Body`): open it with `OpenObject`. A small `EnqueueStream` body is stored inline, and delivered as `Bytes`.

```go
// Stream in. An io.ReadSeeker (*os.File, *bytes.Reader) is rewound and retried after a failed
// attempt; any other io.Reader is sent once and never retried.
f, _ := os.Open("clip.mp4")
defer f.Close()
_, err := client.EnqueueStream(ctx, "videos", f, "video/mp4", &daprmq.EnqueueStreamOptions{Priority: daprmq.Ptr(1)})

// Stream out: always locked. Read the payload, close it, then settle by LockID.
result, err := client.DequeueStream(ctx, "videos", &daprmq.DequeueStreamOptions{LockTTL: 2 * time.Minute})
if err == nil && result.Item != nil {
    item := result.Item
    _, copyErr := io.Copy(out, item.Body)
    item.Close()
    if copyErr == nil {
        err = client.Acknowledge(ctx, "videos", item.LockID, nil)
    }
}

// Buffered dequeue of an item over the cap: fetch it by its claim token.
locked, _ := client.DequeueLocked(ctx, "orders", nil)
for _, i := range locked.Items {
    if i.ObjectClaimToken != "" {
        payload, err := client.OpenObject(ctx, i.ObjectClaimToken)
        // payload.Body, payload.ContentType, payload.Length; payload.Close() when done
    }
}
```

The lock on a streamed item starts when `DequeueStream` returns, before the body is read, so reading the payload counts against `LockTTL` (default 30 seconds). For a large payload, pass a longer one or call `ExtendLock` while reading. Settle only after the read succeeds: `Acknowledge`, or `Nack`/`DeadLetter` on failure. An unsettled lock expires and the item returns to its position with `DeliveryCount` + 1. Closing the item closes the HTTP response; it does not release the lock. An empty queue returns a nil `Item`; a locked one returns `Locked: true`.

Deliveries from `Consume`/`ConsumeSession` and the consumers' messages have `OpenPayload(ctx)`, which returns the payload as a stream either way: fetched by its token, or the inline payload with its content type. A handler that never calls it transfers nothing extra.

```go
consumer := daprmq.NewQueueConsumer(client, "orders", func(ctx context.Context, m daprmq.QueueMessage) error {
    payload, err := m.OpenPayload(ctx)
    if err != nil {
        return err
    }
    defer payload.Close()
    return process(ctx, payload.Body)
}, nil)
```

Failures: `CodePayloadTooLarge` (over the object limit), `CodeObjectStoreFull` (the Binary Store is out of space), `CodeObjectClaimExpired` (the token outlived its claim period, 24 hours after settlement by default), `CodeObjectNotFound`, and `CodeValidation` for a malformed token.

## Consuming a queue over a stream (`Consume`)

`Consume` opens a gRPC stream on a plain queue. The server keeps up to `PrefetchCount` locked items delivered, refills as they are settled, and renews the lock of every delivered item until it is settled, so there's no polling and no `ExtendLock`:

```go
stream, err := client.Consume(ctx, "my-queue", &daprmq.ConsumeOptions{
    PrefetchCount: 50, AllowCompetingConsumers: true,
    OnSettleFailed: func(lockID string, err error) { log.Printf("settle %s: %v", lockID, err) },
})
if err != nil {
    return err
}
defer stream.Close()
for {
    delivery, err := stream.Receive()
    if err != nil {
        return err // io.EOF once the stream ends after Close
    }
    // ... process delivery.Text or delivery.Bytes; delivery.DeliveryCount is 1 on a first delivery ...
    _ = delivery.Ack() // or Nack() / DeadLetter()
}
```

`Receive` is for one goroutine; settle from any. A rejected settle doesn't end the stream: it is reported to `OnSettleFailed` (for example `CodeLockNotFound` after a lost lock). Nor does losing an unsettled item's lock: `OnLockLost` gets the lock id and the [reason](../../../docs/API_REFERENCE.md#consume-grpc-stream), and settling that delivery will fail. `Close()` half-closes: the server applies the settles already sent, returns every unsettled item to its position straight away, then ends the stream. Settling after `Close` returns `ErrStreamClosed`. With `PrefetchCount` 1 and `AllowCompetingConsumers` false, items arrive strictly in queue order.

If the connection breaks, or its server shuts down, the server doesn't return the unsettled items: they stay locked until their locks expire. To carry on with them, pass the deliveries you still hold as `HeldLocks` on the next call: `Receive` returns them again first, and you settle those new copies. `StopDelivering(stillToSettle)` winds a stream down before you close it: the server returns everything else at once. `QueueConsumer` does all this for you.

## Queues: managed consume loop (`QueueConsumer`)

`QueueConsumer` is the recommended way to run a long-lived consumer of a plain queue. It runs your handler over a `Consume` stream, and keeps its messages if the connection breaks (see **Dropped connections**). For a job that takes a batch and exits (a KEDA ScaledJob, a cron job), use `DequeueLocked` instead: a stream's prefetch would lock messages the job never handles.

```go
handler := func(ctx context.Context, msg daprmq.QueueMessage) error {
    // msg.LockID, msg.Text or msg.Bytes, msg.ContentType, msg.Priority, msg.DeliveryCount
    return process(ctx, msg.Payload()) // nil acks; an error applies OnHandlerError
}

consumer := daprmq.NewQueueConsumer(client, "my-queue", handler, &daprmq.QueueConsumerOptions{
    MaxConcurrentHandlers: 10,
})
consumer.Start(ctx)
// ... run your application ...
err := consumer.Stop(context.Background())
```

| Option | Default | Notes |
| --- | --- | --- |
| `MaxActiveMessages` | `MaxConcurrentHandlers`, or 100 when handlers are unlimited | The stream's `PrefetchCount`: messages locked to this consumer, handled or waiting. One still waiting for a handler after `LockTTL` goes back to the queue, counting as a delivery |
| `MaxConcurrentHandlers` | 0 (unlimited) | Bounded by `MaxActiveMessages` |
| `LockTTL` | 30 s | Renewed by the server while the message's handler runs. Also how long the consumer has to reconnect after a break |
| `MaxAutoLockRenewalDuration` | 5 min | How long after its handler starts a message's lock is renewed. A handler still running when the lock then expires is cancelled (see **Lost locks**). Negative is no limit |
| `AllowCompetingConsumers` | `true` | Replicas share the queue; `Ptr(false)` makes this the only lock holder |
| `StrictOrder` | `false` | Queue order even after a nack: a window of 1, one handler, no competing consumers |
| `OnHandlerError` | `NackQueueMessage` | Or `DeadLetterQueueMessage` |
| `MaxRetriableErrorsPerSec` | 10 | Paces nacks after handler errors; negative for unpaced |
| `MinBackoff` / `MaxBackoff` | 1 s / 60 s | Between failed attempts to connect, doubling each time; at most 5 s while the consumer holds messages. A working stream that breaks is reopened within half a second |
| `DrainTimeout` | 30 s | How long `Stop` waits for running handlers |

`Stop(ctx)` stops handing out messages, and the server returns every message no handler has started straight away, without counting it as a delivery. Running handlers finish and settle, then the stream closes. If handlers are still running after `DrainTimeout`, their context is cancelled and `Stop` returns `context.DeadlineExceeded`. Cancelling the context passed to `Start` stops the consumer the same way, and `Done()` is closed once it has fully stopped. Call `Stop` when your application gets `SIGTERM`. `DrainTimeout` has to be shorter than the time the application has to exit: in Kubernetes both default to 30 seconds, so raise `terminationGracePeriodSeconds`.

**Lost locks.** If a message's lock is lost while its handler runs, the handler's `ctx` is cancelled, because another consumer may already have the message. `msg.LockLostReason()` says why, and is empty when `ctx` was cancelled by shutdown instead. The consumer doesn't settle that delivery, whatever the handler returns, and `OnHandlerError` doesn't apply.

- Use `context.WithoutCancel(ctx)` for cleanup that must still run.
- Cancellation can arrive after the message has been redelivered, so handlers still need to be idempotent.
- A handler that ignores `ctx` keeps its handler slot until it returns.

**Dropped connections.** Handlers carry on when the connection breaks. The consumer reconnects, reclaims the locks of everything it holds, and settles on the new stream. That isn't counted as a delivery.

- When a gateway shuts down in a rollout, it says so first, and the consumer moves to another one the same way.
- An ack made while disconnected is sent once the consumer reconnects. One sent just before the break is sent again, in case it was lost.
- If the consumer can't reconnect within `LockTTL`, the locks have expired. Handlers are then cancelled, and `msg.LockLostReason()` is `STREAM_LOST`.
- If the consumer process crashes, its messages wait for their locks to expire, up to `LockTTL`, before anyone else gets them. So does a message that was on its way to the consumer when the connection broke. With `StrictOrder`, nothing else is delivered meanwhile.

## Topics

A topic fans each published item out to every subscriber's own queue, which is consumed with the queue calls above.

```go
sub, err := client.Subscribe(ctx, "orders", "billing", nil)
var mqErr *daprmq.Error
if errors.As(err, &mqErr) && mqErr.Code == daprmq.CodeSubscriberExists {
    sub.QueueID, err = daprmq.TopicSubscriberQueueID("orders", "billing"), nil
}

_, err = client.Publish(ctx, "orders", []daprmq.EnqueueItem{orderItem} // orderItem, err := daprmq.JSONItem(order), nil)

result, err := client.DequeueLocked(ctx, sub.QueueID, nil)
```

- `Subscribe(ctx, topicID, subscriberID, opts)` provisions the subscriber's queue and returns `SubscribeResult{QueueID}`. A subscriber receives only items published after it subscribed. `SubscribeOptions.DedupEnabled` turns de-duplication on for its queue.
- `Publish(ctx, topicID, items, nil)` returns `PublishResult{PublishID, Sequence}` once the topic has accepted the items; relay to the subscriber queues happens afterwards, in publish order per subscriber. A publish whose outcome is unknown isn't retried, since the topic doesn't de-duplicate (`SessionID` is ignored).

## Sessions: manual API

For sticky routing, admin tooling, or callers who don't want a managed consume loop:

```go
lease, err := client.AcceptSession(ctx, "my-queue", &daprmq.AcceptSessionOptions{SessionID: "order-42"})
if err != nil || lease == nil {
    return err // lease == nil: no session available
}
sessionQueue := "my-queue-session-" + lease.SessionID
result, err := client.DequeueLocked(ctx, sessionQueue, &daprmq.DequeueLockedOptions{LeaseID: lease.LeaseID})
// ... Acknowledge/ExtendLock/DeadLetter against sessionQueue with &daprmq.LockOptions{LeaseID: lease.LeaseID} ...
_ = client.ReleaseSession(ctx, "my-queue", lease.SessionID, lease.LeaseID)
```

`RenewSessionLease(ctx, queueID, sessionID, leaseID, opts)` extends the lease. See [API_REFERENCE.md](../../../docs/API_REFERENCE.md#sessions) and [design/sessions.md](../../../docs/design/sessions.md) for the actor-id convention and lease semantics.

## Sessions: one stream (`ConsumeSession`)

`ConsumeSession` claims one session and streams its items; the server renews the lease for as long as the stream stays open, and no lease id is exposed:

```go
stream, err := client.ConsumeSession(ctx, "my-queue", &daprmq.ConsumeSessionOptions{SessionIdleTimeout: 10 * time.Second})
if err != nil {
    return err
}
defer stream.Close()
for {
    delivery, err := stream.Receive()
    if errors.Is(err, io.EOF) {
        break // the session drained, or the server is shutting down: see below
    }
    if err != nil {
        return err // e.g. CodeNoSessionsAvailable, CodeSessionLocked, CodeSessionLost
    }
    // ... process delivery.Text or delivery.Bytes ...
    _ = delivery.Ack() // or DeadLetter() / Nack()
}
```

Call `Receive` from one goroutine; `Ack`/`DeadLetter`/`Nack` may be called from any. `Close()` half-closes the stream: the server applies every settlement already sent and then releases the session (keep calling `Receive` until it returns an error to wait for that). If the server hasn't ended the stream 5 s after `Close`, the client cancels it. Settling after `Close` returns `ErrSessionStreamClosed`. Cancelling `ctx` ends the stream immediately, dropping settlements the server hasn't read yet, and leaves the session claimed until its lease runs out.

If the stream breaks, or its server shuts down (`io.EOF` with `stream.Drained()` false), the session stays yours until its lease runs out. Resuming it is up to you: keep the session id and token from `OnAssigned`, and open another stream with them in `SessionID` and `ResumeToken`, and the deliveries you still hold in `HeldDeliveries`. `SessionQueueConsumer` does this for you.

## Sessions: managed consume loop (`SessionQueueConsumer`)

`SessionQueueConsumer` is the recommended way to consume sessions. It runs `MaxConcurrentSessions` independent slots, each looping over its own `ConsumeSession` stream: claim a session, hand each message to your handler, settle it, repeat until the session drains, then claim another.

```go
handler := func(ctx context.Context, msg daprmq.SessionMessage) error {
    // msg.SessionID, msg.LockID, msg.Text or msg.Bytes, msg.ContentType, msg.Priority
    return process(ctx, msg.Payload()) // nil acks; an error applies OnHandlerError
}

consumer, err := daprmq.NewSessionQueueConsumer(client, "my-queue", handler, &daprmq.SessionQueueConsumerOptions{
    MaxConcurrentSessions: 8,
    OnHandlerError:        daprmq.DeadLetterMessage,
})
if err != nil {
    return err
}
consumer.Start(ctx)
// ... run your application ...
err = consumer.Stop(context.Background())
```

| Option | Default | Notes |
| --- | --- | --- |
| `MaxConcurrentSessions` | 4 | One stream per slot |
| `TargetSessionID` | any session | Sticky routing; requires `MaxConcurrentSessions: 1` (`NewSessionQueueConsumer` returns an error otherwise) |
| `LeaseDuration` | 30 s | Also how long the slot has to reconnect after a break, and how long a session waits for another consumer after a crash. At most 300 s |
| `PrefetchCount` | 1 | Session order holds only at 1 when messages are nacked |
| `SessionIdleTimeout` | the lease duration | How long a session may sit empty before the slot moves on |
| `MinBackoff` / `MaxBackoff` | 1 s / 60 s | After a failed claim; doubles per miss, resets on a successful claim |
| `OnHandlerError` | `DeadLetterMessage` | Or `NackMessage`, `AbandonSession`, `DeadLetterAndAbandonSession` (the other SDKs' `Both`) |
| `DrainTimeout` | 30 s | How long `Stop` waits for in-flight handlers |

`Stop(ctx)` stops claiming sessions, lets in-flight handlers finish and settle, then closes the streams, which releases their sessions; prefetched messages not yet handled return to the session at once, without counting as deliveries. If handlers are still running after `DrainTimeout`, their context is cancelled and `Stop` returns `context.DeadlineExceeded`. Cancelling the context passed to `Start` stops the consumer the same way, and `Done()` is closed once it has fully stopped. The handler's context keeps `Start`'s context values but is cancelled only by that drain timeout, or when the session is lost.

If the stream breaks, or its gateway shuts down in a rollout, the running handler carries on. The slot resumes the session on another stream, usually within half a second, and settles the message there; no other consumer gets the session in between. The slot has `LeaseDuration` to reconnect. Raising it also makes a session wait longer for another consumer after this one crashes.

If the session is lost, the running handler's context is cancelled and `msg.LockLostReason()` says why: `SESSION_LOST` if its lease ran out or was taken, or `STREAM_LOST` if the slot couldn't reconnect within `LeaseDuration`. The message isn't settled and `OnHandlerError` doesn't apply; prefetched messages are dropped, and the slot claims another session.

### Why one shared client

All of a consumer's slots share the single `Client` (and its one gRPC connection) passed to `NewSessionQueueConsumer`. A gRPC connection multiplexes every RPC, including long-lived streams, over HTTP/2, which is what makes tens or hundreds of concurrent `ConsumeSession` streams cheap. Don't construct a `Client` per slot. See [design/sessions.md](../../../docs/design/sessions.md) for the reasoning.

## Testing

- Unit tests: `go test -race ./...` in `sdks/go`. REST behaviour is tested through a fake `http.RoundTripper` (`ClientOptions.HTTPClient`); gRPC streams and health through an in-process server on `bufconn` (`ClientOptions.GRPCDialOptions` with `grpc.WithContextDialer`). The same two seams work for testing your own code against this SDK.
- Integration tests: `go test ./...` in `sdks/go/integration` (a separate module, so the SDK doesn't depend on Testcontainers). It starts its own stack with Testcontainers for Go; build the API image first with `./build-and-test.sh --skip-tests` from the repo root. See [INTEGRATION_TESTS.md](../../testing/INTEGRATION_TESTS.md).
