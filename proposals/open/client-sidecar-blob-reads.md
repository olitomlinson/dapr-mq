# Direct blob reads through the client's own sidecar (opt-in)

**Status:** proposed (2026-12-18). Not yet implemented. Builds on
[large-payload-offload.md](../done/large-payload-offload.md), and needs its phase 2 (claim tokens on every
path) and phase 5 (SDK claim-token fetch) first.

## Context

After [large-payload-offload.md](../done/large-payload-offload.md), a consumer gets any payload it can't
receive inline as a signed claim token. It fetches the bytes through the API server, with
`GET /object/{token}` or gRPC `GetObject`. The API server is the only component with a Dapr sidecar
and the Binary Store component (`daprmq-blobstore`), so it's the only one that can read a blob.

That puts every large payload through the API server twice: from the Binary Store to the API server,
then from the API server to the consumer. For workloads where most of the traffic is large payloads:

- **API server bandwidth, memory and CPU grow with payload volume,** not with message rate.
- **Download capacity is limited by the number of API server replicas,** not by the number of
  consumers.
- **Each fetch costs an extra network hop.**

Some deployments run their consumers on Dapr too, with a sidecar of their own. Those sidecars could
read the Binary Store directly, so the API server would leave the data path.

## Proposal

**A deployment can let its consumers read blobs through their own sidecar. The claim token stays the
delivery contract, and direct reads are an optimisation underneath it.**

Off by default on both sides. A direct read happens only when both are true:
- the server is configured to share blob keys, and
- the SDK is configured with a local Binary Store.

In every other case, behaviour is exactly as in large-payload-offload.

### Server

`DAPRMQ_SHARE_BLOB_KEYS` (default `false`). Helm: `blobStore.shareBlobKeys`.

When it's `true`, every delivery that carries a claim token also carries the blob key, as a field of
its own:

- HTTP dequeue items and HTTP sink payloads: `blobKey`, next to `objectClaimToken`.
- gRPC `DequeueSuccess`, `DequeueLockedSuccess`, `ConsumeDelivered`, `SessionDelivered`:
  `blob_key`, next to `object_claim_token`.

When it's `false`, the field is never set. A deployment that doesn't opt in never exposes a key, so
the rule in large-payload-offload that no response field carries a raw reference still holds there.

Nothing else on the server changes. It still signs a claim token for every such item, and
`GET /object/{token}` and `GetObject` keep working.

The key is a separate field rather than something the SDK decodes out of the token, so the SDKs don't
depend on the token's format. The token isn't secret, though: it's a JWT that's signed, not
encrypted, and anyone holding it can read the key (see [Spike findings](#spike-findings-2026-12-26)).

### SDK

A new client option, the same in all five SDKs:

```csharp
new DaprMQClientOptions
{
    DirectBlobReads = new DirectBlobReadOptions { StoreName = "daprmq-blobstore" }
};
```

For an item with a `blobKey`, when `DirectBlobReads` is set:

1. Read the blob with the Dapr SDK's Binary Store call (`GetBinaryFile`) through the local sidecar,
   using `StoreName` and the key. Stream it to the handler, as the token fetch does.
2. **Fall back to the claim token** if the direct read fails before the first byte: the component
   isn't configured, the sidecar is unreachable, access is denied, or the blob isn't found. Log the
   first fallback for each reason at warning level, and the rest at debug.
3. If the direct read fails after the first byte, discard the partial payload and report the error,
   as a failed token fetch does. Don't retry through the token, because the handler may already
   have consumed part of the stream.

If `DirectBlobReads` isn't set, or the item has no `blobKey`, the SDK fetches with the token as
before. The handler API is the same either way: a lazy payload stream.

### Deployment

The consumer's namespace needs a Binary Store component pointing at the same store as DaprMQ's:

- **The same container or bucket, and the same `prefix` metadata.** A different prefix makes every
  key miss, so each read falls back to the token. That's safe, but slow.
- **Read-only credentials: required.** For example, an Azure SAS or managed identity with only read
  access, or an IAM policy with only `s3:GetObject`. With write access, a consumer can delete or
  overwrite any payload through its sidecar: the spike deleted one, and the gateway's fetch then
  returned `404`. With credentials that can't create the container, the component also needs
  `disableEntityManagement: "true"` (not yet tested).
- **Component `scopes`** limited to the consumer app ids that are trusted with the store.

## Trust model

**This mode is only for deployments where every consumer is trusted to read every blob in the
store.** A typical case is one team running DaprMQ and its consumers.

- **A Dapr component has no per-key or per-queue access control.** A consumer with the component can
  read every blob of every queue, not only the ones it was delivered. Read-only credentials stop
  writes and deletes, but not reads.
- **Claim tokens no longer limit reads.** Their expiry and queue id are checked only when the token
  is redeemed through the API server. A direct read checks neither. A key stays readable until its
  blob is reaped.
- **Storage credentials are shared with each consumer deployment,** not only DaprMQ's namespace.

Deployments with consumers from more than one trust domain should leave `DAPRMQ_SHARE_BLOB_KEYS`
off. The docs say so where the setting is described.

## What becomes a contract

Turning this mode on makes these part of the interface between DaprMQ and its consumers:

- **The claim token's claims.** The pub/sub component docs (dapr/docs #5382) tell apps to decode the
  token and read `blobReference`, so its claim names are already a contract with those apps, with or
  without this mode. Rename them only with a release note.
- **The key format** (`{prefix}/{objectId}`) and the component's `prefix` metadata. Changing either
  makes direct reads miss, so they fall back, but performance drops silently.
- **The Binary Store component type,** which consumers must also be able to load.

Both are configured by the operator and change rarely. DaprMQ's release notes call out any change to
the key format.

## Not changed

- Claim tokens, `GET /object/{token}`, `GetObject`, and their checks.
- Reaping. Blobs are reaped on the same schedule. A direct read after the reap finds nothing and falls
  back to the token, which fails the same way a late token fetch does today.
- Enqueue and streaming. Producers still upload through the API server, and `dequeue-stream` and
  `DequeueStream` still stream through it. Direct writes by producers are out of scope; see
  [Open questions](#open-questions) 3.

## Alternatives considered

- **Direct reads by default.** Rejected: it gives every consumer read access to the whole store,
  which no multi-tenant deployment can accept.
- **The SDK decodes the key out of the claim token.** Rejected: it makes the token format a public
  contract, and it works even when the operator hasn't opted in. Apps can already do it themselves,
  and the pub/sub component docs tell them how, so the opt-in governs only what the SDKs do.
- **Pre-signed storage URLs** (an S3 pre-signed URL or an Azure SAS for one blob). The server would
  issue a short-lived URL that's valid for one blob only, and any client could download straight from
  storage, with or without a sidecar. That keeps authorization per blob and takes the API server out of
  the data path for every deployment, not just trusted ones. It's not chosen here because Dapr's Binary
  Store API would need to support URL signing, and that needs checking. If it doesn't, DaprMQ would
  need code for each storage provider. See [Open questions](#open-questions) 1.

## Tests (TDD order, per CLAUDE.md)

1. **Integration:**
   - With `DAPRMQ_SHARE_BLOB_KEYS` off, no response on any path carries `blobKey`.
   - With it on, deliveries that carry a claim token also carry `blobKey`. Items delivered inline carry
     neither.
2. **Controller / gRPC service** (mocked actor and `IObjectStore`): `blobKey` is set exactly when a
   claim token is and the setting is on, on every buffered path and on HTTP sinks.
3. **SDK** (each language, with a fake sidecar):
   - With `DirectBlobReads` set and a `blobKey`, the payload is read through the sidecar, and
     `GetObject` is never called.
   - A not-found, unreachable sidecar, or access-denied error before the first byte falls back to the
     claim token.
   - A failure after the first byte is reported, with no fallback.
   - Without `DirectBlobReads`, or without a `blobKey`, the SDK uses the token.
4. **End to end** (kind, consumer with its own sidecar and a read-only component): a 20 MB `Consume`
   delivery is read through the consumer's sidecar, and the API server's `GetObject` count doesn't
   move.

## Spike findings (2026-12-26)

Same stack as the [service invocation spike](sidecar-service-invocation.md#spike-findings-2026-12-26),
with a `binarystore.azure.blobstorage` component on the client sidecar that points at DaprMQ's Azurite
container. The key came from decoding the claim token. Reads used daprd 1.19.1's HTTP Binary Store API,
`GET /v1.0-alpha1/binarystore/{component}/{key}`.

| 1 GiB read | Result | First byte | Total | Memory growth |
|---|---|---|---|---|
| Gateway `GET /object`, 50 MB/s | 200, sha matches | 47 ms | 20.5 s | client sidecar flat, gateway +7 MiB |
| Binary Store, 50 MB/s | 200, sha matches | 9 ms | 20.5 s | client sidecar +5 MiB, gateway not involved |
| Gateway `GET /object`, full speed | 200, sha matches | 11 ms | 4.60 s | flat |
| Binary Store, full speed | 200, sha matches | 9 ms | 4.14 s | client sidecar +7 MiB, gateway not involved |

- **It streams,** with flat memory, and `max-body-size` doesn't cap it. It was about 10% faster at
  full speed, and the gateway does no work.
- **The key's `/` must be sent as `%2F`.** Unencoded, daprd routes the call to service invocation and
  returns `404 ERR_DIRECT_INVOKE`.
- **The content type is lost.** The response is always `application/octet-stream`, so the SDK has to
  take the type from the delivery.
- **A missing key returns `404 ERR_BINARY_STORE_FILE_NOT_FOUND`.** There's no `410`, so a direct read
  can't tell an expired payload from one that never existed.
- **A consumer with write access can delete payloads,** with `DELETE` on the same path (`204`).
- **The token isn't opaque.** It's a JWT signed with HMAC-SHA256, not encrypted. Its claims are
  `blobReference`, `contentType`, `queueId`, `size` and `exp`.
- **No URL signing.** The Binary Store API has only `PUT`, `POST`, `GET` and `DELETE` on
  `binarystore/{name}/{fileName}`, which answers open question 1 for now: pre-signed URLs would need
  code for each storage provider.

Not tested: the gRPC `GetBinaryFileAlpha1` stream (the daprd source reads in 32 KiB chunks), read-only
credentials (Azurite has only its account key), and the Dapr SDKs' wrappers, which phase 1 still checks.

## Phases

1. **Check that each SDK can do it.** Confirm that the Dapr SDKs for .NET, Go, Java, Python and
   TypeScript expose the Binary Store's streaming read. If any don't, that SDK ships without
   `DirectBlobReads`, and the docs list it.
2. **Server.** `DAPRMQ_SHARE_BLOB_KEYS`, the `blobKey` / `blob_key` fields, and the Helm value.
3. **SDKs.** `DirectBlobReads` with fallback, in the SDKs that phase 1 cleared.
4. **Docs.** The trust model, the deployment steps (component, read-only credentials, scopes), and
   the setting in [API_REFERENCE.md](../../docs/API_REFERENCE.md) and Helm values.
5. **Measure.** The `extreme` perf suite with large payloads, run with and without direct reads:
   API server CPU, memory and egress, and consumer throughput.

## Open questions

1. **Pre-signed URLs instead.** If Dapr's Binary Store API can sign a per-blob read URL, that may
   replace this proposal, since it works for every deployment and keeps authorization per blob. As of
   daprd 1.19.1 it can't: see [Spike findings](#spike-findings-2026-12-26).
2. **Is it worth it?** The gain depends on how much API server load comes from large payloads.
   Measure an `extreme` run with large payloads through the token path first. If the API server isn't
   the bottleneck, defer this proposal.
3. **Direct writes by producers.** A producer with a sidecar could upload the blob itself and enqueue
   only a reference. That would bring back the forged-reference problem, since the server would have
   to trust a key it didn't create. Out of scope. Revisit only with a design that prevents forging,
   such as the server issuing a one-time upload key.
