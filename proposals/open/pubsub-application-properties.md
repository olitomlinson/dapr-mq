# Pub/sub publish metadata as application properties

**Status:** proposed. Affects only the component, in components-contrib `common/component/daprmq` (branch
`feature/daprmq-pubsub`); the DaprMQ server and SDKs don't change. The other open pub/sub proposal is
[pubsub-component-large-payloads.md](pubsub-component-large-payloads.md).

## Context

When an app publishes through Dapr it can attach metadata (`?metadata.tenant=acme` over HTTP, `metadata` over gRPC). Brokers
that support this keep each key that has no meaning to the broker with the message, and give it to the subscriber. Azure
Service Bus is an example. Its `addMetadataToMessage` (`common/component/azure/servicebus/message.go`) maps its reserved keys
(`MessageId`, `SessionId`, `ScheduledEnqueueTimeUtc`, the TTL keys, …) to broker fields and drops empty values. It writes
every other key to `ApplicationProperties`. On receive (`message_pubsub.go`), each property is delivered as
`metadata.<key>`, next to broker values such as `metadata.DeliveryCount`.

The DaprMQ component does part of this. `wrap()` stores the whole `req.Metadata` map in the envelope's `metadata` field, and
`unwrap()` returns that map as `NewMessage.Metadata`. Custom keys therefore make the round trip in both poll and stream
mode. It differs from Service Bus in four ways:

1. **Reserved keys are not filtered out.** `priority` and `deliverAt` drive the enqueue in `enqueueItem()`. They are also
   stored in the envelope, so the subscriber receives them as if they were app properties.
2. **Keys are delivered without the prefix.** A key published as `tenant` arrives as `tenant`, not `metadata.tenant`. The
   component already uses the prefix for its own `metadata.DeliveryCount`, so the app gets two naming styles. An app key can
   also collide with one the component sets.
3. **Empty values are kept.** Service Bus drops them.
4. **Poll mode never sets `metadata.DeliveryCount`.** Only stream mode sets it (`handleStreamDelivery`), although
   `DequeueLockedItem` carries the count in both modes.

## Proposal

**Publish.** The envelope's `metadata` holds the message's *application properties*: every publish metadata key except
the reserved ones (`priority`, `deliverAt`, and any reserved key added later), and except empty values. The reserved keys
keep driving `EnqueueItem` as they do now.

**Deliver.** Each stored property reaches the subscriber as `metadata.<key>`. Values the component sets itself use the same
prefix: `metadata.DeliveryCount` is set in both poll and stream mode.

**Compatibility.** The envelope field keeps its name, so messages already in a queue can still be read. After the change
they are delivered with the prefix. A subscriber that reads the unprefixed keys has to change. The component is still a
draft, so this break is acceptable now and would not be later.

## Changes

All in `common/component/daprmq/`:

- **`pubsub.go`**: `enqueueItem()` builds the envelope from `applicationProperties(md)`. This new function returns a copy
  of the metadata without reserved keys or empty values. `unwrap()` adds the `metadata.` prefix to each stored key.
- **`pubsub.go` / `stream.go`**: a shared helper sets `metadata.DeliveryCount` (`deliveryCountKey`). Both `handle()` (poll
  mode) and `handleStreamDelivery()` (stream mode) call it.
- The component's `metadata.yaml` files don't change. Per-message keys are not component metadata, but the component docs
  should list the reserved keys and describe the delivery format.

## Tests

Write these first, in `pubsub_test.go` and `stream_test.go`:

- Publishing `{tenant: acme, priority: 0, deliverAt: <future>, empty: ""}` stores `{tenant: acme}` and nothing else in the
  envelope. Priority and `deliverAt` are still applied to the enqueued item.
- Round trip in poll mode and in stream mode: the handler sees `metadata.tenant = acme` and `metadata.DeliveryCount`. It
  sees neither `priority` nor `deliverAt`.
- The existing `wrap`/`unwrap` round-trip test changes its expected metadata from `{"k": "v"}` to `{"metadata.k": "v"}`.

## Out of scope

- Mapping Service Bus's system keys (`MessageId`, `CorrelationId`, `ttlInSeconds`) to DaprMQ equivalents, such as
  idempotency keys or message expiry. Each of these needs its own decision.
- Property values other than strings. Dapr pub/sub metadata is `map[string]string`.
