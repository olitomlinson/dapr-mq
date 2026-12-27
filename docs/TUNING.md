# Tuning guide

This guide covers the Helm values that control DaprMQ's limits, sizes and capacity: what each one does, and when to
change it. It is for anyone who installs and runs DaprMQ with the [Helm chart](../helm/README.md).

**The defaults suit most installations.** Change a value because you have one of the problems below, not in advance.

## Find your problem

| What you see or need | What to do | Default |
|---|---|---|
| Enqueuing items over 64 KiB (48 KiB for bytes) fails, because your installation doesn't have a Binary Store | Either deploy a Binary Store, or set [`blobStore.inlineMaxBytes`](#blobstoreinlinemaxbytes) to `0` to run without one | `65536` (64 KiB) |
| `413 PAYLOAD_TOO_LARGE` on enqueue or publish | Send smaller batches: the limit is on all the items in one call together. If you can't, set [`dapr.maxBodySize`](#daprmaxbodysize) to your largest call plus 3 MiB: `32Mi` allows 29 MiB | `16Mi` |
| Consumers get a claim token and you want the payload itself | Set [`blobStore.inlineDeliveryMaxBytes`](#blobstoreinlinedeliverymaxbytes) to the size of your largest item, up to `15728640` (15 MiB). `10485760` returns items of up to 10 MiB. Larger items always come as a token | `4194304` (4 MiB) |
| You need to stream payloads over 1 GiB to a queue or topic | Set [`blobStore.objectMaxBytes`](#blobstoreobjectmaxbytes) to your largest payload: `5368709120` allows 5 GiB | `1073741824` (1 GiB) |
| Your state store can't hold a 2 MiB value | Set [`segmentMaxBytes`](#segmentmaxbytes) to about half your store's limit: `524288` (512 KiB) for a 1 MiB limit. See [Match your state store](#match-your-state-store) | `2097152` (2 MiB) |
| Enqueuing or dequeuing single items of about 20 KB to 64 KB is slow | Lower [`segmentMaxBytes`](#segmentmaxbytes) to `1048576` (1 MiB) | `2097152` (2 MiB) |
| Dequeuing large batches of items over about 20 KB is slow, and your state store has slow round trips | Try [`segmentMaxBytes`](#segmentmaxbytes) at `4194304` (4 MiB), and measure it. It can also make this slower | `2097152` (2 MiB) |
| Pods restarted with `OOMKilled` | Double the [memory limit](#gateway-and-worker-resources) of the container that was killed: `worker.resources`, `gateway.resources`, or the sidecar's annotation | `512Mi` for workers and gateways. The chart sets none for the sidecar |
| Workers near their CPU limit, with many busy queues | Add workers: raise [`worker.replicaCount`](#replicas) from `2` to `4`, or turn on [worker autoscaling](#worker-autoscaling) | `2` workers, autoscaling `false` |
| Gateways near their CPU limit | Raise [`gateway.replicaCount`](#replicas) from `3` to `5` | `3` |
| One busy queue is slow, but the workers are not busy | No setting helps. Use batches, or [split the work](#scaling-wont-help-one-queue) across queues or sessions | None |
| The first consumer is slow to start from zero | Set [`operator.streamPollIntervalMs` and `operator.depthCacheTtlMs`](#consumer-autoscaling) to `250` | `1000` for both |
| Too few consumers run | Lower `targetValue` on your [KEDA trigger](#consumer-autoscaling). Halving it doubles the consumers | None: you set it on the trigger |

Sizes are in bytes, except `dapr.maxBodySize`. 1 MiB is `1048576`.

## How sizes work

An item is stored in one of two places:

- **Inline**, in the Dapr state store with the queue. A payload of up to 64 KiB, as stored, goes here.
- **In the Binary Store.** Anything larger goes here, and the queue keeps only a reference. This is called *offload*.

A queue keeps its inline items in groups called *segments*. Enqueuing or dequeuing an item saves its whole segment again.

Every save goes through the Dapr sidecar, which refuses anything over `dapr.maxBodySize`. Most of the size values below
exist to keep saves under that limit.

Sizes are measured as stored, which depends on how the payload was sent:

- **Text** (`payload`): each `"`, `\` and control character takes one extra byte, so JSON with many short fields can be 10
  to 20% larger than the text you send. Plain text is about the size you send.
- **Bytes** (`payloadBase64` over HTTP, `payload_raw` over gRPC, or the body of `enqueue-stream` and `publish-stream`): stored as base64, a third
  larger than the bytes. 48 KiB of bytes is stored as 64 KiB.

An item's application properties are always stored inline, even when its payload is in the Binary Store, so they count
towards every size below.

## Size values

| Value | Default | Controls |
|---|---|---|
| `dapr.maxBodySize` | `16Mi` | The largest request or save the sidecars accept |
| `segmentMaxBytes` | `2097152` (2 MiB) | How much inline data a segment holds |
| `blobStore.inlineMaxBytes` | `65536` (64 KiB) | The largest payload stored inline, as stored |
| `blobStore.inlineDeliveryMaxBytes` | `4194304` (4 MiB) | The largest payload returned directly to a consumer |
| `blobStore.objectMaxBytes` | `1073741824` (1 GiB) | The largest payload `enqueue-stream` and `publish-stream` accept |

`dapr.maxBodySize` takes a Kubernetes size, such as `64Mi`. The others are plain numbers of bytes.

### `dapr.maxBodySize`

This sets how much inline data one enqueue or publish call can hold, **whether it carries a single item or a batch**. For a
batch, the limit applies to all its items added together, not to each one:

```text
largest call = dapr.maxBodySize - segmentMaxBytes - 1 MiB
```

That is 13 MiB by default. With offload turned off, for example:

| One call with | Total | Result |
|---|---|---|
| 1 item of 10 MiB | 10 MiB | Accepted |
| 100 items of 100 KiB | about 10 MiB | Accepted |
| 100 items of 200 KiB | about 20 MiB | Refused: send it as two batches of 50 |
| 1 item of 15 MiB | 15 MiB | Refused: raise `dapr.maxBodySize`, or use offload |

A call over the limit is refused with `413 PAYLOAD_TOO_LARGE`, and none of its items are stored. Payloads in the Binary Store don't
count towards the total, but their items' application properties do.

**Raise it when** your calls are refused with that error and you can't use smaller batches. This is most
likely with offload turned off, because every item is then inline.

For example, `64Mi` allows calls of up to 61 MiB, single or batch:

```bash
helm upgrade <release> ./helm --reuse-values --set dapr.maxBodySize=64Mi
```

**The cost** is memory: gateways, workers and their sidecars can each hold a whole request at once. Raise their
[memory limits](#gateway-and-worker-resources) too.

**It doesn't raise** the 16 MiB that the client SDKs accept in one message, so a larger inline item can't be received with
`Consume`. Use offload for items that size.

**Don't lower it** below 11 MiB with the other values at their defaults, or DaprMQ won't start.

### `segmentMaxBytes`

A segment is closed when it holds 100 items or this much inline data, whichever comes first. Items of up to about 20 KB
reach 100 first, so this value makes no difference to them. A single item larger than this gets a segment to itself.

**Lower it when:**

- your items are mostly between about 10 KB and 64 KB and are enqueued and dequeued one at a time. Each operation then saves less.
- your state store limits the size of one value to less than 2 MiB. See [Match your state store](#match-your-state-store).

**Raise it when** consumers dequeue large batches of items over about 20 KB from a state store with slow round trips. A larger
segment means fewer reads per batch.

These are average times per call from one local test with PostgreSQL. Use them to compare settings, not as expected
times:

| | 1 MiB | **2 MiB** | 4 MiB |
|---|---|---|---|
| Enqueue one 50 KB item | 11 ms | **20 ms** | 36 ms |
| Dequeue one 50 KB item | 10 ms | **19 ms** | 34 ms |
| Dequeue 100 items of 50 KB | 79 ms | **82 ms** | 100 ms |
| Dequeue 100 items of 10 KB | 25 ms | **17 ms** | 16 ms |

**The cost** of raising it is that the largest enqueue or publish call shrinks by the same amount. At the default `dapr.maxBodySize`, the
highest value allowed is 7 MiB (`7340032`).

You can change it at any time. Existing segments stay readable.

### `blobStore.inlineMaxBytes`

Payloads up to this size, as stored, are kept inline. Larger ones go to the Binary Store. That is 64 KiB of text by default, or
48 KiB of bytes, because bytes are stored as base64. A small `enqueue-stream` or `publish-stream` body is kept inline the same
way.

**Set it to `0` when** your installation doesn't have a Binary Store and you don't plan to add one. Every item is then stored inline. Calls with more than 13 MiB of items in total are refused, and
`enqueue-stream` and `dequeue-stream` don't work. See
[Running without a Binary Store](../helm/README.md#running-without-a-binary-store).

**Raise it when** many of your items are a little over 64 KiB and you want to avoid a Binary Store upload and download for each. For
example, `262144` (256 KiB) keeps items of up to 256 KiB with the queue. The cost is that more data goes through your state
store, and each segment holds fewer items.

**Lower it when** your state store is small, expensive or limits the size of a value, and your Binary Store is cheap.

It can't be higher than `blobStore.inlineDeliveryMaxBytes`. Changing it affects new items only.

### `blobStore.inlineDeliveryMaxBytes`

When a consumer dequeues an item whose payload is in the Binary Store, DaprMQ returns it directly if it is no larger than this,
whatever its content type. It comes back in the form it was sent: text as text, and bytes as `payloadBase64` over HTTP or raw
bytes over gRPC. Otherwise the consumer gets a *claim token*, and downloads the payload in a second call. This applies to
`dequeue`, `Consume`, `ConsumeSession` and HTTP sinks. `dequeue-stream` always returns the payload itself.

**Raise it when** your consumers can't handle claim tokens and your items are over 4 MiB. Set it to the size of your largest
item. For example, `10485760` returns items of up to 10 MiB:

```bash
helm upgrade <release> ./helm --reuse-values --set blobStore.inlineDeliveryMaxBytes=10485760
```

The highest value allowed is 15 MiB (`15728640`), because of what the SDKs accept in one message. Anything larger always comes
as a claim token, so consumers of those need to handle one.

**Lower it when** consumers have little memory, or usually need only the item's details and not its payload.

It can't be lower than `blobStore.inlineMaxBytes`.

### `blobStore.objectMaxBytes`

This is the largest payload `enqueue-stream`, and `publish-stream` for a topic, accept, whether the body is sent
with a `Content-Length` or chunked. A larger one is refused with `413`. A
topic stores a streamed payload once, however many subscribers it has.

**Raise it when** you need to stream payloads over 1 GiB. Check your Binary Store's own limit first, because the lower one applies.

**Lower it when** you want to stop producers from streaming very large files into your storage, for example `104857600` for
100 MiB.

It doesn't affect a normal `enqueue` or `publish`, whose whole request can be up to about 28 MiB, or `dapr.maxBodySize` if that is larger. Send
anything bigger with `enqueue-stream`.

### Rules that must hold

DaprMQ checks these when it starts. If one is broken, the pods exit and their logs name the setting to change.

- `dapr.maxBodySize` is at least `segmentMaxBytes` + 1 MiB + the larger of 8 MiB and `blobStore.inlineMaxBytes`.
- `blobStore.inlineDeliveryMaxBytes` is at least `blobStore.inlineMaxBytes`, and at most 15 MiB.

Set these values through the chart only. It gives the sidecars, gateways and workers the same numbers, and they have to match.

### Match your state store

Some state stores limit the size of a single value or of one transaction. Azure Cosmos DB and DynamoDB are examples.
Look up your store's limits, then:

1. Set `segmentMaxBytes` well below the limit for one value. Leave room for each item's other details.
2. Keep `blobStore.inlineMaxBytes` below it too, and keep offload on. A single item over `segmentMaxBytes` is still
   stored as one value. Application properties stay inline even when the payload is offloaded.
3. Keep requests and dequeue batches small. DaprMQ saves each one as a single transaction, and one dequeue can move up to
   8 MiB of inline items. That figure can't be changed.

DaprMQ's own tests run on PostgreSQL, so test your settings with your store before relying on them.

## Capacity

Gateways handle client connections. Workers hold the queues.

| Value | Default |
|---|---|
| `gateway.replicaCount` | `3` |
| `worker.replicaCount` | `2` |
| `gateway.resources`, `worker.resources` | 250m CPU and 256Mi requested, limited to 500m and 512Mi |
| `autoscaling.enabled` (workers only) | `false` |
| `autoscaling.minReplicas`, `.maxReplicas` | `2`, `10` |
| `autoscaling.targetCPUUtilizationPercentage` | `70` |

### Replicas

**Add workers when** you have many active queues and the workers are near their CPU limit. Queues are spread across the
workers. Keep at least two, so that one can take over from another.

**Add gateways when** the gateways are near their CPU limit, or you have many client connections.

### Scaling won't help one queue

Each queue runs on one worker and handles one operation at a time. If a single queue is your bottleneck, more workers make no
difference. Instead:

- enqueue, dequeue and acknowledge in batches
- split the work across several queues
- use sessions if you need order only within a group of messages, because each session runs separately

### Gateway and worker resources

**Raise the memory limit when** pods are restarted with `OOMKilled`, or when you raise `dapr.maxBodySize`,
`blobStore.inlineDeliveryMaxBytes` or `blobStore.inlineMaxBytes`. Memory use grows with the size of requests and the number handled
at the same time. Test with your own traffic, because no single figure fits every workload.

**Raise the CPU limit when** pods are being throttled.

These values don't apply to the Dapr sidecar, which holds each request as well. Set its resources with pod annotations:

```yaml
worker:
  podAnnotations:
    dapr.io/sidecar-memory-request: "256Mi"
    dapr.io/sidecar-memory-limit: "512Mi"
    dapr.io/sidecar-cpu-request: "250m"
```

Do the same under `gateway`.

### Worker autoscaling

**Turn it on when** your load varies through the day. It replaces `worker.replicaCount`.

Kubernetes needs a CPU request on every container in the pod, the sidecar included. Without
`dapr.io/sidecar-cpu-request`, as above, the autoscaler can't work out CPU use and won't scale.

When a worker is added or removed, some queues move to another worker, and calls to them pause briefly. The SDKs retry through
this. See [Timeouts and retries](TIMEOUTS_AND_RETRIES.md).

## Consumer autoscaling

These apply when `operator.enabled` is `true` and [KEDA](https://keda.sh) scales your consumers on queue depth.

| Value | Default | Controls |
|---|---|---|
| `operator.streamPollIntervalMs` | `1000` | How often `external-push` triggers check whether to scale up from zero |
| `operator.depthCacheTtlMs` | `1000` | How long a queue's depth is reused before it is read again |

**Lower `streamPollIntervalMs` when** a second is too long to wait for the first consumer to start. Lower `depthCacheTtlMs` with
it, or the check may see an old depth.

**Raise both when** you scale on many queues and the workers spend too much time answering depth reads.

If consumers start promptly but too few of them run, change `targetValue` on your KEDA trigger instead. A lower number means
more consumers.

### Admin console

| Value | Default | Controls |
|---|---|---|
| `console.cacheTtlMs` | `10000` | How long lists and details are reused before they are read again |
| `console.maxWorkerCalls` | `8` | How many reads each operator pod makes at once |
| `console.separateDeployment` | `false` | Whether the console runs in its own pods |

**Lower `cacheTtlMs` when** you need fresher figures. **Raise `maxWorkerCalls` when** the console is slow and the workers have
capacity to spare. **Turn on `separateDeployment` when** heavy use of the console delays consumer autoscaling.

## Binary Store clean-up

| Value | Default | Controls |
|---|---|---|
| `blobStore.reap.backstopSeconds` | `86400` (24 hours) | When a stored payload is deleted after its item is finished with |
| `blobStore.reap.postDownloadSeconds` | `86400` (24 hours) | How long a payload is kept after it is downloaded with a claim token |

**Leave these alone unless storage cost is a problem.**

- **Don't set `backstopSeconds` below `86400` if your consumers use claim tokens.** A token lasts 24 hours, and a download fails with
  `404` once the payload has been deleted.
- **Raising `backstopSeconds`** doesn't make tokens last longer. It only keeps the files in your storage for longer.
- **`postDownloadSeconds`** can only delay a deletion, never bring it forward.

Payloads that nobody consumes are deleted a day after their message expires.

## What the chart doesn't set

These have fixed defaults in the chart. Some can be chosen for each request instead:

| Setting | Default | Choose it per request? |
|---|---|---|
| How long a message is kept | 1 year | Yes, when you enqueue or publish it |
| How long a lock lasts | 30 seconds | Yes, when you dequeue |
| Deliveries before a message is dead-lettered | 10 | No |
| How long a dead-lettered message is kept | 28 days | No |
| How long an idempotency key is remembered | 24 hours | No |
| Application properties on one item | 64, and 64 KiB of keys and values in total | No |

See the [API reference](API_REFERENCE.md) for the request options.

## Making a change

Keep your values in a file, so that upgrades keep them:

```yaml
# my-values.yaml: no Binary Store, enqueue calls (single or batch) of up to 29 MiB
dapr:
  stateStoreName: statestore
  maxBodySize: "32Mi"
blobStore:
  inlineMaxBytes: 0
worker:
  resources:
    requests: { cpu: 250m, memory: 512Mi }
    limits: { cpu: "1", memory: 1Gi }
gateway:
  resources:
    requests: { cpu: 250m, memory: 512Mi }
    limits: { cpu: "1", memory: 1Gi }
```

```bash
helm upgrade <release> ./helm -n <namespace> -f my-values.yaml
kubectl get pods -n <namespace>
```

If the pods don't become ready, a size rule may be broken. The log says which:

```bash
kubectl logs -n <namespace> -l app.kubernetes.io/component=worker -c daprmq
```

Change one value at a time, and test it with traffic like your own before moving on.
