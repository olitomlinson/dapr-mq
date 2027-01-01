"""Tests for chaos.py: python3 -m unittest discover -s tools/k8s-throughput -p 'test_*.py'"""
import unittest

import chaos


def pod(name, uid=None, ready=True, deleting=False, restarts=0):
    meta = {"name": name, "uid": uid or name}
    if deleting:
        meta["deletionTimestamp"] = "2027-01-01T00:00:00Z"
    return {"metadata": meta, "spec": {"nodeName": "node"},
            "status": {"conditions": [{"type": "Ready", "status": "True" if ready else "False"}],
                       "containerStatuses": [{"name": "app", "restartCount": restarts}]}}


class PlanTest(unittest.TestCase):
    def test_the_same_seed_gives_the_same_schedule(self):
        self.assertEqual(chaos.plan("crash", "7", 9, 45), chaos.plan("crash", "7", 9, 45))
        self.assertNotEqual(chaos.plan("crash", "7", 9, 45), chaos.plan("crash", "8", 9, 45))

    def test_every_fault_comes_up_once_before_any_repeats(self):
        for profile, faults in chaos.PROFILES.items():
            steps = chaos.plan(profile, "1", 2 * len(faults), 45)
            names = [s.fault.name for s in steps]
            self.assertEqual(sorted(names[:len(faults)]), sorted(f.name for f in faults))
            self.assertEqual(sorted(names[len(faults):]), sorted(f.name for f in faults))

    def test_waits_stay_within_a_third_of_the_interval(self):
        for step in chaos.plan("rollout", "3", 50, 30):
            self.assertTrue(20 <= step.wait <= 40, step.wait)

    def test_no_fault_can_reach_the_ledger_or_the_run_job(self):
        ledger = {"app.kubernetes.io/name": "throughput-ledger"}
        job = {"app.kubernetes.io/name": "daprmq-throughput-test", "app.kubernetes.io/component": "run"}
        for faults in chaos.PROFILES.values():
            for fault in faults:
                wanted = dict(part.split("=") for part in fault.selector.split(","))
                for labels in (ledger, job):
                    self.assertFalse(wanted.items() <= labels.items(), fault.name)


class RecoveredTest(unittest.TestCase):
    def test_a_deleted_pod_has_recovered_once_a_replacement_is_ready(self):
        before = [pod("a"), pod("b")]
        self.assertFalse(chaos.recovered("delete", before, before[:1], before), "nothing has happened yet")
        self.assertFalse(chaos.recovered("delete", before, before[:1], [pod("a", deleting=True), pod("b")]))
        self.assertFalse(chaos.recovered("delete", before, before[:1], [pod("b"), pod("c", ready=False)]))
        self.assertTrue(chaos.recovered("delete", before, before[:1], [pod("a", deleting=True), pod("b"), pod("c")]))

    def test_a_stateful_pod_comes_back_under_its_own_name(self):
        before = [pod("pg-0", uid="1")]
        self.assertFalse(chaos.recovered("delete", before, before, [pod("pg-0", uid="1")]))
        self.assertTrue(chaos.recovered("delete", before, before, [pod("pg-0", uid="2")]))

    def test_a_killed_container_has_recovered_once_it_restarted_and_is_ready(self):
        before = [pod("a", restarts=1), pod("b")]
        self.assertFalse(chaos.recovered("kill", before, before[:1], before), "still reported as it was")
        self.assertFalse(chaos.recovered("kill", before, before[:1], [pod("a", restarts=2, ready=False), pod("b")]))
        self.assertTrue(chaos.recovered("kill", before, before[:1], [pod("a", restarts=2), pod("b")]))

    def test_a_rollout_has_recovered_once_every_pod_is_new(self):
        before = [pod("a"), pod("b")]
        self.assertFalse(chaos.recovered("rollout", before, before, [pod("b"), pod("c")]))
        self.assertTrue(chaos.recovered("rollout", before, before, [pod("b", deleting=True), pod("c"), pod("d")]))


class SizingTest(unittest.TestCase):
    def test_the_backlog_outlasts_the_schedule(self):
        steps = chaos.plan("crash", "1", 4, 45)
        messages = chaos.backlog(steps, replicas=5)
        drain_seconds = messages / (5 * chaos.HANDLERS * 1000 / chaos.DELAY_MS)
        self.assertGreater(drain_seconds, sum(s.wait for s in steps) + 4 * 30)
        self.assertEqual(messages % 1000, 0)


class ArgumentsTest(unittest.TestCase):
    def test_a_context_is_required(self):
        with self.assertRaises(SystemExit):
            chaos.parse(["--profile", "rollout"])

    def test_crash_needs_a_kind_cluster(self):
        # Only a kind node can be entered to send SIGKILL; anywhere else may not be a test cluster at all.
        with self.assertRaises(SystemExit):
            chaos.parse(["--profile", "crash", "--context", "prod"])
        chaos.parse(["--profile", "crash", "--context", "kind-x"])

    def test_failover_is_about_sessions(self):
        self.assertEqual(chaos.parse(["--profile", "failover", "--context", "c"])[0].workload, "sessions")
        with self.assertRaises(SystemExit):
            chaos.parse(["--profile", "failover", "--context", "c", "--workload", "queue"])

    def test_other_options_go_to_run_sh(self):
        args, rest = chaos.parse(["--profile", "rollout", "--context", "c", "--skip-build", "--max-stall", "60"])
        self.assertEqual(rest, ["--skip-build", "--max-stall", "60"])


class ClaimsTest(unittest.TestCase):
    def test_counts_only_the_coordinators_claims(self):
        metrics = ('dapr_http_client_completed_count{path="actors/SessionCoordinatorActor/{id}/method/AcceptSession",status="200"} 5\n'
                   'dapr_http_client_completed_count{path="actors/SessionCoordinatorActor/{id}/method/ReleaseAndAcceptSession",status="200"} 7\n'
                   'dapr_http_client_completed_count{path="actors/SessionCoordinatorActor/{id}/method/RenewSessionLease",status="200"} 99\n')
        self.assertEqual(chaos.count_claims(metrics), 12)


if __name__ == "__main__":
    unittest.main()
