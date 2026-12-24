# A `daprmq-` prefix on DaprMQ's own headers

**Status:** proposed. Split out of [pubsub-application-properties.md](../done/pubsub-application-properties.md),
where it was Phase 3.

## Context

Application properties travel on `enqueue-stream` and `dequeue-stream` as `app-property-<key>` headers
([pubsub-application-properties.md](../done/pubsub-application-properties.md#streaming)). Most of DaprMQ's own
headers have no prefix at all (`priority`, `lock-id`, …), so DaprMQ's fields and generic header names share
one namespace. A few newer headers are already prefixed: `daprmq-delivery`
([DeliveryFailures.cs](../../server/src/DaprMQ.ApiServer/Services/DeliveryFailures.cs#L16)), `daprmq-timeout` and
`daprmq-retry-timeout` ([DeliveryBudgetSources.cs](../../server/src/DaprMQ.ApiServer/Services/DeliveryBudgetSources.cs#L34)).
This proposal brings the rest in line.

## Change

DaprMQ's own headers take the prefix `daprmq-`, so they stay apart from the `app-property-` namespace. None of them
move under `app-property-`: the server turns every `app-property-*` header into a property, and DaprMQ's fields must
never end up there.

| Now | After |
|---|---|
| `priority`, `idempotency-key`, `session-id`, `deliver-at`, `expiry-ttl-seconds` | `daprmq-priority`, … |
| `require-ack`, `ttl-seconds`, `allow-competing-consumers`, `lease-id`, `count` | `daprmq-require-ack`, … |
| `lock-id`, `lock-expires-at`, `delivery-count`, `expiry-at` | `daprmq-lock-id`, … |

These are the 14 unprefixed headers that the API server reads or sets. Standard headers (`Content-Type`,
`Retry-After`, `traceparent`) don't change.

**Compatibility.** None kept: DaprMQ is pre-v1, so the old names are dropped outright, not aliased. The server and
the five SDKs move to the new names in the same release.

**Changes:**
- The controllers' `[FromHeader]` names and the `Response.Headers` they set.
- The five SDKs and the dashboard.
- [API_REFERENCE.md](../../docs/API_REFERENCE.md).

## Tests (first)

- Integration tests for each header under its new name, and a request using an old name gets the header's default
  (it is no longer read).
- The SDKs' streaming and dequeue tests use the new names.
