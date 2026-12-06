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
p.add_argument("--no-load-gate", action="store_true", help="skip the quiet-host load wait (recorded as loadGate: false)")
p.add_argument("--reeval", action="store_true", help="rebuild the summary from the saved JSON, run nothing")
p.add_argument("--workloads-dll", default=os.path.join(os.path.dirname(__file__), "../../../../../tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll"))
a = p.parse_args()
a.slots = a.slots or (16 if a.rate <= 100 else 64)

def log(m): print(time.strftime("%Y-%m-%dT%H:%M:%S"), m, flush=True)

def gate():
    """Quiet host: 1-min load <= 4 and 5-min <= 5, polled every 30 s."""
    while True:
        one, five, _ = map(float, open("/proc/loadavg").read().split()[:3])
        if a.no_load_gate: log(f"load gate skipped (--no-load-gate), load {one}/{five}"); return one, five
        if one <= 4.0 and five <= 5.0: return one, five
        log(f"load gate {one}/{five}, waiting"); time.sleep(30)

os.makedirs(a.out, exist_ok=True)
name = f"{a.store}-{a.rate}"
full, summ = os.path.join(a.out, name + ".json"), os.path.join(a.out, name + ".summary.json")
store_args = {"redis": ["--redis", a.redis], "postgres": ["--conn", a.conn] if a.conn else [], "sqlite": []}[a.store]
cmd = ["dotnet", os.path.abspath(a.workloads_dll), "bench", "--store", a.store, *store_args, "--mode", "steady",
       "--seconds", str(a.seconds), "--rate", str(a.rate), "--calls", str(a.calls), "--slots", str(a.slots), "--job-ms", str(a.job_ms),
       "--crash-cycles", str(a.cycles), "--drain-store-seconds", "600", "--out", full]
def evaluate(j, rc, wall, load):
    rec, comb, segs = j.get("reconciliation", {}), j.get("combined", {}), j.get("segments", [])
    last = (segs[-1].get("result") or {}) if segs else {}
    by_code, refused = comb.get("refusedByCode") or {}, comb.get("refused") or 0
    checks = {
        # Review fix: each crash segment must have been SIGKILLed after its window (exit 137 plus a result); the last must exit 0.
        "everySegmentEndedAsPlanned": len(segs) == a.cycles + 1 and all(
            s.get("exitCode") == (137 if s.get("killed") else 0) and bool(s.get("result")) for s in segs),
        "everyAcceptedJobSucceeded": rec.get("acceptedMissingFromStore") == 0 and not rec.get("acceptedNotSucceededByState"),
        "noStoreJobWithoutReceiptLeftUnfinished": rec.get("storeJobsWithoutReceiptNotSucceeded") == 0,
        "everyRerunExplainedByACrash": rec.get("rerunsNotExplainedByACrash") == 0,
        # The store's run count can exceed the handler ledger only when a kill fell between Begin and the handler: bound it by what a kill touched.
        "storeRepeatsBoundedByKills": (rec.get("storeExecutionCountAboveOne") or 0) <= (rec.get("acceptedJobsThatCrossedACrash") or 0)
            + (rec.get("storeJobsWithoutReceipt") or 0) + a.cycles * 64,
        "storeDrainedAfterLastSegment": last.get("unfinishedAfterStoreDrain") == 0,
        # Policy v2: a refusal is an explicit answer to the producer (nothing accepted, nothing lost); at most 0.1% of offers, only local_capacity_exceeded.
        "refusalsFewAndExplicit": refused <= 0.001 * (comb.get("offered") or 1) and set(by_code) <= {"local_capacity_exceeded"},
    }
    return {"store": a.store, "rate": a.rate, "seconds": a.seconds, "cycles": a.cycles, "exitCode": rc, "wallSeconds": wall, "policyVersion": 2,
            "loadAtStart": load, "loadGate": not a.no_load_gate, "checks": checks, "passed": rc == 0 and all(checks.values()),
            "offered": comb.get("offered"), "accepted": rec.get("acceptedJobs"), "refused": refused, "refusedByCode": by_code,
            "finishNotConfirmedToWorker": rec.get("acceptedFinishNotConfirmedToWorker"),  # reported, not gated: a kill can swallow the reply to a committed finish
            "jobsRunMoreThanOnce": rec.get("jobsRunMoreThanOnce"), "rerunsAfterCrash": rec.get("rerunsAfterCrash"),
            "storeExecutionCountAboveOne": rec.get("storeExecutionCountAboveOne"),
            "acceptedJobsThatCrossedACrash": rec.get("acceptedJobsThatCrossedACrash"), "storeJobsWithoutReceipt": rec.get("storeJobsWithoutReceipt"),
            "offerToPickupMs": rec.get("offerToPickupMs"), "offerToFinishMs": rec.get("offerToFinishMs"),
            "durableCompletionsPerSec": rec.get("durableCompletionsPerSec"),
            "segments": [{"index": s.get("index"), "killed": s.get("killed"), "exitCode": s.get("exitCode"), "wallSeconds": s.get("wallSeconds"),
                          "completionsPerSec": (s.get("result") or {}).get("completionsPerSec")} for s in segs]}

if a.reeval:  # rebuild the summary from the saved bench JSON under the current policy; runs nothing
    old = json.load(open(summ))
    out = evaluate(json.load(open(full)), old["exitCode"], old["wallSeconds"], old["loadAtStart"])
    out["loadGate"] = old.get("loadGate", True)  # the gate is a property of the run, not of the reeval
    json.dump(out, open(summ, "w"), indent=1)
    print(name, out["passed"], [k for k, v in out["checks"].items() if not v]); sys.exit(0)

one, five = gate()
log(f"start {name} (load {one}/{five}): {' '.join(cmd)}")
t0 = time.time()
r = subprocess.run(cmd, env=dict(os.environ, DOTNET_gcServer="1", DOTNET_NOLOGO="1"), capture_output=True, text=True)
open(os.path.join(a.out, name + ".log"), "w").write(r.stderr[-20000:])
out = evaluate(json.load(open(full)) if os.path.exists(full) else {}, r.returncode, round(time.time() - t0, 1), [one, five])
json.dump(out, open(summ, "w"), indent=1)
log(f"done {name}: passed={out['passed']} {json.dumps(out['checks'])}")
sys.exit(0 if out["passed"] else 1)
