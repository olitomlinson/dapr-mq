# Trace propagation in the SDKs

**Status:** proposed. Split out of [pubsub-application-properties.md](../done/pubsub-application-properties.md),
where it was Phase 4. It depends only on that proposal's Phase 1 (application properties, released in
`v0.0.0-alpha.9`).

## Context

DaprMQ carries no trace context today. Neither the SDKs nor the server use OpenTelemetry or `ActivitySource`, and a
`traceparent` header on the producer's HTTP call goes no further than the API server. This proposal carries trace context
from producer to consumer as application properties, following the OpenTelemetry messaging conventions. Azure Service
Bus's SDKs work the same way. The server gets no new field. Its only tracing work is the HTTP sink, which acts as a
consumer.

It follows the [OpenTelemetry messaging span conventions](https://opentelemetry.io/docs/specs/semconv/messaging/messaging-spans/)
(status: Development). The terms below are theirs. The *creation context* is the trace context a producer attaches to
each message, and here it is the `traceparent` and `tracestate` properties.

### Trace context in Dapr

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

## Design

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

Already handled by the pub/sub component ([Phase 2](../done/pubsub-application-properties.md#phase-2-the-daprmq-pubsub-component)).
CloudEvents carry trace context in the payload. For a raw payload, `metadata.traceparent` becomes a property and is
delivered under the plain key for the runtime. Changing the Dapr runtime is out of our remit.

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
