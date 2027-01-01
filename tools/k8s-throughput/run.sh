#!/usr/bin/env bash
# In-cluster throughput runs: competing consumers (a Deployment, KEDA-scaled by default) drain a
# backlog that a Job publishes and times. Both are the compiled ThroughputTest app; nothing is
# port-forwarded - the Job talks to the gateway and the operator's scaler inside the cluster.
# --workload sessions spreads the backlog over sessions, drained by session consumers instead.
#
# Each run's result is a record in the shared SDK harness schema (sdks/testing/perf/result.schema.json),
# a P-05 queue drain with profile k8s-queue-drain-r<replicas> (or for sessions, a P-04 session drain with
# profile k8s-session-drain-r<replicas>), saved where the harnesses save theirs:
# <out>/sdk-dotnet-k8s/runs/<runId>.json and a line in <out>/sdk-dotnet-k8s/history.jsonl. So
# `DaprMQ.PerfReport report` charts it with the rest, and CI publishes it to the perf-results branch.
#
# Every run gets a fresh queue (tp-<runId>), so runs need no reset between them.
#
# Each record also carries metrics.diagnostics (diagnostics.py), read from the DaprMQ release around the
# run: the gateways' actor calls and their mean latency, coordinator and queue actors apart, and the share
# of CFS periods the worker and gateway containers spent CPU-throttled.
#
# Usage:
#   tools/k8s-throughput/run.sh [options]
#
# Options:
#   --context NAME        kube context (default: current)
#   --namespace NS        namespace for the test (default: daprmq-throughput)
#   --daprmq-namespace NS namespace of the DaprMQ release (default: daprmq)
#   --replicas N[,N...]   max consumer replicas (or the exact count with --fixed); a list runs each in
#                         turn (default: 2,5,10,20, the standard series)
#   --fixed               run exactly --replicas consumers instead of scaling with KEDA
#   --fast-scale-up       with KEDA, let the HPA go straight to --replicas instead of ramping (+100% per 15s)
#   --workload NAME       queue (default) or sessions
#   --handlers N          handlers per consumer (default: 10)
#   --window N            MaxActiveMessages per consumer (default: 40)
#   --delay-ms N          simulated work per message (default: 200)
#   --lock-ttl N          lock TTL in seconds (default: 60)
#   --sessions N          sessions workload: sessions the backlog is spread over; must divide --messages (default: 1000)
#   --concurrent-sessions N  sessions workload: sessions each consumer holds at once (default: 10)
#   --prefetch N          sessions workload: messages in flight per session (default: 1)
#   --lease N             sessions workload: session lease in seconds (default: 30)
#   --session-idle-timeout N  sessions workload: seconds a slot waits on an emptied session (default: 1)
#   --session-length-jitter N  sessions workload: draw each session's length within N% of the mean, 0-90 (default: 0)
#   --publish-jitter N    sessions workload: publish each session at a random time in the first N seconds (default: 0)
#   --messages N          backlog size (default: 100000)
#   --publishers N        concurrent publishers in the Job (default: 10)
#   --publish-seconds N   queue workload: spread publishing evenly over N seconds (default: 0, as fast as it can)
#   --ledger              record every message in a Postgres of its own and check the run from that: what was lost,
#                         repeated or out of order, by message. Saved in <out>/chaos/ and kept out of the history
#   --max-stall N         with --ledger: fail if no message completes for N seconds while some remain (default: 180)
#   --ledger-drop-every N with --ledger: lose every Nth message on purpose, to prove the run then fails
#   --timeout N           seconds to wait for each drain (default: 1800)
#   --repeats N           run each replica count N times in a row, for a spread rather than one sample (default: 1)
#   --env-label NAME      the result's environment.label; runs are only compared within one (default: local)
#   --out DIR             results root (default: <repo>/perf-results)
#   --skip-build          use the daprmq-throughput-test:dev image already built
#   --run-id ID           name the one run this makes (default: the time and a random suffix)
#   --keep                leave the last run's release installed (to read consumer logs)
#   -h, --help            show this help

set -euo pipefail

CONTEXT=""; NS="daprmq-throughput"; DAPRMQ_NS="daprmq"; REPLICAS_LIST="2,5,10,20"; MODE="keda"; FAST_SCALE_UP="false"; WORKLOAD="queue"
REPEATS=1; HANDLERS=10; WINDOW=40; DELAY_MS=200; LOCK_TTL=60; MESSAGES=100000; PUBLISHERS=10; TIMEOUT=1800
SESSIONS=1000; CONCURRENT_SESSIONS=10; PREFETCH=1; LEASE=30; SESSION_IDLE_TIMEOUT=1; LENGTH_JITTER=0; PUBLISH_JITTER=0
PUBLISH_SECONDS=0; LEDGER="false"; MAX_STALL=180; DROP_EVERY=0
RUN_ID=""
ENV_LABEL="local"; OUT=""; SKIP_BUILD="false"; KEEP="false"
IMAGE="daprmq-throughput-test:dev"
REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
TOOL_DIR="$REPO_ROOT/tools/k8s-throughput"
CHART="$TOOL_DIR/chart"

show_help() { sed -n '2,/^set -euo pipefail/p' "$0" | sed '$d' | sed 's/^# \{0,1\}//'; }

while [[ $# -gt 0 ]]; do
    case "$1" in
        --context) CONTEXT="$2"; shift 2 ;;
        --namespace) NS="$2"; shift 2 ;;
        --daprmq-namespace) DAPRMQ_NS="$2"; shift 2 ;;
        --replicas) REPLICAS_LIST="$2"; shift 2 ;;
        --fixed) MODE="fixed"; shift ;;
        --fast-scale-up) FAST_SCALE_UP="true"; shift ;;
        --workload) WORKLOAD="$2"; shift 2 ;;
        --sessions) SESSIONS="$2"; shift 2 ;;
        --concurrent-sessions) CONCURRENT_SESSIONS="$2"; shift 2 ;;
        --prefetch) PREFETCH="$2"; shift 2 ;;
        --lease) LEASE="$2"; shift 2 ;;
        --session-idle-timeout) SESSION_IDLE_TIMEOUT="$2"; shift 2 ;;
        --session-length-jitter) LENGTH_JITTER="$2"; shift 2 ;;
        --publish-jitter) PUBLISH_JITTER="$2"; shift 2 ;;
        --handlers) HANDLERS="$2"; shift 2 ;;
        --window) WINDOW="$2"; shift 2 ;;
        --delay-ms) DELAY_MS="$2"; shift 2 ;;
        --lock-ttl) LOCK_TTL="$2"; shift 2 ;;
        --messages) MESSAGES="$2"; shift 2 ;;
        --publishers) PUBLISHERS="$2"; shift 2 ;;
        --publish-seconds) PUBLISH_SECONDS="$2"; shift 2 ;;
        --ledger) LEDGER="true"; shift ;;
        --max-stall) MAX_STALL="$2"; shift 2 ;;
        --ledger-drop-every) DROP_EVERY="$2"; shift 2 ;;
        --timeout) TIMEOUT="$2"; shift 2 ;;
        --env-label) ENV_LABEL="$2"; shift 2 ;;
        --out) OUT="$2"; shift 2 ;;
        --skip-build) SKIP_BUILD="true"; shift ;;
        --run-id) RUN_ID="$2"; shift 2 ;;
        --keep) KEEP="true"; shift ;;
        --repeats) REPEATS="$2"; shift 2 ;;
        -h|--help) show_help; exit 0 ;;
        *) echo "Unknown option: $1" >&2; show_help >&2; exit 1 ;;
    esac
done

if ! [[ "$REPEATS" =~ ^[1-9][0-9]*$ ]]; then
    echo "--repeats must be a whole number of at least 1, got: $REPEATS" >&2; exit 1
fi

case "$WORKLOAD" in
    queue|sessions) ;;
    *) echo "--workload must be queue or sessions, got: $WORKLOAD" >&2; exit 1 ;;
esac

if [[ -n "$RUN_ID" && ( "$REPLICAS_LIST" == *,* || "$REPEATS" != 1 ) ]]; then
    echo "--run-id names a single run: give it one --replicas and no --repeats" >&2; exit 1
fi
if [[ "$DROP_EVERY" != 0 && "$LEDGER" != "true" ]]; then
    echo "--ledger-drop-every needs --ledger" >&2; exit 1
fi

CONTEXT="${CONTEXT:-$(kubectl config current-context)}"
OUT="${OUT:-$REPO_ROOT/perf-results}"
RESULTS_DIR="$OUT/sdk-dotnet-k8s"
LEDGER_CONNECTION=""
if [[ "$LEDGER" == "true" ]]; then
    # Checks, not measurements: never next to the records the report and regression check read.
    RESULTS_DIR="$OUT/chaos"
    LEDGER_CONNECTION="Host=throughput-ledger;Username=postgres;Database=ledger;Maximum Pool Size=5;Timeout=10"
fi
k() { kubectl --context "$CONTEXT" -n "$NS" "$@"; }

if [[ "$SKIP_BUILD" != "true" ]]; then
    echo "== building $IMAGE"
    docker build -q -t "$IMAGE" -f "$REPO_ROOT/tools/k8s-throughput/Dockerfile" "$REPO_ROOT" >/dev/null
    if [[ "$CONTEXT" == kind-* ]]; then
        kind load docker-image --name "${CONTEXT#kind-}" "$IMAGE" >/dev/null
    fi
fi

if [[ "$LEDGER" == "true" ]]; then
    # Outside the chart, which is reinstalled for every run: the ledger keeps them all.
    echo "== ledger (Postgres) in $NS"
    kubectl --context "$CONTEXT" create namespace "$NS" --dry-run=client -o yaml | kubectl --context "$CONTEXT" apply -f - >/dev/null
    k apply -f "$TOOL_DIR/ledger.yaml" >/dev/null
    k rollout status statefulset/throughput-ledger --timeout=180s >/dev/null
fi

# What the record needs to say about where it ran.
GATEWAY_REPLICAS="$(kubectl --context "$CONTEXT" -n "$DAPRMQ_NS" get deploy -l app.kubernetes.io/component=gateway \
    -o jsonpath='{.items[0].spec.replicas}' 2>/dev/null || true)"
GATEWAY_REPLICAS="${GATEWAY_REPLICAS:-1}"
GIT_SHA="$(git -C "$REPO_ROOT" rev-parse HEAD 2>/dev/null || true)"
GIT_BRANCH="${GITHUB_HEAD_REF:-${GITHUB_REF_NAME:-$(git -C "$REPO_ROOT" rev-parse --abbrev-ref HEAD 2>/dev/null || true)}}"
GIT_DIRTY="false"; [[ -n "$(git -C "$REPO_ROOT" status --porcelain 2>/dev/null)" ]] && GIT_DIRTY="true"

uninstall() { helm --kube-context "$CONTEXT" uninstall throughput -n "$NS" --wait >/dev/null 2>&1 || true; }
trap '[[ "$KEEP" == "true" ]] || uninstall' EXIT

# run_one <replicas>: installs one run, waits for its Job, saves its record. Prints the record's path.
run_one() {
    local replicas="$1" run_id job peak=0 deadline ready succeeded failed record
    run_id="${RUN_ID:-$(date -u +%Y%m%d%H%M%S)-$(printf '%04x' "$RANDOM")}"
    job="tp-$run_id"
    if [[ "$WORKLOAD" == "sessions" ]]; then
        echo "== run $run_id: $MESSAGES messages over $SESSIONS sessions, $MODE session consumers (up to $replicas) x $CONCURRENT_SESSIONS sessions, prefetch $PREFETCH, ${DELAY_MS}ms per message, lease ${LEASE}s, idle timeout ${SESSION_IDLE_TIMEOUT}s, length jitter ${LENGTH_JITTER}%, publish jitter ${PUBLISH_JITTER}s" >&2
    else
        echo "== run $run_id: $MESSAGES messages, $MODE consumers (up to $replicas) x $HANDLERS handlers, window $WINDOW, ${DELAY_MS}ms per message, lock TTL ${LOCK_TTL}s" >&2
    fi
    uninstall
    # Diagnostics are best effort: a failed snapshot leaves them out of the record, not the run.
    local before after diagnostics=null
    before="$(mktemp)"; after="$(mktemp)"
    python3 "$TOOL_DIR/diagnostics.py" snapshot "$CONTEXT" "$DAPRMQ_NS" "$before" 2>/dev/null || : > "$before"
    helm --kube-context "$CONTEXT" upgrade --install throughput "$CHART" -n "$NS" --create-namespace \
        --set-string runId="$run_id" --set daprmq.namespace="$DAPRMQ_NS" --set workload="$WORKLOAD" \
        --set scaling.mode="$MODE" --set scaling.maxReplicas="$replicas" --set scaling.replicas="$replicas" \
        --set scaling.fastScaleUp="$FAST_SCALE_UP" \
        --set consumer.handlers="$HANDLERS" --set consumer.window="$WINDOW" \
        --set consumer.itemDelayMs="$DELAY_MS" --set consumer.lockTtlSeconds="$LOCK_TTL" \
        --set sessions.count="$SESSIONS" --set sessions.concurrent="$CONCURRENT_SESSIONS" --set sessions.prefetch="$PREFETCH" \
        --set sessions.leaseSeconds="$LEASE" --set sessions.idleTimeoutSeconds="$SESSION_IDLE_TIMEOUT" \
        --set sessions.lengthJitterPercent="$LENGTH_JITTER" --set sessions.publishJitterSeconds="$PUBLISH_JITTER" \
        --set run.messages="$MESSAGES" --set run.publishers="$PUBLISHERS" --set run.timeoutSeconds="$TIMEOUT" \
        --set run.publishSeconds="$PUBLISH_SECONDS" --set-string ledger.connectionString="$LEDGER_CONNECTION" \
        --set ledger.maxStallSeconds="$MAX_STALL" --set ledger.dropEvery="$DROP_EVERY" \
        --set-string run.envLabel="$ENV_LABEL" --set run.gatewayReplicas="$GATEWAY_REPLICAS" \
        --set-string run.serverLabel="kubernetes $CONTEXT" --set-string run.gitSha="$GIT_SHA" \
        --set-string run.gitBranch="$GIT_BRANCH" --set-string run.gitDirty="$GIT_DIRTY" >/dev/null

    # Wait for the Job, noting the most consumer replicas seen (the Job can't see replica counts itself).
    deadline=$((SECONDS + TIMEOUT + 360))
    while :; do
        ready="$(k get deploy throughput-consumer -o jsonpath='{.status.readyReplicas}' 2>/dev/null || true)"
        (( ${ready:-0} > peak )) && peak=${ready:-0}
        succeeded="$(k get job "$job" -o jsonpath='{.status.succeeded}' 2>/dev/null || true)"
        failed="$(k get job "$job" -o jsonpath='{.status.failed}' 2>/dev/null || true)"
        [[ "${succeeded:-0}" -ge 1 || "${failed:-0}" -ge 1 ]] && break
        if (( SECONDS > deadline )); then echo "!! gave up waiting for job $job" >&2; break; fi
        sleep 5
    done

    if [[ -s "$before" ]] && python3 "$TOOL_DIR/diagnostics.py" snapshot "$CONTEXT" "$DAPRMQ_NS" "$after" 2>/dev/null; then
        diagnostics="$(python3 "$TOOL_DIR/diagnostics.py" diff "$before" "$after")" || diagnostics=null
    fi
    rm -f "$before" "$after"

    k logs "job/$job" | grep -v '^RESULT ' | sed 's/^/   /' >&2
    record="$(k logs "job/$job" | sed -n 's/^RESULT //p' | tail -1)"
    if [[ -z "$record" ]]; then
        echo "!! run $run_id: no result record - the run failed before measuring" >&2
        return 1
    fi

    # Saved exactly as the harnesses' PerfResults.Save does: the run in full, and a history line without its timeline.
    python3 - "$record" "$RESULTS_DIR" "$peak" "$diagnostics" "$LEDGER" <<'PY'
import json, os, sys
run = json.loads(sys.argv[1]); out = sys.argv[2]
run["metrics"]["peakReplicas"] = int(sys.argv[3])
run["metrics"]["diagnostics"] = json.loads(sys.argv[4])
os.makedirs(os.path.join(out, "runs"), exist_ok=True)
path = os.path.join(out, "runs", run["runId"] + ".json")
with open(path, "w") as f:
    json.dump(run, f, indent=2)
if sys.argv[5] != "true":
    summary = {k: v for k, v in run.items() if k != "timeline"}
    with open(os.path.join(out, "history.jsonl"), "a") as f:
        f.write(json.dumps(summary, separators=(",", ":")) + "\n")
print(path)
PY
}

IFS=',' read -r -a REPLICAS <<< "$REPLICAS_LIST"
PATHS=()
status=0
for replicas in "${REPLICAS[@]}"; do
    for (( repeat = 1; repeat <= REPEATS; repeat++ )); do
        (( REPEATS > 1 )) && echo "== replicas $replicas, repeat $repeat of $REPEATS" >&2
        if path="$(run_one "$replicas")"; then
            PATHS+=("$path")
        else
            status=1
        fi
    done
done

echo "== results ($RESULTS_DIR)"
python3 - "${PATHS[@]}" <<'PY'
import json, sys
def f(v, d=1): return "-" if v is None else f"{v:,.{d}f}"
# Sessions records have no dead-letter count (each session has its own DLQ) but do count FIFO violations.
print(f"   {'profile':<24} {'drained':<8} {'wall s':>8} {'msg/s':>7} {'efficiency':>10} {'delivery p95 ms':>15} {'peak handlers':>13} {'dead-lettered':>13} {'fifo':>5} {'coord ms':>8} {'actor ms':>8} {'thr wkr%':>8} {'thr gw%':>7}  checks")
for path in sys.argv[1:]:
    r = json.load(open(path)); m = r["metrics"]; failures = r["checks"]["failures"]
    checks = "pass" if r["checks"]["passed"] else "FAIL: " + "; ".join(failures)
    drained = not any(f_.endswith("did not drain") for f_ in failures)
    d = m.get("diagnostics") or {}; lat = d.get("actorCallLatencyMs") or {}; thr = d.get("cpuThrottledPercent") or {}
    print(f"   {r['scenario']['profile']:<24} {str(drained):<8} {f(m['wallClockSeconds']):>8} "
          f"{f(m['messagesPerSecond'], 0):>7} {f(m['efficiency'], 2):>10} {f(m['deliveryLatencyMs']['p95'], 0):>15} "
          f"{m['peakConcurrentHandlers']:>13} {f(m.get('deadLettered'), 0):>13} {f(m.get('fifoViolations'), 0):>5} "
          f"{f(lat.get('coordinator'), 0):>8} {f(lat.get('queueActor'), 0):>8} {f(thr.get('worker')):>8} {f(thr.get('gateway')):>7}  {checks}")
PY
for path in "${PATHS[@]}"; do
    python3 -c 'import json,sys; sys.exit(0 if json.load(open(sys.argv[1]))["checks"]["passed"] else 1)' "$path" || status=1
done
exit $status
