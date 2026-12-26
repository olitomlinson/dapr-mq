# Application properties

**Status:** implemented (2026-12-23).

1. **DaprMQ** ([Phase 1](#phase-1-application-properties-in-daprmq)): items gain `ApplicationProperties`, string
   key/value pairs set by the producer, stored with the item and delivered with it. Merged in #164, with
   `DequeueLocked`'s `deliveryCount` in #165, and released in `v0.0.0-alpha.9`.
2. **Pub/sub component** ([Phase 2](#phase-2-the-daprmq-pubsub-component)): components-contrib
   `common/component/daprmq` maps Dapr publish metadata to and from Phase 1's field, on the SDK from
   `v0.0.0-alpha.9`. On the component's branch `feature/daprmq-pubsub` (e2276e81). Checked against a real DaprMQ
   server: the conformance suite passes for both component types, with and without publish metadata, and a raw
   payload delivers its properties, trace context and delivery count in poll and stream mode.

Two phases were split out into their own proposals:

- [daprmq-header-prefix.md](../open/daprmq-header-prefix.md): a `daprmq-` prefix on DaprMQ's own headers (was
  Phase 3).
- [messaging-trace-propagation.md](../open/messaging-trace-propagation.md): SDK and HTTP-sink spans following the
  OpenTelemetry messaging conventions, carrying trace context in the properties (was Phase 4).

The Dapr runtime is out of our remit and does not change. Every gap the runtime leaves is noted as a limit,
not worked around.

The other pub/sub proposal is [pubsub-component-large-payloads.md](../done/pubsub-component-large-payloads.md).

## Context

A DaprMQ item has one user-owned field, `ItemJson`. All the other fields on
[EnqueueItem](../../server/src/DaprMQ.Interfaces/Models.cs#L18) (priority, expiry, `Blob`, …) belong to DaprMQ.
A producer has nowhere to put metadata about a message, such as a tenant, a correlation id or trace context,
except inside the payload.

The pub/sub component works around this. `wrap()` stores the whole publish `req.Metadata` map in an envelope
inside `ItemJson`, and `unwrap()` returns it as `NewMessage.Metadata`. That has these problems:

1. **Large payloads hide it.** If the envelope goes over `DAPRMQ_INLINE_DELIVERY_MAX_BYTES`, a buffered consumer
   gets a claim token, not the item. The metadata is then inside the blob, and has to be fetched to be read.
2. **Only the component can read it.** A message published through Dapr and consumed with an SDK arrives as the
   component's envelope. The server and dashboard treat `ItemJson` as opaque.
3. **Reserved keys are not filtered out.** `priority` and `deliverAt` drive the enqueue, and are also delivered to
   the subscriber as if they were app metadata. Empty values are kept.
4. **The naming differs from other components.** Keys arrive without a prefix (`tenant`), but the component sets
   its own as `metadata.DeliveryCount`. Service Bus and RabbitMQ deliver everything as `metadata.<key>`.
5. **Poll mode never sets `metadata.DeliveryCount`.** Only stream mode does (`handleStreamDelivery`).

### Trace context

With CloudEvents, the runtime writes `traceparent` and `tracestate` into the CloudEvent, which is inside the
payload (dapr `pkg/api/http/http.go:1333`, `pkg/api/grpc/grpc.go:467`). With `rawPayload=true` it writes none.
The trace context then reaches the component only if the app passes `metadata.traceparent` itself. On delivery the
runtime falls back to the message's metadata, under the plain keys `traceparent` and `tracestate`
(`pkg/runtime/subscription/subscription.go:236`, `:314`).

Brokers differ in how they deliver them:

| Component | Delivered as | Raw-payload trace survives |
|---|---|---|
| Service Bus | `metadata.traceparent` (`message_pubsub.go:64`) | No |
| RabbitMQ | `metadata.traceparent` (`rabbitmq.go:1166`) | No |
| Kafka | `traceparent` (`consumer.go:723`) | Yes |

## Phase 1: application properties in DaprMQ

### Model

`ApplicationProperties`: `IReadOnlyDictionary<string, string>?`, null when there are none, so an item without
properties stores nothing extra. Like `ItemJson`, it belongs to the producer. DaprMQ never reads, sets or reserves
a key in it. Values DaprMQ sets (`DeliveryCount`, lock and expiry fields) stay typed fields.

It is added to:

- [EnqueueItem](../../server/src/DaprMQ.Interfaces/Models.cs#L18), which also covers topic publish (`TopicItem`)
  and scheduled delivery (`ScheduleActor`), because both hold an `EnqueueItem`.
- `QueueSegmentItem` and the lock record in [QueueActor.cs](../../server/src/DaprMQ/QueueActor.cs#L129).
- [DequeueItem](../../server/src/DaprMQ.Interfaces/Models.cs#L292) and
  [DequeueLockedItem](../../server/src/DaprMQ.Interfaces/Models.cs#L375).

Every item move keeps it, the same way `Blob` is kept: lock, nack, expiry and lapse restore, dead-letter, topic
fan-out and relay, and scheduled delivery.

### Limits

The controller and gRPC service check these, and reject a request that breaks them with `VALIDATION_ERROR` (400).
Defaults:

| Limit | Default | Setting |
|---|---|---|
| Properties per item | 64 | `DAPRMQ_PROPERTIES_MAX_COUNT` |
| Key | 1–256 characters, HTTP header-name characters only (RFC 9110 `token`) | — |
| Total size (UTF-8 keys + values) | 64 KiB | `DAPRMQ_PROPERTIES_MAX_BYTES` |

Keys are case-insensitive. A request with two keys that differ only in case is rejected. These key rules apply on
every path, so any item can be delivered by `dequeue-stream`, which carries properties as HTTP headers (see
[Streaming](#streaming)). An item that enqueues successfully can always be dequeued, whichever API the consumer uses.

The properties are always stored inline: they never go to the Binary Store and don't count toward
`DAPRMQ_INLINE_MAX_BYTES`. They do count toward the size budgets of the segment and the turn (`SegmentMaxBytes`,
`TurnInlineMaxBytes`, [SaveLimit.cs](../../server/src/DaprMQ.Interfaces/SaveLimit.cs#L49)), so the size callbacks
that call `PayloadStoreConfig.InlineSize(ItemJson)` add the size of the properties too.

### Delivery

Properties are delivered with the item on every buffered path, including a claim-token delivery: the properties
are inline even when the payload is not. This is the fix for problem 1 in [Context](#context).

- **HTTP:** `applicationProperties` on enqueue/publish items and on dequeue results.
- **gRPC:** `map<string, string> application_properties` on `EnqueueItem`, `DequeueSuccess`,
  `DequeueLockedSuccess`, `ConsumeDelivered` and `SessionDelivered`.
- **`enqueue-stream` / `dequeue-stream`:** one header per property, see [Streaming](#streaming).
- **HTTP sinks:** `applicationProperties` on each `SinkItem` in the POST body
  ([HttpSinkActor.cs](../../server/src/DaprMQ/HttpSinkActor.cs#L187-L204)). The POST carries a batch, so properties
  are per item in the body, not request headers.

### Streaming

`enqueue-stream` and `dequeue-stream` are HTTP only, and the body is the payload. They already carry item fields as
plain headers (`priority`, `idempotency-key`, `lock-id`, `delivery-count`,
[QueueController.Streaming.cs](../../server/src/DaprMQ.ApiServer/Controllers/QueueController.Streaming.cs#L26-L30)).
Properties follow the same pattern:

- **Name:** `app-property-<key>`. It has no `x-` prefix (deprecated by RFC 6648), which matches the existing
  headers. The prefix keeps a property from colliding with `priority` or `lock-id`.
- **Value:** always percent-encoded as UTF-8, in both directions, so any string survives the trip.
- **`enqueue-stream`:** each `app-property-*` request header becomes a property. The limits above apply to the
  decoded keys and values. A value with a character that percent-encoding never writes (anything but letters,
  digits, `-._~` and `%`) is refused with 400. That catches a value the client didn't encode, and also two
  headers whose keys differ only in case, which clients and servers merge into one comma-separated value.
- **`dequeue-stream`:** sets one `app-property-*` response header per property. HTTP/2 sends header names in
  lowercase, so keys arrive in lowercase on this path.
- **SDKs:** their streaming methods map the headers, so the caller only ever sees a map.

**Header size.** Percent-encoding can triple the size of a value, so 64 KiB of properties can need about 192 KiB of
headers. Kestrel's `MaxRequestHeadersTotalSize` defaults to 32 KiB. [Program.cs](../../server/src/DaprMQ.ApiServer/Program.cs#L37)
raises it to `3 × DAPRMQ_PROPERTIES_MAX_BYTES + 32 KiB`, derived from the cap the same way `MaxRequestBodySize` is
derived from the sidecar's limit. The response side has no Kestrel limit, but clients do. Several HTTP clients
default to between 16 and 64 KiB (Node, Python's h11, .NET `HttpClient`), so each SDK raises its client's limit for
response headers to match. Proxies in front of the API server need the same headroom. With ingress-nginx, that is
`proxy-buffer-size` and `large-client-header-buffers`, documented beside the Helm values.

### Contract changes

- `daprmq.proto` (server and the copies in the SDKs).
- The five SDKs (dotnet, go, java, python, typescript): set the properties on enqueue/publish, read them on every
  delivery type. The Go SDK is released first, because Phase 2 needs it.
- Dashboard: show the properties on a peeked or dequeued item, and allow them on enqueue.
- `DequeueLocked` (HTTP and gRPC) also returns each item's `deliveryCount`, counting this delivery, as `Consume`
  already does. The actor already has it, so this costs a few bytes per item. Phase 2 needs it for poll mode.
- [API_REFERENCE.md](../../docs/API_REFERENCE.md).

### Tests (first)

- Integration: enqueue with properties, then dequeue, dequeue locked, `Consume` and a session get the same map. The
  same holds after a nack, after a lock expires, through a dead-letter, through a topic to a subscriber, through a
  scheduled delivery, and for a payload over the inline delivery limit (claim token plus properties).
- Integration: each limit gives 400, including two keys that differ only in case.
- Integration: `enqueue-stream` with `app-property-*` headers, then `dequeue-stream` and a buffered dequeue, return
  the same map. Run it with non-ASCII values, and at the full 64 KiB cap with values that encode to three times their
  size.
- SDK: each SDK's streaming round trip at the full cap, which proves its client's response header limit is raised.
- Controller and gRPC: validation, and the mapping both ways.
- Actor: every move keeps the properties. The segment size budget counts them.

### Dedup

Deduplication looks only at the idempotency key. A retry with the same key and different properties is skipped,
like one with a different `ItemJson`, and the first item's properties are kept. This is documented in
[API_REFERENCE.md](../../docs/API_REFERENCE.md#application-properties) rather than changed.

## Phase 2: the DaprMQ pub/sub component

Changes only in components-contrib `common/component/daprmq/`, after it moves to the Go SDK version from Phase 1.

### Publish

`enqueueItem()` sets `ApplicationProperties` from `applicationProperties(md)`: a copy of the publish metadata
without the reserved keys (`priority`, `deliverAt`, and any reserved key added later), and without empty values.
The reserved keys keep driving the enqueue as they do now. The envelope no longer carries metadata. Dapr's metadata
keys are case-sensitive and DaprMQ's are not. A publish with two keys that differ only in case therefore fails with
the server's validation error, and the component does not choose between them. `traceparent`
and `tracestate` are stored like any other key.

### Deliver

- Each property is delivered as `metadata.<key>`, the same as Service Bus and RabbitMQ.
- `traceparent` and `tracestate` are delivered under the plain key as well as the prefixed one, so that the
  runtime's fallback finds them for a raw payload. This is where DaprMQ differs from Service Bus and RabbitMQ.
- The values the component sets itself use the same prefix. `metadata.DeliveryCount` is set in both poll mode
  (`handle()`) and stream mode (`handleStreamDelivery()`), by one shared helper. Poll mode reads it from
  `DequeueLocked`, which Phase 1 makes return it.

### Compatibility

None kept: DaprMQ is pre-v1, so the component carries no migration code. The envelope loses its `metadata` field.
An item published before the change is delivered without its metadata, and a subscriber that reads unprefixed keys
has to change.

### Tests (first), in `pubsub_test.go` and `stream_test.go`

- Publishing `{tenant: acme, priority: 0, deliverAt: <future>, empty: ""}` sets `ApplicationProperties` to
  `{tenant: acme}` and nothing else. Priority and `deliverAt` are still applied. The envelope has no metadata.
- Round trip in poll mode and in stream mode: the handler sees `metadata.tenant = acme` and `metadata.DeliveryCount`,
  and neither `priority` nor `deliverAt`.
- `traceparent` and `tracestate` published as metadata arrive under the plain and the prefixed keys.
- The existing `wrap`/`unwrap` round-trip test changes to match.
- The component docs list the reserved keys and describe the delivery format. The `metadata.yaml` files don't
  change: per-message keys are not component metadata.

## Out of scope

- **Changing the Dapr runtime.** We have no remit there. So a raw-payload publish without `metadata.traceparent`
  from the app carries no trace, and nothing in DaprMQ or the component changes that.
- Mapping Service Bus's system keys (`MessageId`, `CorrelationId`, `ttlInSeconds`) to DaprMQ equivalents, such as
  idempotency keys or message expiry. Each needs its own decision.
- Values other than strings. Dapr pub/sub metadata is `map[string]string`.
- Filtering or routing by property.
