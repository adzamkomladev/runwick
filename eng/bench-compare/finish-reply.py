#!/usr/bin/env python3
"""S7 SQL-only screen. Run python3 eng/bench-compare/finish-reply.py NEW_OUTPUT_DIR.

One psql client in a private postgres:18 container. Each sample includes a
fixture lookup, v3 FinishMany, reply transfer over a Unix socket and COMMIT.
No worker, claim, client serialization or network hop. No connection overrides.
"""
import argparse
import fcntl
import hashlib
import json
import math
import os
from pathlib import Path
import re
import statistics
import subprocess
import time
from contextlib import contextmanager

HERE = Path(__file__).resolve().parent
SQL = HERE.parents[1] / "src/Runwick.Postgres/Sql"
MIGRATIONS = "\n".join(p.read_text() for p in sorted(SQL.glob("000[1-4]_*.sql")))
FIXTURE = (HERE / "finish-reply.sql").read_text()
CHECK = (HERE / "finish-reply-check.sql").read_text()
WARMUP = 25


def production(sql):
    # PgMigrator.StripHooks
    sql = re.sub(r"(?ms)^-- rw:fault-begin\s*$.*?^-- rw:fault-end\s*$", "", sql)
    return "\n".join(line for line in sql.splitlines() if not line.rstrip().endswith("-- rw:fault"))


def function(candidate):
    start = MIGRATIONS.index("CREATE FUNCTION runwick.finish_many_v2(")
    end = MIGRATIONS.index("\n$fn$;", start) + len("\n$fn$;")
    fn = MIGRATIONS[start:end].replace("CREATE FUNCTION", "CREATE OR REPLACE FUNCTION", 1)
    if candidate:
        hook = "            PERFORM runwick.rw_fault('AfterMutation', o.k, p_faults) FROM unnest(v_run) AS o(k); -- rw:fault\n"
        loop = "            FOR v_i IN 1 .. pg_catalog.cardinality(v_run) LOOP"
        if fn.count(hook) != 1 or fn.count(loop) != 1:
            raise RuntimeError("finish_many_v2 changed, review candidate")
        fn = fn.replace(hook, "").replace(loop, hook + """            IF pg_catalog.cardinality(v_run) = v_n THEN
                RETURN runwick.rw_applied_v1('Applied', NULL, v_now, pg_catalog.jsonb_build_object('items', v_run_items));
            END IF;
""" + loop)
    return fn


@contextmanager
def private_postgres():
    # No published ports, network, host mounts or shared database. Use the
    # returned container ID for every operation, including volume cleanup.
    cid = subprocess.check_output([
        "docker", "run", "-d", "--network=none", "-e", "POSTGRES_HOST_AUTH_METHOD=trust",
        "postgres:18", "-c", "listen_addresses="], text=True).strip()
    try:
        psql = ["docker", "exec", "-i", cid, "psql", "-XqAt", "-v", "ON_ERROR_STOP=1", "-U", "postgres"]

        def query(sql, db="postgres"):
            return subprocess.check_output(psql + ["-d", db], input=sql, text=True, timeout=300).strip()

        # The temporary initdb server also accepts socket connections.
        for _ in range(120):
            if subprocess.call(["docker", "exec", cid, "sh", "-c",
                                'test "$(cat /proc/1/comm)" = postgres && pg_isready -U postgres'],
                               stdout=subprocess.DEVNULL) == 0:
                break
            time.sleep(.5)
        else:
            raise RuntimeError("private postgres startup timed out")
        if not query("SHOW server_version_num;").startswith("18"):
            raise RuntimeError("requires PostgreSQL 18")
        yield query, psql, subprocess.check_output(["docker", "inspect", "-f", "{{.Image}}", cid], text=True).strip()
    finally:
        subprocess.run(["docker", "rm", "-fv", cid], check=True, stdout=subprocess.DEVNULL)


def install(query, db, size, calls, hooks=False):
    query(f"CREATE DATABASE {db};")
    migration = MIGRATIONS if hooks else production(MIGRATIONS)
    query(f"BEGIN;\n{migration}\nCOMMIT;\n\\set size {size}\n\\set calls {calls}\n" + FIXTURE, db)


def verify(query, psql):
    for arm in ("A", "B"):
        db = "check_" + arm.lower()
        install(query, db, 32, 1, hooks=True)
        # Advisory locks are database-local. Hold them on a second connection.
        with subprocess.Popen(psql + ["-d", db], stdin=subprocess.PIPE, stdout=subprocess.PIPE, text=True) as holder:
            holder.stdin.write("SELECT pg_advisory_lock(71,30001), pg_advisory_lock(71,40002), 'armed';\n")
            holder.stdin.flush()
            if holder.stdout.readline().strip() != "||armed":
                raise RuntimeError("fault connection failed")
            query(function(arm == "B") + "\n" + CHECK, db)
            print(arm, "rollback, ordered items, commit and replay passed", flush=True)


# Linux backend task CPU only. Excludes psql, background WAL writer and checkpointer.
MARK = """SELECT json_build_array(extract(epoch FROM clock_timestamp()),
    split_part(pg_read_file('/proc/self/schedstat', 0, 100, true), ' ', 1)::bigint);
"""


def measure(query, size, calls, arm):
    query("CREATE DATABASE trial TEMPLATE seeded;")
    query(production(function(arm == "B")), "trial")
    # psql timings go to stdout even when the query output goes to /dev/null.
    def stream(first, count):
        return "".join(f"SELECT (probe({i})).result;\n" for i in range(first, first + count))

    script = ("\\o /dev/null\n" + stream(1, WARMUP) + "\\o\n" + MARK +
              "\\o /dev/null\n\\timing on\n" + stream(WARMUP + 1, calls) +
              "\\timing off\n\\o\n" + MARK)
    load = os.getloadavg()
    lines = query(script, "trial").splitlines()
    start, cpu0 = json.loads(lines[0])
    stop, cpu1 = json.loads(lines[-1])
    samples = [float(line.split()[1]) for line in lines[1:-1] if line.startswith("Time: ")]
    total = size * (WARMUP + calls)
    counts = query("""SELECT (SELECT count(*) FROM runwick.jobs WHERE state = 'succeeded' AND revision = 4),
        (SELECT count(*) FROM runwick.storage_commands WHERE status = 'Applied'),
        (SELECT count(*) FROM runwick.job_attempts WHERE outcome = 'succeeded' AND usage IS NOT NULL),
        (SELECT count(*) FROM runwick.queue_events WHERE event_kind = 'attempt_finished');""", "trial")
    if len(samples) != calls or counts != "|".join([str(total)] * 4):
        raise RuntimeError(f"invalid trial: {len(samples)} samples, counts {counts}, expected {total} each")
    query("DROP DATABASE trial;")
    ordered = sorted(samples)
    return dict(arm=arm, load=load, start=start, elapsed_s=stop-start, jobs_s=size*calls/(stop-start),
                backend_cpu_us_job=None if cpu0 is None or cpu1 is None else (cpu1-cpu0)/1000/(size*calls),
                committed_with_warmup=total, samples_ms=samples,
                **{f"p{p}_ms": ordered[math.ceil(calls*p/100)-1] for p in (50, 95, 99)})


def run(args):
    out = args.output
    out.mkdir(parents=True, exist_ok=False)
    with open("/tmp/runwick-bench.lock", "a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        with private_postgres() as (query, psql, image):
            for arm in ("A", "B"):
                (out / f"{arm}.sql").write_text(production(function(arm == "B")) + "\n")
            sources = [Path(__file__), HERE / "finish-reply.sql", HERE / "finish-reply-check.sql", out / "A.sql", out / "B.sql"]
            metadata = dict(commit=subprocess.check_output(["git", "-C", HERE, "rev-parse", "HEAD"], text=True).strip(),
                            sha256={p.name: hashlib.sha256(p.read_bytes()).hexdigest() for p in sources},
                            image=image, postgres=query("SELECT version();"), warmup=WARMUP,
                            calls=args.calls, pairs=args.pairs, migration_sha256=hashlib.sha256(MIGRATIONS.encode()).hexdigest())
            (out / "environment.json").write_text(json.dumps(metadata, indent=2))
            verify(query, psql)
            (out / "checks.txt").write_text("Both arms passed AfterMutation 2 rollback, reply order, commit and replay.\n")
            if args.verify_only:
                return
            summary = {}
            for size in (1, 16, 32):
                install(query, "seeded", size, WARMUP + args.calls)
                pairs = []
                for number in range(2 * args.pairs):
                    order = "AA" if number < args.pairs else ("AB" if (number - args.pairs) % 2 == 0 else "BA")
                    results = []
                    for position, arm in enumerate(order):
                        row = measure(query, size, args.calls, arm)
                        results.append(row)
                        path = out / f"n{size}-pair{number}-{position+1}-{arm}.json"
                        path.write_text(json.dumps(row, indent=2))
                        print(path.name, round(row["jobs_s"]), "jobs/s", row["p95_ms"], "ms p95", flush=True)
                    base, other = results[::-1] if order == "BA" else results
                    ratios = {key: other[key]/base[key] for key in ("jobs_s", "backend_cpu_us_job", "p50_ms", "p95_ms", "p99_ms")
                              if base[key] and other[key] is not None}
                    pairs.append(ratios)
                query("DROP DATABASE seeded;")
                controls, screen = pairs[:args.pairs], pairs[args.pairs:]
                def medians(rows):
                    return {k: statistics.median(p[k] for p in rows)
                            for k in set.intersection(*(set(p) for p in rows))}
                summary[size] = dict(aa_second_over_first=controls, b_over_a=screen,
                                     median_control=medians(controls), median_b_over_a=medians(screen))
                (out / "summary.json").write_text(json.dumps(summary, indent=2, sort_keys=True))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    parser.add_argument("--verify-only", action="store_true")
    parser.add_argument("--pairs", type=int, default=5)
    parser.add_argument("--calls", type=int, default=300, help="timed calls per arm, excluding warmup")
    args = parser.parse_args()
    if args.calls < 1 or args.pairs < 1:
        parser.error("calls and pairs must be positive")
    run(args)
