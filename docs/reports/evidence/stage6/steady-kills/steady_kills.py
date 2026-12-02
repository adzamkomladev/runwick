#!/usr/bin/env python3
"""Stage 6 step 2: one steady run with worker kills on one store, gated on a quiet host, reduced to a pass/fail summary.

  steady_kills.py --store redis|postgres|sqlite --rate 100 --out DIR [--seconds 1800] [--cycles 2] [--workloads-dll PATH]
                  [--redis 127.0.0.1:56392] [--conn "<admin PostgreSQL connection string>"]
The bench process kills itself (SIGKILL) at the end of each of the first CYCLES segments and the next segment reopens the store.
Writes DIR/<store>-<rate>.json (full bench result) and DIR/<store>-<rate>.summary.json.
"""
import argparse, json, os, subprocess, sys, time

p = argparse.ArgumentParser()
p.add_argument("--store", required=True, choices=["redis", "postgres", "sqlite"])
p.add_argument("--rate", type=int, required=True)
p.add_argument("--out", required=True)
p.add_argument("--seconds", type=int, default=1800)
p.add_argument("--cycles", type=int, default=2)
p.add_argument("--slots", type=int, default=None, help="default 16 up to 100 jobs/s, else 64 (slots / job-ms is the ceiling: 16 / 50 ms = 320 jobs/s)")
p.add_argument("--calls", type=int, default=16)
p.add_argument("--job-ms", type=int, default=50)
p.add_argument("--redis", default="127.0.0.1:56392")
p.add_argument("--conn", default=None)
p.add_argument("--workloads-dll", default=os.path.join(os.path.dirname(__file__), "../../../../../tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll"))
a = p.parse_args()
a.slots = a.slots or (16 if a.rate <= 100 else 64)

def log(m): print(time.strftime("%Y-%m-%dT%H:%M:%S"), m, flush=True)

def gate():
    """Quiet host: 1-min load <= 4 and 5-min <= 5, polled every 30 s."""
    while True:
        one, five, _ = map(float, open("/proc/loadavg").read().split()[:3])
        if one <= 4.0 and five <= 5.0: return one, five
        log(f"load gate {one}/{five}, waiting"); time.sleep(30)

os.makedirs(a.out, exist_ok=True)
name = f"{a.store}-{a.rate}"
full, summ = os.path.join(a.out, name + ".json"), os.path.join(a.out, name + ".summary.json")
store_args = {"redis": ["--redis", a.redis], "postgres": ["--conn", a.conn] if a.conn else [], "sqlite": []}[a.store]
cmd = ["dotnet", os.path.abspath(a.workloads_dll), "bench", "--store", a.store, *store_args, "--mode", "steady",
       "--seconds", str(a.seconds), "--rate", str(a.rate), "--calls", str(a.calls), "--slots", str(a.slots), "--job-ms", str(a.job_ms),
       "--crash-cycles", str(a.cycles), "--drain-store-seconds", "600", "--out", full]
one, five = gate()
log(f"start {name} (load {one}/{five}): {' '.join(cmd)}")
env = dict(os.environ, DOTNET_gcServer="1", DOTNET_NOLOGO="1")
t0 = time.time()
r = subprocess.run(cmd, env=env, capture_output=True, text=True)
open(os.path.join(a.out, name + ".log"), "w").write(r.stderr[-20000:])
wall = round(time.time() - t0, 1)
j = json.load(open(full)) if os.path.exists(full) else {}
rec, comb, segs = j.get("reconciliation", {}), j.get("combined", {}), j.get("segments", [])
last = (segs[-1].get("result") or {}) if segs else {}
checks = {
    "everyAcceptedJobSucceeded": rec.get("acceptedMissingFromStore") == 0 and not rec.get("acceptedNotSucceededByState"),
    "noStoreJobWithoutReceiptLeftUnfinished": rec.get("storeJobsWithoutReceiptNotSucceeded") == 0,
    "everyRerunExplainedByACrash": rec.get("rerunsNotExplainedByACrash") == 0,
    "everyFinishConfirmedToWorker": rec.get("acceptedFinishNotConfirmedToWorker") == 0,
    "storeDrainedAfterLastSegment": last.get("unfinishedAfterStoreDrain") == 0,
    # A refusal is an explicit answer to the producer (nothing accepted, nothing lost); more than 0.1% of offers, or any other code, fails.
    "refusalsFewAndExplicit": (comb.get("refused") or 0) <= 0.001 * (comb.get("offered") or 1) and set(comb.get("refusedByCode") or {}) <= {"local_capacity_exceeded"},
}
out = {"store": a.store, "rate": a.rate, "seconds": a.seconds, "cycles": a.cycles, "exitCode": r.returncode, "wallSeconds": wall,
       "loadAtStart": [one, five], "checks": checks, "passed": r.returncode == 0 and all(checks.values()),
       "offered": comb.get("offered"), "accepted": rec.get("acceptedJobs"), "refusedByCode": comb.get("refusedByCode"),
       "jobsRunMoreThanOnce": rec.get("jobsRunMoreThanOnce"), "rerunsAfterCrash": rec.get("rerunsAfterCrash"),
       "acceptedJobsThatCrossedACrash": rec.get("acceptedJobsThatCrossedACrash"), "storeJobsWithoutReceipt": rec.get("storeJobsWithoutReceipt"),
       "offerToPickupMs": rec.get("offerToPickupMs"), "offerToFinishMs": rec.get("offerToFinishMs"),
       "durableCompletionsPerSec": rec.get("durableCompletionsPerSec"),
       "segments": [{"index": s.get("index"), "killed": s.get("killed"), "wallSeconds": s.get("wallSeconds"),
                     "completionsPerSec": (s.get("result") or {}).get("completionsPerSec")} for s in segs]}
json.dump(out, open(summ, "w"), indent=1)
log(f"done {name}: passed={out['passed']} {json.dumps(checks)}")
sys.exit(0 if out["passed"] else 1)
