#!/usr/bin/env python3
"""Part 2: 18-minute SQLite soak with retained history, cleanup, viewers, schedule, outbox and two kills."""
import json, os, shutil, sqlite3, sys
sys.path.insert(0, os.path.dirname(__file__))
from lib import *  # noqa

MARKER = os.path.join(WORK, "sqlite-fixture-current.path")
SOAK_SEED = os.path.join(WORK, "sqlite-soak-seed-50k.db")
SOAK_READY = os.path.join(WORK, "sqlite-soak-seed-50k.ready")
RUN_DIR = os.path.join(WORK, "p2-run")
IMAGE = os.path.join(SCRATCH, "part2_result.json")
SUMMARY = os.path.join(SCRATCH, "part2_summary.json")

def prepare_seed():
    src = open(MARKER).read().strip()
    if os.path.exists(SOAK_READY) and os.path.exists(SOAK_SEED):
        log(f"soak seed already prepared: {SOAK_SEED}")
        return SOAK_SEED
    con = sqlite3.connect(src)
    con.execute("PRAGMA wal_checkpoint(TRUNCATE)")
    con.close()
    shutil.copy2(src, SOAK_SEED)
    con = sqlite3.connect(SOAK_SEED)
    # The 2026-11-23 run used a fixture that was already older than the 1-hour
    # retention horizon. Age the copy by two hours so cleanup has the same work.
    delta = 2 * 3600 * 1000
    tables = [r[0] for r in con.execute(
        "select name from sqlite_master where type='table' and name like 'runwick_%'")]
    shifted = 0
    for t in tables:
        cols = [(r[1], (r[2] or "").upper()) for r in con.execute(f"pragma table_info({t})")]
        for c, typ in cols:
            if c.endswith("_at") and "INT" in typ:
                con.execute(f"update {t} set {c} = {c} - ? where {c} is not null", (delta,))
                shifted += con.total_changes
    con.commit()
    total, openj = con.execute(
        "select count(*), sum(case when terminal_at is null then 1 else 0 end) "
        "from runwick_jobs where application='bench' and queue='load'").fetchone()
    con.execute("PRAGMA wal_checkpoint(TRUNCATE)")
    con.close()
    if total != 50000 or (openj or 0) != 0:
        raise RuntimeError(f"soak seed bad: total={total} open={openj}")
    open(SOAK_READY, "w").write(str(delta))
    log(f"soak seed {SOAK_SEED}: {total} terminal jobs, timestamps aged {delta} ms")
    return SOAK_SEED

def main():
    seed = prepare_seed()
    os.makedirs(RUN_DIR, exist_ok=True)
    args = [
        "--store", "sqlite", "--mode", "steady",
        "--seconds", "1080", "--rate", "100", "--calls", "16", "--slots", "16", "--job-ms", "50",
        "--retention-hours", "1", "--cleanup-batch-rows", "5",
        "--schedule", "--outbox-rate", "10", "--sample-seconds", "10",
        "--store-viewers", "2", "--crash-cycles", "2", "--trace",
        "--sqlite-seed", seed, "--sqlite-dir", RUN_DIR, "--sqlite-keep",
    ]
    j = run("p2_sqlite_steady_18m_c16", args, part="part2", timeout=3600)
    if j.get("_returncode") != 0:
        raise RuntimeError(f"part2 run failed rc={j.get('_returncode')}")
    shutil.copy2(os.path.join(RUNS, "part2", "p2_sqlite_steady_18m_c16.json"), IMAGE)

    combined = j.get("combined") or {}
    rec = j.get("reconciliation") or {}
    segs = j.get("segments") or []

    # WAL samples across all segments.
    wal_bytes, wal_frames, cp_frames, wal_busy = [], [], [], 0
    sample_count = 0
    for s in segs:
        r = s.get("result") or {}
        for smp in r.get("samples") or []:
            sample_count += 1
            if smp.get("walBytes") is not None:
                wal_bytes.append(smp["walBytes"])
            if smp.get("walFrames") is not None:
                wal_frames.append(smp["walFrames"])
            if smp.get("checkpointedFrames") is not None:
                cp_frames.append(smp["checkpointedFrames"])
            if smp.get("walBusy"):
                wal_busy += 1

    offered = combined.get("offered") or 0
    refused = combined.get("refused") or 0
    summary = {
        "combined": combined,
        "reconciliation": rec,
        "segments": [{"index": s.get("index"), "killed": s.get("killed"),
                      "wallSeconds": s.get("wallSeconds"),
                      "offered": (s.get("result") or {}).get("offered"),
                      "accepted": (s.get("result") or {}).get("inserted"),
                      "refused": (s.get("result") or {}).get("failedDispatch"),
                      "completionsPerSec": (s.get("result") or {}).get("completionsPerSec")}
                     for s in segs],
        "refusals": {
            "offered": offered, "refused": refused,
            "percent": round(100.0 * refused / offered, 2) if offered else None,
            "byCode": combined.get("refusedByCode"),
        },
        "wal": {
            "samples": sample_count,
            "maxWalBytes": max(wal_bytes) if wal_bytes else None,
            "maxWalFrames": max(wal_frames) if wal_frames else None,
            "maxCheckpointedFrames": max(cp_frames) if cp_frames else None,
            "busySamples": wal_busy,
        },
        "advanced": {
            "acceptedMissingFromStore": rec.get("acceptedMissingFromStore"),
            "acceptedFinishNotConfirmedToWorker": rec.get("acceptedFinishNotConfirmedToWorker"),
            "storeJobsWithoutReceipt": rec.get("storeJobsWithoutReceipt"),
            "storeJobsWithoutReceiptNotSucceeded": rec.get("storeJobsWithoutReceiptNotSucceeded"),
            "rerunsNotExplainedByACrash": rec.get("rerunsNotExplainedByACrash"),
            "acceptedJobsThatCrossedACrash": rec.get("acceptedJobsThatCrossedACrash"),
            "jobsRunMoreThanOnce": rec.get("jobsRunMoreThanOnce"),
            "rerunsAfterCrash": rec.get("rerunsAfterCrash"),
            "storeExecutionCountAboveOne": rec.get("storeExecutionCountAboveOne"),
            "acceptedNotSucceededByState": rec.get("acceptedNotSucceededByState"),
            "durableCompletionsPerSec": rec.get("durableCompletionsPerSec"),
            "offerToPickupMs": rec.get("offerToPickupMs"),
            "offerToFinishMs": rec.get("offerToFinishMs"),
            "acceptedJobs": rec.get("acceptedJobs"),
            "sideJobsByQueueAndState": rec.get("sideJobsByQueueAndState"),
        },
        "run": {"directory": j.get("directory"), "loadBefore": j.get("_loadBefore"),
                "loadAfter": j.get("_loadAfter"), "wallSeconds": j.get("_wallSeconds")},
    }
    json.dump(summary, open(SUMMARY, "w"), indent=1)
    log("wrote part2_summary.json")
    print(json.dumps({k: summary[k] for k in ("refusals", "wal", "advanced", "segments")}, indent=1))

    # Keep only summaries, never the database or ledgers.
    d = j.get("directory")
    if d and os.path.isdir(d):
        shutil.rmtree(d, ignore_errors=True)
    if os.path.isdir(RUN_DIR):
        shutil.rmtree(RUN_DIR, ignore_errors=True)

if __name__ == "__main__":
    main()
