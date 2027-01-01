# SDK Integration Test Matrix

Source of truth for the integration scenarios every DaprMQ client SDK must implement against a real server (ApiServer + Dapr sidecar). Unit tests with fakes/mocks do **not** count here.

**Rules**
- Every scenario has a stable ID (`Q-01`, `S-03`…). Name the SDK test after it, e.g. `Q01_Enqueue_Dequeue_Ack_RoundTrips`, so IDs are greppable.
- Each test uses a fresh, unique queue ID. Tests must not depend on each other or on ordering.
- Tick a box only when the test exists **and** passes in CI/locally. Adding a scenario here means adding an unticked row for every SDK.
- Scenarios test the **SDK surface** (typed results, exception mapping, consumer behaviour), not raw HTTP contracts — those are covered by [server/tests/DaprMQ.IntegrationTests](../../server/tests/DaprMQ.IntegrationTests/).
- Error names below are language-neutral; map to each SDK's exception/error type (`LockNotFound`, `LockExpired`, `Validation`, `SessionLocked`, …).

**Test environment strategy (all SDKs): Testcontainers, never docker compose.** Each SDK's integration suite starts its own throwaway stack on a private Docker network with dynamic host ports, so it runs identically on a laptop and on a GitHub Actions runner with no pre-existing server. The stack mirrors the .NET fixture ([DaprTestEnvironment.cs](../../server/tests/DaprMQ.IntegrationTests/Infrastructure/DaprTestEnvironment.cs)):

| Container | Image | Network alias | Notes |
|---|---|---|---|
| Postgres | `mirror.gcr.io/library/postgres:16.2-alpine` | `postgres-db` | db `actor_state`, user `postgres`, password `test_password` |
| Dapr placement | `ghcr.io/dapr/dapr:1.19.1` | `dapr-placement` | `./placement -port 50005` |
| Dapr scheduler | `ghcr.io/dapr/dapr:1.19.1` | `dapr-scheduler` | `./scheduler --port 50006 --etcd-data-dir <mounted dir>` |
| API server | `daprmq-api:test` (override `DAPRMQ_API_IMAGE`) | `api-server` | expose 5000 (REST) + 5001 (gRPC); `REGISTER_ACTORS=true`, `DAPR_HTTP_ENDPOINT=http://dapr-sidecar:3500`, `DAPR_GRPC_ENDPOINT=http://dapr-sidecar:50001` |
| daprd sidecar | `ghcr.io/dapr/daprd:1.19.1` | `dapr-sidecar` | mounts [dapr-components](../../server/tests/DaprMQ.IntegrationTests/dapr-components) at `/tmp/dapr-components` |

No image comes from Docker Hub: CI runners share its anonymous pull limit, which a PR's dozen
parallel jobs used to exhaust. Dapr is pulled from `ghcr.io/dapr`, and Postgres, nginx and the
server's WireMock from `mirror.gcr.io` (Google's Docker Hub mirror). Postgres and nginx used to come
from `public.ecr.aws/docker/library`, until its anonymous data limit ("toomanyrequests: Data limit
exceeded") started failing whole CI runs; the mirror serves the same digests. CI also sets
`TESTCONTAINERS_RYUK_DISABLED=true`, since Testcontainers' own reaper image only lives on Docker Hub
(runners are thrown away after each job, so nothing needs reaping). Those registries throttle bursts
of anonymous pulls, so CI pulls the images one at a time before the tests start
([load-api-image](actions/load-api-image/action.yml)); add any new stack image there too.

**Topology.** The table is the *combined* stack: one API server serves the API and hosts the actors. Production (Helm) is *split*: gateways (`REGISTER_ACTORS=false`) in front of workers (`ENABLE_API=false`). The .NET fixture ([DaprTestEnvironment.cs](../../server/tests/DaprMQ.IntegrationTests/Infrastructure/DaprTestEnvironment.cs)) runs either way: `DAPRMQ_TEST_TOPOLOGY=split` puts a gateway (app-id `daprmq-gateway`) in front of a worker (app-id `daprmq-api`), and CI runs the server suite both ways. The other SDK fixtures stay combined: they test the client surface, which doesn't depend on the server layout.

Readiness: wait for `GET /health/operations` to return 200 (queue operations can be served), or call the SDK's `WaitForReady()` (gRPC health service `daprmq.DaprMQ.operations`), rather than fixed sleeps. Don't send a probe enqueue: it writes a queue to the state store on every run. (The .NET fixture polls each replica's own `/health/ready`.) R-02/R-03 need a split gateway/worker stack, which only the .NET fixture builds; the retry logic itself is covered by each SDK's unit tests. Start the stack once per test session and use a unique queue ID per test. The API image is a prerequisite, built by `./build-and-test.sh --skip-tests` from the repo root (CI must run that step first). Skip (don't fail) when the Docker daemon is unavailable; fail when the image is missing.

**CI:** [.github/workflows/sdk-integration-tests.yml](../../.github/workflows/sdk-integration-tests.yml) builds the API image once and each SDK job loads it via the shared composite action [actions/load-api-image](actions/load-api-image/action.yml). Add a job there when an SDK gains integration tests.

**Running**
- .NET: `dotnet test` in `sdks/dotnet/tests/DaprMQ.Client.IntegrationTests` (Testcontainers for .NET).
- Python: `pytest tests/integration` in `sdks/python` (`testcontainers` package; fixture in `tests/integration/conftest.py`).
- TypeScript: `npm run test:integration` in `sdks/typescript` (`testcontainers` package; fixture in `tests/integration/daprmqServer.ts`, needs Node ≥ 22 with testcontainers 12 / ≥ 18 with the pinned 10.x).
- Go: `go test ./...` in `sdks/go/integration` (Testcontainers for Go; fixture in `main_test.go`). It is its own module, so the SDK doesn't depend on Testcontainers; `go test ./...` in `sdks/go` runs only the unit tests.
- Java: `mvn verify` in `sdks/java` (Testcontainers for Java; fixture in `src/test/java/com/daprmq/client/integration/DaprMQServer.java`). Integration tests are named `*IT` and run under failsafe; `mvn test` runs only the unit tests.

## Coverage matrix

Legend: ✅ implemented and passing · ⬜ not yet · 🚫 permanently out of scope (see notes)

| ID | Capability | .NET | Python | TypeScript | Java | Go |
|---|---|:-:|:-:|:-:|:-:|:-:|
| **Queue basics** | | | | | | |
| Q-01 | Enqueue → DequeueLocked → Ack round trip | ✅ | ⬜ | ⬜ | ⬜ | ✅ |
| Q-02 | FIFO order preserved within a priority | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| Q-03 | Priority ordering (0 before 1+, lower first) | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| Q-04 | Bulk enqueue (many items, one call) | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| Q-05 | Bulk dequeue (`count` > 1) returns up to N items, in order | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| Q-06 | Dequeue on empty queue returns null/none (no error) | ✅ | ⬜ | ⬜ | ⬜ | ✅ |
| Q-07 | Arbitrary JSON payloads round-trip intact (nested, unicode, null fields) | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| Q-08 | Invalid enqueue input surfaces `Validation` error (bad priority, empty batch, >10000 items) | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| **Idempotency** | | | | | | |
| I-01 | Duplicate `idempotencyKey` is skipped; `ItemsDeduplicated` reported | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| I-02 | Same key on different queues does not dedupe | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| I-03 | Over-length / control-character key surfaces `Validation` error | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| **Locks** | | | | | | |
| L-01 | Locked items are not redelivered to a second dequeue | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| L-02 | Lock expiry makes item available again | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| L-03 | Ack after lock expiry raises `LockNotFound` (see notes) | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| L-04 | Ack with unknown lock ID raises `LockNotFound` | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| L-05 | Double ack raises `LockNotFound` | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| L-06 | `ExtendLock` prolongs the lock past its original TTL | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| L-07 | `ExtendLock` on expired/unknown lock raises the matching error | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| L-08 | Redelivery after expiry preserves the item's original FIFO position | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| **Dead-letter** | | | | | | |
| D-01 | `DeadLetter` removes item from source queue and it appears on `{queueId}-deadletter` | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| D-02 | `DeadLetter` with unknown/expired lock raises the matching error | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| **Nack** | | | | | | |
| N-01 | `Nack` returns the item to its original position; it is redelivered ahead of later items with `DeliveryCount` incremented | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| N-02 | `Nack` past the max delivery count dead-letters the item (`DeadLettered`, appears on `{queueId}-deadletter`) | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| **Message expiry** ([message-expiry.md](../../proposals/done/message-expiry.md); the test stack sets `DAPRMQ_MIN_EXPIRY_TTL_SECONDS` to 1) | | | | | | |
| E-01 | An item enqueued with `expiryTtlSeconds` 1 is not delivered once it has expired (dequeue returns null/none) | ✅ | ✅ | ✅ | ✅ | ✅ |
| E-02 | Dequeued and consumed items carry `expiryAt` and `expiryTtlSeconds` | ✅ | ✅ | ✅ | ✅ | ✅ |
| E-03 | A dead-lettered item carries the dead-letter `expiryTtlSeconds` and the producer's `originalExpiryTtlSeconds` | ✅ | ✅ | ✅ | ✅ | ✅ |
| **Scheduled delivery** ([scheduled-delivery.md](../../proposals/done/scheduled-delivery.md)) | | | | | | |
| SD-01 | An item enqueued with a `deliverAt` a few seconds ahead is not delivered before it (dequeue returns null/none) and is delivered after it; the enqueue result carries one schedule id | ✅ | ✅ | ✅ | ✅ | ✅ |
| SD-02 | Cancelling a scheduled item succeeds, cancelling it again raises `ScheduleNotFound`, and the item is never delivered | ✅ | ✅ | ✅ | ✅ | ✅ |
| **Application properties** ([pubsub-application-properties.md](../../proposals/done/pubsub-application-properties.md)) | | | | | | |
| AP-01 | An item enqueued with application properties (one non-ASCII value) delivers them on `DequeueLocked` and `Consume`; an item without any delivers an empty map | ✅ | ✅ | ✅ | ✅ | ✅ |
| AP-02 | Properties round-trip through `EnqueueStream` and `DequeueStream` | ✅ | ✅ | ✅ | ✅ | ✅ |
| AP-03 | An invalid key (e.g. containing a space) surfaces a `Validation` error | ✅ | ✅ | ✅ | ✅ | ✅ |
| **Typed items** ([typed-items.md](../../proposals/done/typed-items.md)) | | | | | | |
| T-01 | A JSON item, a `text/plain` text item and an `image/png` bytes item round-trip through `DequeueLocked`, each in the form it was sent with its content type | ✅ | ✅ | ✅ | ✅ | ✅ |
| T-02 | A bytes item arrives as bytes over `Consume`, and `OpenPayload` returns those bytes with the content type | ✅ | ✅ | ✅ | ✅ | ✅ |
| T-03 | A small `EnqueueStream` body is stored inline and delivered by `DequeueLocked` as bytes, with no claim token | ✅ | ✅ | ✅ | ✅ | ✅ |
| **Batch acknowledge** | | | | | | |
| B-01 | `AcknowledgeBatch` settles every lock from one bulk dequeue in one call; all `ACKNOWLEDGED`, nothing redelivered | ✅ | ⬜ | ⬜ | ⬜ | ✅ |
| B-02 | `AcknowledgeBatch` with an already-settled and an unknown lock reports `LOCK_NOT_FOUND` for those and still settles the rest | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| **Sessions (manual API)** | | | | | | |
| S-01 | Enqueue with `SessionId` → `AcceptSession` (targeted) → dequeue/ack yields that session's items in FIFO order | ✅ | ⬜ | ⬜ | ⬜ | ✅ |
| S-02 | `AcceptSession` with no ID claims any available session and returns its ID | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| S-03 | `AcceptSession` with no sessions available returns null/none | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| S-04 | `AcceptSession` on already-leased session raises `SessionLocked` | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| S-05 | `AcceptSession` on unknown session raises `SessionNotFound` | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| S-06 | Dequeue on leased session without / with wrong `leaseId` raises `Validation`/`InvalidLeaseId` | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| S-07 | `RenewSessionLease` extends expiry; session stays usable past original expiry | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| S-08 | Expired lease makes session reclaimable by another `AcceptSession`; old lease raises `SessionLeaseExpired` | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| S-09 | `ReleaseSession` frees immediately (no wait for expiry) | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| S-10 | `ReleaseSession` twice with same lease is idempotent; wrong lease raises error | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| S-11 | Ack / ExtendLock / DeadLetter honour `leaseId` on a session queue | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| S-12 | Two sessions keep independent FIFO order | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| **Session streaming (`ConsumeSession`)** | | | | | | |
| C-01 | Stream assigns a session, delivers items in order, Ack removes them | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| C-02 | Targeted `sessionId` stream only receives that session | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| C-03 | Delivery `DeadLetter` routes to `{queueId}-session-{sessionId}-deadletter` (see notes) | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| C-04 | `prefetchCount` bounds unacked in-flight deliveries | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| C-05 | Client disconnect/cancel releases the session immediately | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| C-06 | `sessionIdleTimeoutSeconds` ends stream (session drained) and releases session | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| C-07 | Second stream on a leased session surfaces `SessionLocked` | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| C-08 | Unacked delivery at disconnect is redelivered to the next consumer | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| C-09 | Lease lost mid-stream surfaces `SessionLost` | 🚫 | 🚫 | 🚫 | 🚫 | 🚫 |
| **Queue streaming (`Consume`)** | | | | | | |
| QS-01 | Stream delivers a plain queue's items in order with `DeliveryCount` 1, Ack removes them, and the window refills as they settle | ✅ | ✅ | ✅ | ✅ | ✅ |
| QS-02 | Nack redelivers the item on the same stream with `DeliveryCount` 2 | ✅ | ✅ | ✅ | ✅ | ✅ |
| QS-03 | The server keeps a delivered item locked past its `LockTTL` until it is settled | ✅ | ✅ | ✅ | ✅ | ✅ |
| QS-04 | Closing the stream returns unsettled items to the queue straight away, not after `LockTTL` | ✅ | ✅ | ✅ | ✅ | ✅ |
| **QueueConsumer (high-level)** | | | | | | |
| QC-01 | Handler success acks; the queue ends empty | ✅ | ✅ | ✅ | ✅ | ✅ |
| QC-02 | Handler error with `Nack` redelivers with `deliveryCount` 2; with `DeadLetter` it lands in `{queueId}-deadletter` | ✅ | ✅ | ✅ | ✅ | ✅ |
| QC-03 | `maxConcurrentHandlers` is never exceeded | ✅ | ✅ | ✅ | ✅ | ✅ |
| QC-04 | `strictOrder` handles messages in queue order, including after a nack | ✅ | ✅ | ✅ | ✅ | ✅ |
| QC-05 | `stop` drains running handlers, which ack; messages not started are back in the queue straight away (see notes) | ✅ | ✅ | ✅ | ✅ | ✅ |
| QC-06 | A stream broken mid-run reconnects, and every message is handled at least once (see notes) | ✅ | ✅ | ✅ | ✅ | ✅ |
| QC-07 | A handler that outlives lock renewal is cancelled with reason `RENEWAL_LIMIT`, and its message is redelivered with `deliveryCount` 2 | ✅ | ✅ | ✅ | ✅ | ✅ |
| QC-08 | A connection that breaks, or goes silent, under a running handler: the consumer reconnects without waiting for it, and its message is handled once and acked (see notes) | ✅ | ✅ | ✅ | ✅ | ✅ |
| QC-09 | A gateway rollout: the consumer moves to another gateway, every message is handled once with `deliveryCount` 1, and the old gateway exits without waiting out its shutdown timeout | ✅ | ✅ | ✅ | ✅ | ✅ |
| QC-10 | A consumer that stops during a gateway rollout: its running handler still acks, through the other gateway | ✅ | ✅ | ✅ | ✅ | ✅ |
| **SessionQueueConsumer (high-level)** | | | | | | |
| K-01 | Handler success auto-acks; queue ends empty | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| K-02 | Multi-session: per-session FIFO preserved and slow session doesn't stall fast one (`MaxConcurrentSessions` ≥ 2) | ✅ | ✅ | ✅ | ✅ | ✅ |
| K-03 | Handler throws + `DeadLetterMessage` → item dead-lettered, session continues | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| K-04 | Handler throws + `AbandonSession` → session released, item redelivered | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| K-05 | Handler throws + `Both` → item dead-lettered and session abandoned | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| K-06 | `TargetSessionId` (requires `MaxConcurrentSessions == 1`) only consumes that session | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| K-07 | `MaxConcurrentSessions` is never exceeded | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| K-08 | Empty queue backs off (min→max) and picks up sessions enqueued later | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| K-09 | `Stop` drains in-flight handlers within `DrainTimeout` and releases sessions | ✅ | ✅ | ✅ | ✅ | ✅ |
| K-10 | External cancellation token stops the consumer | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| K-11 | `SessionIdleTimeoutSeconds` lets the consumer move on to another session | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| K-12 | Connections broken mid-session: the consumer resumes the session, and every message is handled once, in order | ✅ | ✅ | ⬜ | ⬜ | ⬜ |
| K-13 | A connection that breaks, or goes silent, under a running handler: the handler carries on, the session stays claimed, and its message is handled once and acked | ✅ | ✅ | ⬜ | ⬜ | ⬜ |
| K-14 | A gateway rollout under a running handler: the session moves to the other gateway, in order and handled once, whether or not the consumer is also stopping | ✅ | ✅ | ⬜ | ⬜ | ⬜ |
| **Client lifecycle** | | | | | | |
| X-01 | Construct from options (HTTP + gRPC addresses) and perform a round trip | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| X-02 | Dispose/close is idempotent and cancels in-flight streams | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| X-03 | Server unreachable surfaces an error, not a hang and not a domain error (with retries: `DaprMQUnavailableException` once `RetryTimeout` runs out, see R-04) | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| R-01 | `WaitForReady()` (gRPC health `Watch`, service `daprmq.DaprMQ.operations`) returns against a running stack, and an enqueue then succeeds ([RETRIES_AND_READINESS.md](RETRIES_AND_READINESS.md)) | ✅ | ✅ | ✅ | ✅ | ✅ |
| R-02 | Split stack, every worker stopped: an enqueue with `RetryTimeout` 45 s succeeds once a worker starts 3 s later, stored once | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| R-03 | Split stack, every worker stopped, `RetryTimeout` 8 s: `DaprMQUnavailableException` in under 8 s | ✅ | ⬜ | ⬜ | ⬜ | ⬜ |
| R-04 | Server unreachable, short `RetryTimeout`: `DaprMQUnavailableException`, not a hang | ✅ | ✅ | ✅ | ✅ | ✅ |
| R-05 | `AutoIdempotencyKeys` fills in a key for each item without one, and keeps keys the caller set | ✅ | ✅ | ✅ | ✅ | ✅ |

## Out of scope (not exposed by any SDK today)

Topics/pub-sub, HTTP sink, and large-object offload are server features with no SDK surface yet. When an SDK adds them, add a section and rows here first.

## Notes

- Python, TypeScript, Java and Go cover K-02, K-09, QS-01..QS-04, QC-01..QC-10 and R-01/R-04/R-05 on Testcontainers (Go also Q-01, Q-06, B-01, S-01); the rest of their columns are empty.
- Scenarios relying on TTL expiry (L-02, L-03, S-08) should use the shortest TTL the server accepts and poll with a timeout rather than fixed sleeps. One exception, found while implementing the .NET column:
  - **C-01/C-03**, and any consumer test asserting on post-consumption queue state, must let the server apply the last Ack/DeadLetter before the stream is torn down. Those are fire-and-forget frames on the request stream, so breaking out of the loop immediately after writing one can close the call before it lands. Pairing a short `sessionIdleTimeoutSeconds` with enumerating to the stream's natural end is the reliable shape - the server only ends the stream once nothing is outstanding.

- **QC-06** breaks the stream with a local TCP proxy between the client and the server's gRPC port: the test drops every proxied connection mid-run, and the consumer reconnects through the proxy. Restarting the server container would re-map its host ports, so the client could not reach it again. The consumer reclaims its locks, so every message is handled exactly once.
- **QC-05** also checks that the messages come back while the handler is still running, with `deliveryCount` 1.
- **QC-09**, **QC-10** and **K-14** need two gateways. A local TCP proxy sends new connections to the second one before the first gets `SIGTERM`, as a Kubernetes Service does. The Go, TypeScript, Python and Java tests start an extra gateway in front of the combined API server, which takes over from it. Java allows it 20 seconds to exit rather than 10: grpc-java leaves its connection open after the last stream ends, and the gateway notices at the next keepalive ping, up to 10 seconds later.
- **QC-08** queues its second message only once the consumer has reconnected. Until the server notices a silent connection it goes on delivering to it, and such a message comes back only when its lock expires.

- Claiming a session immediately after another consumer disconnects or stops can see `SessionLocked`: the release happens as the server tears the stream down, slightly after the client-side call returns. Poll through it rather than asserting on the first attempt.

### Rows corrected against implemented behaviour

Found while implementing the .NET column; the row text above now matches what the server does, not what was originally specified.

- **Q-08** - the per-call ceiling is 10000 items (`QueueController.Enqueue`), not 1000.
- **L-03** - `Acknowledge` has no expiry branch at all; expiry is what *deletes* the lock record, so an ack that observes expiry gets `LockNotFound`. `ExtendLock` and `DeadLetter` are the operations that surface `LockExpired` (L-07, D-02), and even there it races the expiry sweep - either error is valid.
- **L-08** - redelivery preserves FIFO position on plain *and* session queues ([issue](../../docs/issues/resolved/lock-redelivery-does-not-preserve-fifo-position.md), resolved 2026-09-30). This row previously described a tail append, which is what the server did until items gained a monotonic `Sequence` and the expiry sweep started merging reclaimed items back by it. Placement is independent of how the expiries batch, so a backlog split across sweeps orders correctly too.
- **C-03** - the server dead-letters against the actor holding the item, which for a session delivery is the per-session `QueueActor`. The DLQ is therefore `{queueId}-session-{sessionId}-deadletter`, not the base queue's.

### Permanently out-of-scope rows

- **C-09** (lease lost mid-stream, [issue](../../docs/issues/wont-fix/consume-session-lease-loss-has-no-test-seam.md)) - the server emits `SessionLost` only when its own background `RenewSessionLease` fails, and it renews every `leaseSeconds/2` against a lease whose id `ConsumeSession` never exposes to the client. With no supported way to invalidate that lease from an SDK, the only lever is racing the renewal interval against expiry at `leaseSeconds = 1`, which lands either side of the boundary on sub-second timing - not a test worth having. A deterministic version would need a server-side test-only lease-revocation seam; that was weighed against the plumbing/fidelity of the alternatives and declined. Each SDK covers the `SessionLost` → exception mapping with a unit test against a fake stream instead (.NET: `DaprMQClientConsumeSessionTests.ConsumeSessionAsync_SessionLostFrame_ThrowsSessionLostException`); this row will stay 🚫 unless that decision is revisited.

### Previously blocked, now unblocked

- **K-11** (idle timeout lets the consumer move on, [issue](../../docs/issues/resolved/session-starvation-beyond-max-concurrent-sessions.md)) - was blocked on **session starvation**: the idle timeout ended the drained session's stream, but the slot re-claimed the *same* session instead of moving on, so a consumer never reached any session beyond its first `MaxConcurrentSessions`. Fixed 2026-09-30 - an untargeted `AcceptSession` now picks the least-recently-claimed directory entry (`SweepCandidate.LastClaimedAt`) rather than the first one in insertion order, so a just-serviced session goes to the back of the line. Unskipped and passing.
