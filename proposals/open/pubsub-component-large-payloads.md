# Large payloads in the DaprMQ pub/sub component

**Status:** proposed (2026-12-20). Not yet implemented. Builds on
[large-payload-offload.md](../done/large-payload-offload.md), and uses its phase 5 Go SDK (#146).
Relates to
[client-sidecar-blob-reads.md](client-sidecar-blob-reads.md).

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

- **Offloaded deliveries are dead-lettered.** `unwrap(delivery.Item())` fails on the empty `Item`, so
  `handleStreamDelivery` (and `handle` in poll mode) dead-letters the message as "undecodable". This
  happens as soon as the component moves to the phase 5 SDK.
- **Dapr can't stream a payload to the app.** `NewMessage.Data` is a whole `[]byte`. The sidecar
  holds it in memory and sends it to the app as one message, bound by the sidecar's
  `max-body-size` (4 MB by default). This is true for declarative, programmatic and streaming
  subscriptions alike: a streaming subscription streams *events*, not one event's body.

So the component can give the app a large payload in one of two ways: read it into `Data` up to a
limit, or hand the app a reference and let it fetch the body itself.

## Proposal

**A new subscription option, `payloadMode`, chooses between buffering offloaded payloads and passing
their claim token through.** It's set on the component as a default and can be overridden in a
subscription's metadata, like `receiveMode`. Both modes apply to `stream` and `poll` receive modes.

| Metadata | Default | Description |
|---|---|---|
| `payloadMode` | `buffer` | `buffer` or `claimToken`. |
| `maxBufferedPayloadBytes` | `4194304` (4 MiB) | `buffer` mode: the largest offloaded payload read into a message. Keep it under the sidecar's `max-body-size`. |

Inline items are delivered exactly as today in both modes.

### `buffer` mode (default)

For a delivery with a claim token:

1. If `PayloadSize` is over `maxBufferedPayloadBytes`, dead-letter the message and log it at error
   level with the queue, lock id and size. Nacking would fail the same way on every redelivery.
2. Otherwise open the payload (`OpenPayload` in stream mode, `OpenObject` in poll mode) and read it, stopping with an error past
   `maxBufferedPayloadBytes` (the size header is a hint, not a guarantee).
3. Unwrap the bytes as an `envelope` when they are JSON in that shape (a message published through
   the component and offloaded by the server). Otherwise deliver them as raw `Data` with the
   payload's content type (a message from an SDK producer using `enqueue-stream`).
4. A failed fetch is a handler failure: nack the message, paced by `maxRetriableErrorsPerSec`.

The lock is renewed while the payload is read: by the server in stream mode, and by the component's
renewal loop in poll mode, which already covers every lock from the moment it's taken.

### `claimToken` mode

For a delivery with a claim token, the component delivers a message with no payload and these
metadata keys:

| Key | Value |
|---|---|
| `daprmq.claimToken` | The signed claim token. |
| `daprmq.payloadSize` | The payload's size in bytes. |
| `daprmq.contentType` | The payload's content type. |
| `daprmq.blobKey` | The blob key, only once the server shares it (`DAPRMQ_SHARE_BLOB_KEYS`, see [client-sidecar-blob-reads.md](client-sidecar-blob-reads.md)). |

The app fetches the body itself, inside its handler and before returning, since the component
settles the message when the handler returns:

- **Through DaprMQ:** `GET /object/{token}` or the SDK's `OpenObject`. Works anywhere and keeps the
  token's expiry and queue checks.
- **Through its own sidecar:** `GetBinaryFile(storeName, blobKey)` on a Binary Store component
  pointing at DaprMQ's store. Keeps the API server off the data path, with the trust model and
  contract described in client-sidecar-blob-reads.md. The app must not decode the blob key out of
  the token.

#### The CloudEvent problem

`claimToken` mode works cleanly only when the blob holds the app's payload. That's not the case for
messages published through Dapr:

- **The blob holds the component's wrapping, not the payload.** A publish through Dapr reaches the
  component as a CloudEvent, which the component wraps in its `envelope`. When that item is over
  `DAPRMQ_INLINE_MAX_BYTES`, the server offloads the whole item. The app's fetch then returns
  envelope + CloudEvent, so the envelope's format becomes a public contract.
- **The component can't give the runtime a real CloudEvent.** Its attributes (`id`, `type`,
  `source`, `traceparent`) are inside the blob. A stand-in CloudEvent breaks routing rules on
  `event.type` and trace propagation. What the runtime does with an empty `Data` on a CloudEvent
  subscription needs checking: it most likely fails to parse it (open question 1).

Messages from SDK producers (`enqueue-stream`, or any SDK enqueue of a large item) don't have this
problem: the blob holds their payload, and subscriptions to such queues use `rawPayload: true`.

**Until open question 2 is answered, `claimToken` mode is supported only for `rawPayload: true`
subscriptions.** The component rejects `payloadMode: claimToken` on any other subscription in
`Subscribe`, with a clear error.

## Not changed

- The server, the SDKs, claim tokens, `GET /object/{token}`, `GetObject` and blob reaping.
- Publish. Large publishes are still offloaded by the server's transparent offload, base64-inflated
  when the payload isn't JSON.
- Inline deliveries, in both modes.

## Alternatives considered

- **Buffer only.** Simplest, but a Dapr subscriber can never receive a payload larger than the
  sidecar's limit, which defeats the 1 GiB `enqueue-stream` path for Dapr consumers.
- **Claim token only.** Breaks every existing subscriber the first time a message is offloaded, and
  has the CloudEvent problem for every Dapr publisher.
- **Choose per message by size** (buffer small, pass the token for large). The handler would have to
  handle both shapes anyway, so it's `claimToken` mode with extra rules. Not worth it.
- **Nack oversize messages in `buffer` mode.** They'd fail on every redelivery until
  `MaxDeliveryCount` dead-letters them. Dead-lettering at once is the same outcome without the churn.

## Open questions

1. **How does the runtime handle a message with empty `Data`** on a CloudEvent (non-`rawPayload`)
   subscription, and on a streaming subscription? Check in daprd's pub/sub subscriber before
   implementing the `rawPayload` restriction, in case a stand-in is accepted.
2. **Inline header, offloaded body.** To lift the `rawPayload` restriction, a publish through the
   component would keep the CloudEvent attributes and envelope inline and offload only `data`. That
   needs the server to support an item made of an inline JSON header plus a blob body, which doesn't
   exist today. Is that worth a server change?
3. **Default `maxBufferedPayloadBytes`.** 4 MiB matches the sidecar's default limit, minus nothing
   for the envelope and gRPC framing. Should it default lower (say 3 MiB) to leave room?
4. **Metadata key names.** `daprmq.*` matches nothing in components-contrib. Service Bus uses
   `metadata.*` for delivered properties (`metadata.DeliveryCount`, which the component already
   uses). Align with that?

## Tests (TDD order)

In components-contrib, `common/component/daprmq`, with the fake stream:

1. `buffer` mode: an offloaded delivery under the limit is fetched, unwrapped and acknowledged; one
   over the limit is dead-lettered without a fetch; a payload whose stream overruns its declared
   size is nacked; a failed fetch is nacked; a raw (non-envelope) payload is delivered as `Data`
   with its content type. Same cases for poll mode.
2. `claimToken` mode: an offloaded delivery has no `Data` and carries the metadata keys; an inline
   delivery is unchanged; `Subscribe` rejects `claimToken` without `rawPayload: true`.
3. Metadata: `payloadMode` and `maxBufferedPayloadBytes` parse, validate and override per
   subscription.
4. Conformance (`tests/config/pubsub/daprmq`): a publish over `DAPRMQ_INLINE_MAX_BYTES` round-trips
   in `buffer` mode.

In this repo, the Go SDK integration tests already cover reading a claim-token payload from both
`DequeueLocked` (`OpenObject`) and `Consume` (`OpenPayload`), in
[large_payload_test.go](../../sdks/go/integration/large_payload_test.go).
