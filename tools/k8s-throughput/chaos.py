#!/usr/bin/env python3
"""Breaks DaprMQ while it drains a backlog, and checks that nothing was lost.

Runs run.sh --ledger, and once messages are being handled, injects one fault after another from a seeded
schedule, waiting for each to recover. The ledger then says whether every accepted message was handled, in
order within its session, and how long the longest stall was. See README.md#chaos.

    chaos.py --context kind-daprmq-e2e --profile rollout                      # a queue, graceful restarts
    chaos.py --context kind-daprmq-e2e --profile crash --workload sessions    # SIGKILL
    chaos.py --context kind-daprmq-e2e --profile crash --seed 1234            # the same faults again
    chaos.py --context kind-daprmq-e2e --profile crash --dry-run              # only print the schedule

Any other option goes to run.sh (--skip-build, --max-stall, --messages, ...).

Exits 0 if every check passed, 1 if one failed, and 3 if the run is inconclusive: it didn't meet all its
faults, or something didn't recover. A failed run's events and faults are saved as CSV beside its record.
"""
import argparse
import json
import math
import os
import random
import re
import signal
import subprocess
import sys
import time
import uuid
from collections import namedtuple
from concurrent.futures import ThreadPoolExecutor

TOOL_DIR = os.path.dirname(os.path.abspath(__file__))
HANDLERS = 10
DELAY_MS = 500
RECOVERY_TIMEOUT = 240
COORDINATOR_WINDOW = 10

# where: daprmq, dapr or test, a namespace. action: delete (graceful), kill (SIGKILL one container),
# rollout (restart the whole deployment) or coordinator (delete the SessionCoordinatorActor's host).
Fault = namedtuple("Fault", "name where selector action container", defaults=[None])
Step = namedtuple("Step", "fault wait pick")

WORKER = "app.kubernetes.io/name=daprmq,app.kubernetes.io/component=worker"
GATEWAY = "app.kubernetes.io/name=daprmq,app.kubernetes.io/component=gateway"
CONSUMER = "app.kubernetes.io/name=daprmq-throughput-test,app.kubernetes.io/component=consumer"

PROFILES = {
    "rollout": [
        Fault("worker-rollout", "daprmq", WORKER, "rollout"),
        Fault("gateway-rollout", "daprmq", GATEWAY, "rollout"),
        Fault("worker-delete", "daprmq", WORKER, "delete"),
        Fault("gateway-delete", "daprmq", GATEWAY, "delete"),
        Fault("consumer-delete", "test", CONSUMER, "delete"),
    ],
    "crash": [
        Fault("worker-kill", "daprmq", WORKER, "kill", "daprmq"),
        Fault("worker-sidecar-kill", "daprmq", WORKER, "kill", "daprd"),
        Fault("gateway-kill", "daprmq", GATEWAY, "kill", "daprmq"),
        Fault("consumer-kill", "test", CONSUMER, "kill", "consumer"),
    ],
    "infra": [
        Fault("postgres-delete", "daprmq", "app.kubernetes.io/name=postgresql,app.kubernetes.io/component=primary", "delete"),
        Fault("placement-delete", "dapr", "app=dapr-placement-server", "delete"),
        Fault("scheduler-delete", "dapr", "app=dapr-scheduler-server", "delete"),
    ],
    "failover": [
        Fault("coordinator-delete", "daprmq", WORKER, "coordinator"),
    ],
}


class Inconclusive(Exception):
    pass


def plan(profile, seed, count, interval):
    """The schedule: every fault of the profile in a random order, then again, until there are `count`."""
    rng = random.Random(f"{profile}/{seed}")
    steps = []
    while len(steps) < count:
        for fault in rng.sample(PROFILES[profile], len(PROFILES[profile])):
            steps.append(Step(fault, round(interval * rng.uniform(2 / 3, 4 / 3), 1), rng.random()))
    return steps[:count]


def backlog(steps, replicas):
    """Enough messages to outlast the schedule, allowing 30s for each recovery and a minute to spare."""
    seconds = sum(s.wait for s in steps) + 30 * len(steps) + 60
    return math.ceil(seconds * replicas * HANDLERS * 1000 / DELAY_MS / 1000) * 1000


def _ready(pod):
    return "deletionTimestamp" not in pod["metadata"] and any(
        c["type"] == "Ready" and c["status"] == "True" for c in pod["status"].get("conditions", []))


def _restarts(pod):
    return sum(c["restartCount"] for c in pod["status"].get("containerStatuses", []))


def recovered(action, before, targets, now):
    """Whether as many pods are ready as before the fault, not counting any it hit that haven't come back."""
    hit = {p["metadata"]["uid"]: _restarts(p) for p in targets}
    back = [p for p in now if _ready(p) and (
        p["metadata"]["uid"] not in hit or (action == "kill" and _restarts(p) > hit[p["metadata"]["uid"]]))]
    return len(back) >= len(before)


def count_claims(metrics):
    return sum(int(float(line.rsplit(" ", 1)[1])) for line in metrics.splitlines() if re.match(
        r'dapr_http_client_completed_count\{.*actors/SessionCoordinatorActor/\{id\}/method/(AcceptSession|ReleaseAndAcceptSession)"', line))


def parse(argv):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter, allow_abbrev=False)
    parser.add_argument("--context", required=True, help="kube context; never taken from the current one")
    parser.add_argument("--profile", required=True, choices=PROFILES)
    parser.add_argument("--workload", choices=["queue", "sessions"])
    parser.add_argument("--seed", default=str(random.SystemRandom().randrange(1_000_000)), help="default: random, and printed")
    parser.add_argument("--count", type=int, help="faults to inject (default: each of the profile's once)")
    parser.add_argument("--interval", type=float, default=30, help="seconds from one recovery to the next fault, +/- a third (default: 30)")
    parser.add_argument("--replicas", type=int, default=5, help="consumers, a fixed number (default: 5)")
    parser.add_argument("--namespace", default="daprmq-throughput")
    parser.add_argument("--daprmq-namespace", default="daprmq")
    parser.add_argument("--dapr-namespace", default="dapr-system")
    parser.add_argument("--out", default=os.path.join(TOOL_DIR, "..", "..", "perf-results"))
    parser.add_argument("--dry-run", action="store_true", help="print the schedule and stop")
    args, rest = parser.parse_known_args(argv)
    if args.profile == "crash" and not args.context.startswith("kind-"):
        parser.error("--profile crash needs a kind cluster: it sends SIGKILL from inside the node")
    if args.profile == "failover" and args.workload == "queue":
        parser.error("--profile failover needs --workload sessions: a plain queue has no coordinator")
    args.workload = args.workload or ("sessions" if args.profile == "failover" else "queue")
    args.count = args.count or len(PROFILES[args.profile])
    return args, rest


def log(message):
    print(f"chaos: {time.strftime('%H:%M:%S')} {message}", flush=True)


class Cluster:
    def __init__(self, args, run_id):
        self.context = args.context
        self.namespaces = {"daprmq": args.daprmq_namespace, "dapr": args.dapr_namespace, "test": args.namespace}
        self.run_id = run_id

    def kubectl(self, *args, **kwargs):
        return subprocess.run(["kubectl", "--context", self.context, *args], check=True, capture_output=True, text=True, **kwargs).stdout

    def pods(self, fault):
        found = json.loads(self.kubectl("-n", self.namespaces[fault.where], "get", "pods", "-l", fault.selector, "-o", "json"))["items"]
        return sorted(found, key=lambda p: p["metadata"]["name"])

    def sql(self, query):
        """Rows of tab-separated text from the ledger. :'run' is the run's id."""
        out = self.kubectl("-n", self.namespaces["test"], "exec", "-i", "throughput-ledger-0", "--", "psql", "-U", "postgres", "-d", "ledger",
                           "-v", "ON_ERROR_STOP=1", "-v", f"run=tp-{self.run_id}", "-qAt", "-F", "\t", input=query)
        return [line.split("\t") for line in out.splitlines()]

    def progress(self):
        """(messages completed, messages accepted but not completed)."""
        completed, accepted = self.sql(
            "SELECT count(DISTINCT message_id) FILTER (WHERE kind = 'completed'), count(DISTINCT message_id) FILTER (WHERE kind = 'accepted') "
            "FROM events WHERE run_id = :'run'")[0]
        return int(completed), int(accepted) - int(completed)

    def _claims(self, pod):
        try:
            return count_claims(self.kubectl("get", "--raw", f"/api/v1/namespaces/{self.namespaces['daprmq']}/pods/{pod}:9090/proxy/metrics"))
        except subprocess.CalledProcessError:
            return 0

    def coordinator_host(self, pods):
        """The worker whose daprd handed its app the most session claims over a few seconds."""
        names = [p["metadata"]["name"] for p in pods]
        with ThreadPoolExecutor(len(names)) as pool:
            before = list(pool.map(self._claims, names))
            time.sleep(COORDINATOR_WINDOW)
            rises = [after - b for after, b in zip(pool.map(self._claims, names), before)]
        if max(rises) <= 0:
            raise Inconclusive("no worker's daprd handed the session coordinator any claims")
        return pods[rises.index(max(rises))]

    def inject(self, step):
        """Applies the fault. Returns (the pods there were, the pods it hit)."""
        fault, before = step.fault, [p for p in self.pods(step.fault) if _ready(p)]
        namespace = self.namespaces[fault.where]
        if not before:
            raise Inconclusive(f"{fault.name}: no ready pod matches {fault.selector} in {namespace}")
        if fault.action == "rollout":
            self.kubectl("-n", namespace, "rollout", "restart", "deployment", "-l", fault.selector)
            return before, before

        target = self.coordinator_host(before) if fault.action == "coordinator" else before[int(step.pick * len(before))]
        name = target["metadata"]["name"]
        if fault.action == "kill":
            # From the node, as the kernel's OOM killer would: a forced delete still sends SIGTERM first.
            subprocess.run(["docker", "exec", target["spec"]["nodeName"], "sh", "-ec",
                            'id=$(crictl ps -q --name "^$3$" --label "io.kubernetes.pod.namespace=$1" --label "io.kubernetes.pod.name=$2")\n'
                            'kill -9 "$(crictl inspect -o go-template --template "{{.info.pid}}" "$id")"',
                            "sh", namespace, name, fault.container], check=True, capture_output=True, text=True)
        else:
            self.kubectl("-n", namespace, "delete", "pod", name, "--wait=false")
        return before, [target]

    def wait_recovered(self, fault, before, targets):
        deadline = time.monotonic() + RECOVERY_TIMEOUT
        while time.monotonic() < deadline:
            time.sleep(1)
            if recovered(fault.action, before, targets, self.pods(fault)):
                return
        raise Inconclusive(f"{fault.name}: the pods weren't ready again within {RECOVERY_TIMEOUT}s")


def wait_while_running(run, seconds):
    try:
        run.wait(seconds)
    except subprocess.TimeoutExpired:
        return
    raise Inconclusive(f"the run ended (exit {run.returncode}) before every fault was injected")


def inject_all(cluster, run, steps):
    while True:
        wait_while_running(run, 2)
        try:
            if cluster.progress()[0] > 0:
                break
        except (subprocess.CalledProcessError, IndexError):
            pass  # the ledger or its tables aren't there yet
    log("messages are being handled")

    for number, step in enumerate(steps, 1):
        wait_while_running(run, step.wait)
        before, targets = cluster.inject(step)
        names = " ".join(t["metadata"]["name"] for t in targets)
        fault_id = uuid.uuid4()
        # Read after the fault, so that a backlog here means the fault met one.
        remaining = cluster.progress()[1]
        cluster.sql(f"INSERT INTO faults (id, run_id, name, targets) VALUES ('{fault_id}', :'run', '{step.fault.name}', '{names}')")
        log(f"fault {number}/{len(steps)}: {step.fault.name} ({names}), {remaining} messages remaining")
        if remaining <= 0:
            raise Inconclusive(f"{step.fault.name} came after the backlog had drained; use more --messages")
        cluster.wait_recovered(step.fault, before, targets)
        cluster.sql(f"UPDATE faults SET recovered_at = clock_timestamp() WHERE id = '{fault_id}'")
    log("every fault was injected, and recovered from")


def stop(run):
    """Stops run.sh and its children; it uninstalls its release on the way out."""
    if run.poll() is None:
        os.killpg(run.pid, signal.SIGTERM)
        try:
            run.wait(60)
        except subprocess.TimeoutExpired:
            os.killpg(run.pid, signal.SIGKILL)


def report(cluster):
    rows = cluster.sql("SELECT to_char(at, 'HH24:MI:SS'), name, coalesce(round(ready_seconds::numeric, 1)::text, '-'), "
                       "round(longest_stall_seconds::numeric, 1), targets FROM fault_effects WHERE run_id = :'run' ORDER BY at")
    print(f"chaos: {'at (UTC)':<9} {'fault':<20} {'ready after s':>13} {'longest stall s':>15}  pods")
    for at, name, ready, stall, targets in rows:
        print(f"chaos: {at:<9} {name:<20} {ready:>13} {stall:>15}  {targets}")


def save_evidence(cluster, out):
    os.makedirs(out, exist_ok=True)
    for table in ("events", "faults"):
        path = os.path.join(out, f"tp-{cluster.run_id}-{table}.csv")
        with open(path, "w") as f:
            f.write(cluster.kubectl("-n", cluster.namespaces["test"], "exec", "throughput-ledger-0", "--", "psql", "-U", "postgres", "-d", "ledger", "-c",
                                    f"COPY (SELECT * FROM {table} WHERE run_id = 'tp-{cluster.run_id}' ORDER BY at) TO STDOUT WITH CSV HEADER"))
        log(f"saved {os.path.normpath(path)}")


def main(argv):
    args, rest = parse(argv)
    steps = plan(args.profile, args.seed, args.count, args.interval)
    replay = f"chaos.py --context {args.context} --profile {args.profile} --workload {args.workload} --seed {args.seed}" \
             f" --count {args.count} --interval {args.interval:g} --replicas {args.replicas}"
    log(f"{args.profile} on {args.workload}, seed {args.seed}. To replay the schedule: {replay}")
    for step in steps:
        print(f"chaos:   after {step.wait:>5}s  {step.fault.name}")
    if args.dry_run:
        return 0

    run_id = time.strftime("%Y%m%d%H%M%S", time.gmtime()) + f"-{random.SystemRandom().randrange(16 ** 4):04x}"
    messages = backlog(steps, args.replicas)
    cluster = Cluster(args, run_id)
    # argparse in run.sh is last-wins, so anything in `rest` overrides the sizing here.
    run = subprocess.Popen([os.path.join(TOOL_DIR, "run.sh"), "--context", args.context, "--namespace", args.namespace,
                            "--daprmq-namespace", args.daprmq_namespace, "--out", args.out, "--run-id", run_id,
                            "--ledger", "--fixed", "--replicas", str(args.replicas), "--workload", args.workload,
                            "--handlers", str(HANDLERS), "--concurrent-sessions", str(HANDLERS), "--delay-ms", str(DELAY_MS),
                            "--messages", str(messages), "--sessions", str(messages // 50),
                            "--publish-seconds", "60", "--publish-jitter", "60", *rest], start_new_session=True)
    inconclusive = None
    try:
        inject_all(cluster, run, steps)
        run.wait()
    except Inconclusive as ex:
        inconclusive = str(ex)
    except subprocess.CalledProcessError as ex:
        inconclusive = f"{' '.join(ex.cmd[:6])}...: {(ex.stderr or '').strip()}"
    finally:
        # Also on Ctrl-C: giving up must not leave a run going on the cluster.
        stop(run)

    status = 3 if inconclusive else 1 if run.returncode else 0
    try:
        report(cluster)
        if status:
            save_evidence(cluster, os.path.join(args.out, "chaos"))
    except subprocess.CalledProcessError as ex:
        log(f"couldn't read the ledger: {(ex.stderr or '').strip()}")
    log({0: "PASS", 1: "FAIL: see the run's checks above", 3: f"INCONCLUSIVE: {inconclusive}"}[status])
    if status:
        log(f"to replay the schedule: {replay}")
    return status


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
