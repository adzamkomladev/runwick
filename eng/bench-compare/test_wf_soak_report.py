"""Small synthetic fixtures for the cold-restart evidence checker."""
from datetime import datetime, timedelta, timezone
import json
from pathlib import Path
import runpy
import subprocess
import tempfile
import unittest
import uuid

HERE = Path(__file__).parent
checks = runpy.run_path(str(HERE / "wf-soak-report.py"))
report = checks["report"]
digest = checks["digest"]


class SoakReportTests(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name).resolve()

    def campaign(self, full=False):
        for i, store in enumerate(checks["STORES"]):
            self.fixture(store, i, full)

    def check_postgres(self, full=False):
        checks["check_store"](self.root / "postgres", "postgres", quick=not full)

    def manifest(self, folder, name, paths):
        (folder / name).write_text("".join(f"{digest(p)}  {p.relative_to(folder).as_posix()}\n" for p in paths))

    def fixture(self, store, index, full=False):
        folder = self.root / store
        workers = folder / "result.json.workers-test"
        workers.mkdir(parents=True)
        for f in checks["VALIDATORS"]:
            (folder / f).write_bytes((HERE / f).read_bytes())
        self.manifest(folder, "validators.sha256", [folder / f for f in checks["VALIDATORS"]])
        (folder / "bin").mkdir()
        for dll in ("Runwick", "Runwick.Workloads", "Runwick.Redis", "Runwick.Sqlite", "Runwick.Postgres"):
            (folder / "bin" / (dll + ".dll")).write_text(dll)
        for name in ("deps", "runtimeconfig"):
            (folder / "bin" / f"Runwick.Workloads.{name}.json").write_text("{}")
        self.manifest(folder, "binaries.sha256", sorted((folder / "bin").glob("*.dll")))
        self.manifest(folder, "runtime.sha256", sorted((folder / "bin").iterdir()))
        for name, value in (("commit", "a" * 40), ("status", " M app"), ("exit-code", "0")):
            (folder / name).write_text(value)
        if store != "sqlite":
            options = (["-c", "max_connections=400"] if store == "postgres" else
                       ["redis-server", "--appendonly", "yes", "--appendfsync", "always",
                        "--no-appendfsync-on-rewrite", "no", "--maxmemory-policy", "noeviction",
                        "--aof-load-truncated", "no", "--save", ""])
            (folder / "server").write_text("sha256:" + "1"*64 + " " + json.dumps(options))
        args = {"postgres": "--conn <redacted> --db workflow_soak", "redis": "--redis <redacted>",
                "sqlite": f"--sqlite-dir {folder}"}[store]
        count, period, history, pairs = (96, 900, 1000, 861) if full else (2, 30, 12, 10)
        seconds = count * period
        start = datetime(2026, 12, 1, tzinfo=timezone.utc) + timedelta(seconds=index*(seconds+60))
        epochs = []
        for n in range(1, count+1):
            ts = start + timedelta(seconds=period*(n-1))
            canary = uuid.UUID(int=(int(ts.timestamp()*1000) << 80) | (7 << 76) | (2 << 62))
            epochs.append(dict(epoch=n, canary=str(canary), startedUtc=ts.isoformat(), elapsedSeconds=period*n,
                               pairs=pairs, prefixBodies=history, attempts=history+3, staleRefused=True, disconnectedCheckpointSpans=0,
                               replayedPrefixBodies=0, ordinaryBodies=pairs, workflowBodies=2*pairs, reexecuted=0, workerRssMiB=111,
                               cleanupRows=pairs if n > 4 else 0, cleanupSkippedLocked=0, cleanupBatches=pairs//20+1,
                               checkpointSpans=2*pairs+1))
            (workers / f"before-{n}.log").write_text(f"  ready\n  disconnected\n  prefix {history} spans 0\n")
            (workers / f"after-{n}.log").write_text(f"  ready\n  canaryParts 0\n  checkpoints {2*pairs+1}\n"
                                                    f"  ordinary {pairs}\n  bodies {2*pairs} reexecuted 0\n")
        total = count * pairs
        data = dict(system="runwick", store=store, scenario="soak", arm="wf", runtime="10.0", serverVersion="test",
                    requestedSeconds=seconds, elapsedSeconds=seconds+1, startedUtc=start.isoformat(), slots=4, checkpoints=history,
                    args=f"--scenario soak --store {store} {args} --seconds {seconds} --epoch-s {period} --slots 4 --body-ms 10 "
                         f"--checkpoints {history} --pairs-per-s 1 --out {folder}/result.json",
                    exitCode=0, fullProfile=full, firstDetailExpired=full, firstRemainingRecords=0 if full else 37,
                    completedPairs=total, epochs=epochs, safety={"pass": True, "storeCompleted": total+count, "liveActivations": 0},
                    counters={"started": total+count, "signals:accepted": count, "signals:duplicate": count,
                              "interventions:applied": 2*count, "interventions:refused": count,
                              "spans:runwick.management.command": 1, "spans:runwick.workflow.signal": 2*count,
                              "spans:runwick.workflow.start": total+count, "spans:send": total})
        (workers / "epochs.jsonl").write_text("".join(json.dumps(row)+"\n" for row in epochs))
        (folder / "result.json").write_text(json.dumps(data))

    def test_quick_is_never_full_and_paths_are_not_published(self):
        self.campaign()
        with self.assertRaises(ValueError):
            report(self.root)
        result = report(self.root, quick=True)
        self.assertEqual(result["profile"], "quick")
        self.assertEqual(result["canaries"]["distinctCanaries"], 6)
        self.assertNotIn(str(self.root), json.dumps(result))
        self.assertNotIn("soak1440Minutes", result)

    def test_full_verifies_all_288_restarts_and_pruning(self):
        self.campaign(full=True)
        result = report(self.root)
        self.assertEqual(result["profile"], "24h")
        self.assertEqual(result["canaries"]["distinctCanaries"], 288)
        for store in checks["STORES"]:
            stats = result["soak1440Minutes"][store]
            self.assertEqual(stats["epochs"], 96)
            self.assertEqual(stats["prefixBodies"], 96000)
            self.assertEqual(stats["pairs"], 96 * 861)
            self.assertEqual(stats["staleRefused"], 96)
            self.assertTrue(stats["firstDetailExpired"])
            self.assertEqual(stats["firstRemainingRecords"], 0)
            self.assertIn("Verified 192 worker logs", stats["workerVerification"])
        with self.assertRaises(ValueError):
            report(self.root, quick=True)

    def test_full_requires_both_expiry_and_finished_pruning_despite_pass_flag(self):
        self.fixture("postgres", 0, full=True)
        path = self.root / "postgres/result.json"
        original = json.loads(path.read_bytes())
        for key, value in (("firstDetailExpired", False), ("firstRemainingRecords", 1),
                           ("firstDetailExpired", None), ("firstRemainingRecords", None)):
            with self.subTest(field=key, value=value):
                data = original.copy()
                if value is None:
                    del data[key]
                else:
                    data[key] = value
                path.write_text(json.dumps(data))
                with self.assertRaises(subprocess.CalledProcessError):
                    self.check_postgres(full=True)

    def test_signal_and_control_receipts_must_reconcile_with_each_restart(self):
        self.fixture("postgres", 0)
        path = self.root / "postgres/result.json"
        data = json.loads(path.read_bytes())
        for key in ("signals:accepted", "signals:duplicate", "interventions:applied", "interventions:refused"):
            with self.subTest(counter=key):
                data["counters"][key] -= 1
                path.write_text(json.dumps(data))
                with self.assertRaises(subprocess.CalledProcessError):
                    self.check_postgres()
                data["counters"][key] += 1

    def test_failed_or_contradictory_outcomes_cannot_hide_behind_pass_flag(self):
        self.fixture("postgres", 0)
        path = self.root / "postgres/result.json"
        original = path.read_bytes()
        for field, key in (("counters", "signals:rejected"), ("counters", "interventions:unknown"),
                           ("safety", "unknown"), (None, "error")):
            with self.subTest(field=key):
                data = json.loads(original)
                target = data[field] if field else data
                target[key] = 1
                path.write_text(json.dumps(data))
                with self.assertRaises(ValueError):
                    self.check_postgres()

    def test_missing_or_inconsistent_controller_spans_fail(self):
        self.fixture("postgres", 0)
        path = self.root / "postgres/result.json"
        data = json.loads(path.read_bytes())
        for key in ("spans:send", "spans:runwick.workflow.start", "spans:runwick.workflow.signal",
                    "spans:runwick.management.command"):
            with self.subTest(counter=key):
                original = data["counters"].pop(key)
                for value in (None, original+1):
                    if value is not None:
                        data["counters"][key] = value
                    path.write_text(json.dumps(data))
                    with self.assertRaisesRegex(ValueError, key):
                        self.check_postgres()
                data["counters"][key] = original

    def test_missing_runtime_config_fails_even_with_consistent_manifest(self):
        self.fixture("postgres", 0)
        folder = self.root / "postgres"
        (folder / "bin/Runwick.Workloads.runtimeconfig.json").unlink()
        self.manifest(folder, "runtime.sha256", sorted((folder / "bin").iterdir()))
        with self.assertRaisesRegex(ValueError, "runtimeconfig"):
            self.check_postgres()

    def test_identical_binaries_on_missing_or_mixed_runtime_fail(self):
        self.campaign()
        path = self.root / "redis/result.json"
        data = json.loads(path.read_bytes())
        del data["runtime"]
        path.write_text(json.dumps(data))
        with self.assertRaisesRegex(ValueError, "runtime"):
            report(self.root, quick=True)
        data["runtime"] = "10.0.1"
        path.write_text(json.dumps(data))
        with self.assertRaisesRegex(ValueError, "different candidate"):
            report(self.root, quick=True)

    def test_coherent_manifests_from_different_builds_are_rejected(self):
        self.campaign()
        folder = self.root / "redis"
        (folder / "bin" / "Runwick.dll").write_text("other")
        self.manifest(folder, "binaries.sha256", sorted((folder / "bin").glob("*.dll")))
        self.manifest(folder, "runtime.sha256", sorted((folder / "bin").iterdir()))
        with self.assertRaisesRegex(ValueError, "different candidate"):
            report(self.root, quick=True)

    def test_missing_worker_evidence_fails_despite_safety_flag(self):
        self.fixture("postgres", 0)
        (self.root / "postgres/result.json.workers-test/before-2.log").unlink()
        with self.assertRaises(subprocess.CalledProcessError):
            self.check_postgres()

    def test_changed_ledger_and_binary_fail_independently(self):
        self.fixture("postgres", 0)
        folder = self.root / "postgres"
        with (folder / "result.json.workers-test/epochs.jsonl").open("a") as out:
            out.write("{}\n")
        with self.assertRaisesRegex(ValueError, "ledger"):
            self.check_postgres()
        (folder / "bin/Runwick.dll").write_text("other")
        with self.assertRaisesRegex(ValueError, "runtime.sha256"):
            self.check_postgres()

    def test_same_canary_across_stores_fails_even_with_consistent_local_logs(self):
        for store in checks["STORES"]:
            self.fixture(store, 0)
        with self.assertRaisesRegex(ValueError, "duplicate canary"):
            report(self.root, quick=True)
