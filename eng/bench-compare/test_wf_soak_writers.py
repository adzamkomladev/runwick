"""Offline recovery writer observations. No SQLite database or Linux locks required."""
import gzip
import json
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile
import unittest


script = Path(__file__).with_name("wf-soak-writers.py")
summarize = runpy.run_path(str(script))["summarize"]


def observation(ms, pid=12345, ticks=67890):
    end = ms * 1_000_000
    return dict(startNs=end - 1, observedNs=end, utcNs=10**18 + end, writerPid=pid, startTicks=ticks)


class WriterObservations(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.directory = Path(tmp.name)
        self.identities = self.directory / "identities.jsonl"
        self.identities.write_text(json.dumps(dict(role="worker", pid=12345, startTicks=67890)) + "\n")
        self.header = dict(boot="private-boot-id", database="/private/runwick.db",
                           files=[[1, 2], [1, 3], [1, 4]], intervalMs=50, seconds=3600)

    def trace(self, *samples, name="trace-001.jsonl", **header):
        path = self.directory / name
        with (gzip.open if name.endswith(".gz") else open)(path, "wt") as stream:
            for row in [self.header | header, *samples]:
                print(json.dumps(row), file=stream)
        return path

    def test_combine_rotated_plain_and_compressed_traces_and_split_after_gap(self):
        one = self.trace(observation(1), observation(51))
        two = self.trace(observation(251), observation(452), observation(502), name="trace-002.jsonl.gz")
        text = subprocess.check_output([sys.executable, "-B", script, "--identities", self.identities,
                                        one, two], text=True)
        for private in ("12345", "67890", "private", "runwick.db"):
            self.assertNotIn(private, text)
        result = json.loads(text)
        self.assertFalse(result["partial"])
        self.assertEqual(5, result["samples"])
        self.assertEqual({"worker": 5}, result["counts"])
        self.assertEqual(dict(role="worker", samples=3, spanMs=250, fromUtcNs=observation(1)["utcNs"],
                              toUtcNs=observation(251)["utcNs"]), result["longestSampledOwner"])
        self.assertEqual(201, result["maxGapMs"])
        self.assertEqual(1, result["gapsOverLimit"])
        self.assertEqual(observation(452)["utcNs"], result["widestGap"]["toUtcNs"])
        self.assertEqual(4, summarize([one, two], max_gap_ms=40)["gapsOverLimit"])

    def test_pid_reuse_unlocked_and_missing_ticks_break_sequences(self):
        trace = self.trace(observation(1), observation(51, ticks=999), observation(101),
                           observation(151, ticks=None), observation(201), observation(251, None, None),
                           observation(301), observation(351), observation(401, pid=9))
        result = summarize([trace], self.identities)
        self.assertEqual(dict(worker=5, unmatched=2, missingStartTicks=1, unlocked=1), result["counts"])
        self.assertEqual(50, result["longestSampledOwner"]["spanMs"])
        self.assertEqual("unmatched", summarize([trace])["longestSampledOwner"]["role"])

    def test_sibling_workers_do_not_merge_and_conflicting_roles_are_refused(self):
        other = dict(pid=4, startTicks=67890, role="worker")
        with self.identities.open("a") as out:
            print(json.dumps(other), file=out)
        trace = self.trace(observation(1), observation(51, pid=4))
        self.assertEqual(1, summarize([trace], self.identities)["longestSampledOwner"]["samples"])
        with self.identities.open("a") as out:
            print(json.dumps(other | {"role": "controller"}), file=out)
        with self.assertRaises(ValueError):
            summarize([trace], self.identities)

    def test_mixed_or_reordered_traces_are_rejected(self):
        first = self.trace(observation(51))
        for changed in [dict(boot="other"), dict(database="other"), dict(files=[[1, 8]])]:
            second = self.trace(observation(101), name="next.jsonl", **changed)
            with self.subTest(changed=changed), self.assertRaises(ValueError):
                summarize([first, second], allow_partial=True)
        with self.assertRaises(ValueError):
            summarize([first, first])
        with self.assertRaises(ValueError):
            summarize([self.trace(observation(1) | {"startNs": 10**9})])

    def test_controller_duration_uses_monotonic_clock_even_if_utc_steps_backwards(self):
        trace = self.trace(observation(1), observation(51) | {"utcNs": 10**18}, seconds=None)
        self.identities.write_text(json.dumps(dict(role="controller", pid=12345, startTicks=67890)) + '\n{"pid":')
        with self.assertRaises(ValueError):
            summarize([trace], self.identities)
        result = summarize([trace], self.identities, allow_partial=True)
        self.assertEqual({"controller": 2}, result["counts"])
        self.assertEqual(50, result["maxGapMs"])
        self.assertEqual(50, result["longestSampledOwner"]["spanMs"])

    def test_torn_trace_can_only_be_the_last_file_in_an_explicitly_partial_report(self):
        one = self.trace(observation(1, None, None))
        for name in ("next.jsonl", "next.jsonl.gz"):
            two = self.trace(observation(51), observation(101), name=name)
            two.write_bytes(two.read_bytes()[:-2])
            with self.subTest(name=name), self.assertRaises((ValueError, EOFError)):
                summarize([one, two])
            result = summarize([one, two], allow_partial=True)
            self.assertTrue(result["partial"])
            self.assertGreaterEqual(result["samples"], 2)
            with self.assertRaises((ValueError, EOFError)):
                summarize([two, one], allow_partial=True)
        self.assertIsNone(summarize([one])["longestSampledOwner"])
        with one.open("a") as stream:
            stream.write("not valid json\n")
        with self.assertRaises(ValueError):
            summarize([one], allow_partial=True)


if __name__ == "__main__":
    unittest.main()
