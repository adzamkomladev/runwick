import contextlib
import io
import json
import os
from pathlib import Path
import platform
import runpy
import sqlite3
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


script = Path(__file__).with_name("wf-sqlite-writer.py")


@unittest.skipUnless(sys.platform == "linux" and platform.machine() == "x86_64", "Linux x86-64 WAL sampler")
class SqliteWriter(unittest.TestCase):
    def setUp(self):
        self.sample = runpy.run_path(str(script))["sample"]
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.db = Path(tmp.name) / "runwick.db"
        self.paths = [Path(str(self.db) + suffix) for suffix in ("", "-wal", "-shm")]

    def test_wait_ready_identifies_external_writer(self):
        with contextlib.closing(sqlite3.connect(self.db)) as conn:
            conn.execute("PRAGMA journal_mode=WAL")
            conn.execute("BEGIN IMMEDIATE")
            trace = subprocess.check_output(
                [sys.executable, "-B", script, self.db, "--wait-ready", "2", "--seconds", "1"],
                text=True, timeout=10)
            header, *samples = map(json.loads, trace.splitlines())
            self.assertEqual([[p.stat().st_dev, p.stat().st_ino] for p in self.paths], header["files"])
            self.assertEqual({os.getpid()}, {s["writerPid"] for s in samples})
            self.assertTrue(all(s["startTicks"] for s in samples))

    def test_wait_restarts_on_warmup_wal_replacement(self):
        checks = 0

        def between_checks(_):
            nonlocal checks
            checks += 1
            if checks == 1:
                for path in self.paths:
                    path.write_bytes(bytes(32768))
            elif checks == 2:
                self.paths[1].unlink()
                self.paths[1].touch()
            elif checks > 3:
                self.fail("still waiting on a stable database")

        with patch("time.sleep", side_effect=between_checks), contextlib.redirect_stdout(io.StringIO()):
            self.sample(self.db, 0, 10, wait_seconds=2)
        self.assertEqual(3, checks)

    def test_replacement_during_sampling_aborts_even_if_filename_is_reused(self):
        for path in self.paths:
            path.write_bytes(bytes(32768))

        def replace(_):
            path.unlink()
            path.write_bytes(bytes(32768))
            if pause.call_count > 1:
                self.fail("continued sampling after replacement")

        for path in self.paths:
            with self.subTest(path=path), patch("time.sleep", side_effect=replace) as pause:
                with contextlib.redirect_stdout(io.StringIO()), self.assertRaisesRegex(RuntimeError, "replaced"):
                    self.sample(self.db, 10, 10)

    def test_missing_files_wait_only_until_deadline(self):
        with patch("time.monotonic", side_effect=[0, 0, .25, .5, .75, 1]), patch("time.sleep") as pause:
            with self.assertRaisesRegex(ValueError, "live SQLite"):
                self.sample(self.db, 1, 10, wait_seconds=1)
            self.assertEqual(4, pause.call_count)
        with patch("time.sleep", side_effect=AssertionError("unexpected retry")):
            with self.assertRaisesRegex(ValueError, "live SQLite"):
                self.sample(self.db, 1, 10)

    def test_wait_does_not_retry_symlinks_or_permission_errors(self):
        with patch("time.sleep", side_effect=AssertionError("unexpected retry")):
            self.db.touch()
            self.paths[1].symlink_to(self.db)
            self.paths[2].write_bytes(bytes(32768))
            with self.assertRaisesRegex(ValueError, "regular SQLite"):
                self.sample(self.db, 1, 10, wait_seconds=2)
            with patch("os.open", side_effect=PermissionError), self.assertRaises(PermissionError):
                self.sample(self.db, 1, 10, wait_seconds=2)


if __name__ == "__main__":
    unittest.main()
