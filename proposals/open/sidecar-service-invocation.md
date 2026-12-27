# SDKs calling the gateway through the client's own Dapr sidecar (opt-in)

**Status:** proposed (2026-12-20). Not yet implemented. Related:
[client-sidecar-blob-reads.md](client-sidecar-blob-reads.md), which this makes easier to adopt.

## Context

Every SDK talks to the gateway directly today. Unary operations go over REST (`HttpBaseAddress`), and
the `Consume`/`ConsumeSession` streams and `grpc.health.v1.Health` go over gRPC (`GrpcAddress`). No
sidecar sits on the client side. That stays the default: we can't assume that people who use DaprMQ
use Dapr for the rest of their system.

Clients that do run Dapr could go through their own sidecar instead (`localhost:3500` and
`localhost:50001`), using Dapr service invocation. They would get:

- mTLS between the client's sidecar and the gateway's sidecar;
- Dapr access-control policies on the gateway, by caller app-id;
- trace propagation from the client's spans through the gateway to the actors;
- name resolution without a Kubernetes Service or ingress for the gateway.

**The constraint:** a Dapr app has one app channel, either HTTP or gRPC.

- HTTP service invocation of a gRPC-channel app goes through `AppCallback.OnInvoke`, not to
  Kestrel's REST routes.
- gRPC proxying only works if the target uses `app-protocol: grpc`.

The gateway serves both REST and gRPC, so one app-id can't carry both. We need two gateway app-ids,
and the SDK sends each call to the right one.

## Proposal

**A deployment can run its gateways as two Dapr apps, one per protocol, and an SDK can be configured
to reach them through its local sidecar.** It's off by default on both sides. Direct mode doesn't
change.

### Server: no code change

The gateway already listens on both ports whatever its app channel: REST on 8080 (HTTP/1.1) and gRPC
on 8081 (h2c). Gateways run with `REGISTER_ACTORS=false`, so they host no actors and their app
channel carries only the invocations below. The two gateways are the same image with different Dapr
annotations:

| Deployment | `dapr.io/app-id` | `app-protocol` | `app-port` | Serves through Dapr |
|---|---|---|---|---|
| `-gateway-http` | `{release}-daprmq-gateway-http` | `http` | 8080 | every REST operation, including `enqueue-stream`, `dequeue-stream` and `GET /object/{token}` |
| `-gateway-grpc` | `{release}-daprmq-gateway-grpc` | `grpc` | 8081 | `Consume`, `ConsumeSession`, `Health/Check` and `Health/Watch` |

Workers, actors, and calls from a gateway's sidecar to the workers are unchanged.

### Helm

- **New value:** `gateway.serviceInvocation.enabled`, default `false`.
  - Off: the single gateway as today, with `dapr.protocol` choosing its channel.
  - On: the chart renders the two deployments above instead of the single one. Each has its own
    replica count (`gateway.serviceInvocation.http.replicaCount` and
    `gateway.serviceInvocation.grpc.replicaCount`). Every other `gateway.*` value applies to both.
- **One Service for both:** both deployments keep the `component: gateway` label, so the existing
  `-gateway` Service selects every gateway pod. Direct clients keep working against either
  deployment, and one install serves both kinds of client at once.
- **One pod template:** move the gateway pod template into a `_helpers.tpl` define that each
  deployment calls, so the env list exists once. Files: `helm/templates/deployment-gateway.yaml`,
  `helm/templates/_helpers.tpl`, `helm/values.yaml`.
- **NOTES and README** cover:
  - the two app-ids to give the SDK;
  - the client's own sidecar needs `dapr.io/max-body-size: 16Mi`, because the limit applies on both
    sides of an invocation;
  - a client in another namespace uses `{appId}.{namespace}`;
  - optionally, `accessControl` in the gateway's Dapr Configuration, to allow only listed client
    app-ids.

### SDK

A second way to build the client options, next to the direct one, in all five SDKs. .NET is shown
below. Go uses a functional option, and TypeScript, Python and Java use their options objects. The
behaviour is specified once in `sdks/testing`.

```csharp
var options = DaprMQClientOptions.ViaDaprSidecar(
    httpAppId: "daprmq-daprmq-gateway-http",
    grpcAppId: "daprmq-daprmq-gateway-grpc");
```

- **Sidecar address:** from the standard Dapr environment variables.
  - HTTP: `DAPR_HTTP_ENDPOINT`, else `http://localhost:${DAPR_HTTP_PORT:-3500}`.
  - gRPC: `DAPR_GRPC_ENDPOINT`, else `localhost:${DAPR_GRPC_PORT:-50001}`.
  - When `DAPR_API_TOKEN` is set, it's sent as `dapr-api-token` on every call.
- **REST:** the base address is the sidecar, and every request carries a
  `dapr-app-id: <httpAppId>` header. Paths, bodies and DaprMQ's own headers (`daprmq-retry-timeout`,
  `daprmq-timeout`, `LeaseId`, idempotency keys) don't change, because Dapr forwards the path and
  headers to the app as they are.
- **gRPC:** the channel goes to the sidecar, with an interceptor that adds
  `dapr-app-id: <grpcAppId>` metadata to every unary and streaming call (Dapr gRPC proxying). The
  receive limit is the same as in direct mode.
- **No Dapr SDK dependency:** sidecar mode is only an address and two headers. Callers who build
  their own `HttpClient` and `GrpcChannel` (the existing DI constructors) can still wire it up
  themselves.

Files, for example: `sdks/dotnet/src/DaprMQ.Client/Models.cs`,
`sdks/dotnet/src/DaprMQ.Client/DaprMQClient.cs`, `sdks/go/client.go`,
`sdks/typescript/src/client.ts`, `sdks/java/src/main/java/com/daprmq/client/DaprMQClient.java`, and
the Python client.

### Failure classification in sidecar mode

This is most of the work. Sidecar mode adds a hop between the SDK and the gateway, and that hop
fails in its own ways. The rules in [readiness-and-retries.md](../done/readiness-and-retries.md),
section 4, still hold. What changes is how the SDK recognises each case:

| What the SDK sees | Who produced it | Class |
|---|---|---|
| Connection refused on the local sidecar's port | the client's sidecar isn't up | not delivered: retried, as today |
| DaprMQ's error body or a `daprmq-delivery` header (`503`, `504`, `4xx`) | the gateway, passed through by Dapr | as today |
| HTTP `500` with Dapr's `{"errorCode":"ERR_DIRECT_INVOKE", …}` body, or gRPC `UNAVAILABLE` without `daprmq-delivery` | a sidecar | settled by phase 0: not delivered when daprd shows it couldn't resolve or connect to a gateway, unknown otherwise |
| A `Consume` or `ConsumeSession` stream drops | either sidecar | reconnect, as today. Unsettled locks expire as today |

When the SDK can't tell, it treats the outcome as **unknown**: it never retries a non-idempotent
call automatically. A gateway rollout is the case to test, because a retry lands on a different pod.
Dapr's built-in service-invocation retries, which run between sidecars before the call is delivered,
should hide most of it.

## Open questions (settled by phase 0)

1. **What daprd returns for each failure:** no gateway instance, a gateway restarting, a gateway
   killed mid-call, and a gateway that times out. Use the "Phase 0 findings" matrix in
   readiness-and-retries as the template.
2. **1 GiB `enqueue-stream` and `dequeue-stream` through two sidecars:** does HTTP invocation stream
   the body or buffer it, and does `max-body-size` cap it? **Answered for `GET /object` and
   `enqueue-stream`** by the [spike of 2026-12-26](#spike-findings-2026-12-26): responses stream;
   request bodies stream only when sent chunked, and never past the client sidecar's
   `max-body-size`. `dequeue-stream` wasn't tested.
3. **Long-lived bidirectional streams through gRPC proxying:** do keepalives, deadlines
   (`grpc-timeout`) and `Health/Watch` pass through, and does the SDK see a closed stream as closed?
4. **Header pass-through,** including `Retry-After` on `503`.

## Spike findings (2026-12-26)

A copy of the components-contrib certification stack: DaprMQ `0.0.0-alpha.11` with its daprd 1.19.1
(`max-body-size 16Mi`, HTTP app channel), and a second daprd with no app as the client, on the same
Docker network (mDNS name resolution). Memory is the peak `docker stats` reading of each sidecar
during the transfer.

**Responses stream.** `GET /v1.0/invoke/daprmq-api/method/object/{token}` through the client sidecar,
which kept the default `max-body-size` of `4Mi`:

| Payload | Reader | Result | First byte | Total | Memory growth (gateway / client sidecar) |
|---|---|---|---|---|---|
| 100 MiB | full speed | 200, sha matches | 13 ms | 0.49 s | too short to sample |
| 100 MiB | 10 MB/s | 200, sha matches | 11 ms | 10.0 s | +3 / +5 MiB |
| 1 GiB | 50 MB/s | 200, sha matches | 13 ms | 20.5 s | +5 / +4 MiB |
| 1 GiB | full speed | 200, sha matches | 15 ms | 4.9 s (direct call: 4.6 s) | +9 / +3 MiB |

- `max-body-size` doesn't apply to response bodies on either sidecar.
- A slow reader holds the transfer back without either sidecar buffering it.
- The gateway's `Content-Type`, chunked transfer and `400` for a bad token pass through unchanged.
  `404`, `410` and `503` with `Retry-After` weren't tested.

**Request bodies stream only when chunked, and are capped by the client sidecar.**
`POST .../method/queue/{id}/enqueue-stream` through the client sidecar:

| Upload | Client `max-body-size` | Result | Client sidecar memory |
|---|---|---|---|
| 100 MiB, `Content-Length` | `4Mi` | `500 ERR_DIRECT_INVOKE ... stream too large` | n/a |
| 512 MiB, chunked | `4Mi` | `500 ERR_DIRECT_INVOKE ... stream too large` | n/a |
| 512 MiB, `Content-Length` | `2Gi` | 200, stored intact | 39 MiB to 1.12 GiB (buffered) |
| 512 MiB, chunked | `2Gi` | 200, stored intact | 54 to 72 MiB (streamed) |

Both come from daprd 1.19.1's HTTP API:

- **The cap:** `MaxBodySizeMiddleware` (`pkg/api/http/middlewares.go`) wraps every request body in a
  `max-body-size` limit, except on endpoints with `SkipRequestBodySizeLimit`. Only the Binary Store's
  upload routes have it; `/v1.0/invoke` doesn't. The gateway sidecar's own limit doesn't apply to an
  invocation it receives.
- **The buffering:** `pkg/api/http/directmessaging.go` marks a request as streaming only when it has no
  `Content-Length` (dapr #9627). Any other request to an app with no resiliency policy gets
  `WithReplay(true)` in `invokeWithRetry`, which buffers the whole body for the built-in retries.
  A streaming request gets no retries: daprd makes a failed one permanent.

**What it means for this proposal:**

- `dequeue-stream` and `GET /object/{token}` can go through sidecar mode, provided `dequeue-stream`
  behaves like `GET /object` (to confirm in phase 0).
- `enqueue-stream` can, if the SDK sends it chunked (no `Content-Length`) and the client sidecar's
  `max-body-size` covers the largest payload, for example `1Gi` to match `blobStore.objectMaxBytes`.
  The SDK must also accept that daprd won't retry it, and refuse a payload over the client sidecar's
  limit with a clear error rather than daprd's `500`. Sent with a `Content-Length`, the whole body is
  held in the client sidecar.
- The pub/sub component docs (dapr/docs #5382) already tell claim-token consumers to fetch with service
  invocation, on the strength of this spike.

Questions 1, 3 and 4 are still open.

## Phases

One PR each. Tests first: show the integration tests failing before changing behaviour.

0. **Spike.** Add a sidecar-mode topology to the integration stack
   (`server/tests/DaprMQ.IntegrationTests/Infrastructure/DaprTopology.cs` and
   `DaprTestEnvironment.cs`). It has a `gateway-http` and a `gateway-grpc` container, each with its
   own daprd, plus a "client" daprd that the tests call through. Answer the open questions and add
   the findings to this proposal.
1. **Helm:** `gateway.serviceInvocation`, the shared pod template, and a Helm test that invokes both
   app-ids from a test pod with a sidecar.
2. **.NET SDK:** `ViaDaprSidecar` and the classification above. Write the shared spec in
   `sdks/testing` (`INTEGRATION_TESTS.md`, `RETRIES_AND_READINESS.md`) so the other SDKs follow it.
3. **Go, TypeScript, Python and Java SDKs:** one PR each. Start after large-payload phase 5 lands in
   those SDKs, because it changes the same client constructors.
4. **Docs:** `docs/CLIENT_SDK.md`, `docs/TIMEOUTS_AND_RETRIES.md`, `docs/ARCHITECTURE.md` and the
   Helm README.

## Verification

- **Every SDK, both modes:** each SDK's integration suite runs a second time in sidecar mode. The
  tests are the same, and the client is built with `ViaDaprSidecar` against the client daprd. Every
  operation must pass in both modes, including `Consume`, `ConsumeSession`, `WaitForReady` and the
  1 GiB stream.
- **Failures:** in sidecar mode, stop the `gateway-http` container during an enqueue, and the
  `gateway-grpc` container during a `Consume`. Assert the outcome phase 0 settled on: retried,
  `DaprMQUnavailableException` or `DeliveryUnknownException`.
- **Kubernetes:** `./kind-create.sh`, `./k8s-base-deploy.sh` and `./daprmq-deploy.sh` with
  `gateway.serviceInvocation.enabled=true`, then `helm test`. Roll the gateways while a client with
  a sidecar is under load: no acknowledged message is lost.

## Out of scope

- **Server changes:** none are needed. If phase 0 finds one is (for example a header Dapr drops),
  it gets its own phase here.
- **Actor calls from clients:** clients never invoke actors directly, even with a sidecar. The
  gateway stays the only API.
- **Direct blob reads:** covered by [client-sidecar-blob-reads.md](client-sidecar-blob-reads.md).
