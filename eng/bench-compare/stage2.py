#!/usr/bin/env python3
"""Stage 2 driver (docs/plans/queue-throughput-engineering-plan.md): runs the `stage2` modes of Runwick.Workloads on this machine, one run at a time,
logging CPU idle before each run, arms in alternating order, one fresh store per run.

  stage2.py dispatch --store redis|postgres|sqlite --out DIR [--rounds 5]
  stage2.py concurrent --store ... --out DIR [--rounds 5]
  stage2.py worker   --store ... --slots 16 --out DIR [--rounds 5] [--n 20000]
  stage2.py concurrent --store postgres --out DIR --store-tmpfs --fast-path pg-no-group --producer-calls 8
  stage2.py dispatch --store sqlite --out DIR --store-tmpfs --fast-path off
  stage2.py worker --store redis --slots 16 --out DIR --fast-path ca16 --claim-ahead 16 --claims-in-flight 2 [--buffered-finish] [--finish-cap 64]
    (Stage 4 worker A/B: public worker, control "off" with default settings vs the candidate with the given settings; rows are stage4-*.json)
  stage2.py worker --store postgres --slots 16 --out DIR --fast-path pg-usage-at-close --claim-ahead 16 --claims-in-flight 2
    (a PostgreSQL switch on top of a profile: both arms get the knobs, only the switch differs)

Stores are the throwaway containers bench-pg (55499) and bench-redis (56392), started like eng/bench-compare/ci/run.py reset_store; --tmpfs puts their data
and the SQLite file in memory. Nothing here talks to GitHub.
"""
import argparse, fcntl, json, os, re, subprocess, sys, time, uuid

p = argparse.ArgumentParser()
p.add_argument("part"); p.add_argument("--store", required=True); p.add_argument("--out", required=True)
p.add_argument("--fast-path", help="run a Stage 3 A/B against off; pass off for a control-only run")
p.add_argument("--callers", default=None); p.add_argument("--producer-calls", type=int)
p.add_argument("--batch", type=int, default=100); p.add_argument("--batch-n", type=int)
p.add_argument("--renew-every-ms", type=int, default=0)
p.add_argument("--payload", type=int, default=1024); p.add_argument("--mixed-payload", action="store_true", help="make every fifth bulk job 64 KiB")
p.add_argument("--workloads-dll", help="use a prebuilt workload binary for every arm")
p.add_argument("--rounds", type=int, default=5); p.add_argument("--slots", type=int, default=16); p.add_argument("--n", type=int, default=None)
p.add_argument("--claim-ahead", type=int); p.add_argument("--claims-in-flight", type=int)
p.add_argument("--buffered-finish", action="store_true"); p.add_argument("--finish-cap", type=int)
p.add_argument("--tmpfs", "--store-tmpfs", action="store_true"); p.add_argument("--variants", default="claim-ahead,claims-in-flight,flush")
a = p.parse_args()
DLL = a.workloads_dll or os.path.join(os.path.dirname(__file__), "../../tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll")
ENV = dict(os.environ, DOTNET_gcServer="1", DOTNET_NOLOGO="1", PATH=os.path.expanduser("~/.dotnet") + ":" + os.environ["PATH"], DOTNET_ROOT=os.path.expanduser("~/.dotnet"))
if a.tmpfs: os.makedirs("/dev/shm/s2", exist_ok=True); ENV["TMPDIR"] = "/dev/shm/s2"
os.makedirs(a.out, exist_ok=True)
CONTAINER = {"redis": "bench-redis", "postgres": "bench-pg"}.get(a.store)

def idle():
    out = subprocess.run(["vmstat", "3", "2"], capture_output=True, text=True).stdout.strip().splitlines()[-1].split()
    return int(out[14])

def wait_idle(limit=1500):
    """The machine is shared (other sessions compile and test here). Wait for CPU idle >= 80% before each run; give up after `limit` seconds and flag it."""
    start = time.time()
    while True:
        i = idle()
        if i >= 80: return i, False
        if time.time() - start > limit: return i, True
        time.sleep(15)

def run(name, args):
    path = f"{a.out}/{name}.json"
    if a.fast_path is None and os.path.exists(path):  # a finished run is kept, so re-running the script only fills the gaps
        j = json.load(open(path))
        if j.get("returncode") == 0 and j.get("confirmed", j.get("jobs")) == j.get("jobs"): return j
    i, gated_out = wait_idle()
    if gated_out and a.fast_path is not None:
        print(f"{name}: CPU idle gate timed out at {i}%", flush=True)
        return None
    t = time.time()
    cmd = ["dotnet", DLL, "stage2", *args, "--store", a.store, "--out", path] + (["--container", CONTAINER] if CONTAINER else [])
    if os.path.exists(path): os.unlink(path)
    r = subprocess.run(cmd, env=ENV, capture_output=True, text=True)
    open(f"{a.out}/{name}.log", "w").write(r.stdout + r.stderr)
    print(f"{time.strftime('%H:%M:%S')} {name} idle={i}%{' (GATE TIMED OUT)' if gated_out else ''} rc={r.returncode} {time.time()-t:.0f}s", flush=True)
    if os.path.exists(path):
        j = json.load(open(path)); j["cpuIdlePctBefore"] = i; j["idleGateTimedOut"] = gated_out; j["returncode"] = r.returncode
        if a.fast_path is not None: j["storage"] = "tmpfs" if a.tmpfs else "disk"
        json.dump(j, open(path, "w"), indent=1)
    return json.load(open(path)) if os.path.exists(path) else None

PG_SWITCHES = ("pg-usage-at-close",)  # PostgreSQL switch arms: worker knobs go to both arms, so the arms differ only by the switch
CANDIDATE = [x for opt, v in (("claim-ahead", a.claim_ahead), ("claims-in-flight", a.claims_in_flight), ("finish-cap", a.finish_cap)) if v is not None for x in ("--" + opt, str(v))] \
    + (["--buffered-finish"] if a.buffered_finish else [])
if CANDIDATE and (a.part != "worker" or a.fast_path in (None, "off")):
    p.error("--claim-ahead/--claims-in-flight/--buffered-finish/--finish-cap set the candidate arm of a worker --fast-path run")

if a.fast_path is not None:
    if a.part not in ("dispatch", "concurrent", "worker") or a.store not in ("postgres", "redis", "sqlite"):
        p.error("--fast-path requires dispatch, concurrent or worker and a known store")
    if not re.fullmatch(r"[a-z0-9]+(?:-[a-z0-9]+)*", a.fast_path):
        p.error("--fast-path must contain lower-case letters, digits or hyphens")
    if a.mixed_payload and a.part != "dispatch":
        p.error("--mixed-payload requires dispatch")
    if a.rounds < 1:
        p.error("--rounds must be positive")
    if CONTAINER:
        mount = "/var/lib/postgresql" if a.store == "postgres" else "/data"
        mounts = json.loads(subprocess.check_output(
            ["docker", "inspect", "-f", "{{json .HostConfig.Tmpfs}}", CONTAINER], text=True)) or {}
        if (mount in mounts) != a.tmpfs:
            p.error(f"{CONTAINER} storage does not match --store-tmpfs")
    if a.part == "worker":
        if a.fast_path in ("pg-no-group", "pg-four-slots"):
            p.error("--fast-path pg-no-group and pg-four-slots are Stage 3 dispatch arms; pick another name for a worker arm")
        if a.fast_path in ("sqlite-one-read", "sqlite-direct-run") and a.store != "sqlite":
            p.error(f"--fast-path {a.fast_path} requires --store sqlite")
        if a.fast_path in ("sqlite-one-read", "sqlite-direct-run") and CANDIDATE:  # the arms must differ only by the switches
            p.error(f"--fast-path {a.fast_path} takes no --claim-ahead/--claims-in-flight/--buffered-finish/--finish-cap")
        if a.fast_path in PG_SWITCHES and a.store != "postgres":
            p.error(f"--fast-path {a.fast_path} requires --store postgres")
        if a.finish_cap is not None and a.finish_cap > 32 and a.store == "postgres":
            p.error("PostgreSQL finish_many_v2 caps batches at 32; raising it is a SQL change")
        failed = False
        # Settings and a run id go into the names and rows, so a later sweep never overwrites or pairs with this one.
        run_id = time.strftime("%Y%m%d%H%M%S") + f"-{os.getpid()}-{uuid.uuid4().hex[:6]}"
        tag = "".join(CANDIDATE).replace("--", "-") or "-default"
        base_id = ["--run-id", run_id]
        storage = "tmpfs" if a.tmpfs else "disk"
        N = str(a.n if a.n is not None else 20000)
        base = ["--part", "worker", "--arm", "public", "--slots", str(a.slots), "--n", N, "--producer-calls", "8"]
        if a.fast_path == "pg-usage-at-close":
            base += ["--usage"]  # both arms record usage: without it the two finish paths write the same rows
        for round_number in range(1, a.rounds + 1):
            arms = ["off"] if a.fast_path == "off" else ["off", a.fast_path]
            if round_number % 2 == 0:
                arms.reverse()
            with open("/tmp/runwick-bench.lock", "a") as lock:
                fcntl.flock(lock, fcntl.LOCK_EX)
                for arm in arms:
                    name = f"stage4-{a.store}-{storage}-worker-s{a.slots}-n{N}-{run_id}-{arm}{tag if arm != 'off' or a.fast_path in PG_SWITCHES else ''}-r{round_number}"
                    result = run(name, base + base_id + ["--fast-path", arm] + (CANDIDATE if arm != "off" or a.fast_path in PG_SWITCHES else []))
                    failed |= not result or result["returncode"] != 0 or result["idleGateTimedOut"] or bool(result.get("writerCountsIncomplete"))
        summary_result = subprocess.run([sys.executable, os.path.join(os.path.dirname(__file__), "stage3-ab-summary.py"), a.out, "--run-id", run_id])
        sys.exit(int(failed or summary_result.returncode != 0))
    workloads = (a.callers or ("1,16" if a.part == "concurrent" else "1")).split(",")
    if not all(c.isdecimal() and int(c) > 0 for c in workloads):
        p.error("--callers must be a comma-separated list of positive integers")
    failed = False
    for callers in workloads:
        base = ["--part", a.part, "--callers", callers, "--batch", str(a.batch),
                "--payload", str(a.payload), "--renew-every-ms", str(a.renew_every_ms)]
        if a.mixed_payload:
            base += ["--mixed-payload"]
        options = {"producer-calls": a.producer_calls, "batch-n": a.batch_n,
                   "n": a.n}
        for option, value in options.items():
            if value is not None:
                base += ["--" + option, str(value)]
        for round_number in range(1, a.rounds + 1):
            arms = ["off"] if a.fast_path == "off" else ["off", a.fast_path]
            if round_number % 2 == 0:
                arms.reverse()
            with open("/tmp/runwick-bench.lock", "a") as lock:
                fcntl.flock(lock, fcntl.LOCK_EX)
                for arm in arms:
                    storage = "tmpfs" if a.tmpfs else "disk"
                    slots = a.producer_calls if a.producer_calls is not None else callers
                    batch = a.batch if a.part == "dispatch" else 1
                    count = a.batch_n if a.part == "dispatch" else a.n
                    payload = f"{a.payload}-65536" if a.mixed_payload else str(a.payload)
                    name = f"stage3-{a.store}-{storage}-{a.part}-c{callers}-b{batch}-s{slots}-p{payload}-renew{a.renew_every_ms}-n{count or 'default'}-{arm}-r{round_number}"
                    result = run(name, base + ["--fast-path", arm])
                    failed |= not result or result["returncode"] != 0 or result["idleGateTimedOut"]
    summary = os.path.join(os.path.dirname(__file__), "stage3-ab-summary.py")
    summary_result = subprocess.run([sys.executable, summary, a.out, "--only-stage3"])
    sys.exit(int(failed or summary_result.returncode != 0))

if a.part == "concurrent":
    run(f"concurrent-{a.store}", ["--part", "concurrent", "--rounds", str(a.rounds)])
    sys.exit()
if a.part == "dispatch":
    run(f"dispatch-{a.store}", ["--part", "dispatch", "--rounds", str(a.rounds)] + (["--trace"] if "trace" in a.out else []))
    sys.exit()

# worker: calibration run of the public worker, then matched pairs, then one-knob variants
S, N = str(a.slots), str(a.n if a.n is not None else 20000)
base = ["--part", "worker", "--slots", S, "--n", N, "--producer-calls", "8"]  # seeding uses 4 callers; two producer slots made it fail now and then
cal = run(f"w{S}-calibration-public", base + ["--arm", "public"])
if not cal: sys.exit("calibration failed")
lat = cal["storeCallLatencies"]
claim = round(lat.get("reserveAndBeginSize", {}).get("meanMs", 1)) or 1      # sizes are recorded through the latency reservoir (count, not ms)
fin = round(lat.get("finishManySize", {}).get("meanMs", 1)) or 1
buf = cal["buffered"]
print(f"observed mean claim size {claim}, mean finish size {fin}, buffered={buf}", flush=True)
matched = ["--claim-size", str(max(1, claim)), "--finish-size", str(max(1, fin)), "--buffered", str(buf).lower(), "--claims-in-flight", str(cal["claimsInFlightSetting"]), "--flush-ms", "5"]
for r in range(1, a.rounds + 1):
    for arm in (["public", "direct"] if r % 2 else ["direct", "public"]):
        run(f"w{S}-pair1-{arm}-r{r}", base + ["--arm", arm] + (matched if arm == "direct" else []))
# pair 2: one knob at a time, same slot budget and durability, 3 rounds, control = the matched arm of the same kind
rr = min(3, a.rounds)
v = a.variants.split(",")
for r in range(1, rr + 1):
    if "claim-ahead" in v: run(f"w{S}-pair2-public-claimahead{min(32, a.slots)}-r{r}", base + ["--arm", "public", "--claim-ahead", str(min(32, a.slots))])  # the option's maximum is 32
    if "claims-in-flight" in v: run(f"w{S}-pair2-public-inflight2-r{r}", base + ["--arm", "public", "--claims-in-flight", "2"])
    if "flush" in v:
        for ms in ("0", "20"):
            run(f"w{S}-pair2-direct-flush{ms}-r{r}", base + ["--arm", "direct"] + [x if x != "5" else ms for x in matched])
    if "claim-size" in v:
        for c in (max(1, claim // 2), min(32, claim * 2)):
            run(f"w{S}-pair2-direct-claim{c}-r{r}", base + ["--arm", "direct"] + [str(c) if x == str(max(1, claim)) else x for x in matched])
