#!/usr/bin/env python3
"""Stage 4 safety checks (docs/plans/queue-throughput-stage-4-plan.md, R1 "Safety checks"; P1 runs the same list on PostgreSQL).

One command per check. Worker settings are the Stage 4 A/B flags; settings off and on are separate invocations, like the A/B:

  stage4-safety.py CHECK --store redis|postgres|sqlite --out DIR [--slots 16] [--claim-ahead K] [--claims-in-flight F] [--buffered-finish] [--label NAME]

  kill-worker     drain --n jobs; SIGKILL the worker once --kill-at of them are confirmed; a fresh worker drains the rest and writes every
                  load job's final state. Every accepted ID must have succeeded. Right after the kill, before worker 2 starts, the store's
                  attempt history of every job worker 1 began is snapshotted. A duplicate is explained only when worker 1 ran it once, worker 2
                  once, and the snapshot shows no stored finish for any of its attempts; a duplicate without snapshot history fails.
  cancel          drain jobs with long handlers (--job-ms, default 60 s) on few slots; once every slot runs one (and the claim-ahead queue has
                  filled), cancel every unfinished job: running, waiting locally, still in the store. Waits for every job to settle in the
                  store, then joins per job ID the cancel acknowledgment, handler starts, token time and final state. Reports
                  acknowledgment-to-token latency for running jobs, and "started after cancel requested" (a handler start after the cancel was
                  sent: a conservative bound, reported but not a failure unless --strict-start). Each target is classified as running,
                  waiting locally or in the store on every attempt (revision retries included): the send time is taken first, then the
                  local state. A locally waiting job counts only if no handler had started by the send time of its accepted attempt. Fails when no cancel was accepted, no running
                  job's token fired, with claim ahead no locally waiting job had an accepted cancel, any accepted cancel settled as succeeded,
                  or a state is missing. Both arms exercise running-job cancellation.
  two-workers     seed --n jobs, then two worker processes with equal slots drain them. The window runs from the later worker's ready
                  time to the earlier of either stop and the last pickup (after it no work remained); share and the longest gap per
                  worker, edges included. The window ends at the store's latest reservation of any job (from its attempt history, read after
                  the run), put on the host clock with the store clock offset measured before and after the run (fails above 50 ms of
                  uncertainty), so a worker counts as starved only while claimable jobs remained. Fail if either share is under 20%; the verdict is
                  taken at every cutoff within the clock uncertainty (both bounds and every pickup between them); if any disagree the row is
                  "inconclusive", which also fails.
  mixed           open loop at --rate for --seconds, 90% no-op and every 10th job 500 ms; pickup delay (offer to handler start) of short
                  and slow jobs, a job that never started counting as a miss. Fails with no slow job or any miss. Compare the off and on rows.
  steady          open loop at 100 and 500 jobs/s for 60 s (--rates, --seconds). The window is the benchmark's own offer window; finished in window
                  counts distinct accepted IDs; pickup percentiles count jobs that never started as misses.
                  Pass: finished in window >= 95% of accepted.

Every check fails when a child bench run fails or a store count is missing.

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
p.add_argument("--rate", type=float, default=100); p.add_argument("--rates", default="100,500"); p.add_argument("--seconds", type=float, default=60)
p.add_argument("--calls", type=int, default=32, help="dispatch calls in flight for the open-loop checks")
p.add_argument("--strict-start", action="store_true", help="cancel: also fail on a handler start after the cancel was requested")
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

CHILDREN, FAILED = [], []

def store_args(first):
    """First process gets a fresh store; later ones reuse it."""
    if a.store == "redis": return ["--redis", a.redis] + ([] if first else ["--redis-reuse"])
    if a.store == "postgres": return (["--conn", a.conn] if a.conn else []) + ([] if first else ["--db-reuse"])
    return ["--sqlite-reuse", SQLITE_DB]

def bench(name, args, first, slots=None):
    cmd = ["dotnet", DLL, "bench", "--store", a.store, *store_args(first), "--slots", str(slots or a.slots or 16), *SETTINGS, *passthrough,
           *args, "--ledger", f"{WORK}/{name}.ledger", "--out", f"{WORK}/{name}.json"]
    log = open(f"{WORK}/{name}.log", "w")
    proc = subprocess.Popen(cmd, env=ENV, stdout=log, stderr=subprocess.STDOUT)
    CHILDREN.append(proc)
    return proc

def finish(proc, name, timeout):
    """The child's result JSON, or None; a non-zero exit or timeout is recorded in FAILED and fails the check."""
    try: proc.wait(timeout=timeout)
    except subprocess.TimeoutExpired: proc.kill(); proc.wait(); FAILED.append(f"{name}: timed out")
    if proc.returncode != 0 and not any(f.startswith(name + ":") for f in FAILED): FAILED.append(f"{name}: exit {proc.returncode}")
    path = f"{WORK}/{name}.json"
    if not os.path.exists(path):
        FAILED.append(f"{name}: no result")
        return None
    return json.load(open(path))

EMPTY = "0" * 32

def ledger(name):
    """(kind, job id, wall ms) lines; a line cut off by a kill is skipped. Markers (o, r, x) carry the empty id."""
    rows = []
    path = f"{WORK}/{name}.ledger"
    if os.path.exists(path):
        for line in open(path):
            parts = line.split()
            if len(parts) == 3 and len(parts[1]) == 32 and parts[2].isdigit(): rows.append((parts[0], parts[1], int(parts[2])))
    return rows

def marker(rows, kind):
    return next((ms for k, i, ms in rows if k == kind and i == EMPTY), None)

def pct(values, q):
    v = sorted(values)
    return v[min(len(v) - 1, max(0, math.ceil(q * len(v)) - 1))] if v else None

def summary(values):
    """Percentiles where a job that never started is +inf (shown as "miss")."""
    show = lambda x: "miss" if x == math.inf else x
    finite = [x for x in values if x != math.inf]
    return {"count": len(values), "misses": len(values) - len(finite), "p50": show(pct(values, .5)), "p99": show(pct(values, .99)),
            "maxStarted": max(finite) if finite else None}

def pickups(rows):
    offered = {i: ms for k, i, ms in rows if k == "a"}
    started = {}
    for k, i, ms in rows:
        if k == "i": started.setdefault(i, ms)
    return offered, started

def waits(offered, started, ids=None):
    return [started[i] - ms if i in started else math.inf for i, ms in offered.items() if ids is None or i in ids]

def outcome(result):
    """Store counts and the unfinished total; unfinished is None (a failure) when the counts are missing or the read failed."""
    o = (result or {}).get("outcome")
    if not o or "error" in o: return o or {}, None
    live = [v for k, v in o.items() if k.startswith("now:")]
    return o, sum(live) if live else sum(o.get(k, 0) for k in ("pending", "reserved", "running", "retrying"))

def job_report(name):
    path = f"{WORK}/{name}.jobs.jsonl"
    return {j["id"]: j for j in map(json.loads, open(path))} if os.path.exists(path) else None

def kill_worker():
    n = a.n or 20000
    first = bench("worker-1", ["--mode", "drain", "--n", str(n), "--job-ms", str(a.job_ms or 0)], first=True)
    deadline = time.time() + 600
    while sum(1 for k, _, _ in ledger("worker-1") if k == "f") < a.kill_at * n:
        if first.poll() is not None or time.time() > deadline:
            return {"pass": False, "error": f"first worker exited or stalled before {a.kill_at:.0%} confirmed; see {WORK}/worker-1.log"}
        time.sleep(0.02)
    first.send_signal(signal.SIGKILL); first.wait()
    killed_ms = int(time.time() * 1000)
    one = ledger("worker-1")
    # Before anything else touches the store: the attempt history of every job worker 1 began, as stored at the kill.
    began = sorted({i for k, i, _ in one if k == "i"})
    open(f"{WORK}/began.txt", "w").write("\n".join(began) + "\n")
    snap_result = finish(bench("snapshot", ["--mode", "report", "--job-report", f"{WORK}/snapshot.jobs.jsonl", "--job-report-ids", f"{WORK}/began.txt"],
                               first=False), "snapshot", 900)
    snapshot = job_report("snapshot") if snap_result and snap_result.get("jobReportWritten") else None
    # A Redis Recovering reply makes the reader finish a pending intent first, so the snapshot would not be the store as the kill left it.
    snapshot_counts_ok = outcome(snap_result)[1] is not None and not (snap_result or {}).get("redisRecoveringReplies")
    snapshot_ms = int(time.time() * 1000)
    # Jobs held by the dead worker come back when their lease expires, so the second worker runs until the store has nothing unfinished.
    result2 = finish(bench("worker-2", ["--mode", "work", "--until-store-drained", "--n", str(n), "--seconds", "900", "--job-ms", "0",
                                        "--job-report", f"{WORK}/worker-2.jobs.jsonl"], first=False), "worker-2", 960)
    two = ledger("worker-2")
    jobs = job_report("worker-2")
    accepted = {i for k, i, _ in one if k == "a"}
    confirmed_before_kill = {i for k, i, _ in one if k == "f"}
    runs = {}
    for proc, rows in ((1, one), (2, two)):
        for k, i, _ in rows:
            if k == "i": runs.setdefault(i, []).append(proc)
    dups = {i: r for i, r in runs.items() if len(r) > 1}
    # Ledger rule: worker 1 ran it once without a recorded confirmed finish, then worker 2 ran it once.
    unexplained = [i for i, r in dups.items() if not (r == [1, 2] and i not in confirmed_before_kill)]
    # Store rule, from the snapshot taken at the kill: explained only if it has attempts for the job and none of them has a stored finish.
    no_history = [i for i in dups if not (snapshot or {}).get(i, {}).get("attempts")]
    store_unexplained = [i for i in dups if i not in no_history
                         and any(x.get("finishedAt") is not None or x.get("outcome") for x in snapshot[i]["attempts"])]
    state = {} if jobs is None else {i: jobs.get(i, {}).get("state", "missing") for i in accepted}
    not_succeeded = {}
    for i, s in state.items():
        if s != "succeeded": not_succeeded[s] = not_succeeded.get(s, 0) + 1
    o, unfinished = outcome(result2)
    return {"pass": jobs is not None and snapshot is not None and snapshot_counts_ok and len(accepted) == n and not not_succeeded and unfinished == 0
                    and not unexplained and not store_unexplained and not no_history,
            "jobs": n, "accepted": len(accepted), "confirmedBeforeKill": len(confirmed_before_kill),
            "startedNotConfirmedAtKill": sum(1 for i, r in runs.items() if 1 in r and i not in confirmed_before_kill),
            "duplicateHandlerCalls": sum(len(r) - 1 for r in dups.values()), "jobsRunMoreThanOnce": len(dups),
            "unexplainedDuplicates": len(unexplained), "unexplainedSample": unexplained[:10],
            "snapshotJobs": None if snapshot is None else len(snapshot), "snapshotStoreCountOk": snapshot_counts_ok,
            "snapshotRedisRecoveringReplies": (snap_result or {}).get("redisRecoveringReplies"), "snapshotOfBegun": len(began), "snapshotTakenMsAfterKill": snapshot_ms - killed_ms,
            "duplicatesWithoutSnapshotHistory": len(no_history), "storeUnexplainedDuplicates": len(store_unexplained),
            "storeUnexplainedSample": store_unexplained[:10],
            "acceptedIdsChecked": len(state), "acceptedNotSucceededByState": not_succeeded, "lostJobs": sum(not_succeeded.values()) if jobs is not None else None,
            "storeUnfinished": unfinished,
            "killToStoreDrainedSeconds": round((int(time.time() * 1000) - killed_ms) / 1000, 1),
            "secondWorkerPickupAfterKillMs": summary([ms - killed_ms for i, ms in pickups(two)[1].items() if i in accepted and i not in confirmed_before_kill])}

def cancel():
    slots = a.slots or 4
    n = a.n or slots + (a.claim_ahead or 0) + 8
    r = finish(bench("worker", ["--mode", "drain", "--n", str(n), "--job-ms", str(a.job_ms or 60000), "--cancel-check"], first=True, slots=slots),
               "worker", 900)
    c = (r or {}).get("cancel") or {}
    kinds = c.get("byKind") or {}
    o, unfinished = outcome(r)
    total = lambda k: sum(v.get(k) or 0 for v in kinds.values())
    running, waiting = kinds.get("running") or {}, kinds.get("waitingLocally") or {}
    ok = (c.get("accepted") or 0) > 0 and (running.get("tokensFired") or 0) > 0 \
        and (not a.claim_ahead or (waiting.get("acceptedNotStartedAtSend") or 0) > 0) \
        and total("settledSucceededAfterAccept") == 0 and total("finalStateMissing") == 0 and unfinished == 0 \
        and (not a.strict_start or total("handlerStartedAfterCancelRequested") == 0)
    return {"pass": ok, "jobs": n, "slots": slots, "targeted": c.get("targeted"), "accepted": c.get("accepted"),
            "waitingLocally": waiting.get("targeted", 0), "waitingLocallyAccepted": waiting.get("acceptedNotStartedAtSend", 0),
            "runningTokensFired": running.get("tokensFired"), "runningAckToTokenMs": running.get("ackToTokenMs"),
            "startedAfterCancelRequested": total("handlerStartedAfterCancelRequested"), "startedAfterCancelRequestedIsConservativeBound": True,
            "handlerStartedAfterAck": total("handlerStartedAfterAck"), "strictStart": a.strict_start,
            "succeededAfterCancel": total("settledSucceededAfterAccept"), "byKind": kinds, "trigger": c.get("trigger"),
            "storeCounts": o, "storeUnfinished": unfinished}

def two_workers():
    n = a.n or 20000
    seed = finish(bench("seed", ["--mode", "bulk", "--n", str(n)], first=True), "seed", 900)
    if not seed or seed.get("failedDispatch"):
        return {"pass": False, "error": f"seeding failed; see {WORK}/seed.log"}
    # Store clock against this host's, before and after the run, to put store reservation times on the workers' clock.
    clock_start = finish(bench("clock-start", ["--mode", "report", "--store-clock"], first=False), "clock-start", 300)
    procs = [bench(f"worker-{k}", ["--mode", "work", "--until-store-drained", "--n", str(n), "--seconds", "900", "--job-ms", str(a.job_ms or 1)], first=False)
             for k in (1, 2)]
    results = [finish(pr, f"worker-{k}", 960) for k, pr in zip((1, 2), procs)]
    rows = [ledger(f"worker-{k}") for k in (1, 2)]
    ready, stop = [marker(r, "r") for r in rows], [marker(r, "x") for r in rows]
    starts = [sorted(pickups(r)[1].values()) for r in rows]
    if None in ready or None in stop:
        return {"pass": False, "error": "a worker wrote no ready or stop marker", "ready": ready, "stop": stop}
    # The end of claimable work, from the store itself: the latest reservation of any load job in its attempt history.
    rep_result = finish(bench("report", ["--mode", "report", "--store-clock", "--job-report", f"{WORK}/report.jobs.jsonl", "--job-report-attempts"], first=False),
                        "report", 900)
    clocks = [(r or {}).get("storeClock") for r in (clock_start, rep_result)]
    if any(c is None or "offsetMs" not in c for c in clocks):
        return {"pass": False, "error": "no store clock reading", "storeClock": clocks}
    offset = (clocks[0]["offsetMs"] + clocks[1]["offsetMs"]) / 2  # store minus host
    uncertainty = max(c["uncertaintyMs"] for c in clocks) + abs(clocks[0]["offsetMs"] - clocks[1]["offsetMs"]) / 2
    clock_row = {"offsetMs": round(offset, 3), "uncertaintyMs": round(uncertainty, 3), "start": clocks[0], "end": clocks[1]}
    if uncertainty > 50:
        return {"pass": False, "error": "store clock uncertainty above 50 ms", "storeClock": clock_row}
    jobs = job_report("report") if rep_result and rep_result.get("jobReportWritten") else None
    reservations = [x["reservedAt"] for j in (jobs or {}).values() for x in j.get("attempts") or []]
    if not reservations or outcome(rep_result)[1] is None:
        return {"pass": False, "error": "no attempt history or store count from the store", "ready": ready, "stop": stop}
    last_claim = max(reservations) - offset  # on the host clock
    lo, hi = max(ready), min(stop + [last_claim])
    if hi <= lo:
        return {"pass": False, "error": "the workers never ran together while claimable work remained", "ready": ready, "stop": stop, "lastClaimAt": last_claim}

    def starved_counts(counts):
        return 5 * min(counts) < sum(counts)  # a share under 20%, compared exactly

    def shares_until(end):
        window = [[t for t in s if lo <= t <= end] for s in starts]
        total = sum(len(w) for w in window)
        return window, [len(w) for w in window] if total else None  # exact counts; shares are rounded only for display

    window, shares = shares_until(hi)
    gaps = [max(y - x for x, y in zip([lo, *w], [*w, hi])) for w in window]  # edge gaps included
    # The cutoff is only known to within the clock uncertainty: the verdict must hold for every cutoff in that interval. It only changes at a
    # pickup, so checking both bounds and every pickup inside them covers every cutoff.
    bounds = [min(stop + [last_claim + d]) for d in (-uncertainty, uncertainty)]
    cutoffs = sorted({*bounds, *(t for st in starts for t in st if bounds[0] <= t <= bounds[1])})
    def verdict(end):
        sh = None if end <= lo else shares_until(end)[1]
        return None if not sh else starved_counts(sh)
    all_verdicts = {verdict(end) for end in cutoffs}
    verdicts = [verdict(end) for end in bounds]
    inconclusive = None in all_verdicts or len(all_verdicts) > 1
    starved = bool(shares is None or starved_counts(shares))
    shares = None if shares is None else [round(c / sum(shares), 4) for c in shares]
    unfinished = [outcome(r)[1] for r in results]
    return {"pass": not starved and not inconclusive and all(u == 0 for u in unfinished), "jobs": n, "pickups": [len(s) for s in starts],
            "storeClock": clock_row, "windowSeconds": round((hi - lo) / 1000, 2), "windowEnd": "lastStoreReservation" if hi == last_claim else "workerStop",
            "readyToFirstPickupMs": [s[0] - r if s else None for s, r in zip(starts, ready)], "shareInWindow": shares, "maxGapBetweenPickupsMs": gaps,
            "starved": starved, "inconclusive": inconclusive, "starvedAtCutoffMinusUncertainty": verdicts[0], "starvedAtCutoffPlusUncertainty": verdicts[1],
            "cutoffsChecked": len(cutoffs),
            "storeUnfinished": unfinished}

def open_loop(name, rate, extra):
    r = finish(bench(name, ["--mode", "steady", "--rate", str(rate), "--seconds", str(a.seconds), "--calls", str(a.calls), *extra], first=True),
               name, a.seconds + 900)
    rows = ledger(name)
    offered, started = pickups(rows)
    return r, rows, offered, started

def mixed():
    r, rows, offered, started = open_loop("worker", a.rate, ["--job-ms", "0", "--slow-every", "10", "--slow-ms", "500"])
    slow = {i for k, i, _ in rows if k == "s"} & offered.keys()
    short = waits(offered, started, offered.keys() - slow)
    long_ = waits(offered, started, slow)
    misses = sum(1 for x in short + long_ if x == math.inf)
    o, unfinished = outcome(r)
    return {"pass": bool(slow) and bool(short) and misses == 0 and unfinished is not None, "storeUnfinished": unfinished, "rate": a.rate, "seconds": a.seconds, "accepted": len(offered),
            "slowAccepted": len(slow), "started": len(started), "misses": misses, "shortPickupMs": summary(short), "slowPickupMs": summary(long_),
            "shortPickupP99Ms": summary(short)["p99"], "failedDispatch": (r or {}).get("failedDispatch")}

def steady():
    out = []
    for rate in (float(x) for x in a.rates.split(",")):
        r, rows, offered, started = open_loop(f"rate{rate:g}", rate, ["--job-ms", str(a.job_ms or 0)])
        deadline = marker(rows, "d")  # the benchmark's own wall-clock offer deadline
        first_finish = {}
        for k, i, ms in rows:
            if k == "f" and i in offered: first_finish.setdefault(i, ms)
        in_window = None if deadline is None else sum(1 for ms in first_finish.values() if ms <= deadline)
        out.append({"rate": rate, "storeUnfinished": outcome(r)[1], "offered": (r or {}).get("offered"), "accepted": len(offered), "finishedInWindow": in_window,
                    "finishedInWindowShare": round(in_window / len(offered), 4) if offered and in_window is not None else None,
                    "pickupMs": summary(waits(offered, started)), "failedDispatch": (r or {}).get("failedDispatch")})
    return {"pass": all((x["finishedInWindowShare"] or 0) >= 0.95 and x["storeUnfinished"] is not None for x in out), "seconds": a.seconds, "rates": out}

# The bench stores are shared and every first process flushes or recreates its store: hold the same lock as stage2.py for the whole check,
# and reap every child before releasing it, whatever happened.
with open("/tmp/runwick-bench.lock", "a") as lock:
    fcntl.flock(lock, fcntl.LOCK_EX)
    try:
        row = {"check": a.check, "store": a.store, "label": LABEL, "runId": RUN_ID, "settings": SETTINGS, "slots": a.slots, "passthrough": passthrough,
               "directory": WORK, **{"kill-worker": kill_worker, "cancel": cancel, "two-workers": two_workers, "mixed": mixed, "steady": steady}[a.check]()}
    finally:
        for child in CHILDREN:
            if child.poll() is None: child.kill()
            child.wait()
row["failedChildren"] = FAILED
row["pass"] = bool(row["pass"]) and not FAILED
path = f"{a.out}/safety-{a.check}-{a.store}-{LABEL}-{RUN_ID}.json"
json.dump(row, open(path, "w"), indent=1)

# Short table: every row of this check and store in DIR, oldest first.
KEYS = {"kill-worker": ["accepted", "confirmedBeforeKill", "duplicateHandlerCalls", "unexplainedDuplicates", "storeUnexplainedDuplicates", "duplicatesWithoutSnapshotHistory", "lostJobs"],
        "cancel": ["targeted", "accepted", "waitingLocallyAccepted", "runningTokensFired", "startedAfterCancelRequested", "succeededAfterCancel", "runningAckToTokenMs"],
        "two-workers": ["pickups", "shareInWindow", "maxGapBetweenPickupsMs", "starved", "inconclusive"],
        "mixed": ["accepted", "slowAccepted", "misses", "shortPickupP99Ms"],
        "steady": ["rates"]}[a.check]
def cell(k, v):
    if k == "rates" and v: return "; ".join(f"{x['rate']:g}/s acc {x['accepted']} win {x['finishedInWindow']} p50 {x['pickupMs']['p50']} p99 {x['pickupMs']['p99']}" for x in v)
    if k == "runningAckToTokenMs" and v: return f"p50 {v.get('p50')} p99 {v.get('p99')}"
    return json.dumps(v)
print(f"{'label':<24} {'pass':<5} " + " ".join(f"{k:<22}" for k in KEYS))
for f in sorted(glob.glob(f"{a.out}/safety-{a.check}-{a.store}-*.json"), key=os.path.getmtime):
    j = json.load(open(f))
    extra = "  " + "; ".join(filter(None, [j.get("error"), *j.get("failedChildren", [])]))
    print(f"{j['label'][:24]:<24} {str(j['pass']):<5} " + " ".join(f"{cell(k, j.get(k)):<22}" for k in KEYS) + extra.rstrip())
sys.exit(0 if row["pass"] else 1)
