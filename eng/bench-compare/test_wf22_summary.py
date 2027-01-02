"""Run with python3 eng/bench-compare/test_wf22_summary.py."""
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import unittest


class DrainSummary(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.meta = dict(scenario="b", store="sqlite", slots=16, pairs=1, quick=1, rate=200,
                         producerCalls=8, seedCallers=2, commit="test", host="test", cores=1,
                         sdk="test", startedUtc="test")
        self.runs = []
        self.samples = {}
        for arm, steps in dict(job=0, wf1=1, wf10=10, wf100=100).items():
            n = 300 // max(1, steps)
            workflows = n if steps else 0
            safety = dict(expectedCompleted=workflows, observedCompleted=workflows, storeCompleted=workflows,
                          sampledRuns=workflows, runStates=dict(completed=workflows),
                          activationJobsLive=dict(pending=0, reserved=0, running=0),
                          seededJobIdsMatched=True, ordinaryJobsFinished=n, ordinaryBodiesReturned=n,
                          seededWorkflowIdsMatched=True, authorityLost=0, stuckEligibleRuns=0, orphanActivations=0,
                          lostCommittedEffects=0, sampledRunsShort=0, acceptedNeverCompleted=0,
                          doubleResolutions=0, stepBodiesReexecuted=0, completionSeenTwice=0)
            safety["pass"] = True
            self.samples[arm] = dict(scenario="b", store="sqlite", slots=16, arm="wf" if steps else "job",
                                     producerCalls=8, seedCallers=2, payloadBytes=1024, resultBytes=128, bodyMs=0,
                                     drained=True, seconds=1, exitCode=0, steps=steps, n=n, completed=n,
                                     committedSteps=n * steps, completionsPerSec=n, committedStepsPerSec=n * steps,
                                     latencies=dict(checkpointMs=dict(count=n * steps, p99=1)), safety=safety)
            self.runs.append(dict(round=1, test="drain", arm=arm, baseline="job", rc=0,
                                  file=arm + ".json", before=dict(loadavg="1")))

    def check_summary(self, status):
        (self.root / "plan.json").write_text(json.dumps(dict(drain=list(self.samples))))
        (self.root / "meta.json").write_text(json.dumps(self.meta))
        (self.root / "runs.jsonl").write_text("".join(json.dumps(r) + "\n" for r in self.runs))
        for arm, sample in self.samples.items():
            (self.root / (arm + ".json")).write_text(json.dumps(sample))
        result = subprocess.run([sys.executable, Path(__file__).with_name("wf22-summary.py"), self.root],
                                capture_output=True, text=True)
        self.assertNotIn("Traceback", result.stderr)
        self.assertEqual(result.returncode, status, result.stderr + result.stdout)
        if (self.root / "summary.json").exists():
            return json.loads((self.root / "summary.json").read_text())

    def test_product_and_history(self):
        for calls in (8, 2):
            self.meta["producerCalls"] = calls
            for sample in self.samples.values():
                sample["producerCalls"] = calls
            self.assertEqual(self.check_summary(0)["tests"]["drain"]["wf100"]["pairedRatio"]["pairs"], 1)

    def test_swapped_profile(self):
        self.samples["wf1"]["producerCalls"] = 2
        self.assertEqual(self.check_summary(1)["failedRuns"], ["wf1.json"])

    def test_wrong_seed_concurrency(self):
        self.samples["wf10"]["seedCallers"] = 8
        self.assertEqual(self.check_summary(1)["failedRuns"], ["wf10.json"])

    def test_missing_arm(self):
        self.runs.pop()
        self.check_summary(1)

    def test_missing_manifest_profile(self):
        self.meta["producerCalls"] = None
        self.check_summary(1)

    def test_failed_control_removes_all_ratios(self):
        self.samples["job"]["safety"]["ordinaryJobsFinished"] -= 1
        report = self.check_summary(1)
        self.assertEqual(report["failedRuns"], ["job.json"])
        for arm in report["tests"]["drain"].values():
            self.assertEqual(arm["pairedRatio"]["pairs"], 0)


if __name__ == "__main__":
    unittest.main()
