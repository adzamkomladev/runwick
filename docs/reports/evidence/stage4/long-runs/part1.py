#!/usr/bin/env python3
"""Part 1: does 50,000 finished jobs slow a fresh 20,000-job drain?

Method: seed the 20,000-job backlog with --mode bulk, then drain it with --mode work on the same store.
Only the work process's first-claim-to-last-finish clock is timed (the harness now publishes it for work mode),
so the dispatch phase and the seed process are outside the measurement. Per store, slots 16/64 and the
default vs fast worker profile, 3 alternating rounds of empty store and 50k-retained store.
Redis is recreated fresh for every run so AOF history cannot leak from an earlier round.
"""
import json, os, sqlite3, subprocess, sys, time
sys.path.insert(0, os.path.dirname(__file__))
from lib import *  # noqa

STORES = ["redis", "postgres", "sqlite"]
SLOTS = [16, 64]
PROFILES = ["default", "fast"]
ROUNDS = 3
N_FRESH = 20000
N_RETAINED = 50000

SQLITE_FIXTURE_MARKER = os.path.join(WORK, "sqlite-fixture-current.path")
SQLITE_OLD_FIXTURE_MARKER = os.path.join(WORK, "sqlite-fixture-old.path")
PG_TEMPLATE = "bench_retained_50k"

def common(store):
    a = ["--store", store]
    if store == "redis":
        a += ["--redis", REDIS]
    return a

def fast_args(store, profile):
    if profile != "fast":
        return []
    a = ["--claim-ahead", "32", "--claims-in-flight", "2"]
    if store == "redis":
        a += ["--buffered-finish"]
    return a

def reset_redis():
    subprocess.run(["docker", "rm", "-f", "bench-redis"], capture_output=True, text=True)
    sh(["docker", "run", "-d", "--name", "bench-redis", "-p", "127.0.0.1:56392:6379",
        "redis:8.2-alpine", "redis-server", "--appendonly", "yes", "--appendfsync", "always",
        "--no-appendfsync-on-rewrite", "no", "--maxmemory-policy", "noeviction",
        "--aof-load-truncated", "no", "--save", ""])
    for _ in range(30):
        r = subprocess.run(["docker", "exec", "bench-redis", "redis-cli", "ping"],
                           capture_output=True, text=True)
        if "PONG" in r.stdout:
            return
        time.sleep(1)
    raise RuntimeError("bench-redis did not start")

def fixture_counts(path):
    con = sqlite3.connect(path)
    total, openj = con.execute(
        "select count(*), sum(case when terminal_at is null then 1 else 0 end) "
        "from runwick_jobs where application='bench' and queue='load'").fetchone()
    con.close()
    return total, openj or 0

def ensure_sqlite_fixture(dll, marker, label):
    if os.path.exists(marker):
        path = open(marker).read().strip()
        if os.path.exists(path):
            try:
                total, openj = fixture_counts(path)
                if total == N_RETAINED and openj == 0:
                    log(f"sqlite fixture {label}: {path} with {total} terminal jobs")
                    return path
            except Exception as e:
                log(f"sqlite fixture {label}: unusable ({e}); recreating")
    for suffix in ("bulk", "drain"):
        f = os.path.join(RUNS, "setup", f"fixture-{label}-{suffix}.json")
        if os.path.exists(f):
            os.unlink(f)
    dirpath = os.path.join(WORK, "sqlite-fixture-" + label)
    os.makedirs(dirpath, exist_ok=True)
    j = run(f"fixture-{label}-bulk", common("sqlite") + [
        "--mode", "bulk", "--n", str(N_RETAINED), "--sqlite-dir", dirpath, "--sqlite-keep"],
        part="setup", dll=dll, check=False)
    if j.get("_returncode") != 0 or j.get("jobs") != N_RETAINED:
        raise RuntimeError(f"fixture {label} bulk failed: jobs={j.get('jobs')}")
    db = j["sqlite"]["databasePath"]
    j2 = run(f"fixture-{label}-drain", common("sqlite") + [
        "--mode", "work", "--n", str(N_RETAINED), "--slots", "32", "--seconds", "3600",
        "--sqlite-reuse", db, "--sqlite-keep"], part="setup", dll=dll, check=False)
    if j2.get("_returncode") != 0 or j2.get("finished") != N_RETAINED:
        raise RuntimeError(f"fixture {label} drain failed: finished={j2.get('finished')}")
    con = sqlite3.connect(db)
    con.execute("PRAGMA wal_checkpoint(TRUNCATE)")
    con.close()
    total, openj = fixture_counts(db)
    if total != N_RETAINED or openj != 0:
        raise RuntimeError(f"fixture {label} bad: total={total} open={openj}")
    open(marker, "w").write(db)
    log(f"sqlite fixture {label}: {db} with {total} terminal jobs")
    return db

def ensure_pg_template():
    try:
        n = int(pg("select count(*) from runwick.jobs where application='bench' and queue='load' and state='succeeded'",
                   db=PG_TEMPLATE))
        if n == N_RETAINED:
            log(f"postgres template {PG_TEMPLATE}: ready with {n} succeeded jobs")
            return
    except Exception:
        pass
    for f in ("pg-template-bulk.json", "pg-template-drain.json"):
        p = os.path.join(RUNS, "setup", f)
        if os.path.exists(p):
            os.unlink(p)
    j = run("pg-template-bulk", common("postgres") + [
        "--mode", "bulk", "--n", str(N_RETAINED), "--db", PG_TEMPLATE], part="setup")
    if j.get("_returncode") != 0 or j.get("jobs") != N_RETAINED:
        raise RuntimeError(f"pg template bulk failed: jobs={j.get('jobs')}")
    j2 = run("pg-template-drain", common("postgres") + [
        "--mode", "work", "--n", str(N_RETAINED), "--slots", "32", "--seconds", "3600",
        "--db", PG_TEMPLATE, "--db-reuse"], part="setup")
    if j2.get("_returncode") != 0 or j2.get("finished") != N_RETAINED:
        raise RuntimeError(f"pg template drain failed: finished={j2.get('finished')}")
    n = int(pg("select count(*) from runwick.jobs where application='bench' and queue='load' and state='succeeded'",
               db=PG_TEMPLATE))
    if n != N_RETAINED:
        raise RuntimeError(f"pg template has {n} succeeded jobs")
    log(f"postgres template {PG_TEMPLATE}: seeded {n}")

def clone_pg():
    pg("select pg_terminate_backend(pid) from pg_stat_activity where datname in "
       f"('bench_runwick','{PG_TEMPLATE}') and pid <> pg_backend_pid()")
    pg("drop database if exists bench_runwick with (force)")
    pg(f"create database bench_runwick template {PG_TEMPLATE}")

def work_metrics(j, old_build=False):
    tr = j.get("trace") or {}
    pickup = j.get("pickupMs") or {}
    wait = pickup.get("p99")
    if wait is None:
        wait = (tr.get("stage:due->handlerInvoked") or {}).get("p99Ms")
    h2c = (tr.get("stage:handlerInvoked->finished") or {}).get("p99Ms")
    finished = j.get("finished")
    invocations = j.get("invocations")
    if old_build:
        # 35c8e21 does not publish a first-claim clock in work mode; use its whole work-process seconds.
        seconds = j.get("seconds")
        jps = round(finished / seconds, 1) if seconds else None
        drain_seconds = seconds
    else:
        jps = j.get("completionsPerSec")
        drain_seconds = j.get("drainSeconds")
    return {
        "jobsPerSec": jps,
        "drainSeconds": drain_seconds,
        "accepted": j.get("jobs"),
        "confirmed": finished,
        "duplicatesJobsRunMinusAccepted": (invocations - finished) if invocations is not None and finished is not None else None,
        "finishReplayed": j.get("finishReplayed"),
        "waitP99Ms": wait,
        "handlerToConfirmedP99Ms": h2c,
        "loadBefore": j.get("_loadBefore"),
    }

def timed_bulk_work(store, slots, profile, arm, rnd, dll=DLL, tag="", sqlite_fixture=None, old_build=False):
    """Seed 20k with bulk, then time work. Store is fresh for this run."""
    name = f"p1b{tag}__{store}__s{slots}__{profile}__{arm}__r{rnd}"
    prior = os.path.join(RUNS, "part1b", name + ".json")
    if os.path.exists(prior):
        try:
            j = json.load(open(prior))
            if j.get("_returncode") == 0 and j.get("mode") == "work" and j.get("finished") == N_FRESH:
                log(f"skip {name} (already complete)")
                return work_metrics(j, old_build)
        except Exception:
            pass

    dir_holder = {"dir": None}
    if store == "redis":
        reset_redis()
        if arm == "retained":
            # Seed and settle 50k first; this is the retained history.
            j = run(f"p1b-seed50-{store}-{slots}-{profile}-r{rnd}", common(store) + [
                "--mode", "bulk", "--n", str(N_RETAINED)], part="part1b", force=True)
            if j.get("_returncode") != 0 or j.get("jobs") != N_RETAINED:
                raise RuntimeError(f"{name}: 50k seed failed")
            j2 = run(f"p1b-drain50-{store}-{slots}-{profile}-r{rnd}", common(store) + [
                "--mode", "work", "--n", str(N_RETAINED), "--slots", "32", "--seconds", "3600",
                "--redis-reuse"], part="part1b", force=True)
            if j2.get("_returncode") != 0 or j2.get("finished") != N_RETAINED:
                raise RuntimeError(f"{name}: 50k drain failed")
        bulk_args = common(store) + ["--mode", "bulk", "--n", str(N_FRESH)]
        if arm == "retained":
            bulk_args += ["--redis-reuse"]
        work_args = common(store) + ["--mode", "work", "--n", str(N_FRESH), "--slots", str(slots),
                                     "--seconds", "1800", "--trace", "--redis-reuse"] + fast_args(store, profile)
    elif store == "postgres":
        if arm == "retained":
            clone_pg()
        bulk_args = common(store) + ["--mode", "bulk", "--n", str(N_FRESH)]
        work_args = common(store) + ["--mode", "work", "--n", str(N_FRESH), "--slots", str(slots),
                                     "--seconds", "1800", "--trace", "--db-reuse"] + fast_args(store, profile)
        if arm == "retained":
            bulk_args += ["--db-reuse"]
    else:
        d = os.path.join(WORK, "p1-sqlite", name)
        os.makedirs(d, exist_ok=True)
        dir_holder["dir"] = d
        bulk_args = common(store) + ["--mode", "bulk", "--n", str(N_FRESH),
                                     "--sqlite-dir", d, "--sqlite-keep"]
        if arm == "retained":
            bulk_args += ["--sqlite-seed", sqlite_fixture]
        work_args = common(store) + ["--mode", "work", "--n", str(N_FRESH), "--slots", str(slots),
                                     "--seconds", "1800", "--trace"] + fast_args(store, profile)
        work_args += ["--sqlite-reuse", "__DB__", "--sqlite-keep"]

    bj = run(name + "__bulk", bulk_args, part="part1b", dll=dll, force=True)
    if bj.get("_returncode") != 0 or bj.get("jobs") != N_FRESH:
        raise RuntimeError(f"{name}: bulk seed failed: jobs={bj.get('jobs')}")
    if store == "sqlite":
        db = bj["sqlite"]["databasePath"]
        work_args = [db if x == "__DB__" else x for x in work_args]
    j = run(name, work_args, part="part1b", dll=dll, force=True)
    if j.get("_returncode") != 0 or j.get("mode") != "work" or j.get("finished") != N_FRESH:
        raise RuntimeError(f"{name}: work failed: finished={j.get('finished')} rc={j.get('_returncode')}")
    if not old_build and not j.get("completionsPerSec"):
        raise RuntimeError(f"{name}: work result has no drain clock")
    if dir_holder["dir"]:
        subprocess.run(["rm", "-rf", dir_holder["dir"]], check=False)
    return work_metrics(j, old_build)

def cell_summary(vals):
    return {
        "jobsPerSec": summarize([v["jobsPerSec"] for v in vals]),
        "confirmed": summarize([v["confirmed"] for v in vals]),
        "duplicates": summarize([v["duplicatesJobsRunMinusAccepted"] for v in vals]),
        "finishReplayed": summarize([v["finishReplayed"] for v in vals]),
        "waitP99Ms": summarize([v["waitP99Ms"] for v in vals]),
        "handlerToConfirmedP99Ms": summarize([v["handlerToConfirmedP99Ms"] for v in vals]),
        "drainSeconds": summarize([v["drainSeconds"] for v in vals]),
    }

def main():
    sqlite_fixture = ensure_sqlite_fixture(DLL, SQLITE_FIXTURE_MARKER, "current")
    ensure_pg_template()

    results = {}
    for store in STORES:
        for slots in SLOTS:
            for profile in PROFILES:
                key = f"{store}|s{slots}|{profile}"
                results[key] = {"store": store, "slots": slots, "profile": profile, "empty": [], "retained": []}
                for rnd in range(1, ROUNDS + 1):
                    order = ["empty", "retained"] if rnd % 2 else ["retained", "empty"]
                    for arm in order:
                        results[key][arm].append(timed_bulk_work(
                            store, slots, profile, arm, rnd, sqlite_fixture=sqlite_fixture))
                for arm in ("empty", "retained"):
                    results[key][arm + "Summary"] = cell_summary(results[key][arm])
                e = results[key]["emptySummary"]["jobsPerSec"]["mean"]
                rt = results[key]["retainedSummary"]["jobsPerSec"]["mean"]
                results[key]["retainedOverEmpty"] = round(rt / e, 3) if e else None
                log(f"CELL {key}: empty {e:.1f}/s retained {rt:.1f}/s ratio {results[key]['retainedOverEmpty']}")

    # Old build: same bulk+work method, retained SQLite, 16 slots, defaults, 3 rounds.
    old_fixture = ensure_sqlite_fixture(OLD_DLL, SQLITE_OLD_FIXTURE_MARKER, "old")
    old = {"store": "sqlite", "slots": 16, "profile": "default", "build": "35c8e21", "retained": []}
    for rnd in range(1, ROUNDS + 1):
        old["retained"].append(timed_bulk_work(
            "sqlite", 16, "default", "retained", rnd, dll=OLD_DLL, tag="-old",
            sqlite_fixture=old_fixture, old_build=True))
    old["retainedSummary"] = cell_summary(old["retained"])
    results["sqlite|s16|default|old"] = old

    json.dump(results, open(os.path.join(SCRATCH, "part1_summary.json"), "w"), indent=1)
    log("wrote part1_summary.json")

if __name__ == "__main__":
    main()
