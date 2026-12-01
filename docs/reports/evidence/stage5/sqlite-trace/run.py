#!/usr/bin/env python3
"""Stage 5 SQLite drain tracer: one fixture, one arm, one round, on a disk file (/root/work/stage5-sqlite).
bulk seeds the backlog (f3/f4 start from a copy of a drained 200,000-job file), then `bench --mode work --trace
--sqlite-count-statements --sqlite-profile-statements` drains it (writer statements per job, native writer time by statement prefix)."""
import argparse, glob, json, os, shutil, subprocess, sys, time
DLL = os.environ.get("DLL", "/root/work/Spindle-s4review/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll")
BASE = "/root/work/stage5-sqlite"; TEMPLATE = BASE + "/template-200k.db"
ENV = dict(os.environ, DOTNET_gcServer="1", DOTNET_NOLOGO="1")
ap = argparse.ArgumentParser()
ap.add_argument("--arm", required=True); ap.add_argument("--round", type=int, required=True)
ap.add_argument("--fixture", choices=["control", "f1", "f2", "f3", "f4"], default="control")
ap.add_argument("--n", type=int, default=20000); ap.add_argument("--slots", type=int, default=16); ap.add_argument("--fast", action="store_true")
ap.add_argument("--outdir", required=True); ap.add_argument("--make-template", action="store_true"); ap.add_argument("--min-load", type=float, default=4.0)
A = ap.parse_args(); os.makedirs(A.outdir, exist_ok=True); os.makedirs(BASE, exist_ok=True)

def bench(*a, wait=True):
    c = ["dotnet", DLL, "bench", "--store", "sqlite", *a]
    return subprocess.run(c, env=ENV, capture_output=True, text=True) if wait else subprocess.Popen(c, env=ENV, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)

def newest(d): return max(glob.glob(d + "/bench-runwick-*/runwick.db"), key=os.path.getmtime)

if A.make_template:
    d = BASE + "/tmpl"; shutil.rmtree(d, ignore_errors=True); os.makedirs(d)
    bench("--mode", "bulk", "--n", "200000", "--sqlite-dir", d, "--sqlite-keep", "--out", A.outdir + "/tmpl-bulk.json")
    f = newest(d); r = bench("--mode", "work", "--n", "200000", "--slots", "64", "--seconds", "3600", "--sqlite-reuse", f, "--claim-ahead", "32", "--claims-in-flight", "2", "--out", A.outdir + "/tmpl-work.json")
    shutil.copy(f, TEMPLATE); shutil.rmtree(d); sys.exit(0)

t = time.time()
while float(open("/proc/loadavg").read().split()[0]) > A.min_load and time.time() - t < 2400: time.sleep(10)
tag = f"{A.arm}-r{A.round}"; d = f"{BASE}/run-{tag}"; shutil.rmtree(d, ignore_errors=True); os.makedirs(d)
rec = {"arm": A.arm, "round": A.round, "fixture": A.fixture, "slots": A.slots, "n": A.n, "fast": A.fast, "load1Before": float(open("/proc/loadavg").read().split()[0])}
seed = ["--mode", "bulk", "--n", str(A.n), "--calls", "1", "--sqlite-dir", d, "--sqlite-keep", "--out", f"{A.outdir}/{tag}-seed.json"]
if A.fixture in ("f1", "f2"): seed += ["--fixture", A.fixture]
if A.fixture in ("f3", "f4"): seed += ["--sqlite-seed", TEMPLATE]
rec["seedRc"] = bench(*seed).returncode; f = newest(d)
drain = ["--mode", "work", "--n", str(A.n), "--slots", str(A.slots), "--seconds", "1800", "--sqlite-reuse", f, "--trace", "--sqlite-count-statements", "--sqlite-profile-statements",
         "--out", f"{A.outdir}/{tag}-drain.json"]
if A.fast: drain += ["--claim-ahead", "32", "--claims-in-flight", "2"]
if A.fixture == "f4": drain += ["--store-viewers", "2", "--retention-hours", "1", "--until-store-drained"]
t0 = time.time(); p = bench(*drain, wait=False)
if A.fixture == "f4":
    time.sleep(3); s = bench("--mode", "work", "--n", "1000000", "--slots", "8", "--seconds", "900", "--sqlite-reuse", f, "--out", f"{A.outdir}/{tag}-second.json", wait=False)
    time.sleep(8); s.kill(); rec["secondWorkerKilledAfterSeconds"] = 11
rec["drainRc"] = p.wait(); rec["wallSeconds"] = time.time() - t0
rec["walBytes"] = os.path.getsize(f + "-wal") if os.path.exists(f + "-wal") else None; rec["dbBytes"] = os.path.getsize(f)
try: rec["drain"] = json.load(open(f"{A.outdir}/{tag}-drain.json"))
except Exception as e: rec["drainReadError"] = repr(e)
json.dump(rec, open(f"{A.outdir}/{tag}-raw.json", "w"), indent=1)
dr = rec.get("drain") or {}; print(json.dumps({"tag": tag, "finished": dr.get("finished"), "jobsPerSec": dr.get("completionsPerSec"), "stmtsPerJob": (dr.get("drainWriterStatements") or 0) / max(1, dr.get("finished") or 1)}))
shutil.rmtree(d, ignore_errors=True); sys.exit(0 if rec["drainRc"] == 0 else 1)
