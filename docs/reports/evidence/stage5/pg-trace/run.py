#!/usr/bin/env python3
"""P2 drain tracer.

Two processes against one private PostgreSQL 18 database:
  1. `bench --mode bulk` seeds the backlog and exits (all its statistics flush at exit).
  2. Counters are reset, the WAL LSN is noted, and `bench --mode work --db-reuse` drains
     the seeded backlog with the public worker.
Collect pg_stat_statements, pg_stat_user_functions, pg_stat_user_tables, pg_stat_wal,
pg_stat_io and pg_stat_activity wait samples over the drain only.
"""
import argparse, json, os, re, signal, subprocess, sys, time

DLL = os.environ.get("DLL", "/root/work/Spindle-s4review/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll")
PORT = int(os.environ.get("PGPORT", "32789"))  # a private PostgreSQL 18 with pg_stat_statements preloaded (start-trace-pg.sh)
ENV = dict(os.environ, PGPASSWORD="pg", DOTNET_gcServer="1", DOTNET_NOLOGO="1")
DB = None
FIXTURES = ("control", "f1", "f2", "f3", "f4")
TEMPLATE = "tmpl_retained_200k"

AP = argparse.ArgumentParser()
AP.add_argument("--arm", required=True)
AP.add_argument("--round", type=int, required=True)
AP.add_argument("--n", type=int, default=20000)
AP.add_argument("--fixture", choices=FIXTURES, default="control", help="Stage 5 discovery fixture; f3/f4 clone the 200k-finished template (make-template)")
AP.add_argument("--make-template", action="store_true", help="build the 200,000-finished-job template database and exit")
AP.add_argument("--slots", type=int, default=16)
AP.add_argument("--claim-ahead", type=int, default=0)
AP.add_argument("--claims-in-flight", type=int, default=1)
AP.add_argument("--no-usage", action="store_true")
AP.add_argument("--outdir", required=True)
AP.add_argument("--sample-ms", type=int, default=50)
AP.add_argument("--checkpoint", action="store_true", help="CHECKPOINT after seed, before the drain (FPI diagnostic)")
AP.add_argument("--min-load", type=float, default=4.0)
A = AP.parse_args()
DB = "bench_runwick_p2"
os.makedirs(A.outdir, exist_ok=True)


def psql(sql, db="postgres", timeout=120):
    r = subprocess.run(["psql", "-X", "-q", "-A", "-t", "-v", "ON_ERROR_STOP=1",
                        "-h", "127.0.0.1", "-p", str(PORT), "-U", "postgres", "-d", db, "-c", sql],
                       env=ENV, capture_output=True, text=True, timeout=timeout)
    if r.returncode != 0:
        raise RuntimeError(f"psql failed ({db}): {r.stderr}\nSQL: {sql[:400]}")
    return r.stdout.strip()


def psql_json(inner, db="postgres"):
    return json.loads(psql("SELECT coalesce(json_agg(t), '[]'::json) FROM (" + inner + ") t", db))


def wait_load(limit_s=2400):
    start = time.time()
    while True:
        l1 = float(open("/proc/loadavg").read().split()[0])
        if l1 <= A.min_load:
            return l1, False
        if time.time() - start > limit_s:
            return l1, True
        time.sleep(10)


def snapshot():
    s = {"taken_at": time.time(), "lsn": psql("SELECT pg_current_wal_lsn()::text")}
    s["wal"] = psql_json("SELECT wal_records, wal_fpi, wal_bytes::text AS wal_bytes, wal_buffers_full FROM pg_stat_wal")[0]
    s["io_wal"] = psql_json("""
        SELECT backend_type, coalesce(sum(writes),0) AS writes, coalesce(sum(write_bytes),0) AS write_bytes,
               coalesce(sum(write_time),0) AS write_time, coalesce(sum(fsyncs),0) AS fsyncs,
               coalesce(sum(fsync_time),0) AS fsync_time
        FROM pg_stat_io WHERE object = 'wal' GROUP BY backend_type ORDER BY backend_type""")
    s["db"] = psql_json(f"""
        SELECT xact_commit, xact_rollback, blks_read, blks_hit, tup_returned, tup_fetched,
               tup_inserted, tup_updated, tup_deleted, deadlocks, temp_files, temp_bytes,
               blk_read_time, blk_write_time, session_time, active_time, idle_in_transaction_time,
               sessions, sessions_abandoned, sessions_fatal, sessions_killed
        FROM pg_stat_database WHERE datname = '{DB}'""")
    return s


def collect():
    out = {"taken_at": time.time(), "lsn": psql("SELECT pg_current_wal_lsn()::text")}
    out["wal"] = psql_json("SELECT wal_records, wal_fpi, wal_bytes::text AS wal_bytes, wal_buffers_full FROM pg_stat_wal")[0]
    out["io_wal"] = psql_json("""
        SELECT backend_type, coalesce(sum(writes),0) AS writes, coalesce(sum(write_bytes),0) AS write_bytes,
               coalesce(sum(write_time),0) AS write_time, coalesce(sum(fsyncs),0) AS fsyncs,
               coalesce(sum(fsync_time),0) AS fsync_time
        FROM pg_stat_io WHERE object = 'wal' GROUP BY backend_type ORDER BY backend_type""")
    out["db"] = psql_json(f"""
        SELECT xact_commit, xact_rollback, blks_read, blks_hit, tup_returned, tup_fetched,
               tup_inserted, tup_updated, tup_deleted, deadlocks, temp_files, temp_bytes,
               blk_read_time, blk_write_time, session_time, active_time, idle_in_transaction_time,
               sessions, sessions_abandoned, sessions_fatal, sessions_killed
        FROM pg_stat_database WHERE datname = '{DB}'""")
    # pg_stat_statements lives in postgres; its rows are cluster-wide, filtered by this DB's oid.
    out["statements"] = psql_json(f"""
        SELECT userid, dbid, toplevel, queryid, query, calls, rows, total_exec_time,
               total_plan_time, plans, min_exec_time, max_exec_time, shared_blks_hit, shared_blks_read,
               shared_blks_dirtied, shared_blks_written, temp_blks_read, temp_blks_written,
               wal_records, wal_fpi, wal_bytes::text AS wal_bytes, wal_buffers_full
        FROM pg_stat_statements
        WHERE dbid = (SELECT oid FROM pg_database WHERE datname = '{DB}')
        ORDER BY total_exec_time DESC""")
    out["functions"] = psql_json("""
        SELECT schemaname, funcname, calls, total_time, self_time
        FROM pg_stat_user_functions WHERE calls > 0 ORDER BY self_time DESC""", DB)
    out["tables"] = psql_json("""
        SELECT schemaname, relname, n_tup_ins, n_tup_upd, n_tup_hot_upd, n_tup_newpage_upd,
               n_tup_del, n_live_tup, n_dead_tup
        FROM pg_stat_user_tables ORDER BY relname""", DB)
    out["attempts"] = psql_json("""
        SELECT count(*) AS rows, count(*) FILTER (WHERE finished_at IS NOT NULL) AS closed,
               count(*) FILTER (WHERE usage IS NOT NULL) AS with_usage
        FROM runwick.job_attempts""", DB)[0]
    out["receipts"] = psql_json("""
        SELECT retention_class, count(*) AS rows, count(*) FILTER (WHERE status IS NOT NULL) AS decided
        FROM runwick.storage_commands GROUP BY retention_class ORDER BY retention_class""", DB)
    out["jobs_by_state"] = psql_json("SELECT state, count(*) AS n FROM runwick.jobs GROUP BY state ORDER BY state", DB)
    return out


def ledger_stats(path):
    inv, fin, starts, finishes = {}, {}, [], []
    if not os.path.exists(path):
        return None
    for line in open(path):
        p = line.split()
        if len(p) != 3:
            continue
        k, jid, ms = p[0], p[1], int(p[2])
        if k == "i":
            inv[jid] = ms
            starts.append(ms)
        elif k == "f":
            fin[jid] = ms
            finishes.append(ms)
    lat = sorted(fin[j] - inv[j] for j in inv if j in fin)
    def q(p):
        return lat[min(len(lat) - 1, int(p * len(lat)))] if lat else None
    return {"jobs": len(lat), "startMs": min(starts) if starts else None, "endMs": max(finishes) if finishes else None,
            "firstHandlerToLastFinishSeconds": (max(finishes) - min(starts)) / 1000 if lat else None,
            "returnToConfirmMs": {"p50": q(.5), "p95": q(.95), "p99": q(.99), "max": lat[-1] if lat else None},
            "duplicateHandlerStarts": len(starts) - len(inv), "duplicateFinishes": len(finishes) - len(fin)}


def delta_io(a, b):
    return {row_b["backend_type"]: {k: float(row_b[k]) - float(row_a[k]) for k in
                                    ("writes", "write_bytes", "write_time", "fsyncs", "fsync_time")}
            for row_a in a for row_b in b if row_a["backend_type"] == row_b["backend_type"]}


def main():
    tag = f"{A.arm}-r{A.round}"
    log_dir = A.outdir
    seed_json = os.path.join(log_dir, f"{tag}-seed.json")
    drain_json = os.path.join(log_dir, f"{tag}-drain.json")
    ledger = os.path.join(log_dir, f"{tag}-ledger.txt")
    wait_path = os.path.join(log_dir, f"{tag}-waits.tsv")
    sampler_sql = os.path.join(log_dir, "sampler.sql")
    if os.path.exists(ledger):
        os.unlink(ledger)
    with open(sampler_sql, "w") as f:
        f.write(f"""
SELECT (extract(epoch FROM clock_timestamp())*1000)::bigint AS ms, a.pid, coalesce(a.application_name,''),
       coalesce(a.wait_event_type,''), coalesce(a.wait_event,''),
       replace(replace(left(a.query, 200), E'\\n', ' '), E'\\t', ' ')
FROM pg_stat_activity AS a
WHERE a.datname = '{DB}' AND a.pid <> pg_backend_pid()
ORDER BY a.pid;
\\watch {A.sample_ms / 1000.0}
""")

    conn = f"Host=127.0.0.1;Port={PORT};Username=postgres;Password=pg;Database=postgres"
    if A.make_template:
        for step in (["--mode", "bulk", "--n", "200000"], ["--mode", "work", "--db-reuse", "--n", "200000", "--slots", "64", "--seconds", "1800"]):
            subprocess.run(["dotnet", DLL, "bench", *step, "--calls", "4", "--store", "postgres", "--conn", conn, "--db", TEMPLATE,
                            "--claim-ahead", "32", "--claims-in-flight", "2"], env=ENV, check=True, stdout=subprocess.DEVNULL)
        psql(f"SELECT count(*) FROM runwick.jobs WHERE state = 'succeeded'", TEMPLATE)
        return 0
    if A.fixture in ("f3", "f4"):
        psql(f"DROP DATABASE IF EXISTS {DB} WITH (FORCE)")
        psql(f"CREATE DATABASE {DB} TEMPLATE {TEMPLATE}")
    load1, gated = wait_load()
    seed_cmd = ["dotnet", DLL, "bench", "--mode", "bulk", "--n", str(A.n), "--calls", "4",
                "--batch-items", "100", "--producer-calls", "8", "--payload", "1024",
                "--store", "postgres", "--conn", conn, "--db", DB, "--out", seed_json]
    if A.fixture in ("f1", "f2"):
        seed_cmd += ["--fixture", A.fixture]
    if A.fixture in ("f3", "f4"):
        seed_cmd += ["--db-reuse"]
    record = {"arm": A.arm, "round": A.round, "n": A.n, "slots": A.slots,
              "claimAhead": A.claim_ahead, "claimsInFlight": A.claims_in_flight,
              "usage": not A.no_usage, "hostLoad1mBefore": load1, "idleGateTimedOut": gated,
              "seedCmd": seed_cmd, "sampleMs": A.sample_ms}

    t0 = time.time()
    with open(os.path.join(log_dir, f"{tag}-seed.log"), "w") as lf:
        r = subprocess.run(seed_cmd, env=ENV, stdout=lf, stderr=subprocess.STDOUT, text=True)
    record["seedReturncode"] = r.returncode
    record["seedWallSeconds"] = time.time() - t0
    if r.returncode != 0:
        record["seedFailed"] = True
        json.dump(record, open(os.path.join(log_dir, f"{tag}-raw.json"), "w"), indent=1)
        print(json.dumps({"tag": tag, "seedRc": r.returncode}, indent=1))
        return 1
    seed = json.load(open(seed_json))
    record["seed"] = {k: seed.get(k) for k in ("jobs", "calls", "failedDispatch", "insertsPerSec")}

    # The seed process has exited, so every pending per-backend counter has been flushed.
    if A.checkpoint:
        psql("CHECKPOINT")
    psql("SELECT pg_stat_statements_reset()")
    psql("SELECT pg_stat_reset()", DB)
    dirty = psql("SELECT coalesce(sum(n_tup_ins + n_tup_upd + n_tup_del), 0) FROM pg_stat_user_tables", DB)
    record["dirtyTableCountersAfterReset"] = int(dirty)
    record["baseline"] = snapshot()

    drain_cmd = ["dotnet", DLL, "bench", "--mode", "work", "--db-reuse", "--n", str(A.n),
                 "--slots", str(A.slots), "--seconds", "900", "--lease-seconds", "300",
                 "--trace", "--ledger", ledger,
                 "--store", "postgres", "--conn", conn, "--db", DB, "--out", drain_json]
    killer = None
    if A.fixture == "f4":
        # Management load, cleanup, and a second worker that is killed mid-drain so its leases are reclaimed.
        drain_cmd += ["--store-viewers", "2", "--retention-hours", "1", "--until-store-drained"]
    if A.claim_ahead:
        drain_cmd += ["--claim-ahead", str(A.claim_ahead)]
    if A.claims_in_flight and A.claims_in_flight != 1:
        drain_cmd += ["--claims-in-flight", str(A.claims_in_flight)]
    if A.no_usage:
        drain_cmd += ["--no-usage"]
    record["drainCmd"] = drain_cmd

    sampler = subprocess.Popen(["psql", "-X", "-q", "-A", "-t", "-F", "\t", "-v", "ON_ERROR_STOP=1",
                                "-h", "127.0.0.1", "-p", str(PORT), "-U", "postgres", "-d", "postgres",
                                "-f", sampler_sql],
                               env=ENV, stdout=open(wait_path, "w"), stderr=subprocess.STDOUT)
    record["drainStartedEpochMs"] = int(time.time() * 1000)
    t1 = time.time()
    with open(os.path.join(log_dir, f"{tag}-drain.log"), "w") as lf:
        main_proc = subprocess.Popen(drain_cmd, env=ENV, stdout=lf, stderr=subprocess.STDOUT, text=True)
        if A.fixture == "f4":
            second_cmd = ["dotnet", DLL, "bench", "--mode", "work", "--db-reuse", "--n", "1000000", "--slots", "8", "--seconds", "900",
                          "--store", "postgres", "--conn", conn, "--db", DB, "--out", os.path.join(log_dir, f"{tag}-second.json")]
            time.sleep(3)
            second = subprocess.Popen(second_cmd, env=ENV, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            time.sleep(8)
            second.kill()  # SIGKILL: its leases must be reclaimed by the main worker
            record["secondWorkerKilledAfterSeconds"] = 11
        class _R: pass
        r = _R(); r.returncode = main_proc.wait()
    record["drainEndedEpochMs"] = int(time.time() * 1000)
    record["drainReturncode"] = r.returncode
    record["drainWallSeconds"] = time.time() - t1
    time.sleep(0.2)
    sampler.terminate()
    try:
        sampler.wait(timeout=10)
    except subprocess.TimeoutExpired:
        sampler.kill()

    record["final"] = collect()
    b, f = record["baseline"], record["final"]
    record["delta"] = {
        "wal": {k: float(f["wal"][k]) - float(b["wal"][k]) for k in ("wal_records", "wal_fpi", "wal_bytes", "wal_buffers_full")},
        "io_wal": delta_io(b["io_wal"], f["io_wal"]),
        "db": {k: float(f["db"][0][k]) - float(b["db"][0][k]) for k in b["db"][0]},
        "lsnStart": b["lsn"], "lsnEnd": f["lsn"],
    }
    try:
        record["delta"]["lsnBytes"] = int(psql(f"SELECT pg_wal_lsn_diff('{f['lsn']}', '{b['lsn']}')"))
    except Exception:
        pass
    try:
        record["drain"] = json.load(open(drain_json))
    except Exception as e:
        record["drainReadError"] = repr(e)
    record["ledger"] = ledger_stats(ledger)

    # pg_stat_activity wait samples inside the drain process window.
    waits = {"rows": 0, "byType": {}, "lock": [], "sampleInstants": 0}
    if os.path.exists(wait_path):
        t0ms, t1ms = record["drainStartedEpochMs"], record["drainEndedEpochMs"]
        instants = set()
        for line in open(wait_path, errors="replace"):
            parts = line.rstrip("\n").split("\t")
            if len(parts) < 6:
                continue
            try:
                ms = int(parts[0])
            except ValueError:
                continue
            if not (t0ms <= ms <= t1ms):
                continue
            instants.add(parts[0])
            pid, app, typ, ev, query = parts[1], parts[2], parts[3], parts[4], parts[5]
            waits["rows"] += 1
            key = f"{typ}/{ev}" if typ or ev else "CPU"
            waits["byType"][key] = waits["byType"].get(key, 0) + 1
            if typ == "Lock":
                waits["lock"].append({"ms": ms, "pid": pid, "event": ev, "query": query})
        waits["sampleInstants"] = len(instants)
    record["waits"] = waits

    json.dump(record, open(os.path.join(log_dir, f"{tag}-raw.json"), "w"), indent=1)
    d = record.get("drain") or {}
    led = record.get("ledger") or {}
    print(json.dumps({
        "tag": tag, "seedRc": record["seedReturncode"], "drainRc": record["drainReturncode"],
        "idle": load1, "gated": gated, "dirty": record["dirtyTableCountersAfterReset"],
        "finished": d.get("finished"), "seconds": d.get("seconds"),
        "drainWall": round(record["drainWallSeconds"], 2),
        "firstToLast": led.get("firstHandlerToLastFinishSeconds"),
        "jobsPerClaim": round(A.n / max(1, sum(1 for s in record["final"]["statements"] if s["query"].startswith("SELECT * FROM runwick.reserve_and_begin_v3"))), 2),
        "retP99": (led.get("returnToConfirmMs") or {}).get("p99"),
        "walBytes": record["delta"]["wal"]["wal_bytes"], "walFpi": record["delta"]["wal"]["wal_fpi"],
        "walPerJob": round(record["delta"]["wal"]["wal_bytes"] / A.n, 1),
        "lockSamples": len(waits["lock"]), "waitRows": waits["rows"],
    }, indent=1))
    return 0 if record["drainReturncode"] == 0 else 1


if __name__ == "__main__":
    sys.exit(main())
