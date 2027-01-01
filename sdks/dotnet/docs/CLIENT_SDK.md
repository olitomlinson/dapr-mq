# DaprMQ.Client (.NET)

A .NET client for DaprMQ's HTTP/gRPC API - `IDaprMQClient`/`DaprMQClient` for direct queue and session operations, plus `SessionQueueConsumer`, a managed multi-session consume loop built on the `ConsumeSession` streaming RPC. Lives in its own solution at `sdks/dotnet/DaprMQ.Client.sln`, physically separate from the server codebase under `dotnet/` - a distributable client library has no business depending on ASP.NET Core hosting or the Dapr actor runtime.

See also: [Cluster Discovery](CLUSTER_DISCOVERY.md) - finding `HttpBaseAddress`/`GrpcAddress` when the target is a `daprmq` Helm release.

## Install / Reference

```bash
dotnet add package DaprMQ.Client --prerelease
```

DaprMQ is pre-release (`0.0.0-alpha.N`), so `--prerelease` is needed. To work on the SDK itself, reference the
project directly:

```bash
dotnet add reference path/to/sdks/dotnet/src/DaprMQ.Client/DaprMQ.Client.csproj
```

## Constructing a client

Two ways to build a `DaprMQClient`:

```csharp
// 1. Convenience constructor - builds and owns both the HttpClient and GrpcChannel.
var client = new DaprMQClient(new DaprMQClientOptions
{
    HttpBaseAddress = new Uri("http://localhost:8002/"),
    GrpcAddress = "http://localhost:8003"
});

// 2. DI-friendly constructor - you own the lifetime of both.
var client = new DaprMQClient(httpClient, grpcChannel);
```

If you build the channel yourself, give it the handler and message size the client uses for its own. The handler sends keepalive pings, so a consumer notices a connection that died silently within about 20 seconds:

```csharp
var grpcChannel = GrpcChannel.ForAddress("http://localhost:8003", new GrpcChannelOptions
{
    MaxReceiveMessageSize = DaprMQClient.MaxReceiveMessageBytes,
    HttpHandler = DaprMQClient.CreateGrpcHandler(),
    DisposeHttpClient = true
});
```

`IDaprMQClient` is REST-backed for every operation except `ConsumeSessionAsync`, which is the one method built on the `ConsumeSession` gRPC streaming RPC - everything else (`Enqueue`, `EnqueueStream`, `DequeueLocked`, `DequeueStream`, `OpenObject`, `Acknowledge`, `AcknowledgeBatch`, `ExtendLock`, `Nack`, `DeadLetter`, `AcceptSession`, `RenewSessionLease`, `ReleaseSession`) is a plain HTTP call under the hood.

Errors map to typed exceptions under `DaprMQ.Client.Exceptions` (`LockNotFoundException`, `LockExpiredException`, `SessionNotFoundException`, `SessionLockedException`, `SessionLeaseExpiredException`, `InvalidLeaseIdException`, `SessionActorUnavailableException`, `NoSessionsAvailableException`, `SessionLostException`, `ValidationException`, `ActorNotFoundException`, `PayloadTooLargeException`, `ObjectStoreFullException`, `ObjectClaimExpiredException`, `ObjectNotFoundException`, `DaprMQUnavailableException`, `DeliveryUnknownException`), all deriving from `DaprMQException`. A `204 No Content` (queue empty / no session available) is not an error - `DequeueLockedAsync`/`AcceptSessionAsync` return `null` instead of throwing.

## Retries, failures and waiting for a server

Calls ride out a DaprMQ that briefly can't serve them, such as a worker restarting, under the shared
contract in [RETRIES_AND_READINESS.md](../../testing/RETRIES_AND_READINESS.md). [docs/TIMEOUTS_AND_RETRIES.md](../../../docs/TIMEOUTS_AND_RETRIES.md) covers what to program for, across all SDKs:

```csharp
var client = new DaprMQClient(httpClient, grpcChannel, new DaprMQRetryOptions
{
    Timeout = TimeSpan.FromSeconds(30),   // default: how long to keep retrying an outage. Zero = off
    AutoIdempotencyKeys = true,           // optional: makes every enqueue safe to retry
});
// or: new DaprMQClientOptions { HttpBaseAddress = ..., GrpcAddress = ..., Retry = new() { ... } }
```

- **Slow is not failed.** A call that reached a busy queue waits its turn for as long as it takes, up to your own cancellation (and a 100 s per-call safety limit). The retry timeout never cuts it short.
- **Certainly not performed** (the server reports it couldn't serve the call, or the connection was
  refused): retried until `Timeout`, then `DaprMQUnavailableException`. Always safe to repeat later.
- **Outcome unknown** (the connection broke after sending, or no response arrived in time): an
  `EnqueueAsync` whose items all have an `IdempotencyKey`, and `AcknowledgeBatchAsync`, are retried; anything else throws
  `DeliveryUnknownException` straight away. It carries the `Operation`, the `QueueId` and, for
  Enqueue, the items' `IdempotencyKeys`. What to do next:
  - **Enqueue without keys:** re-send and accept a possible duplicate.
  - **`DequeueLockedAsync`:** don't re-send. If it ran, the items come back when their locks expire.
  - **Acknowledge / ExtendLock / DeadLetter / Nack:** re-sending is safe in effect. A `LockNotFoundException`
    then means the first attempt worked.
- **Cancelling your token** stops retrying and surfaces as `OperationCanceledException`.

`WaitForReadyAsync()` waits until queue operations can be served (gRPC health service
`daprmq.DaprMQ.operations`), without writing anything. Bound it with your token. Pass
`"daprmq.DaprMQ"` to wait only for the server instance itself.

## Basic queue operations

```csharp
await client.EnqueueAsync("my-queue", [new EnqueueItemDto(new { task = "send_email" })]);

var result = await client.DequeueLockedAsync("my-queue", lockTtlSeconds: 60);
if (result is not null)
{
    foreach (var item in result.Items)
    {
        // ... process item.Item (a JsonElement) ...
        await client.AcknowledgeAsync("my-queue", item.LockId);
    }
}
```

**Message expiry.** Every message expires. Set `ExpiryTtlSeconds` on an `EnqueueItemDto` to give it a time to live; omitted, the server's default applies (one year unless configured). The server rejects values below its minimum (10 minutes by default) or over 10 years with a `ValidationException`. An item still waiting in the queue past its expiry is never delivered. One already locked can still be acked, nacked or dead-lettered. Delivered items (`DequeueLockedItemDto`, `QueueDelivery`, `SessionDelivery` and the consumer contexts) carry `ExpiryAt` (Unix seconds) and `ExpiryTtlSeconds`. Items from a dead-letter queue get the dead-letter period (28 days by default) as their expiry and also carry `OriginalExpiryTtlSeconds`, the producer's time to live.

```csharp
await client.EnqueueAsync("quotes", [new EnqueueItemDto(new { price = 42 }, ExpiryTtlSeconds: 3600)]);
```

**Scheduled delivery.** Set `DeliverAt` on an `EnqueueItemDto` to deliver it no sooner than that time (up to about a second after). If any item in a call has a future `DeliverAt`, the whole call is scheduled: `EnqueueResult.ScheduleIds` then has one id per item, and items without a future `DeliverAt` arrive about a second later. A scheduled item's expiry counts from its `DeliverAt`. Cancel one before it is delivered with `CancelScheduledAsync(queueId, scheduleId)`; once it has been delivered, was already cancelled, or never existed, that throws `ScheduleNotFoundException`.

```csharp
var result = await client.EnqueueAsync("reminders", [new EnqueueItemDto(new { userId = 7 }, DeliverAt: DateTimeOffset.UtcNow.AddHours(24))]);
await client.CancelScheduledAsync("reminders", result.ScheduleIds![0]);
```

**Competing consumers.** By default a queue serves one lock at a time - while any item is locked, further locked dequeues come back `locked` (HTTP 423). When several consumers share a queue (e.g. replicas scaled out by KEDA), pass `allowCompetingConsumers: true` so each can hold its own locks concurrently.

## Large payloads

Items of any size need nothing special to enqueue. How a large one comes back depends on the call:

- **Buffered calls** (`DequeueLockedAsync`, `ConsumeAsync`, `ConsumeSessionAsync`, `QueueConsumer`,
  `SessionQueueConsumer`) return a payload over the server's inline delivery cap (4 MiB by default)
  with neither `Text` nor `Bytes`. `ObjectClaimToken`, `PayloadSize`, `PayloadIsText` (whether it was
  sent as text) and `ContentType` are set instead.
- **Streaming calls** return the payload as a stream, of any content type, up to the server's
  `DAPRMQ_OBJECT_MAX_BYTES` (1 GiB by default). Neither the SDK nor the server holds it in memory.

```csharp
// Stream in: any content type. Small JSON is stored inline; anything else goes to the Binary Store.
await using (var file = File.OpenRead("clip.mp4"))
{
    await client.EnqueueStreamAsync("videos", file, "video/mp4", new EnqueueStreamOptions(Priority: 1));
}

// Stream out: always locked. Read the payload, then settle by LockId.
var result = await client.DequeueStreamAsync("videos", lockTtlSeconds: 120);
if (result?.Item is { } item)
{
    var lockId = item.LockId;
    await using (item)
    await using (var output = File.Create("out.mp4"))
    {
        await item.Content.CopyToAsync(output);
    }
    await client.AcknowledgeAsync("videos", lockId);
}

// Buffered dequeue of an item over the cap: fetch it by its claim token.
var locked = await client.DequeueLockedAsync("orders");
foreach (var i in locked?.Items ?? [])
{
    if (i.ObjectClaimToken != null)
    {
        await using var payload = await client.OpenObjectAsync(i.ObjectClaimToken);
        // payload.Content, payload.ContentType, payload.Length
    }
}
```

The lock on a streamed item starts when `DequeueStreamAsync` returns, before the body is read, so
reading the payload counts against `lockTtlSeconds` (default 30). For a large payload, pass a longer
`lockTtlSeconds` or call `ExtendLockAsync` while reading. Settle only after the read succeeds:
`AcknowledgeAsync`, or `NackAsync`/`DeadLetterAsync` on failure. An unsettled lock expires and the
item returns to its position with `DeliveryCount` + 1. Disposing the item closes the HTTP response;
it does not release the lock.

In `Consume` deliveries and consumer handlers, `OpenPayloadAsync()` returns the payload as a stream
either way: fetched by its token on first call, or the inline `Item`'s JSON. A handler that never
calls it transfers nothing extra.

```csharp
await using var consumer = new QueueConsumer(client, "orders", new QueueConsumerOptions(), async (ctx, ct) =>
{
    await using var payload = await ctx.OpenPayloadAsync(ct);
    await ProcessAsync(payload.Content, ct);
});
```

- `EnqueueStreamAsync` retries a failure that certainly sent nothing only when the stream can seek
  back to where it started; a forward-only stream (a network body, a pipe) gets one attempt. It
  leaves the stream open.
- A token lasts 24 hours. Fetching it keeps the payload another 24 hours. It doesn't touch the
  lock, so settle the item as usual.
- `HttpClient.Timeout` (100 s by default) bounds a whole upload, and a download until its headers.
  Raise it for large uploads over slow links.
- If a `DequeueStreamAsync` transfer breaks part-way, the item comes back when its lock expires.

## Consuming a queue over a stream (`ConsumeAsync`, `QueueConsumer`)

`ConsumeAsync` opens a gRPC stream on a plain queue. The server keeps up to `PrefetchCount` locked items delivered, refills as they are settled, and renews their locks until they are settled, so there's no polling and no `ExtendLockAsync`:

```csharp
var options = new ConsumeOptions
{
    PrefetchCount = 50,
    AllowCompetingConsumers = true,
    OnSettleFailed = (lockId, error) => logger.LogWarning("settle {LockId}: {Error}", lockId, error.Message)
};
await foreach (var delivery in client.ConsumeAsync("my-queue", options, ct))
{
    // ... process delivery.Item; delivery.DeliveryCount is 1 on a first delivery ...
    await delivery.AckAsync(ct); // or NackAsync / DeadLetterAsync
}
```

A rejected settle doesn't end the stream: it goes to `OnSettleFailed`. Nor does losing an unsettled item's lock: `OnLockLost` gets the lock id and the [reason](../../../docs/API_REFERENCE.md#consume-grpc-stream), and settling that delivery will fail. Leaving the loop, or cancelling `ct`, half-closes the stream: the server applies the settles already sent and returns every unsettled item straight away. Settling afterwards throws `StreamClosedException`.

If the connection breaks, or its server shuts down, the server doesn't return the unsettled items: they stay locked until their locks expire. To carry on with them, pass the deliveries you still hold as `HeldLocks` on the next call: it yields them again first, and you settle those new copies. `QueueConsumer` does all this for you.

`QueueConsumer` is the recommended way to run a long-lived consumer. It runs your handler over the stream, and keeps its messages if the connection breaks (see **Dropped connections**):

```csharp
await using var consumer = new QueueConsumer(client, "my-queue", new QueueConsumerOptions { MaxConcurrentHandlers = 10 },
    async (ctx, ct) =>
    {
        // ctx.LockId, ctx.Item, ctx.Priority, ctx.DeliveryCount
        await ProcessAsync(ctx.Item, ct); // returning acks; throwing applies OnHandlerError
    });
await consumer.StartAsync();
// ... run your application ...
await consumer.StopAsync();
```

Stopping - `StopAsync()` - stops handing out messages, and the server returns every message no handler has started straight away, without counting it as a delivery. Running handlers get up to `DrainTimeout` to finish and settle; then their tokens are cancelled and the stream closes. Call it when your application gets `SIGTERM` (from an `IHostedService`'s `StopAsync`, for example). `DrainTimeout` has to be shorter than the time the application has to exit, or it's killed first: in Kubernetes both default to 30 seconds, so raise `terminationGracePeriodSeconds`, and .NET's `HostOptions.ShutdownTimeout` too. For a job that takes a batch and exits (a KEDA ScaledJob, a cron job), use `DequeueLockedAsync` instead: a stream's prefetch would lock messages the job never handles.

| Option | Default | Notes |
| --- | --- | --- |
| `MaxActiveMessages` | `MaxConcurrentHandlers`, or 100 when handlers are unlimited | The stream's prefetch count: messages locked to this consumer, handled or waiting. Above the handler count, the extra messages wait in the buffer, locked |
| `MaxConcurrentHandlers` | 1 | 0 = unlimited, bounded by `MaxActiveMessages` |
| `LockTtl` | 60 s | |
| `MaxAutoLockRenewalDuration` | 5 min | The server renews a message's lock from when its handler starts until it's settled, up to this long. A handler still running when the lock then expires is cancelled (see **Lost locks**). `TimeSpan.Zero` is no limit |
| `AllowCompetingConsumers` | `true` | Replicas share the queue |
| `StrictOrder` | `false` | Queue order even after a nack: a window of 1, one handler, no competing consumers |
| `OnHandlerError` | `Nack` | Or `DeadLetter` |
| `MaxRetriableErrorsPerSec` | 10 | Paces nacks after handler errors; 0 for unpaced |
| `MinBackoffSeconds` / `MaxBackoffSeconds` | 1 / 60 | Seconds between failed attempts to connect, doubling each time; at most 5 while the consumer holds messages. A working stream that breaks is reopened within half a second |
| `DrainTimeout` | 30 s | |

The defaults follow Azure Service Bus's processor: one handler (`MaxConcurrentCalls = 1`), no prefetch beyond what handlers hold (`PrefetchCount = 0`) and a 60-second lock. Locks are renewed the same way too, from the point a handler starts a message. A prefetched message that is still waiting for a handler isn't renewed: if no handler reaches it within `LockTtl`, its lock runs out and it goes back to the queue, counting as a delivery, and the consumer drops its copy without starting a handler.

**Lost locks.** If a message's lock is lost while its handler runs, the handler's `ct` is cancelled, because another consumer may already have the message. `ctx.LockLostReason` says why, and is null when `ct` was cancelled by shutdown instead. The consumer doesn't settle that delivery, whatever the handler does, and `OnHandlerError` doesn't apply.

- Service Bus differs here: it leaves the handler's token alone and raises `MessageLockLostAsync`.
- Pass `CancellationToken.None` to cleanup that must still run.
- Cancellation can arrive after the message has been redelivered, so handlers still need to be idempotent.
- A handler that ignores `ct` keeps its handler slot until it returns.

**Dropped connections.** Handlers carry on when the connection breaks, including when a gateway restarts. The consumer reconnects, reclaims the locks of everything it holds, and settles on the new stream. That isn't counted as a delivery.

- An ack made while disconnected is sent once the consumer reconnects. One sent just before the break is sent again, in case it was lost.
- When a gateway shuts down in a rollout, it says so first, and the consumer moves to another one the same way.
- If the consumer can't reconnect within `LockTtl`, the locks have expired. Handlers are then cancelled, with `ctx.LockLostReason` set to `STREAM_LOST`.
- If the consumer process crashes, its messages wait for their locks to expire, up to `LockTtl`, before anyone else gets them. So does a message that was on its way to the consumer when the connection broke. With `StrictOrder`, nothing else is delivered meanwhile. A lower `LockTtl` shortens the wait, but leaves less time to reconnect.
- `StopAsync` while disconnected still reconnects to settle what handlers finish, for up to `DrainTimeout`.

To prefetch, set `MaxActiveMessages` above `MaxConcurrentHandlers`, but keep it below what the consumer can handle within `LockTtl`. Service Bus suggests at most about `LockTtl ÷ 3 × messages handled per second`.

> **Warning: an oversized window dead-letters messages that were never handled.** A prefetched message whose lock runs out before a handler reaches it goes back to the queue as a delivery attempt. Past the server's max delivery count (`DAPRMQ_MAX_DELIVERY_COUNT`, default 10) it's dead-lettered, even if no handler ever saw it, exactly as with Service Bus prefetch. In a load test with 81 consumers × 1 handler × `MaxActiveMessages = 100` on one queue, 27% of 100,000 messages were dead-lettered this way. The same test with a window equal to the handler count dead-lettered none.
## Sessions - manual (unary) API

For sticky routing, admin tooling, or callers who don't want a managed consume loop:

```csharp
var lease = await client.AcceptSessionAsync("my-queue", sessionId: "order-42");
if (lease is not null)
{
    var dequeued = await client.DequeueLockedAsync($"my-queue-session-{lease.SessionId}", leaseId: lease.LeaseId);
    // ... acknowledge/extend/dead-letter against the same derived queue id + leaseId ...
    await client.ReleaseSessionAsync("my-queue", lease.SessionId, lease.LeaseId);
}
```

See [API_REFERENCE.md](../../../docs/API_REFERENCE.md#sessions) and [design/sessions.md](../../../docs/design/sessions.md) for the underlying actor-id convention and lease semantics.

## Sessions - managed consume loop (`SessionQueueConsumer`)

`SessionQueueConsumer` is the recommended way to consume sessions: it runs `MaxConcurrentSessions` independent slots, each looping over its own `ConsumeSession` stream - claim a session, hand each delivered item to your handler, ack or dead-letter it, repeat until the session drains, then claim another. No manual lease heartbeating is needed; the server renews the lease on its own schedule for as long as the stream stays open.

```csharp
var options = new SessionQueueConsumerOptions
{
    MaxConcurrentSessions = 8,
    LeaseSeconds = 30,
    PrefetchCount = 1,
    OnHandlerException = SessionHandlerFailureAction.DeadLetterMessage
};

await using var consumer = new SessionQueueConsumer(client, "my-queue", options, async (context, ct) =>
{
    // context.SessionId, context.LockId, context.Item (JsonElement), context.Priority
    await ProcessAsync(context.Item, ct);
    // returning normally acks the item; throwing triggers OnHandlerException's behavior
});

await consumer.StartAsync();
// ... run your application ...
await consumer.StopAsync(); // stops claiming, lets in-flight handlers settle, closes streams
```

`StopAsync` stops claiming sessions and closes idle streams at once. A handler that is running finishes and its message is settled (acked, or per `OnHandlerException`) before its stream closes; prefetched messages not yet handled return to the session at once, without counting as deliveries. Stopping cancels the handler's token only if handlers are still running after `DrainTimeout` (default 30 s). `StopAsync` returns once every stream has closed, so the sessions are released by then. Cancelling the token passed to `StartAsync` stops the consumer the same way. Closing a `ConsumeSessionAsync` stream (cancelling its token, or leaving the `await foreach`) half-closes it: settlements already sent are applied before the session is released, and the call is cancelled only if the server hasn't ended it within 5 s.

If the stream breaks, or its gateway shuts down in a rollout, the running handler carries on. The slot resumes the session on another stream, usually within half a second, and settles the message there; no other consumer gets the session in between. The slot has `LeaseSeconds` (default 30, at most 300) to reconnect. The same setting is how long a session waits for another consumer after this one crashes, so raising it trades one for the other. With `ConsumeSessionAsync`, resuming is up to you: keep the token from `ConsumeSessionOptions.OnAssigned` and pass it back in `Resume` with the deliveries you still hold.

If the session is lost, the running handler's token is cancelled and `context.LockLostReason` says why: `SESSION_LOST` if its lease ran out or was taken, or `STREAM_LOST` if the slot couldn't reconnect within `LeaseSeconds`. The message isn't settled and `OnHandlerException` doesn't apply; prefetched messages are dropped, and the slot claims another session.

`OnHandlerException` is one of `DeadLetterMessage` (default), `NackMessage` (return the item to the front of the session for redelivery - counts toward the server's max delivery count, past which it is dead-lettered), `AbandonSession`, or `Both`. Session ordering holds only at the default prefetch of 1: with a larger prefetch, items already delivered are handled before a nacked item comes back.

`AcknowledgeBatchAsync(queueId, lockIds, leaseId?)` settles up to 1,000 locks in one call (one actor turn, one state save), typically everything a bulk `DequeueLockedAsync(count: n)` returned. It returns `AcknowledgeBatchResult(ItemsAcknowledged, Results)` with one `LockAcknowledgeResult(LockId, Outcome)` per lock in request order; `Outcome` is one of the `AcknowledgeOutcomes` constants (`ACKNOWLEDGED`, `LOCK_NOT_FOUND`, `LOCK_EXPIRED`, `INVALID_LOCK_ID`). A lock that can't be settled never fails the others; only a whole-call problem throws (`SessionLeaseExpiredException`, `InvalidLeaseIdException`, `ValidationException` for an empty list, more than 1,000 ids or duplicates). An unknown outcome is retried automatically, so after a retry `LOCK_NOT_FOUND` can mean the first attempt already settled that lock.

`NackAsync(queueId, lockId, leaseId?)` on the client (and `NackAsync` on a `SessionDelivery`) returns a locked item to its original position; it returns `NackResult(DeadLettered, DeliveryCount, DlqId)`.

`SessionMessageContext` deliberately has no `LeaseId` - the `ConsumeSession` wire protocol never exposes one to the client (the server tracks it internally and applies it when calling `Acknowledge`/`DeadLetter` on your behalf), which is exactly what makes the managed loop simpler than the manual API above.

Sticky routing to one specific session: set `TargetSessionId` alongside `MaxConcurrentSessions = 1` (any other combination throws `ArgumentException` - a targeted claim only ever occupies one slot).

On a failed claim (no session currently available), a slot backs off with the same doubling/cap/reset-on-success shape `HttpSinkActor` uses for its own empty-queue polling (`MinBackoffSeconds` → `MaxBackoffSeconds`, reset to `MinBackoffSeconds` the moment a claim succeeds).

### Why one shared `GrpcChannel`

**All of a `SessionQueueConsumer`'s `MaxConcurrentSessions` slots share the single `GrpcChannel` passed into (or built by) its `DaprMQClient`** - never construct a separate `DaprMQClient`/`GrpcChannel` per slot. A `GrpcChannel` multiplexes every RPC, including long-lived streams, over one (or a small number of, if the server's per-connection stream cap is exceeded) underlying HTTP/2 connection - this is what makes running 10s-100s of concurrent `ConsumeSession` streams cheap. Giving each slot its own channel would open that many separate HTTP/2 connections for no benefit, and was considered and rejected during the sessions feature's design - see the "multiplexing many sessions over one stream" discussion in [design/sessions.md](../../../docs/design/sessions.md) for the full reasoning (the conclusion there was the mirror image of this point: many streams over one connection is fine; it's one connection per stream that would be wasteful).
