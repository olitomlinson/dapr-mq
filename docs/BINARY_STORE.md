# Adding a Binary Store

DaprMQ can keep large payloads in object storage, such as Azure Blob Storage or Amazon S3, instead of in the Dapr state
store. It does this through a Dapr **Binary Store** component.

**The Helm chart doesn't install one, and DaprMQ runs without it.** You can add one at install time or at any time later.
This guide is for the operator who runs the [Helm chart](../helm/README.md).

## Do you need one?

| | Without a Binary Store (default) | With one |
|---|---|---|
| Items over 64 KiB | Stored in the state store with the queue | Stored in the Binary Store. The queue keeps a reference |
| Largest single item in a normal enqueue (buffered) | 13 MiB | About 28 MiB |
| Largest batch in a normal enqueue (buffered), all items added together | 13 MiB | About 28 MiB, if most of it is items over 64 KiB (see below) |
| `enqueue-stream` (streamed, one item) | Refused with `501 BINARY_STORE_NOT_CONFIGURED` | Any content type, up to 1 GiB |

**Batches with a Binary Store have two limits.** The whole batch can be up to about 28 MiB. Within it, the items of 64 KiB or less are
still stored inline, and those can add up to 13 MiB at most. For example:

| One batch of | Total | Without a Binary Store | With one |
|---|---|---|---|
| 20 items of 1 MiB | 20 MiB | Refused | Accepted: every item goes to the Binary Store |
| 300 items of 60 KiB | about 18 MiB | Refused | Refused: every item is stored inline, and they total more than 13 MiB. Send two smaller batches |

For a single payload over 28 MiB, use `enqueue-stream`.

**You can raise both limits** with `dapr.maxBodySize`, at the cost of memory. `64Mi` allows 61 MiB of inline items and requests of up to
64 MiB. See the [tuning guide](TUNING.md#daprmaxbodysize).

Add one if you send large items often, need to send files or items over 13 MiB, or want to keep large data out of your state store.

## Before you start

You need:

- DaprMQ running, or ready to install, with Dapr 1.19 or later. Dapr's Binary Store API is in alpha.
- A bucket or container for DaprMQ to use, and credentials that can read, write and delete in it.
- `kubectl` and `helm` access to the namespace DaprMQ runs in.

The commands use `daprmq` as both the release name and the namespace, and `my-binary-store` as the component's name.
**You can use any component name**, as long as steps 2 and 4 use the same one.

## 1. Store the credentials

For Azure Blob Storage:

```bash
kubectl create secret generic my-binary-store -n daprmq \
  --from-literal=connectionString='<your storage account connection string>'
```

For Amazon S3, with an access key:

```bash
kubectl create secret generic my-binary-store -n daprmq \
  --from-literal=accessKey='<access key id>' --from-literal=secretKey='<secret access key>'
```

Skip this step if your pods get their credentials from a cloud identity. See Dapr's guides for
[Azure](https://docs.dapr.io/developing-applications/integrations/azure/azure-authentication/) and
[AWS](https://docs.dapr.io/developing-applications/integrations/aws/authenticating-aws/).

## 2. Create the component

Save one of these as `binary-store.yaml`. It must be in **the same namespace as DaprMQ**.

Azure Blob Storage:

```yaml
apiVersion: dapr.io/v1alpha1
kind: Component
metadata:
  name: my-binary-store
  namespace: daprmq
spec:
  type: binarystore.azure.blobstorage
  version: v1
  metadata:
    - name: connectionString
      secretKeyRef: { name: my-binary-store, key: connectionString }
    - name: containerName
      value: "<your container>"
```

Amazon S3:

```yaml
apiVersion: dapr.io/v1alpha1
kind: Component
metadata:
  name: my-binary-store
  namespace: daprmq
spec:
  type: binarystore.aws.s3
  version: v1
  metadata:
    - name: bucket
      value: "<your bucket>"
    - name: region
      value: "<your region>"
    - name: accessKey
      secretKeyRef: { name: my-binary-store, key: accessKey }
    - name: secretKey
      secretKeyRef: { name: my-binary-store, key: secretKey }
```

For S3, allow `s3:GetObject`, `s3:PutObject` and `s3:DeleteObject` on the objects, and `s3:ListBucket` on the bucket.

To share a bucket with something else, add a `prefix` metadata item. Dapr supports
[other stores](https://docs.dapr.io/reference/components-reference/supported-binarystores/) too, including Google Cloud Storage.
DaprMQ's own tests use Azure Blob Storage, through the Azurite emulator.

Apply it:

```bash
kubectl apply -f binary-store.yaml
kubectl get components -n daprmq
```

## 3. Create a signing key

Consumers sometimes get a *claim token* in place of a very large payload. DaprMQ signs these tokens, so it needs a secret key
of at least 32 characters:

```bash
openssl rand -hex 32
```

Keep this key private: anyone who has it can create tokens that read your stored payloads. If you change it later, tokens already given out stop working.

## 4. Connect DaprMQ to the store

Add the name and key to your values file:

```yaml
# my-values.yaml
blobStore:
  storeName: my-binary-store
  signingKey: "<the key from step 3>"
  inlineMaxBytes: 0   # only for this step, on a running installation
```

```bash
helm upgrade daprmq ./helm -n daprmq -f my-values.yaml
kubectl rollout status deployment/daprmq-worker -n daprmq
kubectl rollout status deployment/daprmq-gateway -n daprmq
```

Every pod can now read from the store, but normal enqueues don't use it yet.

**Then remove the `inlineMaxBytes` line and run the commands again.** Items over 64 KiB now go to the Binary Store.

Two upgrades are needed because pods are replaced one at a time. In a single upgrade, a new pod could store an item that an old pod
can't read, and the item could be lost. Don't use `enqueue-stream` until the first upgrade has finished, for the same reason.

For a new installation, leave `inlineMaxBytes` out and install once.

## 5. Check that it works

```bash
kubectl port-forward -n daprmq deployment/daprmq-gateway 8080:8080
```

In another terminal, enqueue an item of about 100 KB:

```bash
printf '{"items":[{"item":"%s"}]}' "$(head -c 100000 /dev/zero | tr '\0' 'a')" > big.json
curl -i -X POST http://localhost:8080/queue/binary-store-check/enqueue \
  -H "Content-Type: application/json" -d @big.json
```

You should get `200`, and your bucket or container should have a new object whose name starts with `binary-store-check/`. Then
dequeue it, and you should get the item back:

```bash
curl -s -X POST http://localhost:8080/queue/binary-store-check/dequeue -H "require-ack: false" | head -c 200
```

The object stays for a day after that, then DaprMQ deletes it. See [Binary Store clean-up](TUNING.md#binary-store-clean-up).

## What happens to items already in your queues

Nothing. They stay in the state store and are dequeued as before. Only items enqueued after step 4 use the Binary Store.

## If something goes wrong

| What you see | Likely cause | What to do |
|---|---|---|
| `helm upgrade` fails with `blobStore.signingKey must be set` | No key, or one under 32 characters | Do step 3 |
| Pods don't start, and the `daprd` log mentions the component | Wrong credentials, or the bucket or container can't be reached | Correct the secret or component, then restart the pods |
| Enqueuing items over 64 KiB fails with `503`, and smaller ones work | `storeName` doesn't match the component's name, or the component is in another namespace | Compare `kubectl get components -n daprmq` with your values |
| You changed the component and nothing happened | Sidecars read components when they start | Restart the pods |
| `507` on enqueue | The store is full | Free up or add space |

To see the sidecar log and to restart the pods:

```bash
kubectl logs -n daprmq -l app.kubernetes.io/component=gateway -c daprd
kubectl rollout restart deployment/daprmq-worker deployment/daprmq-gateway -n daprmq
```

## Turning it off again

**Set `inlineMaxBytes` to `0`, and keep `storeName` and the component in place:**

```yaml
blobStore:
  storeName: my-binary-store
  signingKey: "<your key>"
  inlineMaxBytes: 0
```

New items are then stored inline. Stop using `enqueue-stream` as well, because it still uses the store.

**Don't clear `storeName` while queues still hold items in the Binary Store.** Those items couldn't be read, and dequeuing one could lose it.
Messages are kept for up to a year by default, and dead-lettered ones for 28 days, so empty your queues, their
dead-letter queues and any scheduled messages first. The same applies to pointing `storeName` at a different store.

## Upgrading from a version that set a name for you

The chart used to set `blobStore.storeName` to `daprmq-blobstore`. It is now empty.

- **If you have a component with that name**, add `storeName: daprmq-blobstore` and a `signingKey` to your values **before** you upgrade.
  Otherwise, items already in the store can't be read.
- **If you don't have a Binary Store**, there is nothing to set. If you upgrade with `--reuse-values`, add
  `--set blobStore.storeName=""`, because Helm keeps the old name.
