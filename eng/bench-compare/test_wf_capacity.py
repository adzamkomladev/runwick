from copy import deepcopy
import json
from pathlib import Path
import runpy
import unittest
import subprocess
import tempfile
from wf_evidence import check_producers
from test_wf_sustained import manifest, sample

capacity = runpy.run_path(str(Path(__file__).with_name("wf-capacity.py")))
bracket, verdict = capacity["bracket"], capacity["verdict"]


class CapacityEvidence(unittest.TestCase):
    """A full ledger with one mixed-arm refusal during warm-up."""
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        meta = dict(scenario="c", sustained=0, quick=0, pairs=1, producerCalls=8, store="sqlite", slots=16,
                    rate=4, host="test", commit="test", cores=1, sdk="test", startedUtc="test")
        (self.root / "meta.json").write_text(json.dumps(meta))
        manifest(self.root)
        runs, plan = [], {}
        for body in (0, 10):
            test = f"steady-r4-body{body}"
            plan[test] = ["job", "wf", "mixed"]
            for arm in plan[test]:
                row = sample(arm, body, len(runs), 300, 60)
                name = f"r1-{test}-{arm}.json"
                (self.root / name).write_text(json.dumps(row))
                runs.append(dict(round=1, arm=arm, test=test, file=name, rc=0, baseline="job", before=dict(loadavg="1")))
        runs[-1]["rc"] = 3
        (self.root / "plan.json").write_text(json.dumps(plan))
        (self.root / "runs.jsonl").write_text("".join(json.dumps(r)+"\n" for r in runs))
        self.path = self.root / runs[-1]["file"]
        row.update(exitCode=3, completionsPerSec=1199 / 300, windowCompletionsPerSec=1199 / 300,
                   scheduledOutstandingPerSecond=[1]*300,
                   scheduledOldestOutstandingMsPerSecond=[i*1000 for i in range(1, 301)])
        row["safety"].update(ordinaryJobsAccepted=599, ordinaryJobsFinished=599, ordinaryBodiesReturned=599)
        row["safety"]["pass"] = False
        row["reconcile"].update(accepted=1199, completed=1199, completedInWindow=1199, refused=1,
                                refusedByCode={"local_capacity_exceeded": 1},
                                refusalSamples=[dict(sequence=0, kind="job", code="local_capacity_exceeded",
                                                     dueMs=0, startMs=0.1, endMs=1000.2)])
        row["reconcile"]["offerToAcceptMs"]["count"] -= 1
        row["admission"]["waitExpired"] = 1
        row["producerTiming"]["job"].update(acceptedCallMs=dict(count=599), refusedCallMs=dict(count=1),
                                            refusedScheduleLagMs=dict(count=1))
        self.row = row

    def analyze(self, row):
        self.path.write_text(json.dumps(row))
        return capacity["analyze"]([self.root])["mixed-10ms"]

    def test_only_a_reconciled_refusal_establishes_an_upper_bound(self):
        self.assertEqual(self.analyze(self.row)["missed"], 4)
        for path, value in (("safety.activationJobsLive.running", 1), ("safety.runStates.waiting", 1),
                            ("safety.sampledRunsShort", 1), ("safety.sampledRuns", 0),
                            ("safety.ordinaryReturnSamples", [{"sequence": 1}]), ("elapsedSeconds", 1),
                            ("reconcile.measuredOfferToAcceptMs.count", 959),
                            ("reconcile.measuredCompletedInWindowPct", 90), ("completionsPerSec", 40)):
            row = deepcopy(self.row)
            *keys, field = path.split(".")
            target = row
            for key in keys:
                target = target[key]
            target[field] = value
            with self.subTest(path=path), self.assertRaises(ValueError):
                self.analyze(row)

    def test_a_known_refusal_remains_outstanding_even_in_a_legacy_build(self):
        del self.row["scheduledOldestOutstandingMsPerSecond"]
        self.assertEqual(self.analyze(self.row)["missed"], 4)
        self.row["scheduledOutstandingPerSecond"][25] = 0
        with self.assertRaises(ValueError):
            self.analyze(self.row)

    def test_overlap_with_another_arm_invalidates_the_screen(self):
        self.row["startedUtc"] = sample("wf", 10, 4, 300, 60)["startedUtc"]
        with self.assertRaisesRegex(ValueError, "overlap"):
            self.analyze(self.row)

    def test_refusal_samples_must_fit_the_offer_clock_and_denied_counts(self):
        for field, value in (("sequence", 1), ("kind", "wf"), ("code", "unknown"), ("dueMs", .01), ("endMs", 0)):
            row = deepcopy(self.row)
            row["reconcile"]["refusalSamples"][0][field] = value
            with self.subTest(field=field), self.assertRaises(ValueError):
                check_producers(row)


class Capacity(unittest.TestCase):
    def test_age_blocks_keep_missing_data_distinct_from_zero(self):
        metrics = capacity["backlog_metrics"]
        j = dict(rate=4, scheduledOutstandingPerSecond=[0] * 60 + [1] * 160 + [0] * 80)
        self.assertIsNone(metrics(j)["oldestMaxMs1"])
        ages = [0] * 60 + [500 + i * 1000 for i in range(160)] + [0] * 80
        j["scheduledOldestOutstandingMsPerSecond"] = ages
        self.assertEqual([79500, 159500, 0], [metrics(j)[f"oldestMaxMs{k}"] for k in (1, 2, 3)])
        for bad in (None, [200] + ages[1:], ages[1:], ages[:-1] + [10], ages[:60] + [1100] + ages[61:], [0] * 300):
            with self.assertRaises(ValueError):
                metrics(dict(j, scheduledOldestOutstandingMsPerSecond=bad))

    def test_resume_rejects_replaced_provider_before_next_rate(self):
        with tempfile.TemporaryDirectory() as raw:
            root = Path(raw)
            dll = root / "Runwick.Workloads.dll"
            provider = root / "Runwick.Sqlite.dll"
            dll.touch()
            provider.touch()
            files = [Path(__file__).resolve().with_name(name) for name in ("wf22.sh", "wf22-summary.py", "wf22_limits.py")]
            (root / "sha256sums").write_bytes(subprocess.check_output(["sha256sum", dll, provider, *files]))
            capacity["check_inputs"](root, dll)
            provider.write_bytes(b"replacement")
            with self.assertRaisesRegex(ValueError, "changed"):
                capacity["check_inputs"](root, dll)

    def test_refusing_mixed_arm_must_reconcile_accepted_jobs_and_workflows_separately(self):
        def counts(accepted, refused):
            return dict(scheduleLagMs=dict(count=accepted+refused), acceptedCallMs=dict(count=accepted),
                        refusedCallMs=dict(count=refused), refusedScheduleLagMs=dict(count=refused))
        j = dict(arm="mixed", rate=4, producerTiming=dict(job=counts(600, 0), wf=counts(599, 1)),
                 admission=dict(slots=8, queueFull=0, waitExpired=1),
                 safety=dict(ordinaryJobsAccepted=600, ordinaryJobsFinished=600, ordinaryBodiesReturned=600,
                             expectedCompleted=599, observedCompleted=599, storeCompleted=599, committedSteps=599),
                 reconcile=dict(offered=1200, accepted=1199, refused=1, skippedInFlightCap=0, unknownByType={},
                                refusedByCode={"local_capacity_exceeded": 1}, refusalSamples=[
                                    dict(sequence=1, code="local_capacity_exceeded", kind="wf",
                                         dueMs=250, startMs=251, endMs=1252)]))
        check_producers(j)
        for field, update in (("safety", dict(ordinaryJobsFinished=599, storeCompleted=600)),
                              ("admission", dict(queueFull=1)), ("reconcile", dict(refusedByCode={})),
                              ("producerTiming", dict(job=counts(599, 1), wf=counts(600, 0)))):
            with self.subTest(field=field), self.assertRaises(ValueError):
                check_producers({**j, field: {**j[field], **update}})

    def test_search_requires_all_six_profiles_and_never_averages_rates(self):
        choose = capacity["next_rate"]
        profiles = {f"{arm}-{body}ms": bracket({4: True}) for arm in ("job", "wf", "mixed") for body in (0, 10)}
        profiles["mixed-10ms"] = bracket({4: False})
        self.assertEqual(2, choose(profiles))
        profiles["job-0ms"] = bracket({4: None})
        with self.assertRaises(ValueError):
            choose(profiles)
        del profiles["job-0ms"]
        with self.assertRaises(ValueError):
            choose(profiles)
        self.assertIsNone(choose(dict.fromkeys([*profiles, "job-0ms"], bracket({10: True, 11: False}))))

    def test_focus_can_narrow_an_independent_profile_but_never_ignore_failed_safety(self):
        choose = capacity["next_rate"]
        profiles = {name: bracket({64: True}) for name in capacity["PROFILES"]}
        profiles["mixed-0ms"] = bracket({68: False, 128: True})
        profiles["wf-0ms"] = bracket({72: True, 80: False})
        for focus in (None, "mixed-0ms", "unknown"):
            with self.assertRaises(ValueError):
                choose(profiles, focus)
        self.assertEqual(76, choose(profiles, "wf-0ms"))
        profiles["wf-0ms"] = bracket({72: True, 76: False})
        self.assertIsNone(choose(profiles, "wf-0ms"))
        profiles["job-10ms"] = bracket({64: None})
        with self.assertRaises(ValueError):
            choose(profiles, "wf-0ms")
        del profiles["job-10ms"]
        with self.assertRaises(ValueError):
            choose(profiles, "wf-0ms")

    def test_find_the_first_miss_then_bisect(self):
        self.assertEqual(4, bracket({})["nextRate"])
        self.assertEqual(2, bracket({4: False})["nextRate"])
        self.assertEqual(8, bracket({4: True})["nextRate"])
        self.assertEqual(6, bracket({4: True, 8: False})["nextRate"])
        self.assertEqual("screened", bracket({10: True, 11: False})["status"])
        self.assertEqual("inconsistent", bracket({4: False, 8: True})["status"])
        self.assertEqual("invalid evidence", bracket({4: None})["status"])

    def test_mixed_refusal_is_a_bound_only_when_accepted_work_is_safe(self):
        rec = dict(remaining=0, unknown=0, earlyCalls=0, accepted=1199, completed=1199, offered=1200,
                   measuredCompletedInWindow=958, measuredOffers=960, refused=1, skippedInFlightCap=0)
        j = dict(arm="mixed", reconcile=rec, exitCode=3, drained=True, completionClock="settlement",
                 safety=dict(authorityLost=0, **{"pass": False}))
        self.assertIsNone(verdict(j, False))
        j["safety"]["acceptedWorkSafe"] = True
        self.assertIs(verdict(j, False), False)
        self.assertIsNone(verdict(dict(j, exitCode=0, safety={**j["safety"], "pass": True}), False))
        j["safety"]["lostCommittedEffects"] = 1
        self.assertIsNone(verdict(j, False))

    def test_growth_lowers_the_bound_but_an_unresolved_offer_invalidates_it(self):
        rec = dict(remaining=0, unknown=0, earlyCalls=0, accepted=1200, completed=1200, offered=1200,
                   completedInWindow=1197, measuredCompletedInWindow=957, measuredOffers=960,
                   refused=0, skippedInFlightCap=0)
        j = dict(reconcile=rec, exitCode=0, drained=True, completionClock="settlement",
                 safety=dict(authorityLost=0, acceptedWorkSafe=True, **{"pass": True}), scheduledOutstandingPerSecond=[3] * 300)
        self.assertIs(verdict(j, True), True)
        j["scheduledOutstandingPerSecond"] = [0] * 60 + [1] * 80 + [2] * 80 + [3] * 80
        self.assertIs(verdict(j, True), False)
        rec["unknown"] = 1
        self.assertIsNone(verdict(j, False))


if __name__ == "__main__":
    unittest.main()
