# daprmq-client (Java)

A Java client for DaprMQ's HTTP/gRPC API - `DaprMQClient` for direct queue and session operations, plus `SessionQueueConsumer`, a managed multi-session consume loop built on the `ConsumeSession` streaming RPC. Lives at `sdks/java/`, physically separate from the server codebase under `dotnet/`. Built on `java.net.http.HttpClient` (REST) and `grpc-java` (streaming); requires Java 17+.

## Install / Reference

Not yet published to Maven Central. Reference the module directly:

```xml
<dependency>
  <groupId>io.github.olitomlinson</groupId>
  <artifactId>daprmq-client</artifactId>
  <version>0.0.0-alpha.0</version>
</dependency>
```

```bash
cd sdks/java && mvn install
```

The gRPC stubs are generated at build time from the shared proto contract (`dotnet/src/DaprMQ.ApiServer/Protos/daprmq.proto` - the same source of truth the .NET, TypeScript, and Python SDKs use) via `protobuf-maven-plugin`; nothing to regenerate by hand, `mvn compile` does it.

## Constructing a client

```java
import com.daprmq.client.DaprMQClient;

// 1. Convenience factory - builds and owns a plaintext gRPC channel, closed by close().
DaprMQClient client = DaprMQClient.create("http://localhost:8002", "localhost:8003");

// 2. DI-friendly constructor - you own the ManagedChannel's lifecycle.
DaprMQClient client = new DaprMQClient("http://localhost:8002", myManagedChannel);

// ... when you're done with it (only closes what it owns - see below) ...
client.close();
```

`DaprMQClient` is REST-backed for every operation except `consumeSession`, which is the one method built on the `ConsumeSession` gRPC streaming RPC - everything else (`enqueue`, `dequeueLocked`, `acknowledge`, `acknowledgeBatch`, `extendLock`, `nack`, `deadLetter`, `acceptSession`, `renewSessionLease`, `releaseSession`) is a plain HTTP call under the hood.

The channel `create(...)` builds accepts gRPC messages of up to 16 MiB (`DaprMQClient.MAX_RECEIVE_MESSAGE_BYTES`); gRPC's 4 MB default would reject a `consume` delivery of an item at the 4 MiB inline cap. It also sends keepalive pings, so a consumer notices a connection that died silently within about 20 seconds, and gives up on an attempt to connect after 5. If you build your own channel, set the same:

```java
ManagedChannel channel = NettyChannelBuilder.forTarget("localhost:8003").usePlaintext()
        .maxInboundMessageSize(DaprMQClient.MAX_RECEIVE_MESSAGE_BYTES)
        .keepAliveTime(10, TimeUnit.SECONDS)
        .keepAliveTimeout(10, TimeUnit.SECONDS)
        .keepAliveWithoutCalls(true) // lets a gateway that is shutting down exit sooner
        .withOption(ChannelOption.CONNECT_TIMEOUT_MILLIS, 5_000)
        .build();
```

`close()` only shuts down the gRPC channel if `create(...)` built it; a channel you constructed and passed in yourself is left alone. Every method blocks the calling thread (there's no async/`Future` variant) except `consumeSession`, which hands back a lazily-pulled `SessionStream`.

Errors map to typed exceptions under `com.daprmq.client.errors` (`LockNotFoundException`, `LockExpiredException`, `SessionNotFoundException`, `SessionLockedException`, `SessionLeaseExpiredException`, `InvalidLeaseIdException`, `SessionActorUnavailableException`, `NoSessionsAvailableException`, `SessionLostException`, `ValidationException`, `ActorNotFoundException`, `DaprMQUnavailableException`, `DeliveryUnknownException`, and for large payloads `PayloadTooLargeException`, `ObjectStoreFullException`, `ObjectClaimExpiredException`, `ObjectNotFoundException`), all extending `DaprMQException`. A `204 No Content` (queue empty / no session available) is not an error - `dequeueLocked`/`acceptSession` return `null` instead of throwing.

## Retries, failures and waiting for a server

Calls ride out a DaprMQ that briefly can't serve them, such as a worker restarting, under the shared
contract in [RETRIES_AND_READINESS.md](../../testing/RETRIES_AND_READINESS.md). [docs/TIMEOUTS_AND_RETRIES.md](../../../docs/TIMEOUTS_AND_RETRIES.md) covers what to program for, across all SDKs:

```java
DaprMQClient client = DaprMQClient.create(httpBaseUrl, grpcTarget, RetryOptions.defaults()
        .withTimeout(Duration.ofSeconds(30))   // default: how long to keep retrying an outage. ZERO = off
        .withAutoIdempotencyKeys(true));       // optional: makes every enqueue safe to retry
```

- **Slow is not failed.** A call that reached a busy queue waits its turn for as long as it takes, up to your own cancellation (and a 100 s per-call safety limit). The retry timeout never cuts it short.
- **Certainly not performed** (the server reports it couldn't serve the call, or the connection was
  refused): retried until the timeout, then `DaprMQUnavailableException`. Always safe to repeat later.
- **Outcome unknown** (the connection broke after sending, or no response arrived in time): an
  `enqueue` whose items all have an `idempotencyKey`, and `acknowledgeBatch`, are retried; anything else throws
  `DeliveryUnknownException` straight away. It carries `getOperation()`, `getQueueId()` and, for
  enqueue, `getIdempotencyKeys()`. What to do next:
  - **Enqueue without keys:** re-send and accept a possible duplicate.
  - **`dequeueLocked`:** don't re-send. If it ran, the items come back when their locks expire.
  - **acknowledge / extendLock / deadLetter / nack:** re-sending is safe in effect. A
    `LockNotFoundException` then means the first attempt worked.
- **Interrupting the calling thread** stops retrying with a `CancellationException`, and the
  interrupt flag stays set.

`client.waitForReady(Duration.ofSeconds(30))` waits until queue operations can be served (gRPC health
service `daprmq.DaprMQ.operations`), without writing anything. It returns `false` if the timeout runs
out first. `waitForReady()` waits until interrupted, and `waitForReady("daprmq.DaprMQ", timeout)`
waits only for the server instance itself.

## Basic queue operations

```java
import com.daprmq.client.types.EnqueueItem;

client.enqueue("my-queue", List.of(
        EnqueueItem.json(Map.of("task", "send_email")),
        EnqueueItem.text("Order 42 shipped", "text/plain").withPriority(0),
        EnqueueItem.bytes(pngBytes, "image/png")));

var result = client.dequeueLocked("my-queue", 1, 60, null);
if (result != null) {
    for (var item : result.items()) {
        Task task = item.decodeJson(Task.class); // or item.text() / item.bytes(), as sent, with item.contentType()
        client.acknowledge("my-queue", item.lockId());
    }
}
```

An item's payload is `text` or `bytes`, exactly one, with a `contentType` (application/json when null). `EnqueueItem.json(value, ...)` serializes `value` with Jackson into `text`; `EnqueueItem.text(...)` and `EnqueueItem.bytes(...)` take the payload as is, and the `with...` methods set the other fields. Every delivered type implements `DeliveredPayload`: `text()` or `bytes()` in the form it was sent, `contentType()`, `payload()` for the bytes of either, and `decodeJson(type)` / `json()` to parse either.

**Message expiry.** Every message expires. Give an item a time to live with `withExpiryTtlSeconds` (or the `expiryTtlSeconds` record component); left null, the server's default applies (one year unless configured). The server rejects values below its minimum (10 minutes by default) or over 10 years with a `ValidationException`. An item still waiting in the queue past its expiry is never delivered. One already locked can still be acked, nacked or dead-lettered. Delivered items (`DequeueLockedItem`, `QueueDelivery`, `SessionDelivery` and the consumer contexts) have an `expiry()` component, a `MessageExpiry(expiryAt, expiryTtlSeconds, originalExpiryTtlSeconds)` whose fields are null when absent. Items from a dead-letter queue get the dead-letter period (28 days by default) as their expiry and also carry `originalExpiryTtlSeconds`, the producer's time to live.

```java
client.enqueue("quotes", List.of(EnqueueItem.json(Map.of("price", 42)).withExpiryTtlSeconds(3600)));
```

**Scheduled delivery.** Use `withDeliverAt(Instant)` on an `EnqueueItem` to deliver it no sooner than that time (up to about a second after). If any item in a call has a future `deliverAt`, the whole call is scheduled: `EnqueueResult.scheduleIds()` then has one id per item, and items without a future `deliverAt` arrive about a second later. A scheduled item's expiry counts from its `deliverAt`. Cancel one before it is delivered with `cancelScheduled(queueId, scheduleId)`; once it has been delivered, was already cancelled, or never existed, that throws `ScheduleNotFoundException`.

```java
EnqueueResult result = client.enqueue("reminders", List.of(EnqueueItem.json(Map.of("userId", 7)).withDeliverAt(Instant.now().plus(Duration.ofHours(24)))));
client.cancelScheduled("reminders", result.scheduleIds().get(0));
```

**Competing consumers.** By default a queue serves one lock at a time - while any item is locked, further locked dequeues come back `locked` (HTTP 423). When several consumers share a queue (e.g. replicas scaled out by KEDA), pass the `dequeueLocked(queueId, count, lockTtlSeconds, leaseId, true)` overload so each can hold its own locks concurrently.

## Large payloads

Items of any size need nothing special to enqueue. How a large one comes back depends on the call:

- **Streaming calls** (`enqueueStream`, `dequeueStream`) carry the payload as bytes, up to the
  server's object limit (1 GiB by default), without buffering it in memory. Any content type.
- **Buffered calls** (`dequeueLocked`, `consume`, `consumeSession`, `QueueConsumer`,
  `SessionQueueConsumer`) deliver a payload of up to 4 MiB inline in `text()` or `bytes()`. A larger
  one arrives with both null and an `objectClaimToken`, plus `payloadSize` and `payloadIsText` (whether it was sent as text): open it with
  `openObject(token)`. A small `enqueueStream` body is stored inline, and delivered as `bytes()`.

```java
// Stream in. A Supplier is opened once per attempt, so a failed attempt is retried;
// a plain InputStream is sent once and never retried.
client.enqueueStream("videos", () -> Files.newInputStream(path), "video/mp4", EnqueueStreamOptions.defaults());

// Stream out: always locked. Read the payload, close it, then settle by lock id.
DequeueStreamResult result = client.dequeueStream("videos", 120, null, false);
if (result != null && result.item() != null) {
    StreamedItem item = result.item();
    try (item; OutputStream out = Files.newOutputStream(target)) {
        item.content().transferTo(out);
    }
    client.acknowledge("videos", item.lockId());
}

// Buffered dequeue of an item over the cap: fetch it by its claim token.
for (DequeueLockedItem i : client.dequeueLocked("orders").items()) {
    if (i.objectClaimToken() != null) {
        try (PayloadStream payload = client.openObject(i.objectClaimToken())) {
            // payload.content(), payload.contentType(), payload.length()
        }
    }
}
```

The lock on a streamed item starts when `dequeueStream` returns, before the body is read, so
reading the payload counts against its lock TTL (`lockTtlSeconds`, default 30). For a large
payload, pass a longer one or call `extendLock` while reading. Settle only after the read succeeds:
`acknowledge`, or `nack`/`deadLetter` on failure. An unsettled lock expires and the item returns to
its position with its delivery count + 1. Closing the item closes the HTTP response; it does not
release the lock.

Deliveries from `consume`/`consumeSession` and the consumers' handler contexts have
`openPayload()`, a `Supplier<PayloadStream>`: `delivery.openPayload().get()` returns the payload as
a stream either way, fetched by its token, or the inline payload with its content type. A handler that never opens a
large payload costs no download.

## Consuming a queue over a stream (`consume`, `QueueConsumer`)

`consume` opens a gRPC stream on a plain queue. The server keeps up to `prefetchCount` locked items delivered, refills as they are settled, and renews their locks until they are settled, so there's no polling and no `extendLock`:

```java
ConsumeOptions options = ConsumeOptions.defaults()
        .withPrefetchCount(50)
        .withAllowCompetingConsumers(true)
        .withOnSettleFailed((lockId, err) -> log.warn("settle {}: {}", lockId, err.getMessage()));
try (QueueStream stream = client.consume("my-queue", options)) {
    for (QueueDelivery delivery : stream) {
        // ... process delivery.text() or delivery.bytes(); delivery.deliveryCount() is 1 on a first delivery ...
        delivery.ack().run(); // or nack() / deadLetter()
    }
}
```

A rejected settle doesn't end the stream: it goes to `onSettleFailed`. Nor does losing an unsettled item's lock: `onLockLost` gets the lock id and the [reason](../../../docs/API_REFERENCE.md#consume-grpc-stream), and settling that delivery will fail. Both are called as you iterate the stream, on that thread. `close()` half-closes the stream: the server applies the settles already sent and returns every unsettled item straight away; keep iterating to wait for the server to end it. Settling afterwards throws `StreamClosedException`.

If the connection breaks, or its server shuts down, the server doesn't return the unsettled items: they stay locked until their locks expire. To carry on with them, pass the deliveries you still hold to the next call with `withHeldLocks(...)`: the stream hands them out again first, and you settle those new copies. `stream.stopping(lockIds)` winds a stream down before you close it: the server returns everything except those locks at once. `QueueConsumer` does all this for you.

`QueueConsumer` is the recommended way to run a long-lived consumer. It runs your handler over the stream, and keeps its messages if the connection breaks (see **Dropped connections**):

```java
try (QueueConsumer consumer = new QueueConsumer(client, "my-queue",
        new QueueConsumerOptions().maxConcurrentHandlers(10),
        ctx -> process(ctx.json()))) { // ctx.text() or ctx.bytes(), ctx.contentType(), ctx.lockId(), ctx.priority(), ctx.deliveryCount(); returning acks, throwing applies onHandlerError
    consumer.start();
    // ... run your application ...
}
```

Stopping - `consumer.stop()`, or closing the consumer - stops handing out messages, and the server returns every message no handler has started straight away, without counting it as a delivery. Running handlers get up to `drainTimeoutMillis` to finish and settle, then their `ctx.cancellation()` is cancelled and their threads are interrupted; the stream closes once they are done, or at that timeout. Do it when your application gets `SIGTERM`, for example in a shutdown hook. `drainTimeoutMillis` has to be shorter than the time the application has to exit: in Kubernetes both default to 30 seconds, so raise `terminationGracePeriodSeconds`. For a job that takes a batch and exits (a KEDA ScaledJob, a cron job), use `dequeueLocked` instead: a stream's prefetch would lock messages the job never handles.

| Option | Default | Notes |
| --- | --- | --- |
| `maxActiveMessages` | `maxConcurrentHandlers`, or 100 when handlers are unlimited | The stream's prefetch count: messages locked to this consumer, handled or waiting. One still waiting for a handler after `lockTtl` goes back to the queue, counting as a delivery |
| `maxConcurrentHandlers` | 0 (unlimited) | Bounded by `maxActiveMessages` |
| `lockTtl` | 30 s | Renewed by the server while the message's handler runs. Also how long the consumer has to reconnect after a break |
| `maxAutoLockRenewal` | 5 min | How long after its handler starts a message's lock is renewed. A handler still running when the lock then expires is cancelled (see **Lost locks**). `Duration.ZERO` is no limit |
| `allowCompetingConsumers` | `true` | Replicas share the queue |
| `strictOrder` | `false` | Queue order even after a nack: a window of 1, one handler, no competing consumers |
| `onHandlerError` | `NACK` | Or `DEAD_LETTER` |
| `maxRetriableErrorsPerSec` | 10 | Paces nacks after handler errors; 0 for unpaced |
| `minBackoffSeconds` / `maxBackoffSeconds` | 1 / 60 | Seconds between failed attempts to connect, doubling each time; at most 5 while the consumer holds messages. A working stream that breaks is reopened within half a second |
| `drainTimeoutMillis` | 30 s | How long `stop()` waits for running handlers before cancelling and interrupting them |

**Lost locks.** If a message's lock is lost while its handler runs, `ctx.cancellation()` is cancelled, because another consumer may already have the message. The handler's thread isn't interrupted, so a handler that should stop early has to check `isCancelled()`, or register what stops its work with `onCancel`:

```java
ctx -> {
    HttpRequest request = buildRequest(ctx);
    CompletableFuture<HttpResponse<String>> call = http.sendAsync(request, BodyHandlers.ofString());
    ctx.cancellation().onCancel(() -> call.cancel(true));
    save(call.join());
}
```

`ctx.lockLostReason()` says why, and is `null` when `stop()` cancelled it instead. The consumer doesn't settle that delivery, whatever the handler does, and `onHandlerError` doesn't apply.

- Work that must finish, such as cleanup, just doesn't check the token.
- The cancellation can arrive after the message has been redelivered, so handlers still need to be idempotent.
- A handler that carries on keeps its handler slot until it returns.

**Dropped connections.** Handlers carry on when the connection breaks. The consumer reconnects, reclaims the locks of everything it holds, and settles on the new stream. That isn't counted as a delivery.

- When a gateway shuts down in a rollout, it says so first, and the consumer moves to another one the same way.
- An ack made while disconnected is sent once the consumer reconnects. One sent just before the break is sent again, in case it was lost.
- If the consumer can't reconnect within `lockTtl`, the locks have expired. Handlers are then cancelled, and `ctx.lockLostReason()` is `STREAM_LOST`.
- If the consumer process crashes, its messages wait for their locks to expire, up to `lockTtl`, before anyone else gets them. So does a message that was on its way to the consumer when the connection broke. With `strictOrder`, nothing else is delivered meanwhile.

## Sessions - manual API

For sticky routing, admin tooling, or callers who don't want a managed consume loop:

```java
var lease = client.acceptSession("my-queue", "order-42", 30);
if (lease != null) {
    var dequeued = client.dequeueLocked("my-queue-session-" + lease.sessionId(), 1, 30, lease.leaseId());
    // ... acknowledge/extendLock/deadLetter against the same derived queue id + leaseId ...
    client.releaseSession("my-queue", lease.sessionId(), lease.leaseId());
}
```

See [API_REFERENCE.md](../../../docs/API_REFERENCE.md#sessions) and [design/sessions.md](../../../docs/design/sessions.md) for the underlying actor-id convention and lease semantics.

## Sessions - managed consume loop (`SessionQueueConsumer`)

`SessionQueueConsumer` is the recommended way to consume sessions: it runs `maxConcurrentSessions` independent slots, each looping over its own `consumeSession` stream - claim a session, hand each delivered item to your handler, ack or dead-letter it, repeat until the session drains, then claim another. No manual lease heartbeating is needed; the server renews the lease on its own schedule for as long as the stream stays open.

```java
import com.daprmq.client.SessionHandlerFailureAction;
import com.daprmq.client.SessionQueueConsumer;
import com.daprmq.client.SessionQueueConsumerOptions;

var options = new SessionQueueConsumerOptions()
        .maxConcurrentSessions(8)
        .leaseSeconds(30)
        .prefetchCount(1)
        .onHandlerException(SessionHandlerFailureAction.DEAD_LETTER_MESSAGE);

var consumer = new SessionQueueConsumer(client, "my-queue", options, context -> {
    // context.sessionId(), context.lockId(), context.text() or context.bytes(), context.contentType(), context.priority()
    process(context.json());
    // returning normally acks the item; throwing triggers onHandlerException's behavior
});

consumer.start();
// ... run your application ...
consumer.stop(); // stops claiming, lets in-flight handlers settle, closes streams
```

`stop()` stops claiming sessions and closes idle streams at once. A handler that is running finishes and its message is settled (acked, or per `onHandlerException`) before its stream closes; prefetched messages not yet handled return to the session at once, without counting as deliveries. Handlers still running after `drainTimeoutMillis` (default 30 s) are cancelled and interrupted. `stop()` returns once every handler has finished and every stream has closed, so the sessions are released by then. `SessionStream.close()` half-closes: settlements already sent are applied before the session is released (keep iterating to wait for that; nothing more is handed out), and the call is cancelled only if the server hasn't ended it within 5 s. Settling after that throws `StreamClosedException`. `cancel()` ends the stream at once, dropping settlements the server hasn't read yet, and leaves the session claimed until its lease runs out.

If the stream breaks, or its gateway shuts down in a rollout, the running handler carries on. The slot resumes the session on another stream, usually within half a second, and settles the message there; no other consumer gets the session in between. The slot has `leaseSeconds` (default 30, at most 300) to reconnect. The same setting is how long a session waits for another consumer after this one crashes, so raising it trades one for the other. With `consumeSession`, resuming is up to you: keep the session id and token from `withOnAssigned`, and open another stream for that session id using `withResume` with the token and the deliveries you still hold. `SessionStream.drained()` tells a session that ran out of messages from a server that is shutting down.

If the session is lost, the running handler's `ctx.cancellation()` is cancelled, without an interrupt, and `ctx.lockLostReason()` says why: `SESSION_LOST` if its lease ran out or was taken, or `STREAM_LOST` if the slot couldn't reconnect within `leaseSeconds`. The message isn't settled and `onHandlerException` doesn't apply; prefetched messages are dropped, and the slot claims another session once the handler has finished.

`sessionIdleTimeoutSeconds` releases a session once no message has arrived for that long, so the slot moves on to another (default 0 = the server default, `leaseSeconds`). Lower it when sessions are short and publishers don't add to them later; it's also a `ConsumeSessionOptions` setting.

`onHandlerException` is one of `DEAD_LETTER_MESSAGE` (default), `NACK_MESSAGE` (return the item to the front of the session for redelivery - counts toward the server's max delivery count, past which it is dead-lettered), `ABANDON_SESSION`, or `BOTH`. Session ordering holds only at the default prefetch of 1: with a larger prefetch, items already delivered are handled before a nacked item comes back.

`acknowledgeBatch(queueId, lockIds[, leaseId])` settles up to 1,000 locks in one call (one actor turn, one state save), typically everything a bulk `dequeueLocked` with `count` returned. It returns `AcknowledgeBatchResult(itemsAcknowledged, results)` with one `LockAcknowledgeResult(lockId, outcome)` per lock in request order; `outcome` is one of the `AcknowledgeOutcome` constants (`ACKNOWLEDGED`, `LOCK_NOT_FOUND`, `LOCK_EXPIRED`, `INVALID_LOCK_ID`). A lock that can't be settled never fails the others; only a whole-call problem throws (`SessionLeaseExpiredException`, `InvalidLeaseIdException`, `ValidationException` for an empty list, more than 1,000 ids or duplicates). An unknown outcome is retried automatically, so after a retry `LOCK_NOT_FOUND` can mean the first attempt already settled that lock.

`nack(queueId, lockId[, leaseId])` on the client (and `nack()` on a `SessionDelivery`) returns a locked item to its original position; it returns `NackResult(deadLettered, deliveryCount, dlqId)`.

`SessionMessageContext` deliberately has no `leaseId` - the `ConsumeSession` wire protocol never exposes one to the client (the server tracks it internally and applies it when calling `acknowledge`/`deadLetter` on your behalf), which is exactly what makes the managed loop simpler than the manual API above.

Sticky routing to one specific session: set `targetSessionId(...)` alongside `maxConcurrentSessions(1)` (any other combination throws `IllegalArgumentException` - a targeted claim only ever occupies one slot).

On a failed claim (no session currently available), a slot backs off with a doubling/cap/reset-on-success shape (`minBackoffSeconds` → `maxBackoffSeconds`, reset to `minBackoffSeconds` the moment a claim succeeds).

### Why one shared client

**All of a `SessionQueueConsumer`'s `maxConcurrentSessions` slots share the single `DaprMQClient` (and its one gRPC channel) passed into its constructor** - never construct a separate `DaprMQClient` per slot. A gRPC channel multiplexes every RPC, including long-lived streams, over one (or a small number of, if the server's per-connection stream cap is exceeded) underlying HTTP/2 connection - this is what makes running 10s-100s of concurrent `consumeSession` streams cheap. Giving each slot its own channel would open that many separate HTTP/2 connections for no benefit - see the "multiplexing many sessions over one stream" discussion in [design/sessions.md](../../../docs/design/sessions.md) for the full reasoning.

## Testing your own code against this SDK

`SessionQueueConsumer` depends only on `SessionCapableClient` (the one-method `consumeSession` slice of `DaprMQClient`) rather than the concrete class, so it can be driven against a fake in tests without a live server. See `sdks/java/src/test/java/com/daprmq/client/FakeRequestObserver.java` and `SessionStreamTest`/`SessionQueueConsumerTest` for the pattern this SDK's own test suite uses.
