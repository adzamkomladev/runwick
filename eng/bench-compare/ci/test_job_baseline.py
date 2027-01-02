"""Run with python3 eng/bench-compare/ci/test_job_baseline.py."""
import json
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


class JobBaseline(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.out = Path(tmp.name)
        args = ["run.py", "--workload", "normal", "--system", "runwick-sqlite", "--producer-calls", "8",
                "--head-root", str(self.out / "head"), "--base-root", str(self.out / "base"), "--out", tmp.name]
        with patch.object(sys, "argv", args):
            self.driver = runpy.run_path(str(Path(__file__).with_name("run.py")))
        self.report = runpy.run_path(str(Path(__file__).with_name("job_pairs.py")))["report"]

    def drains(self, claims=False, fresh=False):
        for rnd in range(1, 6):
            for i, base in enumerate((False, True) if rnd % 2 else (True, False)):
                system = "runwick-pg" + ("@base" if base else "")
                path = self.out / f"{system}--normal--drain-w1--r{rnd}.json"
                settings = dict(mode="drain", store="postgres", workerSlots=1, callers=8,
                                payloadBytes=1024, producerSlots=8, usage=True, jobMs=0)
                if claims:
                    settings.update(claimAhead=0, claimsInFlight=1 if base else 2)
                row = dict(system=system, test="drain-w1", round=rnd, trace=False, workload="normal",
                           startedNs=rnd*2+i, build=dict(commit="abc", sha256="hash"), ok=True, complete=True,
                           result=dict(mode="drain", jobs=100, completionsPerSec=100, settings=settings,
                                       readyBeforeStart=dict(pending=100), drained=True, finished=100, invocations=100),
                           outcome=dict(accepted=100, succeeded=100, failed=0),
                           derived=dict(timed=dict(seconds=1), confirmedPerSec_workerStart=100 if base else 101))
                if fresh:
                    row.update(freshStore=dict(id=str(row["startedNs"]), imageId="pg-18"))
                path.write_text(json.dumps(row))
        return path, row

    def test_paired_drain_checks_accounting_and_uses_worker_start(self):
        path, row = self.drains()
        row["derived"]["confirmedPerSec_workerStart"] = 110
        path.write_text(json.dumps(row))
        summary = self.report(self.out, ["drain-w1"], 5)
        self.assertTrue(summary["identicalBuilds"])
        rate = summary["tests"]["drain-w1"]["confirmedPerSec"]
        self.assertEqual(1.01, rate["pairedMedian"])
        self.assertFalse(rate["withinFivePercent"])
        self.assertIn("confirmedPerSec", summary["diagnostics"]["drain-w1"]["controlIssues"][0])
        row["result"]["readyBeforeStart"]["pending"] -= 1
        path.write_text(json.dumps(row))
        with self.assertRaisesRegex(ValueError, "incorrectly seeded"):
            self.report(self.out, ["drain-w1"], 5)
        row["outcome"]["succeeded"] -= 1
        path.write_text(json.dumps(row))
        with self.assertRaisesRegex(ValueError, "Unfinished"):
            self.report(self.out, ["drain-w1"], 5)
        path.unlink()
        with self.assertRaisesRegex(ValueError, "Missing"):
            self.report(self.out, ["drain-w1"], 5)

    def test_identical_build_is_not_a_noise_control_when_settings_differ(self):
        path, row = self.drains(claims=True)
        summary = self.report(self.out, ["drain-w1"], 5)
        self.assertTrue(summary["identicalBuilds"])
        self.assertEqual(["different settings"], summary["diagnostics"]["drain-w1"]["controlIssues"])
        row["result"]["settings"]["producerSlots"] = 2
        path.write_text(json.dumps(row))
        with self.assertRaisesRegex(ValueError, "settings changed"):
            self.report(self.out, ["drain-w1"], 5)

    def test_disposable_stores_are_distinct_on_the_same_image(self):
        path, row = self.drains(fresh=True)
        summary = self.report(self.out, ["drain-w1"], 5)
        self.assertEqual("pg-18", summary["freshStoreImage"])
        self.assertEqual([], summary["diagnostics"]["drain-w1"]["controlIssues"])
        for server in [dict(id="2", imageId="pg-18"), dict(id="11", imageId="other"), None]:
            row["freshStore"] = server
            path.write_text(json.dumps(row))
            with self.assertRaisesRegex(ValueError, "server|fresh stores"):
                self.report(self.out, ["drain-w1"], 5)
        self.drains()
        (self.out / "manifest-runwick-pg-normal.json").write_text('{"freshStores":true}')
        with self.assertRaisesRegex(ValueError, "manifest"):
            self.report(self.out, ["drain-w1"], 5)

    def test_steady_uses_actual_offers_and_never_grants_a_ratio_for_refusals(self):
        report = self.report
        def finish(count):
            return dict(completed=count, latencySamples=count, invocations=count, inserted=count,
                        completedByEndOfOffers=count-2, clocks=dict(completedDuringOffers=count-2, secondsToClearAfterOffers=.02))

        for rnd in range(1, 6):
            for i, base in enumerate((False, True) if rnd % 2 else (True, False)):
                system = "runwick-pg" + ("@base" if base else "")
                path = self.out / f"{system}--normal--steady-100--r{rnd}.json"
                n = 3000 + i
                row = dict(system=system, test="steady-100", round=rnd, trace=False, workload="normal",
                           startedNs=rnd*2+i, build=dict(commit="abc", sha256="hash"), ok=True, complete=True,
                           result=dict(mode="steady", offered=n, seconds=30, offeredPerSec=100, **finish(n),
                                       settings=dict(mode="steady", store="postgres", workerSlots=16, callers=16,
                                                     payloadBytes=1024, producerSlots=16, usage=True, jobMs=0),
                                       completionsPerSec=100, latencyMs=dict(p99=5)),
                           derived=dict(timed=dict(seconds=30.02)),
                           outcome=dict(accepted=n, succeeded=n, failed=0))
                path.write_text(json.dumps(row))
        self.assertIn("steady-100", report(self.out, ["steady-100"], 5)["tests"])
        row["result"]["latencySamples"] -= 1
        path.write_text(json.dumps(row))
        with self.assertRaisesRegex(ValueError, "latency samples"):
            report(self.out, ["steady-100"], 5)
        row["result"].update(latencySamples=n, completedByEndOfOffers=n+1)
        path.write_text(json.dumps(row))
        with self.assertRaisesRegex(ValueError, "offer window"):
            report(self.out, ["steady-100"], 5)
        row["result"].update(offered=2996, **finish(2996))
        row["outcome"].update(accepted=2996, succeeded=2996)
        path.write_text(json.dumps(row))
        short = report(self.out, ["steady-100"], 5)
        self.assertEqual({}, short["tests"])
        self.assertEqual(2996, short["offSchedule"]["steady-100"][0]["offered"])
        row["result"].update(offered=n, failedDispatch=1, **finish(n-1))
        row["outcome"].update(accepted=n-1, succeeded=n-1)
        path.write_text(json.dumps(row))
        result = report(self.out, ["steady-100"], 5)
        self.assertEqual({}, result["tests"])
        self.assertEqual(1, result["refusedCases"]["steady-100"][0]["count"])

    def test_fresh_store_never_removes_an_existing_container_on_a_name_conflict(self):
        with patch.object(subprocess, "check_output", side_effect=subprocess.CalledProcessError(125, "docker run")), \
                patch.object(subprocess, "run") as run:
            with self.assertRaises(subprocess.CalledProcessError):
                self.driver["reset_store"]("bench-redis")
            self.driver["remove_owned_store"]("bench-redis")
            run.assert_not_called()

    def test_fresh_store_replacement_targets_the_returned_id_only(self):
        with patch.object(subprocess, "check_output", side_effect=["id-one", "image", "id-two", "image"]) as launch, \
                patch.object(subprocess, "run", return_value=subprocess.CompletedProcess([], 0)) as run:
            self.driver["reset_store"]("bench-redis")
            second = self.driver["reset_store"]("bench-redis")
            self.assertEqual(dict(id="id-two", imageId="image"), second)
            self.driver["remove_owned_store"]("bench-redis")
            self.assertEqual([["docker", "rm", "-fv", i] for i in ("id-one", "id-two")],
                             [c.args[0] for c in run.call_args_list if c.args[0][1] == "rm"])
            command = launch.call_args_list[0].args[0]
            self.assertEqual("always", command[command.index("--appendfsync") + 1])
            self.assertIn("127.0.0.1:56392:6379", command)

    def test_timed_pressure_and_aof_growth_require_observed_stable_endpoints(self):
        start = dict(sampleNs=1000000000, pressureUs=dict(cpu=10, io=1), app=[1], store=None,
                     counters=dict(aof_current_size=100, aof_rewrites=1, aof_rewrite_in_progress=0))
        end = dict(sampleNs=3000000000, pressureUs=dict(cpu=2010, io=0), app=[2], store=None)
        def timed(**changes):
            return self.driver["timed"]({"timed-start": start, "timed-end": dict(end, counters={
                **start["counters"], "aof_current_size": 1100, **changes})}, 10)

        stable = timed()
        self.assertEqual(2, stable["seconds"])
        self.assertEqual(dict(cpu=2), stable["hostPressureSomeMs"])
        self.assertEqual(100, stable["aofBytesPerJob"])
        self.assertFalse(stable["aofRewriteObserved"])
        for changes in [dict(aof_rewrites=2), dict(aof_rewrite_in_progress=1), dict(aof_current_size=90)]:
            self.assertNotIn("aofBytesPerJob", timed(**changes))
        start["counters"].pop("aof_rewrites")
        self.assertNotIn("aofBytesPerJob", timed())
        self.assertNotIn("aofRewriteObserved", timed())

    def test_redis_manifest_preserves_disabled_snapshot_schedule(self):
        manifest = self.driver["store_manifest"]
        def fake(command):
            if "CONFIG" in command:
                self.assertIn("--json", command)
                return '{"save":"","appendfsync":"always"}'
            return "redis_version:8.2.13" if "INFO" in command else "id"

        with patch.dict(manifest.__globals__, sh=fake):
            settings = manifest("bench-redis")["settings"]
        self.assertEqual({"save": "", "appendfsync": "always", "redis_version": "8.2.13"}, settings)

    def test_redis_control_records_rewrite_and_keeps_raw_ratio(self):
        for rnd in range(1, 6):
            for i, base in enumerate((False, True) if rnd % 2 else (True, False)):
                system = "runwick-redis" + ("@base" if base else "")
                path = self.out / f"{system}--normal--bulk--r{rnd}.json"
                row = dict(system=system, test="bulk", round=rnd, trace=False, workload="normal",
                           startedNs=rnd*2+i, build=dict(commit="abc", sha256="hash"), ok=True, complete=True,
                           result=dict(mode="bulk", jobs=20000, insertsPerSec=100, callLatencyMs=dict(p99=40),
                                       settings=dict(mode="bulk", store="redis", workerSlots=16, callers=1,
                                                     payloadBytes=1024, producerSlots=2, usage=True, jobMs=0, bulkChunk=100)),
                           derived=dict(timed=dict(seconds=200, aofRewriteObserved=False, counters=dict(aof_current_size=1000))),
                           outcome=dict(accepted=20000, succeeded=0, failed=0))
                path.write_text(json.dumps(row))
        diagnostic = self.report(self.out, ["bulk"], 5)["diagnostics"]["bulk"]
        self.assertEqual([], diagnostic["controlIssues"])
        self.assertEqual(200, diagnostic["bulkCallsPerArm"])
        self.assertEqual(1, diagnostic["bulkCallP99Ms"]["pairedMedian"])
        row["derived"]["timed"]["aofRewriteObserved"] = True
        path.write_text(json.dumps(row))
        summary = self.report(self.out, ["bulk"], 5)
        self.assertEqual(["AOF rewrite observed"], summary["diagnostics"]["bulk"]["controlIssues"])
        self.assertTrue(summary["tests"]["bulk"]["insertsPerSec"]["withinFivePercent"])

    def test_native_bulk_with_23_calls_cannot_support_a_p99_guard(self):
        diagnose = self.report.__globals__["control_diagnostics"]
        row = dict(system="runwick-pg", round=1, derived=dict(timed=dict(seconds=1)),
                   result=dict(mode="bulk", jobs=20000, settings=dict(store="postgres", bulkChunk=905)))
        metrics = {"insertsPerSec": {"withinFivePercent": True}}
        diagnostic = diagnose([row, dict(row, system="runwick-pg@base")], metrics, True, True)
        self.assertEqual(23, diagnostic["bulkCallsPerArm"])
        self.assertNotIn("bulkCallP99Ms", diagnostic)
        self.assertEqual(["fewer than 100 bulk calls"], diagnostic["controlIssues"])

    def test_budget_is_independent_of_callers_for_both_frozen_builds(self):
        for arm, folder in zip(self.driver["SYSTEMS"], ["head", "base"], strict=True):
            for test in ("enqueue-c1", "enqueue-c16", "enqueue-c64", "bulk", "bulk-100",
                         "drain-w1", "drain-w16", "drain-w64", "steady-100", "steady-500"):
                cmd, _ = self.driver["cmd"](arm, test)
                self.assertTrue(Path(cmd[1]).is_relative_to(self.out / folder))
                self.assertEqual("8", cmd[cmd.index("--producer-calls") + 1])
                if test.startswith("enqueue"):
                    self.assertEqual(test.split("-c")[1], cmd[cmd.index("--calls") + 1])

    def test_frozen_builds_alternate_adjacent_pairs_before_the_next_case(self):
        cases = self.driver["round_cases"]
        tests = ["enqueue-c1", "steady-500"]
        for rnd, arms in [(1, ["head", "base"]), (2, ["base", "head"])]:
            self.assertEqual([(arm, [test]) for test in tests for arm in arms],
                             list(cases(["head", "base"], tests, rnd)))

    def test_postgres_bulk_sizes_use_the_same_api_in_both_arms(self):
        for arm in ("runwick-pg", "runwick-pg@base"):
            for name, size in (("bulk-1", "1"), ("bulk-100", "100"), ("bulk", "1000")):
                args, _ = self.driver["cmd"](arm, name)
                self.assertEqual("bulk", args[args.index("--mode") + 1])
                self.assertEqual(size, args[args.index("--batch-items") + 1])

    def test_long_bulk_extends_both_arms_without_changing_the_chunk(self):
        args = ["run.py", "--workload", "normal", "--system", "runwick-pg", "--out", str(self.out),
                "--base-root", str(self.out), "--head-root", str(self.out), "--tests", "bulk-100", "--long-bulk"]
        with patch.object(sys, "argv", args):
            driver = runpy.run_path(str(Path(__file__).with_name("run.py")))
        for arm in driver["SYSTEMS"]:
            cmd, _ = driver["cmd"](arm, "bulk-100")
            self.assertEqual("100000", cmd[cmd.index("--n") + 1])
            self.assertEqual("100", cmd[cmd.index("--batch-items") + 1])

    def test_claims_pair_changes_only_parallelism(self):
        args = ["run.py", "--workload", "normal", "--system", "runwick-pg", "--out", str(self.out),
                "--base-root", str(self.out), "--head-root", str(self.out), "--claims-pair", "--tests", "drain-w16"]
        with patch.object(sys, "argv", args):
            driver = runpy.run_path(str(Path(__file__).with_name("run.py")))
        head, base = [driver["cmd"](arm, "drain-w16")[0] for arm in driver["SYSTEMS"]]
        self.assertEqual("0", head[head.index("--claim-ahead") + 1])
        index = head.index("--claims-in-flight") + 1
        self.assertEqual(("2", "1"), (head[index], base[index]))
        head[index] = "1"
        self.assertEqual(head, base)

    def test_missing_and_contradictory_settings_are_incomplete(self):
        matches = self.driver["matches_budget"]
        self.assertTrue(matches({"settings": {"producerSlots": 8}}, 8))
        self.assertFalse(matches({"producerCalls": 8}, 8))
        self.assertFalse(matches({"settings": {"producerSlots": 2}, "producerCalls": 8}, 8))
        self.assertFalse(matches({"settings": {"producerSlots": 8}, "producerCalls": 2}, 8))


if __name__ == "__main__":
    unittest.main()
