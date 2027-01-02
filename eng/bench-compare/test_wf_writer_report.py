import json
from pathlib import Path
import runpy
import unittest

report = runpy.run_path(str(Path(__file__).with_name("wf-writer-report.py")))["report"]


class WriterReport(unittest.TestCase):
    def setUp(self):
        self.result = dict(store="sqlite", scenario="c", elapsedSeconds=3,
                           sqliteClock=dict(directory="bench-runwick-s2-test", startTicks=100, ticksPerSecond=10**9, pid=7),
                           reconcile=dict(refused=2, refusalSamples=[dict(startMs=1, endMs=3), dict(startMs=6, endMs=7)]))
        self.lines = [json.dumps(dict(database="/tmp/bench-runwick-s2-test/runwick.db", intervalMs=10))]
        for start, end, pid in [(0, 1, None), (1, 2, 7), (2, 3, 10), (4, 5, None), (5, 6, 7)]:
            self.lines.append(json.dumps(dict(startNs=100 + start * 10**6, observedNs=100 + end * 10**6,
                                              writerPid=pid, startTicks=42)))

    def test_only_fully_contained_samples_count_and_empty_windows_stay_unknown(self):
        result = report(self.result, self.lines)
        self.assertEqual({"unlocked": 2, "workload": 2, "10@42": 1}, result["samples"])
        self.assertEqual({"workload": 1, "10@42": 1}, result["windows"][0]["samples"])
        self.assertEqual({}, result["windows"][1]["samples"])

    def test_only_overlapping_groups_reported_separately_from_lock_samples(self):
        group = dict(startMs=3, endMs=15, firstOperation="SaveStep", groupSize=2)
        self.result["sqliteWriter"] = dict(minimumMs=10, slowGroups=1, longest=[group])
        result = report(self.result, self.lines)
        self.assertEqual([], result["windows"][0]["overlappingGroups"])
        self.assertEqual([group], result["windows"][1]["overlappingGroups"])
        self.assertEqual({}, result["windows"][1]["samples"])
        self.result["sqliteWriter"]["slowGroups"] = 2
        with self.assertRaises(ValueError):
            report(self.result, self.lines)

    def test_different_run_and_legacy_results_are_rejected(self):
        self.result["sqliteClock"]["directory"] += "-other"
        with self.assertRaises(ValueError):
            report(self.result, self.lines)
        del self.result["sqliteClock"]
        with self.assertRaises(ValueError):
            report(self.result, self.lines)


if __name__ == "__main__":
    unittest.main()
