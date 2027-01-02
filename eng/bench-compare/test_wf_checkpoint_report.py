import csv
from pathlib import Path
import runpy
import tempfile
import unittest

report = runpy.run_path(str(Path(__file__).with_name("wf-checkpoint-report.py")))


class CheckpointReport(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)

    def series(self, phase, speed=1.0, single=1.0, rounds=None):
        d = self.root / phase
        d.mkdir()
        (d / "phase").write_text(phase)
        for name in ("server", "runtime"):
            (d / name).write_text(name)
        (d / "hashes").write_text("a base/Runwick.Workloads.dll\na candidate/Runwick.Workloads.dll\nb base/Runwick.Postgres.dll\n"
                                  + ("b" if phase == "control" else "c") + " candidate/Runwick.Postgres.dll\n")
        with (d / "pairs.csv").open("w") as f:
            writer = csv.writer(f)
            writer.writerow(["phase", "slots", "round", "arm", "completed", "steps", "authorityLost", "serverVersion", *report["metrics"]])
            for slots, n in [(16, 64), (1, 12)]:
                for r in range(1, (rounds or (7 if phase == "confirm" else 5)) + 1):
                    for arm in (("base", "candidate") if r % 2 else ("candidate", "base")):
                        factor = 1 if arm == "base" else speed if slots == 16 else single
                        writer.writerow([phase, slots, r, arm, n, n * 100, 0, "18", 100 * factor, 2, 3, 4, 800])
        return d

    def test_requires_fresh_confirmation_and_single_slot_guard(self):
        control, screen = self.series("control"), self.series("screen", 1.2)
        self.assertEqual("needs confirmation", report["summarize"]([control, screen])["status"])
        result = report["summarize"]([control, screen, self.series("confirm", 1.2, .99)])
        self.assertEqual("miss", result["status"])
        self.assertEqual(["confirm/1/stepsPerSec"], result["missedThresholds"])

    def test_noise_overrides_gain(self):
        result = report["summarize"]([self.series("control", .94), self.series("screen", 1.3)])
        self.assertEqual("inconclusive", result["status"])

    def test_incomplete_pairs_and_different_binaries_are_invalid(self):
        control = self.series("control")
        with self.assertRaises(ValueError):
            report["summarize"]([control, self.series("screen", rounds=4)])
        with (control / "hashes").open("a") as f:
            f.write("z candidate/Other.dll\n")
        with self.assertRaises(ValueError):
            report["summarize"]([control])


if __name__ == "__main__":
    unittest.main()
