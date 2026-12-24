# Typed items: any payload, with a content type

**Status:** proposed (2026-12-23). Not yet implemented. Builds on
[large-payload-offload.md](../done/large-payload-offload.md). Prerequisite of
[pubsub-component-large-payloads.md](pubsub-component-large-payloads.md).

## Context

An item's payload must be JSON. Inside the server that rule is only skin-deep:

- `ItemJson` is a `string` that actors store and pass on without parsing it
  ([ItemJsonConverter.cs](../../server/src/DaprMQ.Interfaces/ItemJsonConverter.cs)).
- gRPC already carries it as `string item_json`.
- Only the HTTP API parses it on the way in and emits it as a JSON value on the way out
  (`ToItemElement` in [QueueController.cs](../../server/src/DaprMQ.ApiServer/Controllers/QueueController.cs)).
- Only `enqueue-stream` and `dequeue-stream` carry non-JSON. `DeliversInline`
  ([PayloadStore.cs](../../server/src/DaprMQ.Interfaces/PayloadStore.cs)) inlines only
  `application/json` blobs, so a non-JSON payload of any size reaches a buffered consumer as a claim
  token.

Producers with other formats pay for this:

- **Text and binary data has to be wrapped.** A producer base64-encodes it into JSON, paying a third
  more, and the consumer has to know to decode it.
- **Topics and batches can't carry raw bytes.** `enqueue-stream` takes one item, and only on a
  queue. [topic-publish-stream.md](../done/topic-publish-stream.md) adds the topic form for one large
  payload. Nothing gives a batch, or a topic payload held in memory, raw bytes.
- **The pub/sub component works around it with special cases.** It has an `envelope` (`data`,
  `dataBase64`, `contentType`), and its large-payload design gained a rule for each format.

## Proposal

**An item is a payload with a `contentType`, sent as text or as base64.**
- `contentType` says what the payload is.
- The field it's sent in, `item` or `itemBase64`, says how it's written.
- One rule decides where a payload is stored, and one rule decides how it's delivered, whatever its
  format.

### The item

| Field | Description |
|---|---|
| `item` | The payload as text, as is. |
| `itemBase64` | The payload's bytes, base64-encoded. |
| `contentType` | A media type, at most 255 characters, parameters allowed (`text/plain; charset=utf-8`). Defaults to `application/json`. |

An item has exactly one of `item` and `itemBase64`, or the call fails with `VALIDATION_ERROR`.
Invalid base64 fails the same way. The server doesn't parse `item`, and it never works out the form
from `contentType`: any content type works in either field. CloudEvents makes the same split between
`data` and `data_base64`.

It has to be explicit. A content type can't tell text from base64: `b3JkZXI6IDQy` sent as
`application/yaml` could be that literal text, or the bytes `order: 42`. If the form were worked out
from a list of text types, the server and all five SDKs would have to agree on that list for good.
Any mismatch would silently corrupt payloads, and short text such as `test` is valid base64.

Over gRPC, the item is a `oneof payload { string item; bytes item_bytes; }` with a string
`content_type`. `item_bytes` is raw, so nothing is base64-encoded on that wire. The server stores
`item_bytes` as base64, the same as `itemBase64`.

```json
POST /queue/{queueId}/enqueue
{
  "items": [
    { "item": "{\"orderId\":42}" },
    { "item": "Order 42 shipped", "contentType": "text/plain" },
    { "itemBase64": "iVBORw0KGgoAAAANSUhEUgAA…", "contentType": "image/png" }
  ]
}
```

Delivered items come back in the form they were sent, with their content type:

```json
{ "items": [
  { "item": "{\"orderId\":42}", "contentType": "application/json", "priority": 1, … },
  { "itemBase64": "iVBORw0KGgoAAAANSUhEUgAA…", "contentType": "image/png", "priority": 1, … }
] }
```

A payload that was offloaded and is delivered inline again comes back in its original form. The
item's blob remembers it (`BlobRef.IsText`).

### Storage rule

Every item is stored the same way, whatever its format:

- **Inline:** a payload whose stored string is at most `DAPRMQ_INLINE_MAX_BYTES` stays inline in
  actor state, as text or base64, as it was sent.
- **Offloaded:** anything larger is uploaded to the Binary Store as its raw bytes: a text item as
  UTF-8, or a base64 item decoded. It's uploaded with its content type and has `Blob` set, as today.

`enqueue-stream` follows the same rule. A body within the limit is stored inline as a base64 item,
rather than always uploaded.

"Stored string" means the item's size in actor state. The threshold, segment budgets and turn
budgets count it, as `ItemJsonConverter.StoredSize` and `PayloadStore.InlineSize` already do:

- **Base64 items:** the base64 length, a third more than the bytes. Base64 needs no JSON escaping.
  So a base64 payload is offloaded from about 48 KiB of bytes.
- **Text items:** the escaped length. With the relaxed encoder already in use, only `"`, `\` and
  control characters are escaped, and non-ASCII is written as UTF-8. That's about 10–20% for
  quote-heavy JSON, and close to nothing for plain text.

Actor state reaches every store as the .NET SDK's System.Text.Json output, with one record per key.
There's no binary path, so base64 in state is the baseline for base64 items, even when the gRPC wire
carries raw bytes.

### Delivery rule

Every item is delivered the same way, whatever its format:

- **Buffered calls** (dequeue, `Consume`, `ConsumeSession`, sinks) return a payload up to
  `DAPRMQ_INLINE_DELIVERY_MAX_BYTES` inline, in the form it was sent (`item` or `itemBase64`, or
  `item` or `item_bytes` on gRPC), with its content type. Anything
  larger is a claim token, as today. `DeliversInline` loses its `application/json` condition.
- **`dequeue-stream`** returns the raw bytes with a `Content-Type` header. That holds for every
  item: inline text, inline base64 (decoded) and blobs.

### The content type and form travel with the item

- **On the item:** `Item`, `ItemBase64` and `ContentType` are fields beside `Blob`, mirroring the
  wire. Only one of `Item` and `ItemBase64` is set, so the field says the form. Every move carries
  them.
  That covers lock and restore, nack, dead-letter, the expiry sweep, topic fan-out, scheduled
  delivery and the relay.
- **In state:** an unset field is omitted, and so is `ContentType` when it's `application/json`. A
  JSON text item costs nothing extra.
- **On blobs:**
  - An offloaded item has neither payload field, so `BlobRef` records the form with `IsText`. A
    buffered delivery that inlines the blob again then knows whether to return `item` or
    `itemBase64`.
  - `IsText` is false for `enqueue-stream` items, since the server can't know their bytes are text.
    That only matters on HTTP JSON buffered calls, which return them as `itemBase64`. They're stored
    as raw bytes, and every other path returns raw bytes: `dequeue-stream`, `GET /object/{token}`,
    `GetObject` and gRPC `item_bytes`.
  - The item's `ContentType` replaces `BlobRef.ContentType`.

### Renames

There's no aliasing of old names, per the pre-v1 rule.

- **Server:** `ItemJson` becomes `Item`, with `ItemBase64` beside it. `ItemJsonConverter` becomes
  `ItemConverter`, used for `Item`.
- **gRPC:** `item_json` becomes the `oneof payload { string item; bytes item_bytes; }` plus
  `content_type`. The batch messages, which use `repeated string item_json` today, get a repeated
  message holding that `oneof`, because a `oneof` can't be repeated.
- **HTTP:** `item` changes from a JSON value to a string, and `itemBase64` is added. This holds for
  every content type, both ways. A JSON item is an escaped string in `item`, and the SDKs decode it
  transparently.

### SDKs

All five SDKs take a payload as text or as bytes, with a content type. They also get JSON helpers,
so a JSON producer writes no more code than today. The caller's choice of text or bytes is the
form: text is sent as `item`, and bytes as `itemBase64` on HTTP or `item_bytes` on gRPC. No SDK
needs a list of text types. For example, in Go:

```go
type EnqueueItem struct {
    Text        string // set exactly one of Text and Bytes
    Bytes       []byte
    ContentType string // default application/json
    // ...
}

func JSONItem(v any) (EnqueueItem, error) // marshals v into Text, application/json

type QueueDelivery struct {
    Text        string // the form it was sent in
    Bytes       []byte
    ContentType string
    // ...
}

func (d QueueDelivery) Payload() []byte          // either form, as bytes
func (d QueueDelivery) DecodeJSON(v any) error
```

The SDKs do the base64 on HTTP, so callers never see it.

### Other consumers

- **HTTP sinks:** each entry in the POST body carries `item` or `itemBase64`, and `contentType`.
- **Dashboard:** shows `item` as text, and an `itemBase64` item as its content type and size.
- **Docs:** [API_REFERENCE.md](../../docs/API_REFERENCE.md), [ARCHITECTURE.md](../../docs/ARCHITECTURE.md)
  and the `CLAUDE.md` Domain Knowledge (large payloads). They lose the JSON-only rule and gain the
  two rules above.

## Not changed

- Thresholds and their settings: `DAPRMQ_INLINE_MAX_BYTES`, `DAPRMQ_INLINE_DELIVERY_MAX_BYTES` and
  `DAPRMQ_OBJECT_MAX_BYTES`.
- Claim tokens, `GET /object/{token}`, `GetObject`, blob reaping and shared topic blobs.
- Segments and size budgets. They already count the stored string.
- Application properties, expiry, scheduling, sessions and locks.

## Alternatives considered

- **Binary items as a second payload kind** (`bytes` beside a JSON `item`). This was the first draft
  of this proposal. It keeps two shapes and two delivery rules, and text still needs a third rule.
- **Keep `item` a JSON value over HTTP when the content type is JSON.** This is friendlier for curl
  users, but it gives every HTTP client two shapes to handle. The SDKs hide the escaping anyway.
- **Store binary payloads raw in actor state.** The stock .NET actor SDK serializes state as JSON,
  so a `byte[]` becomes base64 anyway. Avoiding that would mean replacing `IActorStateManager` with
  calls to the sidecar's gRPC state transaction, and reimplementing the SDK's caching and change
  tracking. Postgres and Cosmos DB would still store binary as base64.
- **Store JSON items as raw JSON in state** (`WriteRawValue`) rather than as escaped strings. This
  saves the escaping on JSON items only: about 10–20% for JSON heavy in quotes and keys. In
  exchange:
  - every JSON item has to be validated on the way in;
  - one invalid item that gets through makes a whole segment unreadable;
  - JSON items need a second state field, because a JSON string item and a text item look the same
    once embedded;
  - reads get slower.

  The large overhead was the old default encoder, already fixed. Measure state size before
  revisiting this.
- **Work out the form from the content type,** with a list of text types (`application/json`,
  `+json`, `text/*`, …) sent as is and everything else as base64. The list would be a contract that
  the server and all five SDKs must match exactly, and that could never grow safely. A type one side
  counts as text and the other doesn't would be corrupted without an error.
- **An `itemIsBase64` flag beside `item`.** It carries the same information, but a forgotten flag
  stores base64 as text without an error, and it means nothing on gRPC, where bytes are raw.
- **Always offload binary payloads.** Small binary items would each cost a blob, and the storage
  rule would depend on format again.

## Plan

Each phase is a PR, test first, outside-in, as `CLAUDE.md` describes.

1. **Server.** Models, HTTP and gRPC contracts, both rules, `enqueue-stream` and `dequeue-stream`,
   and sinks.
2. **SDKs.** All five, with JSON helpers.
3. **Dashboard and docs.**
4. **Pub/sub component.** See [pubsub-component-large-payloads.md](pubsub-component-large-payloads.md).

## Tests (TDD order)

1. **Integration (HTTP and gRPC).**
   - JSON and `text/plain` items in `item`, and `image/png` in `itemBase64` (`item_bytes` on gRPC),
     each round-trip in the same form with their content type:
     - inline and offloaded;
     - through dequeue, `Consume` and `dequeue-stream`;
     - through a topic publish, a scheduled item and a dead-letter.
   - A 2 MiB `image/png` item is delivered inline in a buffered call.
   - A 5 MiB one becomes a claim token whose fetch returns the raw bytes.
   - A `text/plain` payload sent as `itemBase64` comes back as `itemBase64`.
   - Invalid base64 fails with `VALIDATION_ERROR`, and so does an item with both or neither of
     `item` and `itemBase64`.
2. **Controller and gRPC service.**
   - The content type defaults to `application/json`.
   - Over 255 characters fails.
   - gRPC `item_bytes` is stored as base64 and `item` as text, whatever the content type.
3. **Actor.**
   - `ItemBase64`, `ContentType` and `BlobRef.IsText` survive every move.
   - A JSON text item has no `ItemBase64` or `ContentType` in state.
   - An offloaded `item` is delivered inline again as `item`, and an offloaded `itemBase64` as
     `itemBase64`.
4. **SDKs.** The JSON helpers, text items and byte items round-trip in each SDK, over HTTP and gRPC.
