"""python3 eng/bench-compare/test_wf_sustained.py"""
import json
from datetime import datetime, timedelta, timezone
from pathlib import Path
import runpy
import tempfile
import unittest

verify = runpy.run_path(str(Path(__file__).with_name("wf-sustained.py")))["analyze"]


def manifest(directory):
    files = ("Runwick.dll", "Runwick.Harness.dll", "Runwick.Sqlite.dll", "Runwick.Workloads.dll",
             "wf22.sh", "wf22-summary.py", "wf22_limits.py")
    (directory / "sha256sums").write_text("".join(f"{n:064x}  /build/{name}\n" for n, name in enumerate(files)))


def sample(arm, body, index, seconds=1200, warmup=300):
    total, measured = seconds * 4, (seconds - warmup) * 4
    jobs = {"job": total, "wf": 0, "mixed": total // 2}[arm]
    wf = total - jobs
    safety = dict(expectedCompleted=wf, storeCompleted=wf, observedCompleted=wf, committedSteps=wf,
                  sampledRuns=wf, runStates=dict(completed=wf), activationJobsLive=dict(pending=0, reserved=0, running=0),
                  acceptedWorkSafe=True, authorityLost=0, stuckEligibleRuns=0, orphanActivations=0, lostCommittedEffects=0,
                  sampledRunsShort=0, acceptedNeverCompleted=0, doubleResolutions=0, stepBodiesReexecuted=0,
                  completionSeenTwice=0, ordinaryJobsAccepted=jobs, ordinaryJobsFinished=jobs, ordinaryBodiesReturned=jobs,
                  acceptedJobIdsMissing=0, unexpectedOrRepeatedJobIds=0, invalidJobExecutions=0, ordinaryReturnMismatches=0,
                  ordinaryReturnSamples=[], acceptedWorkflowIdsMissing=0, unexpectedOrRepeatedWorkflowIds=0)
    safety["pass"] = True
    lat = dict(count=measured, p50=1, p95=5, p99=10, max=500)
    rec = dict(remaining=0, unknown=0, refused=0, skippedInFlightCap=0, earlyCalls=0, refusalSamples=[],
               refusedByCode={}, unknownByType={}, offered=total, accepted=total, completed=total, completedInWindow=total,
               measuredCompletedInWindow=measured, measuredOffers=measured, measuredCompletedInWindowPct=100,
               offerToAcceptMs=dict(lat, count=total), measuredOfferToAcceptMs=lat, offerToCompletionMs=dict(lat, p99=20))
    timing = {k: dict(scheduleLagMs=dict(count=n), acceptedCallMs=dict(count=n), refusedCallMs=dict(count=0),
                      refusedScheduleLagMs=dict(count=0)) for k, n in (("job", jobs), ("wf", wf))}
    stamp = datetime(2026, 1, 1, tzinfo=timezone.utc) + timedelta(seconds=index * (seconds + 1))
    return dict(scenario="c", store="sqlite", slots=16, arm=arm, steps=int(arm != "job"), bodyMs=body, rate=4,
                producerCalls=8, admission=dict(slots=8, waitExpired=0, queueFull=0), producerTiming=timing,
                startedUtc=stamp.isoformat(), elapsedSeconds=seconds, seconds=seconds, warmupSeconds=warmup,
                completionsPerSec=4, windowCompletionsPerSec=4, drained=True, exitCode=0, serverVersion="test",
                completionClock="settlement", reconcile=rec, safety=safety, scheduledOutstandingPerSecond=[0]*seconds,
                scheduledOldestOutstandingMsPerSecond=[0]*seconds)


class Sustained(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.budgets = dict(store="sqlite", slots=16, rate=4, profiles={})
        self.meta = dict(scenario="c", sustained=1, quick=0, pairs=3, producerCalls=8, store="sqlite", slots=16,
                         rate=4, host="test", commit="test", cores=1, sdk="test", startedUtc="test")
        self.runs = []
        plan = {}
        for i in range(1, 4):
            for body in (0, 10):
                test = f"steady-r4-body{body}"
                plan[test] = ["job", "wf", "mixed"]
                for arm in plan[test]:
                    name = f"r{i}-{test}-{arm}.json"
                    self.budgets["profiles"][f"{arm}-{body}ms"] = dict(oldestMaxMs=250, acceptP99Ms=10, completionP99Ms=20)
                    self.write(name, sample(arm, body, len(self.runs)))
                    self.runs.append(dict(round=i, arm=arm, test=test, file=name, rc=0, baseline="job", before=dict(loadavg="1")))
        self.write("plan.json", plan)
        self.write("meta.json", self.meta)
        manifest(self.root)
        self.write("summary.json", "untouched")
        (self.root / "runs.jsonl").write_text("".join(json.dumps(r)+"\n" for r in self.runs))
        self.name = self.runs[0]["file"]

    def write(self, name, obj):
        (self.root / name).write_text(json.dumps(obj))

    def test_strict_pass_and_unknown_budgets(self):
        report = verify(self.root, self.budgets)
        self.assertTrue(report["windowsPassed"])
        self.assertTrue(report["budgetsMet"])
        self.assertEqual(report["inputsSha256"]["Runwick.Workloads.dll"], f"{3:064x}")
        self.assertEqual(len(report["profiles"]), 6)
        self.assertEqual(len(report["profiles"]["wf-0ms"]["windows"]), 3)
        unassessed = verify(self.root)
        self.assertTrue(unassessed["windowsPassed"])
        self.assertIsNone(unassessed["budgetsMet"])
        self.assertIsNone(unassessed["profiles"]["job-0ms"]["budgets"]["acceptP99Ms"]["met"])
        self.assertEqual(json.loads((self.root / "summary.json").read_text()), "untouched")
        self.assertFalse((self.root / "summary.md").exists())

    def test_require_the_provider_and_validation_scripts_in_the_build_record(self):
        path = self.root / "sha256sums"
        lines = path.read_text().splitlines(keepends=True)
        for missing in ("Runwick.Sqlite.dll", "wf22-summary.py", "Runwick.Workloads.dll"):
            path.write_text("".join(line for line in lines if missing not in line))
            with self.subTest(missing=missing), self.assertRaises(ValueError):
                verify(self.root)

    def test_worst_window_and_block_boundaries(self):
        j = sample("job", 0, 0)
        j["scheduledOutstandingPerSecond"][300:600] = [1]*300
        j["scheduledOldestOutstandingMsPerSecond"][300:600] = [500]*300
        self.write(self.name, j)
        report = verify(self.root, self.budgets)
        self.assertFalse(report["budgetsMet"])
        profile = report["profiles"]["job-0ms"]
        self.assertEqual([b["outstandingMedian"] for b in profile["windows"][0]["blocks"]], [1, 0, 0])
        self.assertFalse(profile["budgets"]["oldestMaxMs"]["met"])
        self.assertTrue(profile["budgets"]["completionP99Ms"]["met"])
        self.assertTrue(profile["budgets"]["acceptP99Ms"]["met"])

    def test_missing_and_exceeded_latency_budgets_are_distinct(self):
        limits = self.budgets["profiles"]["mixed-10ms"]
        del limits["acceptP99Ms"]
        limits["completionP99Ms"] = 19
        report = verify(self.root, self.budgets)
        self.assertFalse(report["budgetsMet"])
        checks = report["profiles"]["mixed-10ms"]["budgets"]
        self.assertIsNone(checks["acceptP99Ms"]["met"])
        self.assertIs(checks["completionP99Ms"]["met"], False)
        self.assertTrue(checks["oldestMaxMs"]["met"])
        with self.assertRaises(ValueError):
            verify(self.root, dict(self.budgets, rate=8))

    def test_reject_contradictory_evidence(self):
        for path, value in (("producerCalls", 2), ("admission.slots", 2), ("admission.queueFull", 1),
                            ("admission.waitExpired", 1), ("reconcile.unknownByType", {"timeout": 1}),
                            ("producerTiming.job.acceptedCallMs.count", 4799), ("reconcile.refused", 1),
                            ("elapsedSeconds", 1199.9), ("safety.acceptedWorkSafe", False),
                            ("startedUtc", sample("wf", 0, 1)["startedUtc"]),
                            ("scheduledOutstandingPerSecond", [0]*1199),
                            ("scheduledOldestOutstandingMsPerSecond", None),
                            ("scheduledOldestOutstandingMsPerSecond", [0]*1199),
                            ("scheduledOldestOutstandingMsPerSecond", [250]+[0]*1199)):
            with self.subTest(path=path):
                j = sample("job", 0, 0)
                target = j
                *keys, field = path.split(".")
                for key in keys:
                    target = target[key]
                target[field] = value
                self.write(self.name, j)
                with self.assertRaises(ValueError):
                    verify(self.root, self.budgets)

    def test_age_cannot_jump_or_contradict_offer_clock(self):
        for age in (1001, 200, -1, True, float("nan")):
            j = sample("job", 0, 0)
            j["scheduledOutstandingPerSecond"][1] = 1
            j["scheduledOldestOutstandingMsPerSecond"][1] = age
            self.write(self.name, j)
            with self.assertRaises(ValueError):
                verify(self.root, self.budgets)

    def test_settled_offers_are_never_outstanding_again(self):
        # All three oldest IDs (0, 1, 2) were due before the first cutoff.
        # Counts can neither omit the last ID at t=1 nor keep the first ID
        # while also advancing the oldest and adding all four new arrivals.
        for counts, ages in (([2, 1, 1], [1000, 1750, 2500]), ([2, 6], [1000, 1500])):
            j = sample("job", 0, 0)
            j["scheduledOutstandingPerSecond"][:len(counts)] = counts
            j["scheduledOldestOutstandingMsPerSecond"][:len(ages)] = ages
            self.write(self.name, j)
            with self.subTest(counts=counts), self.assertRaises(ValueError):
                verify(self.root, self.budgets)

    def test_pending_warmup_offer_cannot_be_younger_than_measurement_window(self):
        j = sample("job", 0, 0)
        j["scheduledOutstandingPerSecond"][-1] = 1
        j["scheduledOldestOutstandingMsPerSecond"][-1] = 250
        j["reconcile"]["completedInWindow"] -= 1
        j["windowCompletionsPerSec"] = 4799 / 1200
        self.write(self.name, j)
        with self.assertRaises(ValueError):
            verify(self.root, self.budgets)

    def test_incomplete_or_short_windows(self):
        for override in (dict(pairs=2), dict(quick=1), dict(sustained=0)):
            self.write("meta.json", dict(self.meta, **override))
            with self.assertRaises(ValueError):
                verify(self.root, self.budgets)


if __name__ == "__main__":
    unittest.main()
