# DaprMQ - Behavior Instructions

**Context:** C# Dapr actor library for FIFO queuing. Stack: C# 13, .NET 10, Dapr 1.19.0+

## Output Rules

**Be extremely concise.** No explanations unless asked. Code only by default.

**For changes:**
1. Write or modify test first in /server/tests/DaprMQ.Tests/ (no exceptions)
2. Run `dotnet test` in /server/tests/DaprMQ.Tests/ immediately after code change
3. Only minimal implementation - no extra features
4. Use file:line format for references (e.g., [QueueActor.cs:96](server/src/DaprMQ/QueueActor.cs#L96))

**For questions:** One sentence. Point to code if relevant.

## TDD Workflow (Mandatory)

**New Features (Outside-In):**
1. Integration test (HTTP contract) → make compile
2. Controller test (mocked actor) → implement
3. Actor test (mocked state) → implement
4. Run Unit tests `dotnet test` in /server/tests/DaprMQ.Tests/ - all must pass
5. **Before commit:** run integration test `./build-and-test.sh`

**Bug fixes:** Create a failing test → Fix → `dotnet test` in /server/tests/DaprMQ.Tests/

**Before commit:** run integration test `./build-and-test.sh`

## Key Architecture Rules

**Use segmented storage pattern:** 100 items per segment.

**Atomic by default:** an actor turn stages all its state changes and saves them with one `SaveStateAsync()` at the end, so the turn commits as one transaction. Helpers stage; they don't save. More than one save in a turn needs a reason: weigh it against keeping the turn atomic before deciding, and give the reason in a comment at the save.

**Error handling:** Actor results carry `ErrorCode` as a string (null on success); check it first and map it to an HTTP status in the controller ([QueueController.cs](server/src/DaprMQ.ApiServer/Controllers/QueueController.cs)) and a gRPC status in [DaprMQGrpcService.cs](server/src/DaprMQ.ApiServer/Services/DaprMQGrpcService.cs). Transport failures of the actor call itself arrive as `ActorCallException` and map via [DeliveryFailures.cs](server/src/DaprMQ.ApiServer/Services/DeliveryFailures.cs).

**In-memory state:** actors derive from [DaprMQActor](server/src/DaprMQ/DaprMQActor.cs), not `Actor`. A field that outlives a turn must be set in `OnActivateAsync` or reset in `ForgetMemory`: an actor can outlive its sidecar and come back to stale memory.

**Actor invocation:** Use `ActorMethodNames` constants, never strings ([ActorMethodNames.cs](server/src/DaprMQ.ApiServer/Constants/ActorMethodNames.cs)).

**Validation:** Controller validates format, Actor validates business logic.

**Testing:** Mock `IQueueActorInvoker` in controllers. Mock `IActorStateManager` with `Dictionary<string, object>` in actors.

## Project Layout

- Actor: [QueueActor.cs](server/src/DaprMQ/QueueActor.cs)
- Models: [Models.cs](server/src/DaprMQ.Interfaces/Models.cs), [IQueueActor.cs](server/src/DaprMQ.Interfaces/IQueueActor.cs)
- API: [QueueController.cs](server/src/DaprMQ.ApiServer/Controllers/QueueController.cs), [DaprMQGrpcService.cs](server/src/DaprMQ.ApiServer/Services/DaprMQGrpcService.cs)
- Tests: [QueueActorTests.cs](server/tests/DaprMQ.Tests/)
- Dashboard: [useQueueOperations.ts](dashboard/src/hooks/useQueueOperations.ts)
- Local k8s: `./kind-create.sh | ./k8s-base-deploy.sh | ./daprmq-deploy.sh` (see [CONTRIBUTOR_GUIDE.md](helm/CONTRIBUTOR_GUIDE.md))

## Domain Knowledge (Reference Only)

**Queue ops:** Enqueue (FIFO), Dequeue, DequeueLocked (creates lock), Acknowledge (removes lock), AcknowledgeBatch (up to 1000 locks, per-lock outcomes, always 200 when valid), Nack (returns item to its original position, +1 DeliveryCount, DLQ past max), ExtendLock

**Priority:** 0=fast lane, 1+=normal. Lower first.

**Locks:** A locked item moves out of the queue into `{lockId}-lock` (`LockCount` tracks them). Enables DLQ routing (`{id}-deadletter`), lock extension, FIFO preservation. Default mode blocks further locked dequeues (423) while `LockCount > 0`; `AllowCompetingConsumers` lets each caller hold its own locks (all 5 SDKs expose it). `MaxConcurrency` caps total in-flight locks - set only via HTTP sink config, not a public dequeue parameter.
An expired lock's item returns to the position it was taken from, not the tail: every item carries a monotonic
`Sequence` stamped at enqueue, and the expiry sweep merges reclaimed items back into the head segment by it.

**Error codes:** strings on the result models ([Models.cs](server/src/DaprMQ.Interfaces/Models.cs)), e.g. `LOCK_NOT_FOUND`, `LOCK_EXPIRED`, `INVALID_LOCK_ID`, `VALIDATION_ERROR`, `SESSION_LEASE_EXPIRED`, `SESSION_LOCKED`, `SESSION_NOT_FOUND`, `DEADLETTER_NOT_ALLOWED`. An empty or locked queue is a result flag (`IsEmpty`, `Locked`, `ExpiredMore`), not a code. Delivery failures add `UNAVAILABLE` (not performed) and `DELIVERY_UNKNOWN` (may have been) - see [readiness-and-retries.md](proposals/done/readiness-and-retries.md).

**HTTP mappings:** Empty→204, Locked→423, LOCK_EXPIRED/SESSION_LEASE_EXPIRED→410, LOCK_NOT_FOUND→404, validation→400, UNAVAILABLE→503 (+Retry-After), DELIVERY_UNKNOWN→504, other failures→500

**State keys:** `metadata` (one blob per actor), `queue_{priority}_seg_{segmentNum}`, `{lockId}-lock`, `idem_{key}`, plus the lock index: `locks_exp_{bucket}` on a plain queue, `locks_session` on a session actor

**Lock expiry:** no reminder or timer. Locks are swept lazily at the top of Dequeue/DequeueLocked/SetSessionLease and on activation, using the index to find them. Plain queues expire per-item TTL and restore the item to its original position (by `Sequence`); session actors hold locks for the life of the lease and bulk-restore to the *front* when it lapses. `DeliveryCount` increments per expiry, and past `MaxDeliveryCount` the item is dead-lettered.

**Message expiry:** every message expires ([message-expiry.md](proposals/done/message-expiry.md)). The API server stamps `ExpiryAt`/`ExpiryTtlSeconds` once (default 1 year, min `DAPRMQ_MIN_EXPIRY_TTL_SECONDS`, max 10 years); actors never compute them. Expired items are removed lazily when a dequeue reaches them (at most `ExpirySweepBatchSize` per turn, then `ExpiredMore`, which callers retry), or dropped instead of restored on nack/lapse; a locked item can still be settled. Dead-lettering resets the expiry to the dead-letter period and keeps `OriginalExpiryTtlSeconds`. A `-deadletter` queue never dead-letters. Every expiry field name contains "expiry", never `TtlSeconds`/`ExpiresAt` (those are lock fields).

**Scheduled delivery:** `deliverAt` on enqueue/publish items ([design](docs/design/scheduled-delivery.md)). A request with any future `deliverAt` goes whole to a `ScheduleActor` (`queue:{targetActorId}` or `topic:{topicId}`, one per target), which enqueues it on the target via the normal path once due; `QueueActor` never sees it before. State: `sched_hours`, `sched_hour_{h}`, `sched_{second}_seg_{n}`; one periodic reminder `schedule-due`. Cancel (`DELETE .../scheduled/{scheduleId}`, `SCHEDULE_NOT_FOUND`→404) leaves a tombstone. Expiry counts from `deliverAt`.

**Typed items:** ([proposal](proposals/done/typed-items.md)) An item's payload is text (`payload`) or bytes (`payloadBase64` over HTTP, `payload_raw` over gRPC), exactly one and non-empty, plus `contentType` (default application/json, ≤255 chars); the server never parses it. Stored items keep `Payload` or `PayloadBase64` and `ContentType` under short JSON names.

**Large payloads:** ([proposal](proposals/done/large-payload-offload.md)) Storage rule: the API server keeps a payload whose stored size is at most `DAPRMQ_INLINE_MAX_BYTES` (64 KiB) inline (a small stream inline as base64), and uploads the raw bytes of anything else to the Dapr Binary Store before the actor call, setting `Blob` (`BlobRef(Key, Size, IsText, Shared)`) instead of an inline payload. Only the API server sets `Blob`, and every item move carries it. Delivery rule, by the consumer's call: `dequeue-stream` returns the bytes; buffered calls (dequeue, `Consume`, `ConsumeSession`, sinks) return a payload up to `DAPRMQ_INLINE_DELIVERY_MAX_BYTES` (4 MiB) inline in the form it was sent, otherwise no item plus a signed claim token, `payloadSize`, `contentType` and `payloadIsText` (the form it was sent in), redeemed with `GET /object/{token}` or gRPC `GetObject` (no actor call). `enqueue-stream`/`dequeue-stream` cap at `DAPRMQ_OBJECT_MAX_BYTES` (1 GiB). Deletion is scheduled at expiry + 24 h before upload and moved to `BlobReapConfig`'s delay on settlement. Topic publish uploads once under `topic_{topicId}` with `BlobRef.Shared` set: settling a copy leaves the blob, which is deleted only at expiry + 24 h. `POST /topic/{id}/publish-stream` is `enqueue-stream` for a topic (no `daprmq-session-id`; shared blob via `StoreSharedStreamAsync`); only the Go SDK has it (`PublishStream`), as only Go has topics. HTTP: 413 too large, 507 store full; on `GET /object`: 400 invalid, 410 expired, 404 missing.

**Sessions:** AcceptSession/RenewSessionLease/ReleaseSession, actor id `{queueId}-session-{sessionId}`. Lease via the `daprmq-lease-id` header on Dequeue/Ack/Nack/ExtendLock/DeadLetter. A `ConsumeSession` stream that breaks keeps its lease, and the client resumes it with the token from `SessionAssigned` (`ResumeSession`, new lease id); a stream the client closes releases it.

See [ARCHITECTURE.md](docs/ARCHITECTURE.md) and [API_REFERENCE.md](docs/API_REFERENCE.md) for details.
