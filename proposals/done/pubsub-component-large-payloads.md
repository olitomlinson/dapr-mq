# Large payloads in the DaprMQ pub/sub component

**Status:** implemented (2026-12-25) on the component branch (olitomlinson/components-contrib,
`feature/daprmq-pubsub`): binary-mode CloudEvents, `buffer` mode and `claimToken` mode, on the
v0.0.0-alpha.10 Go SDK, with conformance and certification tests (`tests/certification/pubsub/daprmq`)
in its CI. Proposed 2026-12-20, revised 2026-12-23 for typed
items and binary-mode CloudEvents. The open questions are settled below. Builds on [large-payload-offload.md](large-payload-offload.md), and
uses its phase 5 Go SDK (#146). Needs [typed-items.md](typed-items.md) first. Relates to
[client-sidecar-blob-reads.md](../open/client-sidecar-blob-reads.md).

The component lives in the components-contrib fork, on branch
[`feature/daprmq-pubsub`](https://github.com/olitomlinson/components-contrib/tree/feature/daprmq-pubsub)
(`common/component/daprmq`, `pubsub/daprmq/{queues,topics}`).

## Context

The DaprMQ pub/sub component consumes a queue with the Go SDK, either with a `Consume` stream
(`receiveMode: stream`, the default) or by polling `DequeueLocked` (`receiveMode: poll`). For each
delivery it unwraps `Item` from the component's JSON `envelope` into a `pubsub.NewMessage` and calls
the runtime's handler.

Since large-payload-offload phase 2b, a delivery whose payload is over
`DAPRMQ_INLINE_DELIVERY_MAX_BYTES` has no `Item`. It carries a claim token, payload size and content
type instead. The phase 5 Go SDK exposes these as an embedded `Payload` (`ObjectClaimToken`,
`PayloadSize`, `ContentType`) on `QueueDelivery` and `DequeueLockedItem`. A `QueueDelivery` opens
its payload with `OpenPayload`; a `DequeueLockedItem` is read with `Client.OpenObject(token)`.

The component doesn't know about payloads yet:

- **Offloaded deliveries are dead-lettered.** `unwrap(delivery.Item())` fails on the empty `Item`.
  So `handleStreamDelivery` (and `handle` in poll mode) dead-letters the message as "undecodable".
  This happens as soon as the component moves to the phase 5 SDK.
- **Dapr can't stream a payload to the app.** `NewMessage.Data` is a whole `[]byte`. The sidecar
  holds it in memory and sends it to the app as one message. This is true for declarative,
  programmatic and streaming subscriptions alike: a streaming subscription streams *events*, not one
  event's body. The sidecar's `max-body-size` doesn't limit that message: tested with a 6 MiB
  delivery to an HTTP and a gRPC app through sidecars at the default 4 MB, it limits only what an
  app sends the sidecar, such as a publish.
- **A Dapr publish is stored whole, wrapping and all.** The runtime wraps the app's body in a
  CloudEvent before calling the component's `Publish` (daprd `pkg/api/http/http.go` and
  `pkg/api/grpc/grpc.go`, `NewCloudEvent`). The component wraps the CloudEvent in its `envelope`,
  because an item had to be JSON. When that item is over `DAPRMQ_INLINE_MAX_BYTES`, the server
  offloads the whole item, so the blob holds envelope + CloudEvent + the app's body:

  ```json
  { "data": { "specversion": "1.0", "id": "7f3c…", "type": "com.dapr.event.sent",
              "source": "checkout", "traceparent": "00-4bf9…-01",
              "datacontenttype": "application/json",
              "data": { "orderId": 42, "scan": "<5 MB>" } } }
  ```

So the component can give the app a large payload in one of two ways: read it into `Data` up to a
limit, or hand the app a reference and let it fetch the body itself. The reference is only useful if
the blob holds the app's body, and the CloudEvent attributes are somewhere the component can reach
without reading it.

[typed-items.md](typed-items.md) makes an item any payload with a content type, stored and delivered
by one rule whatever its format. That removes the reason for the `envelope`, and with it most of
this proposal's special cases.

## Proposal

Two changes:

- **The component publishes CloudEvents in binary mode.** The event's `data` becomes the item, with
  `datacontenttype` as its content type, and the other attributes become `ce_*` application
  properties. This is the CloudEvents spec's
  ["binary-mode message"](https://github.com/cloudevents/spec/blob/main/cloudevents/spec.md#message):
  "the event data is stored in the message body, and event attributes are stored as part of message
  metadata".
- **A new subscription option, `payloadMode`, chooses how an offloaded payload reaches the app.**
  It's either buffered into the message or passed through as its claim token.

`ce_` is the prefix Dapr uses for
[binary CloudEvents](https://docs.dapr.io/developing-applications/building-blocks/pubsub/pubsub-cloudevents/)
(`BinaryCloudEventHeaderPrefix` in daprd's `pkg/runtime/subscription/subscription.go`). The
[Kafka binding](https://github.com/cloudevents/spec/blob/main/cloudevents/bindings/kafka-protocol-binding.md#3231-property-names)
uses it for headers too.

The component's `envelope` is removed.

### What the runtime hands the component

Per Dapr's [CloudEvents doc](https://docs.dapr.io/developing-applications/building-blocks/pubsub/pubsub-cloudevents/)
and daprd's publish path (`NewCloudEvent`, then contrib's `NewCloudEventsEnvelope` or
`FromCloudEvent`), by the time `Publish` runs:

- **The attributes are final.** The runtime sets `id`, `source`, `type`, `specversion`,
  `datacontenttype`, `topic`, `pubsubname`, `time`, `traceid`, `traceparent` and `tracestate`. It
  has already applied the `cloudevent.*` overrides (`cloudevent.id`, `cloudevent.source`,
  `cloudevent.type`, `cloudevent.subject`, `cloudevent.traceid`, `cloudevent.traceparent`,
  `cloudevent.tracestate`, `cloudevent.baggage`). It has also added `expiration` from
  `ttlInSeconds`, since the component doesn't declare `FeatureMessageTTL`. The component reads
  attributes from the CloudEvent and never from that metadata.
- **`data` depends on the content type.** JSON content types give parsed JSON in `data`.
  `application/octet-stream` (and protobuf CloudEvents) give `data_base64`. Anything else, for
  example `text/plain`, gives a JSON string in `data`.
- **An app can publish its own CloudEvent** (`application/cloudevents+json`). The runtime fills in
  only missing attributes, and "will pass these fields as-is" for extensions. Extension values can
  be any JSON type, and `data` can be any JSON whatever `datacontenttype` says.

### Publishing

When `Publish` or `BulkPublish` receives a CloudEvent (any publish without `rawPayload: true`), the
component parses it. If the event qualifies, it enqueues the event in binary mode:

- **Item:** the event's payload, in the form the CloudEvent holds it:
  - `data_base64` goes in `payloadBase64`, as is;
  - `data` goes in `payload`: as JSON text when `datacontenttype` is JSON (`application/json` or
    `+json`), and as the string itself otherwise. Dapr gives `text/plain` data as a JSON string.
- **Content type:** `datacontenttype`.
- **Application properties:** every other attribute as `ce_{name}`, beside the publish metadata the
  component already sends. A `ce_*` key in the publish metadata is replaced by the CloudEvent's
  attribute, since the runtime's `cloudevent.*` overrides are the documented way to set one.

For the example above, the item is just `{"orderId":42,"scan":"<5 MB>"}` with content type
`application/json`, and these properties:

```json
{
  "ce_specversion": "1.0",
  "ce_id": "7f3c…",
  "ce_type": "com.dapr.event.sent",
  "ce_source": "checkout",
  "ce_time": "2026-12-23T10:00:00Z",
  "ce_traceid": "00-4bf9…-01",
  "ce_traceparent": "00-4bf9…-01",
  "ce_tracestate": "",
  "ce_topic": "orders",
  "ce_pubsubname": "daprmq"
}
```

An event qualifies when all of these are true:

- **It has `data` or `data_base64`.** If `datacontenttype` isn't JSON, `data` must also be a
  string. The runtime's own events always qualify; a custom CloudEvent may not.
- **Every attribute is a string.** Properties are strings, so a number, boolean or object extension
  couldn't be restored with its type. The runtime's own attributes are all strings.
- **Its properties fit the server's default limits** (64 properties, 64 KiB in all).

Any other event is published in **structured mode**: the whole CloudEvent is the item, with content
type `application/cloudevents+json`. The CloudEvents spec uses that content type to mark structured
mode. Keys are case-insensitive, and CloudEvents attribute names are lowercase (daprd also lowercases
`ce_*` keys), so nothing is lost.

### Publish matrix

The matrix is the same for queues and topics. The component calls `Enqueue` on the queues component
and `Publish` on the topics component. `Publish` sends one item, and `BulkPublish` sends every entry
in one call.

Every row is then stored by typed-items' one storage rule:

- **Within `DAPRMQ_INLINE_MAX_BYTES`:** inline.
- **Over it:** offloaded as raw bytes with the item's content type.
- **With the store off:** inline up to the request limits, as for any item.

The component has no store-dependent logic.

| # | Publish | `payload` | Content type | Properties |
|---|---|---|---|---|
| 1 | CloudEvent, JSON `data` | `payload`: `data` as JSON text | `datacontenttype` | `ce_*` + publish metadata |
| 2 | CloudEvent, `text/*` `data` | `payload`: the text | `datacontenttype` | `ce_*` + publish metadata |
| 3 | CloudEvent, `data_base64` (e.g. `application/octet-stream`) | `payloadBase64`: `data_base64`, as is | `datacontenttype` | `ce_*` + publish metadata |
| 4 | CloudEvent that doesn't qualify | `payload`: the whole CloudEvent | `application/cloudevents+json` | publish metadata |
| 5 | `rawPayload: true` | `payload` when the body is valid JSON, otherwise `payloadBase64` | the publish's content type, or `application/json` for a JSON body, otherwise `application/octet-stream` | publish metadata |

In row 3 the component decodes the runtime's base64 into the SDK's `Bytes`, which the SDK sends as
`payloadBase64` over HTTP and raw over gRPC.

Row 5 also covers a publish that isn't a CloudEvent at all (no `specversion`), whatever
`rawPayload` says.

An SDK producer that wants a Dapr subscriber to see a CloudEvent sends any typed item with `ce_*`
properties. At least `ce_id`, `ce_type`, `ce_source` and `ce_specversion` are needed. The
component then delivers it like rows 1–3.

### Delivery

The component builds the message from the item's content type and properties. The payload is
inline, or read in `buffer` mode.

- **Binary mode** (the properties include `ce_specversion`). The component rebuilds the CloudEvent:
  - every `ce_*` property becomes an attribute;
  - `datacontenttype` is the item's content type;
  - an `payloadBase64` payload goes in `data_base64`;
  - an `payload` payload goes in `data`: as JSON when the content type is JSON, otherwise as a
    string.

  This is the mapping contrib's `NewCloudEventsEnvelope` uses on publish. The `ce_*` properties are
  left out of the `metadata.*` keys the subscriber sees (`deliveryMetadata` in
  [pubsub.go](https://github.com/olitomlinson/components-contrib/blob/feature/daprmq-pubsub/common/component/daprmq/pubsub.go)).
- **Structured mode** (`application/cloudevents+json`). `Data` is the item, as is.
- **Anything else.** `Data` is the raw payload, and `ContentType` is the item's.

The runtime gets the same CloudEvent bytes it would have got before. So these behave as today:
routing rules, trace propagation, the runtime's `expiration` check (`HasExpired`) and `rawPayload`
subscriptions.

The component rebuilds the CloudEvent itself rather than handing `ce_*` metadata to daprd's own
binary-mode path. daprd takes that path only for `application/octet-stream`, and it overwrites
`datacontenttype` with the message's content type.

### `payloadMode`

`payloadMode` is set on the component as a default and can be overridden in a subscription's
metadata, like `receiveMode`. Both modes apply to the `stream` and `poll` receive modes. A payload
within `DAPRMQ_INLINE_DELIVERY_MAX_BYTES` arrives inline and is delivered as above in both modes.

| Metadata | Default | Description |
|---|---|---|
| `payloadMode` | `buffer` | `buffer` or `claimToken`. |
| `maxBufferedPayloadBytes` | `16777216` (16 MiB) | `buffer` mode: the largest offloaded payload read into a message. Only payloads over the server's 4 MiB inline delivery limit are offloaded, so a value at or below that buffers nothing. |

### `buffer` mode (default)

For a delivery with a claim token:

1. **Check the declared size.** If `PayloadSize` is over `maxBufferedPayloadBytes`, dead-letter the
   message and log it at error level with the queue, lock id and size. Nacking would fail the same
   way on every redelivery.
2. **Read the payload.** Open it (`OpenPayload` in stream mode, `OpenObject` in poll mode) and read
   it, stopping with an error past `maxBufferedPayloadBytes`. The size header is a hint, not a
   guarantee.
3. **Build the message as in [Delivery](#delivery),** in the form the payload was sent. The fetch
   returns only raw bytes, so a claim-token delivery carries `payloadIsText` (from the blob's
   `IsText`), and the component rebuilds a text payload as `data` rather than `data_base64`.
4. **Treat a failed fetch as a handler failure.** Nack the message, paced by
   `maxRetriableErrorsPerSec`.

The lock is renewed while the payload is read. In stream mode the server renews it. In poll mode
the component's renewal loop does, since it already covers every lock from the moment it's taken.

### `claimToken` mode

For a delivery with a claim token, the component doesn't read the payload. What it delivers depends
on the item:

- **Binary mode:** the CloudEvent rebuilt from its properties, with no `data` or `data_base64`.
  Routing rules, trace propagation and the event's `id`, `type` and `source` work as for any other
  event. The blob is the app's own body, exactly as published.
- **Structured mode:** buffered as in `buffer` mode. The blob is the whole CloudEvent, and the
  runtime needs it. Only matrix row 4 ends up here.
- **Anything else:**
  - On a `rawPayload: true` subscription, a message with no `Data`. The blob is the producer's
    payload.
  - On a CloudEvent subscription, daprd would fail to parse an empty `Data`. So the component
    dead-letters the message itself, logged at error level, rather than handing it over.

Messages delivered without the payload carry these metadata keys:

| Key | Value |
|---|---|
| `metadata.daprmq.claimToken` | The signed claim token. |
| `metadata.daprmq.payloadSize` | The payload's size in bytes. |
| `metadata.daprmq.contentType` | The payload's content type. |
| `metadata.daprmq.blobKey` | The blob key, only once the server shares it (`DAPRMQ_SHARE_BLOB_KEYS`, see [client-sidecar-blob-reads.md](../open/client-sidecar-blob-reads.md)). |

A CloudEvent without its payload also carries the claim as extension attributes:
`daprmqclaimtoken`, `daprmqpayloadsize` (an integer) and `daprmqcontenttype`. The component sets
them after the event's own attributes, so a publisher can't forge them. They're for a streaming
subscription (`SubscribeTopicEventsAlpha1`): daprd builds its event from the CloudEvent alone and
drops the message metadata, but passes extension attributes through as `extensions`. A `rawPayload`
streaming subscription has no CloudEvent of the component's, so it can't get the claim and needs
`buffer` mode.

The app fetches the body itself, inside its handler and before returning, since the component
settles the message when the handler returns:

- **Through DaprMQ:** `GET /object/{token}` or the SDK's `OpenObject`. Works anywhere and keeps the
  token's expiry and queue checks.
- **Through its own sidecar:** `GetBinaryFile(storeName, blobKey)` on a Binary Store component
  pointing at DaprMQ's store. Keeps the API server off the data path, with the trust model and
  contract described in client-sidecar-blob-reads.md. The app must not decode the blob key out of
  the token.

`claimToken` mode works on both CloudEvent and `rawPayload: true` subscriptions. The app's fetch
returns its own payload, never a wrapper. Structured mode is the exception, and it's buffered.

## Not changed

- The server and the SDKs, beyond [typed-items.md](typed-items.md) and `payloadIsText` on claim
  tokens (settled question 4). `GET /object/{token}`, `GetObject` and blob reaping are unchanged.
- How the publish metadata travels: as application properties, as today.

## Alternatives considered

- **Buffer only.** This is the simplest option. But a Dapr subscriber could never receive a payload
  larger than the sidecar's limit, which defeats the 1 GiB `enqueue-stream` path for Dapr consumers.
- **Claim token only.** This breaks every existing subscriber the first time a message is
  offloaded.
- **Keep the `envelope`, and pass the token for it.** The blob would hold envelope + CloudEvent,
  which would make the envelope a public contract. The component would also have no attributes to
  give the runtime without reading the blob, so routing on `event.type` and trace propagation would
  break.
- **Binary items beside JSON items, with no typed items.** This was an earlier draft. It needed a
  rule per format (JSON, `text/*`, binary), store-dependent fallbacks in the component, and a
  publish matrix twice this size.
- **Binary mode only for large events.** The component would need a copy of the server's
  `DAPRMQ_INLINE_MAX_BYTES`, and one topic would hold items of two shapes for no gain.
- **Choose per message by size** (buffer small payloads, pass the token for large ones). The handler
  would have to handle both shapes anyway, so it's `claimToken` mode with extra rules. It isn't
  worth it.
- **Nack oversize messages in `buffer` mode.** They'd fail on every redelivery until
  `MaxDeliveryCount` dead-letters them. Dead-lettering at once is the same outcome without the
  churn.

## Settled questions

1. **A CloudEvent with no `data`, all the way to the app.** It works. daprd's subscriber parses the
   CloudEvent JSON without requiring `data` (`pkg/runtime/subscription/subscription.go`). The HTTP
   app channel posts the CloudEvent as the body, without `data`, and the message metadata as
   headers. The gRPC channel leaves `Data` empty and passes the metadata as gRPC metadata. A
   streaming subscription gets no metadata at all (`GRPCEnvelopeFromSubscriptionMessage` builds its
   event from the CloudEvent alone), which is why the claim is also in the event's extension
   attributes.
2. **Default `maxBufferedPayloadBytes`: 16 MiB.** It must be over the server's 4 MiB inline
   delivery limit to do anything: smaller payloads arrive inline anyway, and testing showed the
   first choice, 3 MiB, dead-lettered every offloaded payload. The sidecar's `max-body-size` turned
   out not to bound deliveries, so it doesn't bound this either. The cost is memory: each message
   being handled holds its payload, up to `maxActiveMessages` (100) of them.
3. **Metadata key names: `metadata.daprmq.*`.** This fits the `metadata.*` keys the component
   already delivers (`metadata.DeliveryCount`), and the `daprmq.` part keeps them clear of producer
   properties of the same name.
4. **A claim token says its payload's form.** Raised while building `buffer` mode: a fetch returns
   only the raw bytes, so a large `text/plain` event couldn't be rebuilt exactly. Claim-token
   deliveries now carry `payloadIsText` (HTTP), `payload_is_text` (gRPC) and `PayloadIsText` in all
   five SDKs, from the blob's `IsText`.

## Tests (TDD order)

In components-contrib, `common/component/daprmq`, with the fake stream:

1. **Publish:** one test per row of the publish matrix, each for `Publish` and `BulkPublish`, on
   queues and topics. Row 4 includes a custom CloudEvent with a numeric extension, and one with a
   `data`/content-type mismatch. A `ce_*` publish metadata key is replaced by the CloudEvent's
   attribute. `cloudevent.*` overrides and `ttlInSeconds` (`expiration`) round-trip.
2. **Delivery:**
   - The rebuilt CloudEvent's bytes are the same as the published CloudEvent's for rows 1–3.
   - A row 4 item is delivered as is, and a row 5 item raw with its content type.
   - No `ce_*` key appears in the metadata.
   - An SDK typed item with `ce_*` properties is rebuilt like rows 1–3.
3. **`buffer` mode:**
   - Offloaded deliveries under the limit, for each matrix row, are fetched, built and
     acknowledged.
   - One over the limit is dead-lettered without a fetch.
   - A payload whose stream overruns its declared size is nacked, and so is a failed fetch.
   - The same cases in poll mode.
4. **`claimToken` mode:**
   - An offloaded binary-mode delivery is the CloudEvent without `data`, plus the metadata keys.
   - An offloaded structured-mode delivery is buffered.
   - An offloaded item without `ce_*` properties has no `Data` on a `rawPayload: true`
     subscription, and is dead-lettered on a CloudEvent subscription.
   - An inline delivery is unchanged.
5. **Metadata:** `payloadMode` and `maxBufferedPayloadBytes` parse, validate and override per
   subscription.
6. **Conformance** (`tests/config/pubsub/daprmq`):
   - A publish over `DAPRMQ_INLINE_MAX_BYTES` round-trips in `buffer` mode, for JSON, `text/plain`
     and `application/octet-stream`.
   - Routing on `event.type` still matches an offloaded event in `claimToken` mode.

In this repo, the Go SDK integration tests already cover reading a claim-token payload from both
`DequeueLocked` (`OpenObject`) and `Consume` (`OpenPayload`), in
[large_payload_test.go](../../sdks/go/integration/large_payload_test.go).
