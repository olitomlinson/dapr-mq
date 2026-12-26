# Topic publish stream

**Status:** done (2026-12-23). Builds on
[large-payload-offload.md](large-payload-offload.md). Independent of
[typed-items.md](../done/typed-items.md), and either can land first.

**As built:** only the Go SDK got `PublishStream`. The other four SDKs have no topic API (no
`publish` or `subscribe`), so they get `publishStream` when they get one.

## Context

`enqueue-stream` takes one payload of any size (up to `DAPRMQ_OBJECT_MAX_BYTES`, 1 GiB by
default) as the raw request body. It streams the body to the Binary Store without holding it in
memory ([QueueController.Streaming.cs](../../server/src/DaprMQ.ApiServer/Controllers/QueueController.Streaming.cs),
`PayloadStore.StoreStreamAsync`).

Topic publish has no streaming form. A topic payload has to fit in a buffered JSON request, so its
limit is the request size, not 1 GiB.

The server already has everything a topic stream needs:

- **Shared blobs.** A large topic publish is uploaded once under the `topic:{topicId}` prefix with
  `BlobRef.Shared` set ([TopicController.cs](../../server/src/DaprMQ.ApiServer/Controllers/TopicController.cs),
  `OffloadedEnqueue.RunAsync(..., shared: true)`). Every subscriber's copy references the one blob.
  Settling a copy leaves it in place, and it's deleted at expiry + 24 h.
- **Streaming upload.** `StoreStreamAsync` enforces the size cap, deletes a partial blob, and keeps a
  small body inline.
- **Scheduling.** A topic publish with a future `deliverAt` goes to the topic's `ScheduleActor`
  (`topic:{topicId}`).

## Proposal

**Add `POST /topic/{topicId}/publish-stream`: one payload as the raw body, fanned out to every
subscriber, like `enqueue-stream` for a queue.**

```
POST /topic/orders/publish-stream
Content-Type: application/pdf
Content-Length: 524288000
priority: 1
idempotency-key: invoice-42
expiry-ttl-seconds: 86400
app-property-tenant: acme

<500 MB of PDF>
```

### Request

The request is like `enqueue-stream`'s, minus sessions:

- **Body and content type:** the body is the payload, with its `Content-Type`.
- **Headers:** `priority`, `idempotency-key`, `deliver-at`, `expiry-ttl-seconds` and
  `app-property-{key}` mean what they do on `enqueue-stream`.
- **No `session-id`:** topic publish has no sessions. A request with that header fails with 400.
- **Limits:** the same 413 rules as `enqueue-stream`, at `DAPRMQ_OBJECT_MAX_BYTES`. A declared
  `Content-Length` over the cap gets 413 before the body is read. A body that grows past it fails,
  and the partial blob is deleted.

### What the server does

1. **Validate and stamp.** The server validates the headers and stamps the expiry once, as
   `publish` does. Every copy expires at the same moment.
2. **Store the payload.** It streams the body with `StoreStreamAsync`, under the `topic:{topicId}`
   prefix and with `Shared` set. That needs a shared variant of `StoreStreamAsync`, the way
   `OffloadSharedAsync` sits beside `OffloadAsync`. A body small enough to stay inline stays inline,
   as on `enqueue-stream`.
3. **Publish or schedule.** It calls `TopicActor.Publish` with the one item. With a future
   `deliver-at`, it calls the topic's `ScheduleActor` instead, exactly as `publish` does.
4. **Respond.** The response is the `publish` response: `202` with `publishId` and `sequence`, or
   `202` with `scheduleIds` when scheduled.

If the actor call fails after the upload, the blob is left to its scheduled deletion
(expiry + 24 h), as for a large `publish` today.

### SDKs

All five SDKs get `publishStream(topicId, content, contentType, options)` beside `enqueueStream`,
with the same options minus the session id. In Go:

```go
func (c *Client) PublishStream(ctx context.Context, topicID string, content io.Reader, contentType string, options *PublishStreamOptions) (PublishResult, error)
```

### Delivery

Delivery is unchanged. Each subscriber's copy is a blob item, so it's delivered by the rules every
blob item follows: `dequeue-stream` returns the bytes, and buffered calls inline or return a claim
token.

## Not changed

- `publish`, `enqueue-stream`, `TopicActor`, `ScheduleActor`, shared-blob reaping and claim tokens.
- Batches. A stream carries one payload. Streaming several in one call would need multipart and
  all-or-nothing semantics, and nothing needs that yet. [typed-items.md](../done/typed-items.md) covers
  raw bytes in batches for payloads held in memory.

## Alternatives considered

- **Upload with `enqueue-stream` to one queue, then fan out.** Subscriber queues aren't the
  producer's to target, and the blob wouldn't be shared.
- **gRPC streaming.** It's dropped for queues too (see [large-payload-offload.md](large-payload-offload.md), "No gRPC
  streaming"). HTTP is the streaming transport.

## Plan

One PR, test first, outside-in, as `CLAUDE.md` describes.

1. **Server:** the endpoint, plus the shared `StoreStreamAsync` variant.
2. **SDKs:** `publishStream` in all five.
3. **Docs:** [API_REFERENCE.md](../../docs/API_REFERENCE.md) (Topics and Large Payloads) and the
   `CLAUDE.md` Domain Knowledge (large payloads).

## Tests (TDD order)

1. **Integration.**
   - A 10 MiB `application/pdf` published by stream to a topic with two subscribers reaches both.
     Each fetch returns the exact bytes and content type, and one blob is shared.
   - Settling one copy leaves the other readable.
   - A future `deliver-at` is scheduled, and delivered once due.
   - Over the cap gets 413, with no blob left. A `session-id` header gets 400.
   - A small body stays inline.
2. **Controller.**
   - Headers are validated and the expiry is stamped once.
   - An upload failure maps to 503 (`UNAVAILABLE`), as on `enqueue-stream`, and a full store to 507.
3. **PayloadStore.** The shared stream variant writes under `topic:{topicId}` with `Shared` set.
4. **SDKs.** `publishStream` round-trips in each SDK.
