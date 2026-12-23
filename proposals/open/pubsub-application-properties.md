# Application properties

**Status:** Phase 1 implemented (branch `application-properties`); Phase 2 implemented in components-contrib (branch `feature/daprmq-pubsub`, waiting on a Go SDK tag); Phases 3–4 proposed. Four phases:

1. **DaprMQ** ([Phase 1](#phase-1-application-properties-in-daprmq)): items gain `ApplicationProperties`, string
   key/value pairs set by the producer, stored with the item and delivered with it. Server, proto, the five SDKs and
   the dashboard change.
2. **Pub/sub component** ([Phase 2](#phase-2-the-daprmq-pubsub-component)): components-contrib
   `common/component/daprmq` (branch `feature/daprmq-pubsub`) maps Dapr publish metadata to and from Phase 1's field.
   It depends on a Go SDK release from Phase 1.
3. **Header prefix** ([Phase 3](#phase-3-a-daprmq--prefix-on-daprmqs-own-headers)): DaprMQ's own HTTP headers gain
   a `daprmq-` prefix, so they sit beside `app-property-*`. Independent of the other phases, so it can ship first.
4. **Trace propagation** ([Phase 4](#phase-4-trace-propagation-in-the-sdks)): the SDKs and the HTTP sink create
   spans that follow the OpenTelemetry messaging conventions. The producer writes each message's trace context
   (`traceparent`, `tracestate`) into its properties, and consumers and sinks link back to it. Depends on Phase 1.

The Dapr runtime is out of our remit and does not change. Every gap the runtime leaves is noted as a limit,
not worked around.

The other open pub/sub proposal is [pubsub-component-large-payloads.md](pubsub-component-large-payloads.md).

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

### Open questions

- **Dedup:** an idempotent retry with different properties is skipped, like one with different `ItemJson`. Is that
  enough, or should it be documented?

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

## Phase 3: a `daprmq-` prefix on DaprMQ's own headers

The API server's own headers have no prefix today. `app-property-` is reserved for the producer's properties, so
DaprMQ's own headers take a prefix of their own, `daprmq-`, and the two namespaces stay apart. None of DaprMQ's
headers move under `app-property-`: the server turns every `app-property-*` header into a property, and DaprMQ's
fields must never land there.

| Now | After |
|---|---|
| `priority`, `idempotency-key`, `session-id`, `deliver-at`, `expiry-ttl-seconds` | `daprmq-priority`, … |
| `require-ack`, `ttl-seconds`, `allow-competing-consumers`, `lease-id`, `count` | `daprmq-require-ack`, … |
| `lock-id`, `lock-expires-at`, `delivery-count`, `expiry-at` | `daprmq-lock-id`, … |

These are all 14 headers that the API server reads or sets. Standard headers (`Content-Type`, `Retry-After`,
`traceparent`) don't change.

**Compatibility.** None kept: DaprMQ is pre-v1, so the old names are dropped outright, not aliased. The server and
the five SDKs move to the new names in the same release.

**Changes:** the controllers' `[FromHeader]` names and the `Response.Headers` they set, the five SDKs, the
dashboard, [API_REFERENCE.md](../../docs/API_REFERENCE.md).

**Tests (first):** integration tests for each header under its new name. SDK streaming tests use the new names.

## Phase 4: trace propagation in the SDKs

DaprMQ carries no trace context today. Neither the SDKs nor the server use OpenTelemetry or `ActivitySource`, and a
`traceparent` header on the producer's HTTP call goes no further than the API server. This phase carries trace context
from producer to consumer as application properties, following the OpenTelemetry messaging conventions. Azure Service
Bus's SDKs work the same way. The server gets no new field. Its only tracing work is the HTTP sink, which acts as a
consumer.

It follows the [OpenTelemetry messaging span conventions](https://opentelemetry.io/docs/specs/semconv/messaging/messaging-spans/)
(status: Development). The terms below are theirs. The *creation context* is the trace context a producer attaches to
each message, and here it is the `traceparent` and `tracestate` properties.

### Producer (SDKs)

| Call | Spans | Creation context injected |
|---|---|---|
| Enqueue or publish of one item | `send {queueId}`, kind `PRODUCER` | the send span's |
| Enqueue or publish of a batch | one `create {queueId}` per item, kind `PRODUCER`, and one `send {queueId}`, kind `CLIENT`, linking to each | each item's own create span |

- A `traceparent` the caller set is kept unchanged, and that item gets no create span (OTel: a custom creation
  context SHOULD NOT be modified).
- An option turns off create spans for batches, which the conventions recommend offering.
- With no tracer configured, no spans are made and nothing is written.

### Server

- Stores and moves `traceparent` and `tracestate` like any other property, so they survive nack, lock expiry,
  dead-letter, topic fan-out and scheduled delivery. A topic's copies all carry the publisher's creation context.
- The request's own `traceparent` header is not copied into the item: it describes the HTTP call, not the message.

### Consumer (SDKs)

| Call | Span | Kind | Creation context |
|---|---|---|---|
| `Dequeue`, `DequeueLocked`, `dequeue-stream` (pull) | `receive {queueId}` | `CLIENT` | a link per item |
| `Consume`, `ConsumeSession` handler (push) | `process {queueId}`, one per handler call | `CONSUMER` | a link |
| `Acknowledge`, `AcknowledgeBatch`, `Nack`, `DeadLetter` | `settle {queueId}` | `CLIENT` | a link per item |

- A process span's parent is the ambient span, if there is one, and the creation context is a link. The conventions
  don't recommend making the creation context the parent while processing runs inside another span.
- An option makes the creation context the parent of a single-message process span, with the ambient span as a link.
  This is the conventions' opt-in.
- No span is made for an item the SDK has prefetched until it is handed to the caller.

### HTTP sinks (server)

The sink pulls a batch from its queue and pushes it to the endpoint in one POST, so it is traced as a consumer:

- A `receive {queueId}` span, kind `CLIENT`, linking to each item's creation context, with
  `messaging.batch.message_count`. This applies to a batch of one too, since OTel prefers links to parents.
- The outbound POST is an HTTP client span under it, and its `traceparent` request header is that span's context. It
  is set explicitly, so a context left over from whatever started the actor turn is never sent.
- The endpoint reads each item's creation context from `applicationProperties` in the body, and links its own
  process spans to them.

This makes the API server create spans for the first time: an `ActivitySource` named `DaprMQ`, exported through
OpenTelemetry's OTLP exporter when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. When it isn't set, nothing is recorded,
but the POST still carries a `traceparent`. The Dapr sidecar's own tracing configuration doesn't change.

### Attributes

| Attribute | Value |
|---|---|
| `messaging.system.name` | `daprmq` (not on the conventions' list of values, so a custom value is allowed) |
| `messaging.operation.name` | the SDK call: `enqueue`, `publish`, `dequeue`, `consume`, `acknowledge`, `nack`, `dead_letter`, … |
| `messaging.operation.type` | `create`, `send`, `receive`, `process` or `settle` |
| `messaging.destination.name` | the queue or topic id, on single-message spans or when it is the same for the whole batch |
| `messaging.batch.message_count` | on batch spans only |
| `messaging.message.id` | not set: DaprMQ items have no public message id |
| `error.type` | the result's `ErrorCode`, or the exception type; only on failure |
| `server.address`, `server.port` | the API server |

The attributes used for sampling (system, operation, destination, server) are set when the span starts.

### Versioning

The conventions are not stable yet. The SDKs pin the semconv version they follow, and record it in each SDK's
README. These spans are new, so there are no older conventions to keep emitting, and `OTEL_SEMCONV_STABILITY_OPT_IN`
is not needed now. Once the conventions are stable, a change to the stable version follows their migration rules.

### Dapr

Handled by Phase 2. CloudEvents already carry trace context in the payload. For a raw payload,
`metadata.traceparent` becomes a property and is delivered under the plain key for the runtime.

### Per SDK

OpenTelemetry API for Go, Java, Python and TypeScript. `System.Diagnostics.ActivitySource` for .NET, which needs no
extra package.

### Tests (first)

For each SDK, with an in-memory exporter:

- A single enqueue makes one producer send span, and its context arrives in the item's properties.
- A batch enqueue makes one create span per item, and a send span linking to them.
- A caller-set `traceparent` is unchanged, and that item has no create span.
- With no tracer, no spans are made and nothing is written.
- A dequeue makes a receive span linking to each item's creation context. A `Consume` handler runs in a process
  span linked to it, and with the opt-in it is the parent. An ack or nack makes a settle span.
- The creation context survives a nack, a lock expiry, a dead-letter and a topic fan-out.

For the server: a sink POST carries a `traceparent` from a receive span linking to every item in the batch, and a
batch of one is linked, not parented.

## Out of scope

- **Changing the Dapr runtime.** We have no remit there. So a raw-payload publish without `metadata.traceparent`
  from the app carries no trace, and nothing in DaprMQ or the component changes that.
- Mapping Service Bus's system keys (`MessageId`, `CorrelationId`, `ttlInSeconds`) to DaprMQ equivalents, such as
  idempotency keys or message expiry. Each needs its own decision.
- Values other than strings. Dapr pub/sub metadata is `map[string]string`.
- Filtering or routing by property.
