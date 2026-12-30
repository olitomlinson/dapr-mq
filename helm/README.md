# DaprMQ Helm Chart

This Helm chart deploys DaprMQ, a Dapr actor-based FIFO queue system, to Kubernetes.

This document assumes a real target environment (an existing state store, a registry-hosted image, a namespace your organization already manages). Developing or testing the chart/server itself, or just want a throwaway local cluster to try things out? See [CONTRIBUTOR_GUIDE.md](CONTRIBUTOR_GUIDE.md).

## Recommended namespace and release name

**Use namespace `daprmq` and release name `daprmq`.** This guide, the [example apps](../examples/README.md), and [CONTRIBUTOR_GUIDE.md](CONTRIBUTOR_GUIDE.md) all assume these two values throughout - every command below uses them literally, not as placeholders. Following them means every command here is copy-pasteable as-is, and the example apps chart works against your install with zero `--set` flags.

Only deviate from `daprmq`/`daprmq` if you specifically need multiple installations in one cluster - running several environments (dev/staging/prod) or multiple tenants side by side. Those are real, supported scenarios, covered later in [Multiple Installations](#multiple-installations-example) and [Namespace Strategy](#namespace-strategy) - but they're deliberate exceptions to make only when you actually have that need, not the default starting point. If you do deviate, see the note at the end of [Quick Start](#quick-start) for what else you'll need to change to match.

## Prerequisites

Before installing this chart, ensure the following requirements are met:

1. **Kubernetes cluster** (v1.24+)
2. **Helm** (v3.0+)
3. **Dapr control plane** installed in cluster (v1.19.0+)
   ```bash
   dapr init -k
   ```
4. **A Dapr state store** - see below
5. **Dapr state store Component CR** deployed to cluster - see below

### Recommended: PostgreSQL via the bitnami chart

```bash
kubectl create namespace daprmq

helm repo add bitnami https://charts.bitnami.com/bitnami
helm install postgres bitnami/postgresql \
  -n daprmq \
  --set auth.postgresPassword=daprmq_secret_123 \
  --set auth.database=actor_state \
  --set primary.resources.requests.cpu=500m --set primary.resources.requests.memory=512Mi \
  --set primary.resources.limits.cpu=2 --set primary.resources.limits.memory=1Gi \
  --wait
```

Replace `daprmq_secret_123` with a real secret for anything beyond a quick trial - anyone who can read Secrets in the `daprmq` namespace can otherwise see it in plain text via `--set`. This creates a `postgres-postgresql` Service in the `daprmq` namespace, which the Component CR below points at.

**Size Postgres explicitly.** Without `primary.resources` the bitnami chart applies its `nano` preset (150m CPU, 192Mi). Every DaprMQ actor call waits on the state store, so that preset becomes DaprMQ's ceiling: in the session throughput test it held 10 consumer replicas to about a third of their throughput and was OOMKilled under load. The values above are the ones this repo's own scripts use ([postgres-values.yaml](../postgres-values.yaml)); size up from there for production. The same applies to a Postgres you already run.

Already have a Postgres, Redis, or CosmosDB instance you'd rather use? Skip this step and adjust the `connectionString`/`type` in the Component CR below to match yours instead - see [Dapr's state store docs](https://docs.dapr.io/reference/components-reference/supported-state-stores/) for other store types.

### Deploy the State Store Component

```yaml
apiVersion: dapr.io/v1alpha1
kind: Component
metadata:
  name: statestore
  namespace: daprmq  # MUST match the namespace you install DaprMQ into
spec:
  type: state.postgresql
  version: v2
  metadata:
    - name: connectionString
      value: "host=postgres-postgresql.daprmq.svc.cluster.local user=postgres password=daprmq_secret_123 port=5432 database=actor_state connect_timeout=10"
    - name: actorStateStore
      value: "true"
    - name: tablePrefix
      value: daprmq_
```

Apply the component:
```bash
kubectl apply -f statestore.yaml -n daprmq
```

**Important Notes:**
- The state store Component CR must be deployed to the **same namespace** where you install this Helm chart. Dapr Components are namespace-scoped.
- **Multiple installations**: Multiple DaprMQ instances in the same namespace can share the same state store Component. The actor runtime handles isolation using the app-id.
- You must specify the state store name when installing the chart - there is no default value.

## Installation

### Quick Start

Install a published release (chart and images come from `ghcr.io/olitomlinson`):

```bash
helm install daprmq oci://ghcr.io/olitomlinson/charts/daprmq \
  --version 0.0.0-alpha.3 \
  -n daprmq \
  --set dapr.stateStoreName=statestore
```

From a checkout, use `./helm` in place of the OCI reference. Add `--set image.registry=` to run images you
built locally (e.g. on kind or Docker Desktop).

> **Namespace Selection**: You must explicitly specify the target namespace using `-n` or `--namespace`. There is no default namespace - but see [Recommended namespace and release name](#recommended-namespace-and-release-name) above for why you should use `daprmq` unless you have a specific reason not to.

> **State Store Name**: The `dapr.stateStoreName` parameter is **required** and must match the name of your Dapr state store Component deployed in the same namespace (`statestore`, if you followed the steps above verbatim).

> **Using a different namespace or release name anyway?** The example apps chart won't find your gateway automatically - pass `--set daprmq.releaseName=<your-release-name>` and/or `--set daprmq.namespace=<your-namespace>` when installing `examples/helm`. See [examples/README.md](../examples/README.md) for the full override list.

### Custom Installation

Create a custom `values.yaml`:

```yaml
# Custom image
image:
  registry: myregistry.azurecr.io
  repository: daprmq
  tag: "0.0.0-alpha.1"

# Protocol selection
dapr:
  protocol: "http"  # or "grpc"
  stateStoreName: "my-statestore"

# Scale worker
worker:
  replicaCount: 3
  resources:
    requests:
      cpu: 500m
      memory: 512Mi

# Enable autoscaling
autoscaling:
  enabled: true
  minReplicas: 2
  maxReplicas: 10
```

Install with custom values:
```bash
helm install daprmq ./helm -n daprmq -f my-values.yaml
```

### Multiple Installations Example

You can install multiple DaprMQ instances in the same namespace, sharing a single state store:

```bash
# Example: Two DaprMQ instances in the same namespace sharing a state store

# Deploy one state store Component
kubectl apply -f statestore.yaml -n shared  # name: shared-statestore

# Install first instance
helm install daprmq-app1 ./helm \
  -n shared \
  --set dapr.stateStoreName=shared-statestore

# Install second instance (different release name, same state store)
helm install daprmq-app2 ./helm \
  -n shared \
  --set dapr.stateStoreName=shared-statestore

# Result:
# - daprmq-app1-daprmq-worker and daprmq-app1-daprmq-gateway (using shared-statestore)
# - daprmq-app2-daprmq-worker and daprmq-app2-daprmq-gateway (using shared-statestore)
# Both installations are isolated by their unique app-ids
```

## Configuration

For when to change the size, limit and capacity values, see the [tuning guide](../docs/TUNING.md).

### Global Settings

| Parameter | Description | Default |
|-----------|-------------|---------|
| `image.registry` | Container registry (`""` for local images) | `ghcr.io/olitomlinson` |
| `image.repository` | Image repository | `daprmq` |
| `image.tag` | Image tag | `latest` |
| `image.pullPolicy` | Image pull policy | `IfNotPresent` |

### Dapr Configuration

| Parameter | Description | Default |
|-----------|-------------|---------|
| `dapr.protocol` | Dapr sidecar protocol (`http` or `grpc`) | `http` |
| `dapr.logLevel` | Dapr sidecar log level | `info` |
| `dapr.maxBodySize` | Largest body the gateway and worker sidecars accept, which caps one save. See [Running without a Binary Store](#running-without-a-binary-store) | `16Mi` |
| `segmentMaxBytes` | Inline item bytes in one queue segment, which closes at this size or at 100 items | `2097152` |
| `dapr.stateStoreName` | **REQUIRED:** Name of Dapr state store Component | `""` (must be set) |
| `dapr.skipStateStoreCheck` | Skip the install-time check that `dapr.stateStoreName` is an actor state store Component in the release namespace | `false` |

**Important:** The `dapr.protocol` setting controls which protocol the **gateway** uses:
- `http`: Gateway uses REST API on port 8080 for external communication
- `grpc`: Gateway uses gRPC on port 8081 for external communication (lower latency)

**Note:**
- **Worker nodes always use HTTP (port 8080)** for Dapr communication - this is required for actor registration and invocation
- **Gateway nodes use the configured protocol** (HTTP or gRPC) - this controls how external clients communicate with the gateway
- The DaprMQ application **always exposes both ports** (8080 for HTTP, 8081 for gRPC) on all nodes
- Health checks always use port 8080 (HTTP) regardless of the protocol setting

### Running without a Binary Store

Set `blobStore.inlineMaxBytes: 0` to keep every payload in the state store. `enqueue-stream` and `dequeue-stream` still need a
Binary Store.

One request, and so one item, can then hold up to 13 MiB. That is what the Dapr sidecar accepts in one save
(`dapr.maxBodySize`, default 16Mi) less 3 MiB for what is saved with it. A larger one is refused with
`413 PAYLOAD_TOO_LARGE`; look for `Refused` in the gateway and worker logs. How much is already queued makes no
difference.

To raise the limit:

1. Work out the size you need: your largest request, plus 3 MiB. JSON with many quotes takes up to twice its size.
2. Set it for the gateway and worker together:

   ```bash
   helm upgrade <release> . --reuse-values --set dapr.maxBodySize=64Mi
   ```

   Without this chart, set the `dapr.io/max-body-size` annotation (or daprd's `--max-body-size`) and
   `DAPRMQ_DAPR_MAX_BODY_SIZE` to the same value on every gateway and worker. If the variable is higher than the sidecar's
   real limit, requests fail with `504 DELIVERY_UNKNOWN` instead of a clear `413`.
3. Allow for the memory: sidecars and workers hold a whole save at once.

Raising it doesn't raise the SDKs' 16 MiB receive limit, so an item over that can't be consumed over gRPC (`Consume`).

### Worker Configuration

| Parameter | Description | Default |
|-----------|-------------|---------|
| `worker.enabled` | Enable worker deployment | `true` |
| `worker.replicaCount` | Number of actor host replicas | `2` |
| `worker.httpPort` | HTTP REST API port (always exposed) | `8080` |
| `worker.grpcPort` | gRPC API port (always exposed) | `8081` |
| `worker.resources.requests.cpu` | CPU request | `250m` |
| `worker.resources.requests.memory` | Memory request | `256Mi` |
| `worker.resources.limits.cpu` | CPU limit | `500m` |
| `worker.resources.limits.memory` | Memory limit | `512Mi` |

### Gateway Configuration

| Parameter | Description | Default |
|-----------|-------------|---------|
| `gateway.enabled` | Enable gateway deployment | `true` |
| `gateway.replicaCount` | Number of gateway replicas | `3` |
| `gateway.httpPort` | HTTP REST API port (always exposed) | `8080` |
| `gateway.grpcPort` | gRPC API port (always exposed) | `8081` |
| `gateway.keepAlive.pingDelaySeconds` | Ping a gRPC connection that has been quiet this long (at least 1) | `10` |
| `gateway.keepAlive.pingTimeoutSeconds` | Drop it if the ping isn't answered within this (at least 1) | `10` |
| `gateway.shutdownTimeoutSeconds` | How long a terminating gateway waits for calls still running, while its `Consume` streams move to other gateways. Also sets the sidecar's shutdown delay (+5 s) and the pod's termination grace period (+15 s) | `30` |
| `gateway.resources.*` | Resource limits (same as worker) | See values.yaml |

### Autoscaling Configuration

| Parameter | Description | Default |
|-----------|-------------|---------|
| `autoscaling.enabled` | Enable HorizontalPodAutoscaler | `false` |
| `autoscaling.minReplicas` | Minimum replicas | `2` |
| `autoscaling.maxReplicas` | Maximum replicas | `10` |
| `autoscaling.targetCPUUtilizationPercentage` | Target CPU percentage | `70` |

### Operator (KEDA consumer autoscaling)

`DaprMQ.Operator` hosts a [KEDA external scaler](https://keda.sh/docs/latest/scalers/external/) so you can scale your
**consumer** Deployments on queue depth (KEDA itself must be installed separately). It runs under its own Dapr app-id and
reads depth from the workers via Dapr service invocation; see
[examples/keda/consumer-scaledobject.yaml](../examples/keda/consumer-scaledobject.yaml) and
[ARCHITECTURE.md](../docs/ARCHITECTURE.md#autoscaling-consumers-with-keda).

| Parameter | Description | Default |
|-----------|-------------|---------|
| `operator.enabled` | Deploy the operator and its `<fullname>-operator` Service (requires `worker.enabled`) | `false` |
| `operator.replicaCount` | Replicas (stateless) | `2` |
| `operator.image.repository` | Image repository | `daprmq-operator` |
| `operator.image.registry` / `.tag` | Default to `image.registry` / `image.tag` | `""` |
| `operator.grpcPort` | KEDA `scalerAddress` port | `8081` |
| `operator.depthCacheTtlMs` | Depth-read cache shared by KEDA's calls per poll | `1000` |
| `operator.streamPollIntervalMs` | `external-push` activation re-check interval | `1000` |

### Admin console

The operator can also serve a read-only admin console: queues, DLQs, topics and sinks, with message, lock and session
browsing. It has **no authentication**: anyone who can reach the `<fullname>-operator-console` Service can read message
payloads and lock ids. The Service is ClusterIP only; port-forward to it or put your own authenticating ingress in front.
See [docs/CONSOLE.md](../docs/CONSOLE.md).

```bash
helm upgrade --install daprmq ./helm --set operator.enabled=true --set console.enabled=true ...
kubectl port-forward svc/daprmq-operator-console 9100:8080   # http://localhost:9100
```

| Parameter | Description | Default |
|-----------|-------------|---------|
| `console.enabled` | Serve the console and add the `<fullname>-operator-console` Service (requires `operator.enabled`) | `false` |
| `console.cacheTtlMs` | List and detail reads are cached this long, shared by every user | `10000` |
| `console.maxWorkerCalls` | Worker calls the console may have in flight at once, per operator pod | `8` |
| `console.separateDeployment` | Run the console as its own Deployment (scaler off there), so it can never delay KEDA | `false` |
| `console.kubernetesRead` | Give the console's pods a service account with cluster-wide read access to ScaledObjects, ScaledJobs, HPAs and Jobs, so the Scaling page shows replicas, min/max and health. `false` creates no ClusterRole | `true` |
| `console.scaling.sampleIntervalSeconds` / `.historyMinutes` | Scaling page sampling, kept in memory per pod | `15` / `60` |
| `console.replicaCount` / `.resources` | For the separate Deployment | `1` |
| `console.ingress.*` | Optional ingress to the console Service. Add authentication in front of it | disabled |

## Usage

### Access the Gateway

The gateway exposes both HTTP REST and gRPC APIs simultaneously on different ports.

**HTTP REST API (port 8080):**
```bash
# Port forward to gateway HTTP port
kubectl port-forward -n <namespace> deployment/<release-name>-gateway 8080:8080

# Test enqueue operation - note "items" is a plural array, even for a single item
curl -X POST http://localhost:8080/queue/my-queue/enqueue \
  -H "Content-Type: application/json" \
  -d '{"items":[{"payload":"{\"message\":\"hello\"}","priority":1}]}'

# Test dequeue operation
curl -X POST http://localhost:8080/queue/my-queue/dequeue
```

**gRPC API (port 8081):**
```bash
# Port forward to gateway gRPC port
kubectl port-forward -n <namespace> deployment/<release-name>-gateway 8081:8081

# Test with grpcurl
grpcurl -plaintext -d '{"queue_id":"my-queue","items":[{"payload":"{\"message\":\"hello\"}","priority":1}]}' \
  localhost:8081 daprmq.DaprMQ/Enqueue
```

**Note:** Both APIs are always available regardless of the `dapr.protocol` setting. The protocol setting only affects which API Dapr uses for actor invocations.

### Run Tests

```bash
helm test daprmq -n <namespace>
```

### Verify Deployment

```bash
# Check pods (should show 2/2 containers - app + Dapr sidecar)
kubectl get pods -n <namespace>

# Check Dapr sidecar annotations
kubectl describe pod -n <namespace> -l app.kubernetes.io/component=worker

# View logs
kubectl logs -n <namespace> -l app.kubernetes.io/component=worker -c daprmq

# View Dapr sidecar logs
kubectl logs -n <namespace> -l app.kubernetes.io/component=worker -c daprd
```

## Architecture

### Components

- **Worker** (`{release-name}-daprmq-worker`): Deployment with `REGISTER_ACTORS=true`, `ENABLE_API=false`
  - Hosts the actual queue actors
  - Does not expose the REST/gRPC API - only the gateway serves external requests
  - All replicas share the same Dapr app-id (derived from release name) for actor distribution
  - Scalable via HorizontalPodAutoscaler
  - Default: 2 replicas
  - Example: Release `my-app` creates app-id `my-app-daprmq-worker`

- **Gateway** (`{release-name}-daprmq-gateway`): Deployment with `REGISTER_ACTORS=false`, `ENABLE_API=true`
  - Entry point for external requests
  - Separate Dapr app-id from worker (derived from release name)
  - Routes requests to worker via Dapr service invocation
  - Default: 1 replica
  - Example: Release `my-app` creates app-id `my-app-daprmq-gateway`

### Dapr Integration

Each pod is automatically injected with a Dapr sidecar via annotations:

```yaml
dapr.io/enabled: "true"
dapr.io/app-id: "{release-name}-daprmq-worker"  # or "{release-name}-daprmq-gateway"
dapr.io/app-port: "8080"
dapr.io/app-protocol: "http"  # or "grpc"
dapr.io/config: "{release-name}-dapr-config"
```

The Dapr sidecar injector automatically creates Kubernetes Services for each app-id, so no explicit Service manifests are needed.

## Best Practices

### Namespace Strategy

**Default recommendation:** namespace `daprmq` (see [above](#recommended-namespace-and-release-name)). The patterns below are for when you actually need multiple environments or tenants in one cluster - they're deliberate deviations from that default, not alternatives to pick from freely.

This Helm chart is namespace-agnostic and follows Kubernetes best practices:

- **No default namespace**: You must explicitly specify the namespace at install time
- **Namespace isolation**: Each installation can live in its own namespace
- **Component co-location**: Deploy the Dapr state store Component to the same namespace as the chart
- **Multiple installations**: You can install multiple instances in the same namespace or different namespaces

Example multi-environment setup (different namespaces):
```bash
# Development environment
helm install daprmq-dev ./helm \
  -n development \
  --set dapr.stateStoreName=statestore

# Staging environment
helm install daprmq-staging ./helm \
  -n staging \
  --set dapr.stateStoreName=statestore

# Production environment
helm install daprmq-prod ./helm \
  -n production \
  --set dapr.stateStoreName=statestore
```

Example multi-tenant setup (same namespace, shared state store):
```bash
# Deploy shared state store
kubectl apply -f statestore.yaml -n multi-tenant

# Tenant A
helm install tenant-a-daprmq ./helm \
  -n multi-tenant \
  --set dapr.stateStoreName=statestore

# Tenant B
helm install tenant-b-daprmq ./helm \
  -n multi-tenant \
  --set dapr.stateStoreName=statestore

# Both tenants share the state store but are isolated by app-id
```

### Release Naming

**Default recommendation:** release name `daprmq` (see [above](#recommended-namespace-and-release-name)). The rules below matter once you deviate from that - e.g. running multiple installations - since the release name propagates into the Dapr app-id and actor type.

- **Release names are unique identifiers**: Choose descriptive release names as they become part of the Dapr app-id and actor type
- **App-id format**: `{release-name}-daprmq-worker` and `{release-name}-daprmq-gateway`
- **Actor type format**: `{release-name}-daprmq-QueueActor`
- **Example**: Release name `my-app` creates:
  - App-ids: `my-app-daprmq-worker` and `my-app-daprmq-gateway`
  - Actor type: `my-app-daprmq-QueueActor`

## Upgrading

### Upgrade the Release

```bash
helm upgrade daprmq ./helm -n <namespace> -f my-values.yaml
```

### Scaling Worker

```bash
# Manual scaling
kubectl scale deployment daprmq-workers --replicas=5 -n <namespace>

# Or enable autoscaling
helm upgrade daprmq ./helm -n <namespace> --set autoscaling.enabled=true
```

## Troubleshooting

### Pods Not Starting

Check Dapr control plane:
```bash
kubectl get pods -n dapr-system
```

Verify sidecar injection:
```bash
kubectl describe pod -n <namespace> <pod-name>
```

### State Store Issues

Verify the state store Component exists:
```bash
kubectl get components -n <namespace>
```

Check connectivity to database:
```bash
kubectl logs -n <namespace> <pod-name> -c daprd
```

### Actor Distribution

Check actor placement:
```bash
# View actor activation logs
kubectl logs -n <namespace> -l app.kubernetes.io/component=worker -c daprmq | grep "Actor activated"

# Check Dapr placement service
kubectl logs -n dapr-system -l app=dapr-placement
```

### Health Check Failures

Test health endpoint directly (always on HTTP port 8080):
```bash
kubectl exec -n <namespace> <pod-name> -c daprmq -- curl http://localhost:8080/health
```

Readiness (sidecar up and connected to placement; on workers, also hosting `QueueActor`):
```bash
kubectl exec -n <namespace> <pod-name> -c daprmq -- curl http://localhost:8080/health/ready
```

**Note:** Liveness uses `/health` (the process is up) and readiness uses `/health/ready`, both on the HTTP port (8080). The same readiness check is also served on the gRPC port (8081) as the standard `grpc.health.v1.Health` service. A gateway's readiness deliberately doesn't depend on the workers, so a worker outage doesn't take every gateway out of rotation. Whether queue operations can be served is a separate signal, `/health/operations` (gRPC health service `daprmq.DaprMQ.operations`): on a gateway it reports whether any worker answers; use it for monitoring, never as a probe (see `proposals/done/readiness-and-retries.md`).

## Uninstallation

```bash
# Uninstall the release
helm uninstall daprmq -n <namespace>

# Optionally delete the namespace
kubectl delete namespace daprmq
```

## Support

- GitHub: https://github.com/olitomlinson/dapr-mq
- Issues: https://github.com/olitomlinson/dapr-mq/issues
- Dapr Docs: https://docs.dapr.io/
- Developing or testing this chart locally: [CONTRIBUTOR_GUIDE.md](CONTRIBUTOR_GUIDE.md)