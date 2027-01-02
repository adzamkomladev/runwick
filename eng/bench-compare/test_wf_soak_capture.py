import gzip
import json
import os
from pathlib import Path
import platform
import runpy
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch

script = Path(__file__).with_name("wf-soak-capture.py")
capture = runpy.run_path(str(script))


class WriterCapture(unittest.TestCase):
    def test_worker_must_belong_to_same_controller_and_database_and_keep_identity(self):
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            process = root / "41"
            process.mkdir()
            database = root / "runwick.db"
            args = ["dotnet", str(root / "bin/Runwick.Workloads.dll"), "wf", "--scenario", "worker",
                    "--soak-worker", "--store", "sqlite", "--store-reuse", "--sqlite-file", str(database)]
            cmd = os.fsencode("\0".join(args) + "\0")
            (process / "cmdline").write_bytes(cmd)
            stat = b"41 (name) with parens) S 31 " + b"0 " * 17 + b"100"
            (process / "stat").write_bytes(stat)

            def worker(pid=31, db=database):
                return capture["identity"](process, pid, root, db)

            self.assertEqual(worker()["startTicks"], 100)
            self.assertIsNone(worker(pid=32))
            self.assertIsNone(worker(db=root / "other.db"))
            with patch.object(Path, "read_bytes", side_effect=[stat, cmd, stat[:-1] + b"1"]):
                self.assertIsNone(worker())
            (process / "cmdline").write_bytes(cmd.replace(b"--soak-worker", b"--something"))
            self.assertIsNone(worker())

    @unittest.skipUnless(hasattr(os, "pidfd_open") and platform.machine() == "x86_64", "Linux x86-64 WAL sampler")
    def test_controller_and_worker_trace(self):
        # A tiny Python stand-in exposes the exact argv and WAL paths of the
        # managed drill. No benchmark, dotnet build or Docker daemon required.
        with tempfile.TemporaryDirectory() as tmp:
            root = Path(tmp)
            dll = root / "bin/Runwick.Workloads.dll"
            dll.parent.mkdir()
            dll.write_text("""
import sqlite3, subprocess, sys, time
from pathlib import Path
if "--soak-worker" in sys.argv:
    db = sqlite3.connect(sys.argv[-1])
    db.execute("BEGIN IMMEDIATE")
    time.sleep(2)
else:
    path = Path(sys.argv[-1]).parent / "bench-runwick-s2-test" / "runwick.db"
    path.parent.mkdir()
    db = sqlite3.connect(path)
    db.execute("PRAGMA journal_mode=WAL")
    db.execute("CREATE TABLE sample(i)")
    subprocess.run([sys.executable, __file__, "wf", "--scenario", "worker",
                    "--soak-worker", "--store", "sqlite", "--store-reuse", "--sqlite-file", path], check=True)
    db.close()
    path.unlink()
""")
            with subprocess.Popen([sys.executable, dll, "wf", "--scenario", "soak", "--store", "sqlite",
                                   "--sqlite-dir", root, "--out", root / "result.json"]) as parent:
                subprocess.run([sys.executable, "-B", script, root, str(parent.pid)], check=True, timeout=10)
                self.assertEqual(parent.wait(), 0)
            folder = root / "wal-owners"
            controller, worker = map(json.loads, (folder / "identities.jsonl").read_text().splitlines())
            self.assertEqual((controller["role"], controller["pid"]), ("controller", parent.pid))
            self.assertEqual(worker["role"], "worker")
            with gzip.open(folder / "trace-001.jsonl.gz") as trace:
                self.assertEqual(json.loads(next(trace))["intervalMs"], 50)
                self.assertIn((worker["pid"], worker["startTicks"]),
                              {(r["writerPid"], r["startTicks"]) for r in map(json.loads, trace)})

            summarize = runpy.run_path(str(script.with_name("wf-soak-writers.py")))["summarize"]
            summary = summarize([folder / "trace-001.jsonl.gz"], folder / "identities.jsonl")
            self.assertGreater(summary["counts"]["worker"], 0)


if __name__ == "__main__":
    unittest.main()
