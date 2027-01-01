# In-cluster throughput test

Measures how fast competing consumers drain a backlog from one queue, entirely inside a Kubernetes cluster. The
publisher and the consumers are compiled .NET code ([ThroughputTest](ThroughputTest/Program.cs)) running as a Job
and a Deployment. Nothing is port-forwarded. With `--workload sessions` the backlog is spread over sessions and
drained by session consumers instead (see [Sessions](#sessions)).

Results are records in the shared SDK harness schema ([result.schema.json](../../sdks/testing/perf/result.schema.json)),
so the perf report charts them alongside the SDK runs.

```bash
tools/k8s-throughput/run.sh --context kind-daprmq-e2e                    # the standard series: 2, 5, 10 and 20 replicas x 10 handlers
tools/k8s-throughput/run.sh --replicas 20                                # one run
tools/k8s-throughput/run.sh --replicas 20 --fixed                        # exactly 20, no autoscaling
tools/k8s-throughput/run.sh --replicas 20 --fast-scale-up                # KEDA, but no HPA ramp
tools/k8s-throughput/run.sh --replicas 80 --window 100 --handlers 1      # any other shape
tools/k8s-throughput/run.sh --workload sessions                          # the session series: 2, 5, 10 and 20 replicas x 10 sessions
dotnet run --project sdks/testing/perf/DaprMQ.PerfReport -- report --results perf-results   # -> perf-results/report.html
```

It needs a DaprMQ release with the operator's KEDA scaler (`operator.enabled`) and KEDA.
`k8s-base-deploy.sh` followed by `daprmq-deploy.sh` sets both up.

## What a run does

1. **Builds and loads the image.** `run.sh` builds `daprmq-throughput-test:dev` and, on a kind context, loads it
   into the cluster (`--skip-build` reuses it).
2. **Installs the chart** ([chart/](chart/)) into `daprmq-throughput` for each replica count in turn, with a fresh
   run id. The run id names the queue (`tp-<runId>`) and the Job, so every run starts on an empty queue.
3. **Starts the consumers.** They're a Deployment of `ThroughputTest consume`: a `QueueConsumer` with `--handlers`,
   `--window` (`MaxActiveMessages`), `--lock-ttl` and `--delay-ms` of simulated work per message. A KEDA
   ScaledObject scales them 0..`--replicas` from the queue's depth, as in production; `--fixed` runs exactly
   `--replicas`.
   - Every 5 seconds each consumer sends its cumulative stats to `tp-<runId>-stats`: messages handled, handlers
     busy, and a histogram of delivery latency (from the publish time stamped on each message to its handler
     starting).
4. **Runs the Job,** `ThroughputTest run`, which:
   - publishes `--messages` through the gateway, from `--publishers` concurrent publishers in batches of 100
   - polls the queue's depth (ready + locked) from the operator's KEDA scaler, the same endpoint KEDA reads,
     until the queue is empty
   - reads the stats queue, and prints the run as one `RESULT {json}` record
5. **Saves the record.** `run.sh` saves it where the harnesses save theirs:
   - `<out>/sdk-dotnet-k8s/runs/<runId>.json` holds the run in full
   - `<out>/sdk-dotnet-k8s/history.jsonl` gets the same record without its timeline

   It then prints a table of every run and uninstalls the release (`--keep` leaves the last one, to read
   consumer logs). It exits 0 only if every run passed its checks.

## The record

A run is a P-05 queue drain by the .NET SDK, at scale `extreme`, with profile `k8s-queue-drain-r<replicas>`.

- **Key:** `k8s-queue:<messages>@<delay>ms/active<window>/handlers<handlers>/replicas<replicas>`, with `+fixed`
  without KEDA, or `+fastscale` with `--fast-scale-up`. By default the HPA adds at most 100% (or 4 pods) every 15s,
  so ramping from 1 to 20 replicas takes about a minute of every run; `--fast-scale-up` lets it go straight to
  `--replicas` once KEDA activates the consumers. The report and regression check compare runs by `(environment.label, topology.apiReplicas,
  scenario.key)`, so a run is only ever compared with runs of the same shape on the same kind of machine. Set
  the label with `--env-label`; CI uses `ci-k8s-<runner>`.
- **Topology:** `apiReplicas` is the gateway's replica count, and `server` is `kubernetes <context>`.
- **Metrics:** P-05's, plus `deadLettered`, `peakDepth` and `peakReplicas`.

| Metric | Meaning |
|---|---|
| `wallClockSeconds` | From the first publish to the first of two consecutive empty depth reads. The scaler caches depth for a second, and an expired lock can put an item back after one empty read |
| `messagesPerSecond` | Messages handled ÷ wall clock |
| `idealSeconds`, `efficiency` | The handler work spread over every handler that can run (replicas × min(handlers, window)), and ideal ÷ wall clock. With one queue actor, expect this to fall as replicas rise |
| `deliveryLatencyMs` | Publish to handler start, merged from every consumer's histogram. Percentiles are within 10% |
| `peakConcurrentHandlers` | The most handlers busy at once across all consumers, from their 5-second reports |
| `messagesHandled`, `duplicates`, `missing` | From the consumers' counts. Redeliveries count as handled again |
| `deadLettered` | What reached `tp-<runId>-deadletter`. It should be 0: a non-zero count usually means a window too large for the handlers |

- **Timeline:** `messagesPerSecond` and `busyHandlers` in 5-second buckets.
- **Checks** fail if the queue didn't drain, if messages are missing, or if any were dead-lettered.

These profiles aren't in [profiles.json](../../sdks/testing/perf/profiles.json) or any harness suite: only
this test produces them.

## Sessions

`--workload sessions` runs the same backlog as session queues. The Job publishes `--sessions` sessions (default
1,000) of `--messages ÷ --sessions` each (default 100). Each publisher owns whole sessions and sends each one's
messages in order, numbered from 0, so every message's place in its session is known.

The consumers are `SessionQueueConsumer`s:
- `--concurrent-sessions` (`MaxConcurrentSessions`, default 10) sessions per consumer, the queue run's 10 handlers
- `--prefetch` messages in flight per session (default 1)
- `--lease` seconds per session lease (default 30)
- `--session-idle-timeout` seconds a slot waits on an emptied session before claiming another (default 1).
  Not the server's default (the lease), which would hold every drained session for 30s.
- `--session-length-jitter` draws each session's message count within that percentage of the mean (0–90,
  default 0). The counts are rounded so they still add up to `--messages`.
- `--publish-jitter` publishes each session at a random time in the first that-many seconds (default 0, all at
  once). With every session the same length and all of them available at the start, consumers claim, finish
  and claim again in waves. A window of about one session's length spreads them out.

Both draws use fixed seeds, so every run with the same settings publishes the same sessions at the same
times.

KEDA scales them with the scaler's `sessions` mode: the metric is the number of sessions with work, aiming for
`--concurrent-sessions` per replica. The drain is decided from that count, as KEDA sees it, but timed from the
consumers: the count falls as consumers release drained sessions, but a session that isn't released only drops
out after the session directory's empty debounce (30s by default).

A run is a P-04 session drain by the .NET SDK, with profile `k8s-session-drain-r<replicas>`. Sessions of other
than 100 messages get their own profile, `k8s-session-drain-<per session>per-r<replicas>` (for example
`k8s-session-drain-10per-r20` for 10,000 sessions of 10), as they load the session coordinator differently.

- **Key:** `k8s-sessions:<sessions>x<per session>@<delay>ms/<concurrent>slots/prefetch<p>/lease<l>s/idle<i>s/replicas<replicas>`,
  with `+len<percent>` and `+pubjitter<seconds>s` when those are on, and `+fixed` without KEDA.
- **Metrics:** the queue run's headlines, except that a few differ:

| Metric | Meaning |
|---|---|
| `wallClockSeconds` | From the first publish to the last message handled, once the scaler's session count has read 0 twice |
| `scalerDrainSeconds` | When that count first read 0. Close to the wall clock when consumers release their sessions; up to the debounce later when they don't |
| `idealSeconds`, `efficiency` | A lower bound on the drain: the work spread over every slot with a session to run (min(replicas × concurrent sessions, sessions)), or the session that finishes last at best (its publish time plus its own messages, one after another), whichever is later. Sessions can't be split, so no run quite reaches it. Efficiency is ideal ÷ wall clock |
| `peakConcurrentHandlers` | The most sessions being handled at once |
| `peakDepth` | The most sessions with work at once |
| `fifoViolations` | Messages a consumer handled after a later message of their session. A message seen before is a redelivery, not a violation. Each consumer checks what it handled, so a session that moves between consumers is checked within each |

- **Timeline:** `messagesPerSecond` and `busySlots` (sessions being handled) in 5-second buckets.
- **Not measured:** claim latency and the idle-time breakdown of the SDK harnesses' session drains, which need
  per-stream timings `SessionQueueConsumer` doesn't expose. Dead-letters aren't read either, as every session has
  its own DLQ. The handler never fails, so a dead-lettered message shows as missing.
- **Checks** fail if the sessions didn't drain, if messages are missing, or on any FIFO violation.

## Ledger

By default a run counts messages: published less handled. That is cheap, and right while nothing fails, but a
duplicate can balance out a lost message, and a killed consumer takes its last counts with it. `--ledger` checks
the run message by message instead:

```bash
tools/k8s-throughput/run.sh --context kind-daprmq-e2e --ledger --replicas 5 --messages 30000 --publish-seconds 60
```

Every message published and handled is recorded in a Postgres of its own ([ledger.yaml](ledger.yaml)), separate from
DaprMQ's. A handler waits for its record to commit before it acks, so a message can be handled twice but never
acked and missed. Publishing uses idempotency keys, and retries for as long as the run lasts.

| Check | |
|---|---|
| Every message was accepted, and every accepted message was handled | fails the run |
| In a session, every earlier message was completed before one first started, whichever pods they ran on | fails the run |
| The longest wait for a message to complete while some remain is at most `--max-stall` | fails the run |
| Messages handled again (`duplicates`), and two pods in one session at once (`sessionOverlaps`) | reported |

Recording costs time, so these runs aren't comparable with the rest: their records go to `<out>/chaos/`, and never
to the history. `--ledger-drop-every N` loses every Nth message on purpose, to see a run fail.

The ledger outlives the runs, so any of them can be looked at afterwards. The views are in
[ledger.sql](ThroughputTest/ledger.sql):

```bash
kubectl -n daprmq-throughput exec -it throughput-ledger-0 -- psql -U postgres ledger
#   SELECT * FROM missing WHERE run_id = 'tp-...';      -- also duplicates, order_violations, session_overlaps, stalls
#   SELECT at, kind, pod, delivery FROM events WHERE run_id = 'tp-...' AND message_id = '...' ORDER BY at;
```

## Chaos

`chaos.py` breaks DaprMQ while it drains a backlog. It starts a [ledger](#ledger) run with a fixed number of consumers,
waits until messages are being handled, then injects faults one at a time, letting each recover before the next:

```bash
tools/k8s-throughput/chaos.py --context kind-daprmq-e2e --profile crash                        # a queue
tools/k8s-throughput/chaos.py --context kind-daprmq-e2e --profile crash --workload sessions
tools/k8s-throughput/chaos.py --context kind-daprmq-e2e --profile crash --seed 1234 --dry-run  # only print the schedule
```

| Profile | Faults |
|---|---|
| `rollout` | Rolling restarts of the workers and of the gateways; a worker, a gateway and a consumer deleted |
| `crash` | SIGKILL of a worker, a worker's sidecar, a gateway and a consumer. Needs a kind cluster |
| `infra` | DaprMQ's Postgres, Dapr placement and a Dapr scheduler deleted |
| `failover` | The worker hosting the queue's `SessionCoordinatorActor` deleted. Sessions only |

- **It restarts parts of the DaprMQ release and the Dapr control plane,** so only point it at a test cluster.
  `--context` is required for that reason.
- **The seed** fixes the order, timing and choice of faults. It is printed with the command that replays them. What the
  system was doing at that moment still varies.
- **The backlog** is sized to outlast the faults. Options it doesn't know go to `run.sh`, so `--messages` and the rest
  can be overridden.
- **Exit code:** 0 if the ledger's checks pass, 1 if one fails, and 3 if the run is inconclusive because it ended before
  every fault or something didn't recover. Unless it's 0, the run's events and faults are saved as CSV in `<out>/chaos/`.

It ends with a line per fault: how long until as many pods were ready as before, and the longest stall around it. That
is the ledger's `fault_effects` view.

## In CI

The [Performance (extreme)](../../.github/workflows/perf-extreme.yml) workflow runs nightly, and by hand. Its
`k8s-throughput` job:
- creates a kind cluster on the runner and deploys the stack
- runs `--replicas` from the `k8s_replicas` input (default `2,5,10,20`, the standard series), for the queue and
  then for sessions (1,000 of 100)
- runs short sessions, 10,000 of 10, at `k8s_short_replicas` (default `10,20`), unless `k8s_short_sessions` is off
- writes each table to the job summary
- uploads the records as `perf-sdk-dotnet-k8s`, which the publish job merges into the perf-results branch

Its `k8s-chaos` jobs run each profile of `chaos.py` on a cluster of its own, for a queue and then sessions, with a new
seed every night. They publish nothing. Turn them off with `k8s_chaos`, or replay a night with `chaos_seed`.

A standard runner has 4 vCPUs shared by every pod, so the larger replica counts can measure the runner as much
as DaprMQ. Use the workflow's `runner` input for a larger one.
