#!/usr/bin/env python3
"""Stage 6 step 3: Stage 5 Redis drain tracer with F4 split into one ingredient per fixture:
f4v = viewers only, f4c = retention cleanup only, f4k = killed second worker only, f4 = all three (f3 = none), f4u = no ingredient but the --until-store-drained count probe every F4 arm also runs.
Stage 5 Redis drain tracer: one fixture, one arm, one round.
A fresh redis:8.2 container (AOF always, disk, the bench-redis settings), seeded by `bench --mode bulk`, then counters reset and
`bench --mode work` drains it. Records Redis CPU (INFO cpu), every command's calls and time (INFO commandstats, so the script
total per job is cmdstat_evalsha usec / jobs), AOF bytes written, and the harness's own result JSON.
f3/f4 start from a copy of a 200,000-finished-job data directory (--make-template builds it once)."""
import argparse, json, os, shutil, subprocess, sys, time

DLL = os.environ.get("DLL", "/root/work/Spindle-stage6/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll")
PORT = int(os.environ.get("REDIS_PORT", "56393")); NAME = "trace-redis"
TEMPLATE = os.environ.get("REDIS_TEMPLATE", "/root/work/stage5-redis-template-200k")
ENV = dict(os.environ, DOTNET_gcServer="1", DOTNET_NOLOGO="1")
ap = argparse.ArgumentParser()
ap.add_argument("--arm", required=True); ap.add_argument("--round", type=int, required=True)
ap.add_argument("--fixture", choices=["control", "f1", "f2", "f3", "f4", "f4v", "f4c", "f4k", "f4u"], default="control")
ap.add_argument("--n", type=int, default=20000); ap.add_argument("--slots", type=int, default=16)
ap.add_argument("--fast", action="store_true", help="claim ahead 32, two claims in flight, buffered finish")
ap.add_argument("--outdir", required=True); ap.add_argument("--make-template", action="store_true"); ap.add_argument("--min-load", type=float, default=4.0)
A = ap.parse_args(); os.makedirs(A.outdir, exist_ok=True)


def sh(*c, **k): return subprocess.run(list(c), capture_output=True, text=True, **k).stdout
def rcli(*c): return sh("docker", "exec", NAME, "redis-cli", *c)


def start(data=None):
    sh("docker", "rm", "-f", NAME)
    mount = ["-v", f"{data}:/data"] if data else (["--tmpfs", "/data"] if os.environ.get("REDIS_TMPFS") == "1" else [])  # REDIS_TMPFS=1: memory-backed AOF (Step 4)
    sh("docker", "run", "-d", "--name", NAME, *mount, "-p", f"127.0.0.1:{PORT}:6379", "redis:8.2-alpine", "redis-server", "--appendonly", "yes", "--appendfsync", "always",
       "--no-appendfsync-on-rewrite", "no", "--maxmemory-policy", "noeviction", "--aof-load-truncated", "no", "--save", "")
    while "PONG" not in rcli("ping"): time.sleep(1)


def info(section): return dict(l.strip().split(":", 1) for l in rcli("info", section).splitlines() if ":" in l and not l.startswith("#"))
def stats():
    cs = {}
    for k, v in info("commandstats").items():
        d = dict(p.split("=") for p in v.split(",")); cs[k.replace("cmdstat_", "")] = {"calls": int(d["calls"]), "usec": int(d["usec"])}
    c = info("cpu"); persist = info("persistence")
    return {"commandstats": cs, "cpu": {k: float(c[k]) for k in ("used_cpu_sys", "used_cpu_user")}, "aofSize": int(persist.get("aof_current_size", 0))}


def bench(*args, out):
    r = subprocess.run(["dotnet", DLL, "bench", "--store", "redis", "--redis", f"127.0.0.1:{PORT}", *args, "--out", out], env=ENV, capture_output=True, text=True)
    if r.returncode: print(r.stderr[-800:], file=sys.stderr)
    return r.returncode


def wait_load():
    t = time.time()
    while float(open("/proc/loadavg").read().split()[0]) > A.min_load and time.time() - t < 2400: time.sleep(10)
    return float(open("/proc/loadavg").read().split()[0])


if A.make_template:
    start(); o = os.path.join(A.outdir, "tmpl")
    bench("--mode", "bulk", "--n", "200000", out=o + "-bulk.json")
    bench("--mode", "work", "--n", "200000", "--slots", "64", "--seconds", "1800", "--redis-reuse", "--claim-ahead", "32", "--claims-in-flight", "2", "--buffered-finish", out=o + "-work.json")
    rcli("bgrewriteaof"); time.sleep(5); sh("docker", "stop", NAME)
    shutil.rmtree(TEMPLATE, ignore_errors=True); sh("docker", "cp", f"{NAME}:/data", TEMPLATE); sys.exit(0)

tag = f"{A.arm}-r{A.round}"; load = wait_load(); rec = {"arm": A.arm, "round": A.round, "fixture": A.fixture, "slots": A.slots, "n": A.n, "fast": A.fast, "load1Before": load}
if A.fixture.startswith(("f3", "f4")):
    work = f"/tmp/stage5-redis-data-{tag}"; shutil.rmtree(work, ignore_errors=True); shutil.copytree(TEMPLATE, work); start(work)
    seed_extra = ["--redis-reuse"]
else:
    start(); seed_extra = []
seed = ["--mode", "bulk", "--n", str(A.n), "--calls", "1"] + (["--fixture", A.fixture] if A.fixture in ("f1", "f2") else []) + seed_extra
rec["seedRc"] = bench(*seed, out=f"{A.outdir}/{tag}-seed.json")
rec["keysAfterSeed"] = int(rcli("dbsize").split()[0])
rcli("config", "resetstat"); before = stats(); t0 = time.time()
drain = ["--mode", "work", "--n", str(A.n), "--slots", str(A.slots), "--seconds", "1200", "--redis-reuse", "--trace"]
if A.fast: drain += ["--claim-ahead", "32", "--claims-in-flight", "2", "--buffered-finish"]
VIEW, CLEAN, KILL = A.fixture in ("f4", "f4v"), A.fixture in ("f4", "f4c"), A.fixture in ("f4", "f4k")
if A.fixture.startswith("f4"): drain += ["--until-store-drained"]
if VIEW: drain += ["--store-viewers", "2"]
if CLEAN: drain += ["--retention-hours", "1"]
p = subprocess.Popen(["dotnet", DLL, "bench", "--store", "redis", "--redis", f"127.0.0.1:{PORT}", *drain, "--out", f"{A.outdir}/{tag}-drain.json"], env=ENV, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
if KILL:
    time.sleep(3)
    s = subprocess.Popen(["dotnet", DLL, "bench", "--store", "redis", "--redis", f"127.0.0.1:{PORT}", "--mode", "work", "--n", "1000000", "--slots", "8", "--seconds", "900", "--redis-reuse", "--out", f"{A.outdir}/{tag}-second.json"], env=ENV, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    time.sleep(8); s.kill(); rec["secondWorkerKilledAfterSeconds"] = 11
rec["drainRc"] = p.wait(); rec["wallSeconds"] = time.time() - t0; after = stats()
rec["delta"] = {"cpuSeconds": {k: round(after["cpu"][k] - before["cpu"][k], 3) for k in after["cpu"]}, "aofBytes": after["aofSize"] - before["aofSize"],
                "commands": {k: {"calls": v["calls"] - before["commandstats"].get(k, {"calls": 0})["calls"], "usec": v["usec"] - before["commandstats"].get(k, {"usec": 0})["usec"]} for k, v in after["commandstats"].items()}}
try: rec["drain"] = json.load(open(f"{A.outdir}/{tag}-drain.json"))
except Exception as e: rec["drainReadError"] = repr(e)
json.dump(rec, open(f"{A.outdir}/{tag}-raw.json", "w"), indent=1)
d = rec.get("drain") or {}; cmd = rec["delta"]["commands"]
print(json.dumps({"tag": tag, "finished": d.get("finished"), "jobsPerSec": d.get("completionsPerSec"), "redisCpuMsPerJob": round(1000 * sum(rec["delta"]["cpuSeconds"].values()) / max(1, d.get("finished") or A.n), 3),
                  "scriptUsecPerJob": round(sum(v["usec"] for k, v in cmd.items() if k in ("evalsha", "eval", "fcall")) / max(1, d.get("finished") or A.n), 1)}))
if A.fixture.startswith(("f3", "f4")): shutil.rmtree(work, ignore_errors=True)
sys.exit(0 if rec["drainRc"] == 0 else 1)
