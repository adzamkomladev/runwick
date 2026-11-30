#!/usr/bin/env python3
"""Shared helpers for the Stage 4 long runs: load gate, one bench process at a time, logs and JSON."""
import json, os, re, subprocess, sys, time

ROOT = "/root/work/Spindle-stage4-long"
OLD = "/root/work/Spindle-stage4-old"
DLL = os.path.join(ROOT, "tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll")
OLD_DLL = os.path.join(OLD, "tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll")
SCRATCH = "/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/long"
RUNS = os.path.join(SCRATCH, "runs")
WORK = "/tmp/runwick-long-work"
REDIS = "127.0.0.1:56392"
PG_CONTAINER = "bench-pg"

os.makedirs(RUNS, exist_ok=True)
os.makedirs(WORK, exist_ok=True)

ENV = dict(os.environ, DOTNET_gcServer="1", DOTNET_NOLOGO="1",
           PATH=os.path.expanduser("~/.dotnet") + ":" + os.environ["PATH"],
           DOTNET_ROOT=os.path.expanduser("~/.dotnet"))

def now():
    return time.strftime("%Y-%m-%dT%H:%M:%S")

def load():
    parts = open("/proc/loadavg").read().split()
    return float(parts[0]), float(parts[1]), float(parts[2])

def log(msg):
    print(f"{now()} {msg}", flush=True)

def gate():
    """Wait until 1-min <= 4 and 5-min <= 5; poll every 30 s."""
    waited = 0
    while True:
        one, five, fifteen = load()
        if one <= 4.0 and five <= 5.0:
            return {"one": one, "five": five, "fifteen": fifteen, "waitedSeconds": waited}
        log(f"load gate: {one:.2f}/{five:.2f}/{fifteen:.2f} (need <=4 / <=5), waiting 30s")
        time.sleep(30)
        waited += 30

def sh(cmd, timeout=120):
    r = subprocess.run(cmd, capture_output=True, text=True, timeout=timeout)
    if r.returncode != 0:
        raise RuntimeError(f"{cmd} failed ({r.returncode}): {r.stdout}\n{r.stderr}")
    return r.stdout.strip()

def pg(sql, db="postgres"):
    return sh(["docker", "exec", PG_CONTAINER, "psql", "-U", "postgres", "-d", db,
               "-v", "ON_ERROR_STOP=1", "-At", "-c", sql])

def run(name, args, part="part1", dll=DLL, timeout=7200, check=True, force=False):
    """Run one bench process. Gated before starting. Writes <name>.json and <name>.log."""
    outdir = os.path.join(RUNS, part)
    os.makedirs(outdir, exist_ok=True)
    out = os.path.join(outdir, name + ".json")
    logf = os.path.join(outdir, name + ".log")
    if os.path.exists(out) and not force:
        try:
            prior = json.load(open(out))
            if prior.get("_returncode") == 0 and not prior.get("_incomplete"):
                log(f"skip {name} (already complete)")
                return prior
        except Exception:
            pass
    g = gate()
    started = time.time()
    cmd = ["dotnet", dll, "bench", *args, "--out", out]
    log(f"start {name}: load {g['one']:.2f}/{g['five']:.2f}/{g['fifteen']:.2f} "
        f"(gate waited {g['waitedSeconds']}s) :: {' '.join(cmd)}")
    r = subprocess.run(cmd, env=ENV, capture_output=True, text=True, timeout=timeout)
    open(logf, "w").write(r.stdout + ("\n--- stderr ---\n" + r.stderr if r.stderr else ""))
    wall = round(time.time() - started, 1)
    if os.path.exists(out):
        try:
            j = json.load(open(out))
        except Exception as e:
            j = {"_parseError": str(e)}
    else:
        j = {}
    j["_name"] = name
    j["_returncode"] = r.returncode
    j["_wallSeconds"] = wall
    j["_loadBefore"] = g
    one, five, fifteen = load()
    j["_loadAfter"] = {"one": one, "five": five, "fifteen": fifteen}
    if r.returncode != 0:
        j["_stderr"] = r.stderr[-4000:]
    json.dump(j, open(out, "w"), indent=1)
    log(f"done {name}: rc={r.returncode} wall={wall}s loadAfter={one:.2f}/{five:.2f}/{fifteen:.2f}")
    if check and r.returncode != 0:
        raise RuntimeError(f"{name} failed rc={r.returncode}; see {logf}")
    return j

def valid_drain(j, expect=20000):
    return (isinstance(j, dict) and j.get("_returncode") == 0
            and j.get("mode") == "drain"
            and j.get("accepted") == expect and j.get("finished") == expect
            and j.get("drained") is True)

def drain_metrics(j):
    tr = j.get("trace") or {}
    pickup = j.get("pickupMs") or {}
    wait = pickup.get("p99")
    if wait is None:
        wait = (tr.get("stage:due->handlerInvoked") or {}).get("p99Ms")
    h2c = (tr.get("stage:handlerInvoked->finished") or {}).get("p99Ms")
    chk = j.get("check") or {}
    return {
        "jobsPerSec": j.get("completionsPerSec"),
        "drainSeconds": j.get("drainSeconds"),
        "accepted": j.get("accepted"),
        "confirmed": j.get("finished"),
        "duplicatesJobsRunMinusAccepted": chk.get("jobsRunMinusAccepted"),
        "finishReplayed": j.get("finishReplayed"),
        "waitP99Ms": wait,
        "handlerToConfirmedP99Ms": h2c,
        "loadBefore": j.get("_loadBefore"),
    }

def summarize(values):
    values = [v for v in values if v is not None]
    if not values:
        return None
    values = sorted(values)
    mean = sum(values) / len(values)
    med = values[len(values) // 2] if len(values) % 2 else (values[len(values)//2 - 1] + values[len(values)//2]) / 2
    return {"n": len(values), "mean": round(mean, 2), "median": round(med, 2),
            "min": round(values[0], 2), "max": round(values[-1], 2)}

def store_reset_redis():
    # Fresh logical store per run is done by bench itself (FLUSHALL) unless --redis-reuse.
    pass
