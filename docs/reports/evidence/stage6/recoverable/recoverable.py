#!/usr/bin/env python3
"""Stage 6 step 4: recoverable-throughput runs, one store and one profile at a time, each preceded by a zero-fault self-check.

  recoverable.py --store redis|postgres|sqlite --profile default|tuned --out DIR [--seconds 600] [--rate 100]
                 [--redis 127.0.0.1:56392] [--conn "<admin PostgreSQL connection string>"] [--workloads-dll PATH]
Fault run: offers at --rate; 5% of the producer replies are dropped after the dispatch committed and the same operation is resent;
the whole process (producer and worker) is killed twice, each time once 4 handlers have returned and their finish is not yet confirmed;
the last segment drains the store. Zero-fault run: the same without kills and drops; it must reconcile exactly.
"""
import argparse, json, os, subprocess, sys, time

p = argparse.ArgumentParser()
p.add_argument("--store", required=True, choices=["redis", "postgres", "sqlite"]); p.add_argument("--profile", required=True, choices=["default", "tuned"])
p.add_argument("--out", required=True); p.add_argument("--seconds", type=int, default=600); p.add_argument("--rate", type=int, default=100)
p.add_argument("--redis", default="127.0.0.1:56392"); p.add_argument("--conn", default=None)
p.add_argument("--workloads-dll", required=True)
p.add_argument("--extra", nargs=argparse.REMAINDER, default=[], help="extra bench flags (for example a throttled tenant)")
a = p.parse_args()
def log(m): print(time.strftime("%Y-%m-%dT%H:%M:%S"), m, flush=True)
def gate():
    while True:
        one, five, _ = map(float, open("/proc/loadavg").read().split()[:3])
        if one <= 4.0 and five <= 5.0: return one, five
        log(f"load gate {one}/{five}, waiting"); time.sleep(30)

os.makedirs(a.out, exist_ok=True)
store_args = {"redis": ["--redis", a.redis], "postgres": ["--conn", a.conn] if a.conn else [], "sqlite": []}[a.store]
# The tuned profile is the Stage 4 worker settings: claim ahead 32, two claims in flight, buffered finish.
profile = [] if a.profile == "default" else ["--claim-ahead", "32", "--claims-in-flight", "2", "--buffered-finish"]
def bench(name, seconds, extra):
    out = os.path.join(a.out, name + ".json")
    cmd = ["dotnet", os.path.abspath(a.workloads_dll), "bench", "--store", a.store, *store_args, "--mode", "recoverable", "--seconds", str(seconds),
           "--rate", str(a.rate), "--calls", "16", "--slots", "16", "--job-ms", "50", *profile, *a.extra, *extra, "--drain-store-seconds", "600", "--out", out]
    one, five = gate(); log(f"start {name} (load {one}/{five})")
    r = subprocess.run(cmd, env=dict(os.environ, DOTNET_gcServer="1", DOTNET_NOLOGO="1"), capture_output=True, text=True)
    open(os.path.join(a.out, name + ".log"), "w").write(r.stderr[-20000:])
    return (json.load(open(out)) if os.path.exists(out) else {}), r.returncode

def checks(j, rc, faults):
    r, rec, segs = j.get("reconciliation", {}), j.get("reconciliation", {}).get("recoverable", {}), j.get("segments", [])
    last = (segs[-1].get("result") or {}) if segs else {}
    c = {"exitedZero": rc == 0,
         "everyAcceptedJobSucceeded": r.get("acceptedMissingFromStore") == 0 and not r.get("acceptedNotSucceededByState"),
         "noStoreJobWithoutReceiptLeftUnfinished": r.get("storeJobsWithoutReceiptNotSucceeded") == 0,
         "everyRerunExplainedByACrash": r.get("rerunsNotExplainedByACrash") == 0,
         "noOperationProducedTwoJobs": rec.get("operationsThatProducedTwoJobs") == 0,
         "everyResentJobIsInTheStoreAndSucceeded": rec.get("resentJobsInStore") == rec.get("repliesDroppedThenResentWithSameJob") == rec.get("resentJobsSucceeded"),
         "storeDrained": last.get("unfinishedAfterStoreDrain") == 0}
    if faults:
        c["killsAsPlanned"] = len(segs) == 3 and [s.get("exitCode") for s in segs] == [137, 137, 0] and all(s.get("result") for s in segs)
        c["firstTwoKillsWereUnsettledKills"] = len(segs) >= 2 and all((s.get("result") or {}).get("trigger") == "unsettled" and ((s.get("result") or {}).get("unsettledAtKill") or 0) >= 4 for s in segs[:2])
        # The snapshot taken at the trigger can be ~0.1 s older than the kill, so the held count comes from the store reconciliation instead.
        c["eachKillHeldJobs"] = len(rec.get("recoveryByKill") or []) == 2 and all((k.get("jobsHeldByTheKill") or 0) >= 4 for k in rec["recoveryByKill"])
        # A dropped reply must be followed by a resend that returns: a segment that ended normally has none missing; a killed one may lose the few in flight.
        res = lambda s: (s.get("result") or {})
        c["noResendFailedOrVanished"] = all((res(s).get("failedDispatch") or 0) == 0 for s in segs) and \
            all((res(s).get("repliesDropped") or 0) - (res(s).get("resendSameJob") or 0) - (res(s).get("resendOtherJob") or 0) == 0 for s in segs[-1:]) and \
            all(0 <= (res(s).get("repliesDropped") or 0) - (res(s).get("resendSameJob") or 0) - (res(s).get("resendOtherJob") or 0) <= 4 for s in segs[:-1])
        c["dropsHappened"] = (rec.get("repliesDroppedThenResentWithSameJob") or 0) > 0
    else:   # zero faults must reconcile exactly: nothing ran twice, nothing unconfirmed, nothing refused
        c["exactNoReruns"] = r.get("jobsRunMoreThanOnce") == 0 and r.get("storeExecutionCountAboveOne") == 0
        c["exactEveryFinishConfirmed"] = r.get("acceptedFinishNotConfirmedToWorker") == 0 and r.get("storeJobsWithoutReceipt") == 0
        c["nothingRefused"] = (j.get("combined", {}).get("refused") or 0) == 0
    return c

tag = f"{a.store}-{a.profile}"
zero, rc0 = bench(tag + "-zero-fault", 30, ["--crash-cycles", "0"])
z = checks(zero, rc0, False)
fault, rc1 = bench(tag + "-faults", a.seconds, ["--crash-cycles", "2", "--crash-after-seconds", "20", "--crash-unsettled", "4", "--drop-replies", "0.05"])
f = checks(fault, rc1, True)
rec = fault.get("reconciliation", {}); rr = rec.get("recoverable", {}); comb = fault.get("combined", {})
out = {"store": a.store, "profile": a.profile, "rate": a.rate, "seconds": a.seconds, "extra": a.extra,
       "zeroFault": {"passed": all(z.values()), "checks": z, "accepted": zero.get("reconciliation", {}).get("acceptedJobs")},
       "faults": {"passed": all(f.values()), "checks": f, "offered": comb.get("offered"), "accepted": rec.get("acceptedJobs"), "refused": comb.get("refused"),
                  "refusedByCode": comb.get("refusedByCode"), "normalOfferToFinishMs": rr.get("normalOfferToFinishMs"), "recoveryByKill": rr.get("recoveryByKill"),
                  "extraHandlerInvocations": rr.get("extraHandlerInvocations"), "repliesDroppedThenResent": rr.get("repliesDroppedThenResentWithSameJob"),
                  "operationsThatProducedTwoJobs": rr.get("operationsThatProducedTwoJobs"), "acceptedJobsThatCrossedACrash": rec.get("acceptedJobsThatCrossedACrash"),
                  "finishNotConfirmedToWorker": rec.get("acceptedFinishNotConfirmedToWorker"), "durableCompletionsPerSec": rec.get("durableCompletionsPerSec")}}
json.dump(out, open(os.path.join(a.out, tag + ".summary.json"), "w"), indent=1)
log(f"done {tag}: zero-fault {out['zeroFault']['passed']}, faults {out['faults']['passed']}")
sys.exit(0 if out["zeroFault"]["passed"] and out["faults"]["passed"] else 1)
