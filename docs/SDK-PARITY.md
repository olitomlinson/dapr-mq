# SDK Parity

Which server features each of the five SDKs (.NET, Go, Python, TypeScript, Java) exposes. Last checked
2026-12-24, against `main` plus `POST /topic/{topicId}/publish-stream` (#167).

Update this table in the same PR that adds a feature to an SDK or to the server.

## Gaps between SDKs

The SDKs differ only on topics.

| Feature | Server route | .NET | Go | Python | TS | Java |
|---|---|---|---|---|---|---|
| Publish | `POST /topic/{id}/publish` | ✗ | ✓ | ✗ | ✗ | ✗ |
| Publish stream | `POST /topic/{id}/publish-stream` | ✗ | ✓ | ✗ | ✗ | ✗ |
| Subscribe | `POST /topic/{id}/subscribers/{subscriberId}` | ✗ | ✓ | ✗ | ✗ | ✗ |
| Subscriber queue id helper | (`{topicId}-sub-{subscriberId}`) | ✗ | ✓ | ✗ | ✗ | ✗ |
| Unsubscribe | `DELETE /topic/{id}/subscribers/{subscriberId}` | ✗ | ✗ | ✗ | ✗ | ✗ |
| List subscribers | `GET /topic/{id}/subscribers` | ✗ | ✗ | ✗ | ✗ | ✗ |
| Publish status | `GET /topic/{id}/publish/{publishId}` | ✗ | ✗ | ✗ | ✗ | ✗ |
| Circuit breaker status | `GET /topic/{id}/subscribers/{subscriberId}/circuit-breaker` | ✗ | ✗ | ✗ | ✗ | ✗ |
| Circuit breaker reset | `POST /topic/{id}/subscribers/{subscriberId}/reset-circuit-breaker` | ✗ | ✗ | ✗ | ✗ | ✗ |
| Cancel a scheduled publish | `DELETE /topic/{id}/scheduled/{scheduleId}` | ✗ | ✗ | ✗ | ✗ | ✗ |

Go's `CancelScheduled` covers queues only.

## The same in all five

- **Queue calls:** enqueue, enqueue stream, dequeue locked, dequeue stream, acknowledge, acknowledge
  batch, nack, extend lock, dead-letter, cancel scheduled (queues).
- **Sessions:** accept, renew lease, release.
- **gRPC streams:** `Consume` and `ConsumeSession`.
- **Large payloads:** open object (`GET /object/{token}`) and open payload (inline JSON or claim token).
- **Consumers:** queue consumer and session queue consumer, with strict order, the retriable-error
  rate limit, and the nack, dead-letter and abandon-session failure actions.
- **Readiness:** wait for ready.
- **Options and item fields:** allow competing consumers, automatic idempotency keys, lease id,
  application properties, delivery count, expiry.

## On the server but in no SDK

| Feature | Server route | Why |
|---|---|---|
| Dequeue without a lock | `POST /queue/{id}/dequeue` with `daprmq-require-ack: false` | Every SDK dequeues under a lock, `dequeueStream` included. An unlocked dequeue loses the item if the consumer fails. |
| HTTP sink register and unregister | `POST /queue/{id}/sink/http/register`, `.../unregister` | Push delivery is set up by operators, not by application code. |
| Admin and console reads, queue depth, scaling registry | `/internal/admin/...`, `/internal/queue-depth`, `/internal/scaling/registrations` | For the console and the operator, not applications. |
| Health, test unload | `/health`, `POST /queue/{id}/test-unsafe-unload` | Infrastructure and tests only. |
