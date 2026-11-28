#!/usr/bin/env python3
"""Stage 4 safety checks (docs/plans/queue-throughput-stage-4-plan.md, R1 "Safety checks"; P1 runs the same list on PostgreSQL).

One command per check. Worker settings are the Stage 4 A/B flags; settings off and on are separate invocations, like the A/B:

  stage4-safety.py CHECK --store redis|postgres|sqlite --out DIR [--slots 16] [--claim-ahead K] [--claims-in-flight F] [--buffered-finish] [--label NAME]

  kill-worker     drain --n jobs; SIGKILL the worker once --kill-at of them are confirmed; a fresh worker drains the rest.
                  Duplicates are counted by job id across both ledgers; a duplicate is explained when the first process had not
                  recorded the job's finish as confirmed (its ledger line is written per confirmation, before the kill).
                  Pass: every accepted job succeeded in the store, nothing unfinished, no unexplained duplicate.
  cancel          drain --n jobs of --job-ms with few slots; --cancel-at-ms after start, cancel every job claimed but not yet started
                  (claimed ahead, waiting locally); report handlers that still ran. Pass: none ran after the cancel applied.
  two-workers     seed --n jobs, then two worker processes with equal slots drain them. Share and longest gap between pickups per
                  worker, over the window both were running. Fail if either share is under 20%.
  mixed           open loop at --rate for --seconds, 90% no-op and every 10th job 500 ms; pickup delay (offer to handler start) of the
                  short jobs. Compare the off and on rows.
  steady          open loop at 100 and 500 jobs/s for 60 s (--rates, --seconds); offered, accepted, finished in window, pickup p50/p99.
                  Pass: finished in window >= 95% of accepted.

Each check writes one JSON row per run (DIR/safety-<check>-<store>-<label>-<runid>.json) and prints a table of every row for that check in
DIR, so off and on sit side by side. Unknown arguments pass through to every bench process (for example --lease-seconds 20).
Stores: the throwaway containers bench-redis (56392) and bench-pg (55499), as for stage2.py; SQLite uses a file under --out.
"""
import argparse, fcntl, glob, json, math, os, signal, subprocess, sys, time, uuid

p = argparse.ArgumentParser()
p.add_argument("check", choices=["kill-worker", "cancel", "two-workers", "mixed", "steady"])
p.add_argument("--store", required=True, choices=["redis", "postgres", "sqlite"]); p.add_argument("--out", required=True)
p.add_argument("--slots", type=int); p.add_argument("--claim-ahead", type=int); p.add_argument("--claims-in-flight", type=int)
p.add_argument("--buffered-finish", action="store_true"); p.add_argument("--label")
p.add_argument("--n", type=int); p.add_argument("--kill-at", type=float, default=0.5); p.add_argument("--job-ms", type=float)
p.add_argument("--cancel-at-ms", type=int, default=1000)
p.add_argument("--rate", type=float, default=100); p.add_argument("--rates", default="100,500"); p.add_argument("--seconds", type=float, default=60)
p.add_argument("--calls", type=int, default=32, help="dispatch calls in flight for the open-loop checks")
p.add_argument("--redis", default="127.0.0.1:56392"); p.add_argument("--conn"); p.add_argument("--workloads-dll")
a, passthrough = p.parse_known_args()

DLL = a.workloads_dll or os.path.join(os.path.dirname(__file__), "../../tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll")
ENV = dict(os.environ, DOTNET_gcServer="1", DOTNET_NOLOGO="1", PATH=os.path.expanduser("~/.dotnet") + ":" + os.environ["PATH"], DOTNET_ROOT=os.path.expanduser("~/.dotnet"))
os.makedirs(a.out, exist_ok=True)
RUN_ID = time.strftime("%Y%m%d%H%M%S") + "-" + uuid.uuid4().hex[:6]
SETTINGS = [x for opt, v in (("claim-ahead", a.claim_ahead), ("claims-in-flight", a.claims_in_flight)) if v is not None for x in ("--" + opt, str(v))] \
    + (["--buffered-finish"] if a.buffered_finish else [])
LABEL = a.label or ("".join(SETTINGS).replace("--", "-").strip("-") or "off")
WORK = os.path.join(a.out, f"safety-{a.check}-{a.store}-{LABEL}-{RUN_ID}")
os.makedirs(WORK)
SQLITE_DB = os.path.join(WORK, "runwick.db")

def store_args(first):
    """First process gets a fresh store; later ones reuse it."""
    if a.store == "redis": return ["--redis", a.redis] + ([] if first else ["--redis-reuse"])
    if a.store == "postgres": return (["--conn", a.conn] if a.conn else []) + ([] if first else ["--db-reuse"])
    return ["--sqlite-reuse", SQLITE_DB]

def bench(name, args, first, slots=None):
    cmd = ["dotnet", DLL, "bench", "--store", a.store, *store_args(first), "--slots", str(slots or a.slots or 16), *SETTINGS, *passthrough,
           *args, "--ledger", f"{WORK}/{name}.ledger", "--out", f"{WORK}/{name}.json"]
    log = open(f"{WORK}/{name}.log", "w")
    return subprocess.Popen(cmd, env=ENV, stdout=log, stderr=subprocess.STDOUT)

def finish(proc, name, timeout):
    try: proc.wait(timeout=timeout)
    except subprocess.TimeoutExpired: proc.kill(); proc.wait()
    path = f"{WORK}/{name}.json"
    return json.load(open(path)) if os.path.exists(path) else None

def ledger(name):
    """(kind, job id, wall ms) lines; a line cut off by a kill is skipped."""
    rows = []
    path = f"{WORK}/{name}.ledger"
    if os.path.exists(path):
        for line in open(path):
            parts = line.split()
            if len(parts) == 3 and len(parts[1]) == 32 and parts[2].isdigit(): rows.append((parts[0], parts[1], int(parts[2])))
    return rows

def pct(values, q):
    v = sorted(values)
    return v[min(len(v) - 1, max(0, math.ceil(q * len(v)) - 1))] if v else None

def summary(values):
    return {"count": len(values), "p50": pct(values, .5), "p99": pct(values, .99), "max": max(values) if values else None}

def pickups(rows):
    offered = {i: ms for k, i, ms in rows if k == "a"}
    started = {}
    for k, i, ms in rows:
        if k == "i": started.setdefault(i, ms)
    return offered, started

def outcome(result):
    o = (result or {}).get("outcome") or {}
    live = [v for k, v in o.items() if k.startswith("now:")]
    unfinished = sum(live) if live else sum(o.get(k, 0) for k in ("pending", "reserved", "running", "retrying"))
    return o, unfinished

def kill_worker():
    n = a.n or 20000
    first = bench("worker-1", ["--mode", "drain", "--n", str(n), "--job-ms", str(a.job_ms or 0)], first=True)
    deadline = time.time() + 600
    while sum(1 for k, _, _ in ledger("worker-1") if k == "f") < a.kill_at * n:
        if first.poll() is not None or time.time() > deadline:
            first.kill()
            return {"pass": False, "error": f"first worker exited or stalled before {a.kill_at:.0%} confirmed; see {WORK}/worker-1.log"}
        time.sleep(0.02)
    first.send_signal(signal.SIGKILL); first.wait()
    killed_ms = int(time.time() * 1000)
    one = ledger("worker-1")
    # Jobs held by the dead worker come back when their lease expires, so the second worker runs until the store has nothing unfinished.
    second = bench("worker-2", ["--mode", "work", "--until-store-drained", "--n", str(n), "--seconds", "900", "--job-ms", "0"], first=False)
    result2 = finish(second, "worker-2", 960)
    two = ledger("worker-2")
    accepted = {i for k, i, _ in one if k == "a"}
    confirmed_before_kill = {i for k, i, _ in one if k == "f"}
    runs = {}
    for proc, rows in ((1, one), (2, two)):
        for k, i, _ in rows:
            if k == "i": runs.setdefault(i, []).append(proc)
    dups = {i: r for i, r in runs.items() if len(r) > 1}
    # Explained: the first worker ran it once without a confirmed finish, then the second worker ran it once.
    unexplained = [i for i, r in dups.items() if not (r == [1, 2] and i not in confirmed_before_kill)]
    finished_any = confirmed_before_kill | {i for k, i, _ in two if k == "f"}
    o, unfinished = outcome(result2)
    succeeded = o.get("succeeded")
    lost = len(accepted) - (succeeded or 0)
    return {"pass": bool(accepted) and len(accepted) == n and lost == 0 and unfinished == 0 and not unexplained,
            "jobs": n, "accepted": len(accepted), "confirmedBeforeKill": len(confirmed_before_kill),
            "startedNotConfirmedAtKill": sum(1 for i, r in runs.items() if 1 in r and i not in confirmed_before_kill),
            "duplicateHandlerCalls": sum(len(r) - 1 for r in dups.values()), "jobsRunMoreThanOnce": len(dups),
            "unexplainedDuplicates": len(unexplained), "unexplainedSample": unexplained[:10],
            "storeSucceeded": succeeded, "storeUnfinished": unfinished, "lostJobs": lost,
            "acceptedWithoutConfirmedFinishInLedgers": len(accepted - finished_any),
            "killToStoreDrainedSeconds": round((int(time.time() * 1000) - killed_ms) / 1000, 1),
            "secondWorkerStorePickupMs": summary([ms - killed_ms for i, ms in pickups(two)[1].items() if i in accepted and i not in confirmed_before_kill])}

def cancel():
    n, slots = a.n or 400, a.slots or 4
    r = finish(bench("worker", ["--mode", "drain", "--n", str(n), "--job-ms", str(a.job_ms or 200), "--cancel-at-ms", str(a.cancel_at_ms)],
                     first=True, slots=slots), "worker", 1800)
    c = (r or {}).get("cancel") or {}
    o, unfinished = outcome(r)
    return {"pass": bool(c) and c.get("handlersStartedAfterCancelApplied") == 0 and unfinished == 0, "jobs": n, "slots": slots,
            **{k: c.get(k) for k in ("waitingLocallyAtCancel", "applied", "results", "handlersStartedWhileCancelPending", "handlersStartedAfterCancelApplied")},
            "storeCancelled": o.get("cancelled"), "storeSucceeded": o.get("succeeded"), "storeUnfinished": unfinished}

def two_workers():
    n = a.n or 20000
    seed = finish(bench("seed", ["--mode", "bulk", "--n", str(n)], first=True), "seed", 900)
    if not seed or seed.get("failedDispatch"):
        return {"pass": False, "error": f"seeding failed; see {WORK}/seed.log"}
    procs = [bench(f"worker-{k}", ["--mode", "work", "--until-store-drained", "--n", str(n), "--seconds", "900", "--job-ms", str(a.job_ms or 1)], first=False)
             for k in (1, 2)]
    results = [finish(pr, f"worker-{k}", 960) for k, pr in zip((1, 2), procs)]
    starts = [sorted(pickups(ledger(f"worker-{k}"))[1].values()) for k in (1, 2)]
    if not all(starts):
        return {"pass": False, "error": "a worker picked up nothing", "pickups": [len(s) for s in starts]}
    # Only the window where both were running: process start-up skew must not count as starvation.
    lo, hi = max(s[0] for s in starts), min(s[-1] for s in starts)
    window = [[t for t in s if lo <= t <= hi] for s in starts]
    total = sum(len(w) for w in window) or 1
    shares = [round(len(w) / total, 4) for w in window]
    gaps = [max((y - x for x, y in zip(w, w[1:])), default=None) for w in window]
    o, unfinished = outcome(results[-1])
    return {"pass": min(shares) >= 0.2 and unfinished == 0, "jobs": n, "pickups": [len(s) for s in starts], "overlapSeconds": round((hi - lo) / 1000, 2),
            "shareInOverlap": shares, "maxGapBetweenPickupsMs": gaps, "starved": min(shares) < 0.2, "storeUnfinished": unfinished}

def open_loop(name, rate, extra):
    r = finish(bench(name, ["--mode", "steady", "--rate", str(rate), "--seconds", str(a.seconds), "--calls", str(a.calls), *extra], first=True),
               name, a.seconds + 900)
    rows = ledger(name)
    offered, started = pickups(rows)
    t0 = min(offered.values()) if offered else 0
    in_window = sum(1 for k, i, ms in rows if k == "f" and ms <= t0 + a.seconds * 1000)
    return r, rows, offered, started, in_window

def mixed():
    r, rows, offered, started, _ = open_loop("worker", a.rate, ["--job-ms", "0", "--slow-every", "10", "--slow-ms", "500"])
    slow = {i for k, i, _ in rows if k == "s"}
    short = [started[i] - ms for i, ms in offered.items() if i in started and i not in slow]
    long_ = [started[i] - ms for i, ms in offered.items() if i in started and i in slow]
    return {"pass": bool(short) and len(started) == len(offered), "rate": a.rate, "seconds": a.seconds, "accepted": len(offered),
            "started": len(started), "shortPickupMs": summary(short), "slowPickupMs": summary(long_),
            "shortPickupP99Ms": pct(short, .99), "failedDispatch": (r or {}).get("failedDispatch")}

def steady():
    out = []
    for rate in (float(x) for x in a.rates.split(",")):
        r, rows, offered, started, in_window = open_loop(f"rate{rate:g}", rate, ["--job-ms", str(a.job_ms or 0)])
        waits = [started[i] - ms for i, ms in offered.items() if i in started]
        out.append({"rate": rate, "offered": (r or {}).get("offered"), "accepted": len(offered), "finishedInWindow": in_window,
                    "finishedInWindowShare": round(in_window / len(offered), 4) if offered else None,
                    "pickupMs": summary(waits), "failedDispatch": (r or {}).get("failedDispatch")})
    return {"pass": all(x["finishedInWindowShare"] and x["finishedInWindowShare"] >= 0.95 for x in out), "seconds": a.seconds, "rates": out}

# The bench stores are shared and every first process flushes or recreates its store: hold the same lock as stage2.py for the whole check.
with open("/tmp/runwick-bench.lock", "a") as lock:
    fcntl.flock(lock, fcntl.LOCK_EX)
    row = {"check": a.check, "store": a.store, "label": LABEL, "runId": RUN_ID, "settings": SETTINGS, "slots": a.slots, "passthrough": passthrough,
           "directory": WORK, **{"kill-worker": kill_worker, "cancel": cancel, "two-workers": two_workers, "mixed": mixed, "steady": steady}[a.check]()}
path = f"{a.out}/safety-{a.check}-{a.store}-{LABEL}-{RUN_ID}.json"
json.dump(row, open(path, "w"), indent=1)

# Short table: every row of this check and store in DIR, oldest first.
KEYS = {"kill-worker": ["accepted", "confirmedBeforeKill", "duplicateHandlerCalls", "unexplainedDuplicates", "lostJobs", "storeUnfinished"],
        "cancel": ["waitingLocallyAtCancel", "applied", "handlersStartedWhileCancelPending", "handlersStartedAfterCancelApplied"],
        "two-workers": ["pickups", "shareInOverlap", "maxGapBetweenPickupsMs", "starved"],
        "mixed": ["accepted", "started", "shortPickupP99Ms"],
        "steady": ["rates"]}[a.check]
def cell(k, v):
    if k == "rates": return "; ".join(f"{x['rate']:g}/s acc {x['accepted']} win {x['finishedInWindow']} p50 {x['pickupMs']['p50']} p99 {x['pickupMs']['p99']}" for x in v)
    return json.dumps(v)
print(f"{'label':<24} {'pass':<5} " + " ".join(f"{k:<22}" for k in KEYS))
for f in sorted(glob.glob(f"{a.out}/safety-{a.check}-{a.store}-*.json"), key=os.path.getmtime):
    j = json.load(open(f))
    print(f"{j['label'][:24]:<24} {str(j['pass']):<5} " + " ".join(f"{cell(k, j.get(k)):<22}" for k in KEYS) + ("  " + j["error"] if j.get("error") else ""))
sys.exit(0 if row["pass"] else 1)
