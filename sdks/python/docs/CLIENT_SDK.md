# daprmq-client (Python)

An async Python client for DaprMQ's HTTP/gRPC API - `DaprMQClient` for direct queue and session operations, plus `SessionQueueConsumer`, a managed multi-session consume loop built on the `ConsumeSession` streaming RPC. Lives at `sdks/python/`, physically separate from the server codebase under `dotnet/`. Built on `httpx` (REST) and `grpc.aio` (streaming) - every public method is a coroutine.

## Install / Reference

```bash
pip install daprmq-client
```

DaprMQ is pre-release (`0.0.0aN`); pip installs it because no stable version exists. Don't add `--pre`: it
lets pip pick pre-releases of every dependency too. To work on the SDK itself, install from the local path
(editable):

```bash
uv pip install -e path/to/sdks/python
```

or add it as a path dependency in your own `pyproject.toml`:

```toml
[project]
dependencies = ["daprmq-client @ file:///path/to/sdks/python"]
```

The gRPC stubs under `daprmq_client/grpc/` are generated from the shared proto contract (`dotnet/src/DaprMQ.ApiServer/Protos/daprmq.proto` - the same source of truth the .NET and TypeScript SDKs use) and checked in; re-run `python scripts/generate_grpc.py` from `sdks/python/` after the proto changes.

## Constructing a client

```python
from daprmq_client import DaprMQClient

async with DaprMQClient(
    http_base_url="http://localhost:8002",
    grpc_address="localhost:8003",
) as client:
    ...  # client.aclose() runs automatically on exit
```

or without the context manager:

```python
client = DaprMQClient(http_base_url="http://localhost:8002", grpc_address="localhost:8003")
try:
    ...
finally:
    await client.aclose()
```

`DaprMQClient` is REST-backed for every operation except `consume_session`, which is the one method built on the `ConsumeSession` gRPC streaming RPC - everything else (`enqueue`, `dequeue_locked`, `acknowledge`, `acknowledge_batch`, `extend_lock`, `nack`, `dead_letter`, `accept_session`, `renew_session_lease`, `release_session`) is a plain HTTP call under the hood (via `httpx.AsyncClient`).

The gRPC channel accepts messages up to `MAX_RECEIVE_MESSAGE_BYTES` (16 MiB), so a `consume` delivery at the server's inline cap fits. It also sends keepalive pings, so a consumer notices a connection that died silently within about 20 seconds, and waits at most 5 seconds between attempts to reconnect.

`grpc_address` is required unless you pass a pre-built `grpc_stub` (e.g. in tests - `http_client`/`grpc_stub` are both DI/test seams). `aclose()` only tears down the `httpx.AsyncClient`/gRPC channel this instance built itself; an `http_client` or `grpc_stub` you supplied yourself is left alone.

Errors map to typed exceptions exported alongside the client (`LockNotFoundError`, `LockExpiredError`, `SessionNotFoundError`, `SessionLockedError`, `SessionLeaseExpiredError`, `InvalidLeaseIdError`, `SessionActorUnavailableError`, `NoSessionsAvailableError`, `SessionLostError`, `ValidationError`, `ActorNotFoundError`, `DaprMQUnavailableError`, `DeliveryUnknownError`, and for large payloads `PayloadTooLargeError`, `ObjectStoreFullError`, `ObjectClaimExpiredError`, `ObjectNotFoundError`), all deriving from `DaprMQError`. A `204 No Content` (queue empty / no session available) is not an error - `dequeue_locked`/`accept_session` return `None` instead of raising.

## Retries, failures and waiting for a server

Calls ride out a DaprMQ that briefly can't serve them, such as a worker restarting, under the shared
contract in [RETRIES_AND_READINESS.md](../../testing/RETRIES_AND_READINESS.md). [docs/TIMEOUTS_AND_RETRIES.md](../../../docs/TIMEOUTS_AND_RETRIES.md) covers what to program for, across all SDKs:

```python
client = DaprMQClient(
    http_base_url=..., grpc_address=...,
    retry=RetryOptions(
        timeout=30.0,                # default, in seconds: how long to keep retrying an outage. 0 = off
        auto_idempotency_keys=True,  # optional: makes every enqueue safe to retry
    ),
)
```

- **Slow is not failed.** A call that reached a busy queue waits its turn for as long as it takes, up to your own cancellation (and a 100 s per-call safety limit). The retry timeout never cuts it short.
- **Certainly not performed** (the server reports it couldn't serve the call, or the connection was
  refused): retried until `timeout`, then `DaprMQUnavailableError`. Always safe to repeat later.
- **Outcome unknown** (the connection broke after sending, or no response arrived in time): an
  `enqueue` whose items all have an `idempotency_key`, and `acknowledge_batch`, are retried; anything else raises
  `DeliveryUnknownError` straight away. It carries the `operation`, the `queue_id` and, for enqueue,
  the items' `idempotency_keys`. What to do next:
  - **Enqueue without keys:** re-send and accept a possible duplicate.
  - **`dequeue_locked`:** don't re-send. If it ran, the items come back when their locks expire.
  - **Acknowledge / extend_lock / dead_letter / nack:** re-sending is safe in effect. A `LockNotFoundError`
    then means the first attempt worked.
- **Cancelling the task** (e.g. `asyncio.wait_for`) stops retrying as normal cancellation.

`await client.wait_for_ready()` waits until queue operations can be served (gRPC health service
`daprmq.DaprMQ.operations`), without writing anything. Bound it with `asyncio.wait_for`. Pass
`"daprmq.DaprMQ"` to wait only for the server instance itself.

## Basic queue operations

```python
from daprmq_client import EnqueueItem, json_item

await client.enqueue("my-queue", [
    json_item({"task": "send_email"}),
    EnqueueItem(text="Order 42 shipped", content_type="text/plain"),
    EnqueueItem(bytes=png_bytes, content_type="image/png"),
])

result = await client.dequeue_locked("my-queue", lock_ttl_seconds=60)
if result is not None:
    for item in result.items:
        task = item.decode_json()  # or item.text / item.bytes, as sent, with item.content_type
        await client.acknowledge("my-queue", item.lock_id)
```

An item's payload is `text` or `bytes`, exactly one, with a `content_type` (application/json when `None`). `json_item(value, **fields)` serializes `value` into `text`. A delivery comes back in the form it was sent: `text` or `bytes`, with `content_type`; `payload()` returns the bytes of either, and `decode_json()` parses either.

**Message expiry.** Every message expires. Set `expiry_ttl_seconds` on an `EnqueueItem` to give it a time to live; left as `None`, the server's default applies (one year unless configured). The server rejects values below its minimum (10 minutes by default) or over 10 years with a `ValidationError`. An item still waiting in the queue past its expiry is never delivered. One already locked can still be acked, nacked or dead-lettered. Delivered items (`DequeueLockedItem`, `QueueDelivery`, `SessionDelivery` and the consumer contexts) carry `expiry_at` (Unix seconds) and `expiry_ttl_seconds`. Items from a dead-letter queue get the dead-letter period (28 days by default) as their expiry and also carry `original_expiry_ttl_seconds`, the producer's time to live.

```python
await client.enqueue("quotes", [json_item({"price": 42}, expiry_ttl_seconds=3600)])
```

**Scheduled delivery.** Set `deliver_at` (a timezone-aware `datetime`) on an `EnqueueItem` to deliver it no sooner than that time (up to about a second after). If any item in a call has a future `deliver_at`, the whole call is scheduled: `EnqueueResult.schedule_ids` then has one id per item, and items without a future `deliver_at` arrive about a second later. A scheduled item's expiry counts from its `deliver_at`. Cancel one before it is delivered with `cancel_scheduled(queue_id, schedule_id)`; once it has been delivered, was already cancelled, or never existed, that raises `ScheduleNotFoundError`.

```python
result = await client.enqueue("reminders", [json_item({"user_id": 7}, deliver_at=datetime.now(timezone.utc) + timedelta(hours=24))])
await client.cancel_scheduled("reminders", result.schedule_ids[0])
```

**Competing consumers.** By default a queue serves one lock at a time - while any item is locked, further locked dequeues come back `locked` (HTTP 423). When several consumers share a queue (e.g. replicas scaled out by KEDA), pass `allow_competing_consumers=True` so each can hold its own locks concurrently.

## Large payloads

Items of any size need nothing special to enqueue. How a large one comes back depends on the call:

- **Streaming calls** (`enqueue_stream`, `dequeue_stream`) carry the payload as bytes, of any content type, up to the server's object limit (1 GiB by default). Neither the SDK nor the server holds it in memory.
- **Buffered calls** (`dequeue_locked`, `consume`, `consume_session`, `QueueConsumer`, `SessionQueueConsumer`) deliver a payload of up to 4 MiB inline in `text` or `bytes`. A larger one arrives with both `None`, and `object_claim_token`, `payload_size` and `payload_is_text` (whether it was sent as text) set: open it with `open_object(token)`, or `open_payload()` on the item.

```python
# Stream in. Bytes, and a seekable binary file (sent from its current position), are re-sent after
# a failed attempt; an (async) iterable of chunks is sent once and never retried.
with open("clip.mp4", "rb") as f:
    await client.enqueue_stream("videos", f, "video/mp4", priority=1)

# Stream out: always locked. Read the payload, close it, then settle by lock_id.
result = await client.dequeue_stream("videos", lock_ttl_seconds=120)
if result is not None and result.item is not None:
    item = result.item
    async with item:
        with open("out.mp4", "wb") as out:
            async for chunk in item.aiter_bytes():
                out.write(chunk)
    await client.acknowledge("videos", item.lock_id)

# Buffered dequeue of an item over the cap: fetch it by its claim token.
locked = await client.dequeue_locked("orders")
for i in locked.items if locked else []:
    if i.object_claim_token is not None:
        async with await client.open_object(i.object_claim_token) as payload:
            data = await payload.read()  # payload.content_type, payload.length
```

The lock on a streamed item starts when `dequeue_stream` returns, before the body is read, so reading the payload counts against `lock_ttl_seconds` (default 30). For a large payload, pass a longer one or call `extend_lock` while reading. Settle only after the read succeeds: `acknowledge`, or `nack`/`dead_letter` on failure. An unsettled lock expires and the item returns to its position with its delivery count + 1. Closing the item closes the HTTP response; it does not release the lock. An empty queue returns `None`; a locked one returns a result with `locked=True`.

`QueueDelivery`, `SessionDelivery`, `DequeueLockedItem` and the consumers' contexts have `await open_payload()`, which returns the payload as a `PayloadStream` either way: fetched by its token, or the inline payload with its content type. A handler that never calls it transfers nothing extra.

```python
async def handler(ctx: QueueMessageContext) -> None:
    async with await ctx.open_payload() as payload:
        await process(await payload.read())
```

Failures: `PayloadTooLargeError` (over the object limit), `ObjectStoreFullError` (the Binary Store is out of space), `ObjectClaimExpiredError` (the token outlived its claim period, 24 hours after settlement by default), `ObjectNotFoundError`, and `ValidationError` for a malformed token.

## Consuming a queue over a stream (`consume`, `QueueConsumer`)

`consume` opens a gRPC stream on a plain queue. The server keeps up to `prefetch_count` locked items delivered, refills as they are settled, and renews their locks until they are settled, so there's no polling and no `extend_lock`:

```python
import contextlib

async with contextlib.aclosing(client.consume(
    "my-queue", prefetch_count=50, allow_competing_consumers=True,
    on_settle_failed=lambda lock_id, err: log.warning("settle %s: %s", lock_id, err),
)) as stream:
    async for delivery in stream:
        # ... process delivery.text or delivery.bytes; delivery.delivery_count is 1 on a first delivery ...
        await delivery.ack()  # or nack() / dead_letter()
```

A rejected settle doesn't end the stream: it goes to `on_settle_failed`. Nor does losing an unsettled item's lock: `on_lock_lost` gets the lock id and the [reason](../../../docs/API_REFERENCE.md#consume-grpc-stream), and settling that delivery will fail. Both are called as the loop reads the stream, so not while its body is awaiting something. Leaving the loop, or setting the `cancel` event, half-closes the stream: the server applies the settles already sent and returns every unsettled item straight away (`aclosing` waits for that). Settling afterwards raises `StreamClosedError`. Don't cancel a task while it is settling an item: gRPC then cancels the whole stream.

If the connection breaks, or its server shuts down, the server doesn't return the unsettled items: they stay locked until their locks expire. To carry on with them, pass the deliveries you still hold as `held_locks` on the next call: the loop hands them out again first, and you settle those new copies. `stopping` winds a stream down before you close it: when its `event` is set, the server returns everything except `still_to_settle()` at once. `QueueConsumer` does all this for you.

`QueueConsumer` is the recommended way to run a long-lived consumer. It runs your handler over the stream, and keeps its messages if the connection breaks (see **Dropped connections**):

```python
from daprmq_client import QueueConsumer, QueueConsumerOptions, QueueMessageContext

async def handler(ctx: QueueMessageContext) -> None:
    # ctx.lock_id, ctx.text or ctx.bytes, ctx.content_type, ctx.priority, ctx.delivery_count
    await process(ctx.decode_json())  # returning acks; raising applies on_handler_error

async with QueueConsumer(client, "my-queue", QueueConsumerOptions(max_concurrent_handlers=10), handler):
    ...  # run your application
```

Stopping - `await consumer.stop()`, or leaving the `async with` - stops handing out messages, and the server returns every message no handler has started straight away, without counting it as a delivery. Running handlers get up to `drain_timeout_seconds` to finish and settle, then they are cancelled; the stream closes once they are done. Do it when your application gets `SIGTERM`. `drain_timeout_seconds` has to be shorter than the time the application has to exit: in Kubernetes both default to 30 seconds, so raise `terminationGracePeriodSeconds`. For a job that takes a batch and exits (a KEDA ScaledJob, a cron job), use `dequeue_locked` instead: a stream's prefetch would lock messages the job never handles.

| Option | Default | Notes |
| --- | --- | --- |
| `max_active_messages` | `max_concurrent_handlers`, or 100 when handlers are unlimited | The stream's prefetch count: messages locked to this consumer, handled or waiting. One still waiting for a handler after `lock_ttl_seconds` goes back to the queue, counting as a delivery |
| `max_concurrent_handlers` | 0 (unlimited) | Bounded by `max_active_messages` |
| `lock_ttl_seconds` | 30 s | Renewed by the server while the message's handler runs. Also how long the consumer has to reconnect after a break |
| `max_auto_lock_renewal_seconds` | 300 | How long after its handler starts a message's lock is renewed. A handler still running when the lock then expires is cancelled (see **Lost locks**). 0 is no limit |
| `allow_competing_consumers` | `true` | Replicas share the queue |
| `strict_order` | `false` | Queue order even after a nack: a window of 1, one handler, no competing consumers |
| `on_handler_error` | `QueueHandlerFailureAction.NACK` | Or `DEAD_LETTER` |
| `max_retriable_errors_per_sec` | 10 | Paces nacks after handler errors; 0 for unpaced |
| `min_backoff_seconds` / `max_backoff_seconds` | 1 / 60 | Seconds between failed attempts to connect, doubling each time; at most 5 while the consumer holds messages. A working stream that breaks is reopened within half a second |
| `drain_timeout_seconds` | 30 s | How long `stop()` waits for running handlers before cancelling them |

**Lost locks.** If a message's lock is lost while its handler runs, the handler is cancelled: `CancelledError` is raised at its current `await`, because another consumer may already have the message. `ctx.lock_lost_reason` says why, and is `None` when `stop()` cancelled it instead. The consumer doesn't settle that delivery, whatever the handler does, and `on_handler_error` doesn't apply.

- Put cleanup that must still run in `finally`, and wrap calls that mustn't be cut short in `asyncio.shield`.
- The cancellation can arrive after the message has been redelivered, so handlers still need to be idempotent.
- A handler that catches `CancelledError` and carries on keeps its handler slot until it returns.
- A handler that blocks the event loop also blocks the cancellation, and everything else the consumer does. Run blocking work with `asyncio.to_thread`; cancelling stops the wait for it, not the thread.

**Dropped connections.** Handlers carry on when the connection breaks. The consumer reconnects, reclaims the locks of everything it holds, and settles on the new stream. That isn't counted as a delivery.

- When a gateway shuts down in a rollout, it says so first, and the consumer moves to another one the same way.
- An ack made while disconnected is sent once the consumer reconnects. One sent just before the break is sent again, in case it was lost.
- If the consumer can't reconnect within `lock_ttl_seconds`, the locks have expired. Handlers are then cancelled, and `ctx.lock_lost_reason` is `STREAM_LOST`.
- If the consumer process crashes, its messages wait for their locks to expire, up to `lock_ttl_seconds`, before anyone else gets them. So does a message that was on its way to the consumer when the connection broke. With `strict_order`, nothing else is delivered meanwhile.

## Sessions - manual API

For sticky routing, admin tooling, or callers who don't want a managed consume loop:

```python
lease = await client.accept_session("my-queue", session_id="order-42")
if lease is not None:
    dequeued = await client.dequeue_locked(f"my-queue-session-{lease.session_id}", lease_id=lease.lease_id)
    # ... acknowledge/extend_lock/dead_letter against the same derived queue id + lease_id ...
    await client.release_session("my-queue", lease.session_id, lease.lease_id)
```

See [API_REFERENCE.md](../../../docs/API_REFERENCE.md#sessions) and [design/sessions.md](../../../docs/design/sessions.md) for the underlying actor-id convention and lease semantics.

## Sessions - managed consume loop (`SessionQueueConsumer`)

`SessionQueueConsumer` is the recommended way to consume sessions: it runs `max_concurrent_sessions` independent slots, each looping over its own `consume_session` stream - claim a session, hand each delivered item to your handler, ack or dead-letter it, repeat until the session drains, then claim another. No manual lease heartbeating is needed; the server renews the lease on its own schedule for as long as the stream stays open.

```python
from daprmq_client import SessionHandlerFailureAction, SessionQueueConsumer, SessionQueueConsumerOptions

options = SessionQueueConsumerOptions(
    max_concurrent_sessions=8,
    lease_seconds=30,
    prefetch_count=1,
    on_handler_exception=SessionHandlerFailureAction.DEAD_LETTER_MESSAGE,
)

async def handler(context):
    # context.session_id, context.lock_id, context.text or context.bytes, context.content_type, context.priority
    await process(context.decode_json())
    # returning normally acks the item; raising triggers on_handler_exception's behavior

async with SessionQueueConsumer(client, "my-queue", options, handler):
    ...  # consumer.start() ran on entry; consumer.stop() runs on exit
```

`stop()` stops claiming sessions and closes idle streams at once. A handler that is running finishes and its message is settled (acked, or per `on_handler_exception`) before its stream closes; prefetched messages not yet handled return to the session at once, without counting as deliveries. Handlers still running after `drain_timeout_seconds` (default 30) are cancelled, which raises `CancelledError` in them. `stop()` returns once every stream has closed, so the sessions are released by then. A `consume_session` stream stopped by its `cancel` event, by leaving the `async for` (close it with `contextlib.aclosing` to wait), or by an error half-closes: settlements already sent are applied before the session is released, and the call is cancelled only if the server hasn't ended it within 5 s. Settling after that raises `StreamClosedError`.

If the stream breaks, or its gateway shuts down in a rollout, the running handler carries on. The slot resumes the session on another stream, usually within half a second, and settles the message there; no other consumer gets the session in between. The slot has `lease_seconds` (default 30, at most 300) to reconnect. The same setting is how long a session waits for another consumer after this one crashes, so raising it trades one for the other. With `consume_session`, resuming is up to you: keep the session id and token from `on_assigned`, and pass them back in `session_id` and `resume` with the deliveries you still hold.

If the session is lost, the running handler is cancelled and `ctx.lock_lost_reason` says why: `SESSION_LOST` if its lease ran out or was taken, or `STREAM_LOST` if the slot couldn't reconnect within `lease_seconds`. The message isn't settled and `on_handler_exception` doesn't apply; prefetched messages are dropped, and the slot claims another session.

`session_idle_timeout_seconds` releases a session once no message has arrived for that long, so the slot moves on to another (default 0 = the server default, `lease_seconds`). Lower it when sessions are short and publishers don't add to them later; it's also a `consume_session` argument.

`on_handler_exception` is one of `DEAD_LETTER_MESSAGE` (default), `NACK_MESSAGE` (return the item to the front of the session for redelivery - counts toward the server's max delivery count, past which it is dead-lettered), `ABANDON_SESSION`, or `BOTH`. Session ordering holds only at the default prefetch of 1: with a larger prefetch, items already delivered are handled before a nacked item comes back.

`await client.acknowledge_batch(queue_id, lock_ids, lease_id=...)` settles up to 1,000 locks in one call (one actor turn, one state save), typically everything a bulk `dequeue_locked(count=n)` returned. It returns `AcknowledgeBatchResult(items_acknowledged, results)` with one `LockAcknowledgeResult(lock_id, outcome)` per lock in request order; `outcome` is one of the `AcknowledgeOutcome` constants (`ACKNOWLEDGED`, `LOCK_NOT_FOUND`, `LOCK_EXPIRED`, `INVALID_LOCK_ID`). A lock that can't be settled never fails the others; only a whole-call problem raises (`SessionLeaseExpiredError`, `InvalidLeaseIdError`, `ValidationError` for an empty list, more than 1,000 ids or duplicates). An unknown outcome is retried automatically, so after a retry `LOCK_NOT_FOUND` can mean the first attempt already settled that lock.

`await client.nack(queue_id, lock_id, lease_id=...)` (and `await delivery.nack()` on a `SessionDelivery`) returns a locked item to its original position; it returns `NackResult(dead_lettered, delivery_count, dlq_id)`.

or without the context manager:

```python
consumer = SessionQueueConsumer(client, "my-queue", options, handler)
consumer.start()
# ... run your application ...
await consumer.stop()  # stops claiming, lets in-flight handlers settle, closes streams
```

`SessionMessageContext` deliberately has no `lease_id` - the `ConsumeSession` wire protocol never exposes one to the client (the server tracks it internally and applies it when calling `acknowledge`/`dead_letter` on your behalf), which is exactly what makes the managed loop simpler than the manual API above.

Sticky routing to one specific session: set `target_session_id` alongside `max_concurrent_sessions=1` (any other combination raises `ValueError` - a targeted claim only ever occupies one slot).

On a failed claim (no session currently available), a slot backs off with a doubling/cap/reset-on-success shape (`min_backoff_seconds` → `max_backoff_seconds`, reset to `min_backoff_seconds` the moment a claim succeeds).

### Why one shared client

**All of a `SessionQueueConsumer`'s `max_concurrent_sessions` slots share the single `DaprMQClient` (and its one gRPC channel) passed into its constructor** - never construct a separate `DaprMQClient` per slot. A gRPC channel multiplexes every RPC, including long-lived streams, over one (or a small number of, if the server's per-connection stream cap is exceeded) underlying HTTP/2 connection - this is what makes running 10s-100s of concurrent `consume_session` streams cheap. Giving each slot its own channel would open that many separate HTTP/2 connections for no benefit - see the "multiplexing many sessions over one stream" discussion in [design/sessions.md](../../../docs/design/sessions.md) for the full reasoning.

## Testing your own code against this SDK

`DaprMQClient`'s `http_client`/`grpc_stub` constructor arguments are DI/test seams - substitute a fake `httpx.AsyncTransport` and a fake gRPC stub to exercise code that depends on `DaprMQClient` without a live server. See `sdks/python/tests/fake_transport.py` and `sdks/python/tests/fake_grpc_stub.py` for the pattern this SDK's own test suite uses.
