"""Diagnostic after pg-oldest.py. Run from repository root with stdout redirected to a new JSON file.
Tests an extra generated column and index only in disposable PostgreSQL databases.
"""
import fcntl
import hashlib
import json
import os
from pathlib import Path
import runpy
import statistics
import subprocess

helpers = runpy.run_path("eng/bench-compare/finish-reply.py")
sql = helpers["SQL"]
migrations = [next(sql.glob(f"000{i}_*.sql")) for i in (1, 2, 3)]
extra = """
ALTER TABLE runwick.wf_runs ADD COLUMN eligible_at timestamptz GENERATED ALWAYS AS
  (CASE WHEN state IN ('ready','needs_attention') THEN updated_at END) STORED;
CREATE INDEX wf_runs_oldest_ix ON runwick.wf_runs (application, queue, state, eligible_at)
  WHERE state IN ('ready','needs_attention');
"""
current = """
SELECT r.queue, r.state, min(r.updated_at) FROM runwick.wf_runs AS r
WHERE r.application = 'bench' AND r.state = ANY (ARRAY['ready','running','waiting','needs_attention'])
AND r.state IN ('ready','needs_attention') GROUP BY 1, 2
"""
candidate = """
WITH RECURSIVE oldest AS (
  (SELECT queue, state, eligible_at FROM runwick.wf_runs
   WHERE application = 'bench' AND state IN ('ready','needs_attention')
   ORDER BY queue, state, eligible_at LIMIT 1)
  UNION ALL
  SELECT n.* FROM oldest o CROSS JOIN LATERAL (
     SELECT r.queue, r.state, r.eligible_at FROM runwick.wf_runs r
     WHERE r.application = 'bench' AND r.state IN ('ready','needs_attention')
       AND (r.queue,r.state) > (o.queue,o.state)
     ORDER BY r.queue, r.state, r.eligible_at LIMIT 1
  ) n
) SELECT * FROM oldest
"""
# Five queues. The other app has earlier timestamps and must contribute nothing.
seed = """
INSERT INTO runwick.wf_runs(run_id, application, name, version, queue, business_id, state, revision,
   activation_seq, input, created_at, updated_at, chain_depth, generation)
SELECT md5(i::text)::uuid, CASE WHEN i < 1 THEN 'unrelated' ELSE 'bench' END, 'sample', 1,
   'q' || (i % 5), i::text,
   CASE WHEN i <= 0 THEN 'ready' WHEN i <= 100000 THEN 'waiting' WHEN i <= 105000 THEN 'running'
        WHEN i % 2 = 0 THEN 'ready' ELSE 'needs_attention' END,
   1, 1, repeat('x', 128)::bytea, timestamp '2026-01-01', timestamp '2026-01-01' + i * interval '1 second', 0, 0
FROM generate_series({start},{end}) i;
ANALYZE runwick.wf_runs;
"""
write = """
BEGIN;
SELECT pg_current_wal_insert_lsn() AS start \\gset
UPDATE runwick.wf_runs SET revision = revision + 1, updated_at = timestamp '2026-11-01' + revision * interval '1s'
WHERE run_id IN (SELECT md5(i::text)::uuid FROM generate_series({start},{end},5) i);
SELECT json_build_array(n_tup_upd,n_tup_hot_upd,pg_wal_lsn_diff(pg_current_wal_insert_lsn(), :'start'::pg_lsn))
FROM pg_stat_xact_user_tables WHERE relname = 'wf_runs';
COMMIT;
"""


def probe(query, eligible, vacuum, after_updates=False):
    gauges = dict(before=current, same=current, after=candidate)
    expect = query(current + " ORDER BY 1, 2;", "before")
    if len(expect.splitlines()) != (10 if eligible else 0):
        raise ValueError(expect)
    for db, gauge in gauges.items():
        if query(gauge + " ORDER BY 1, 2;", db) != expect:
            raise ValueError(db)
    measurements = {}
    for label, other, count in (("control", "same", 5), ("screen", "after", 5), ("confirm", "after", 7)):
        series = {"before": [], other: []}
        for i in range(count):
            for db in (("before", other) if i % 2 == 0 else (other, "before")):
                explain = "EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON) " + gauges[db] + ";"
                plan = json.loads(query(explain, db))[0]
                root = plan["Plan"]
                series[db].append(dict(ms=plan["Execution Time"], hits=root["Shared Hit Blocks"],
                                       reads=root["Shared Read Blocks"], indexed="wf_runs_oldest_ix" in str(plan)))
        ratios = [b["ms"] / a["ms"] for a, b in zip(series["before"], series[other])]
        measurements[label] = dict(series=series, pairedMedian=statistics.median(ratios),
                                   medians={k: statistics.median(r["ms"] for r in v) for k,v in series.items()})
    return dict(waiting=100000, eligible=eligible, vacuum=vacuum, afterUpdates=after_updates,
                load=os.getloadavg(), **measurements)


with open("/tmp/runwick-bench.lock", "a") as lock:
    fcntl.flock(lock, fcntl.LOCK_EX)
    with helpers["private_postgres"]() as (query, _, image):
        result = dict(image=image, server=query("SHOW server_version;"), commit=subprocess.check_output(
            ["git", "rev-parse", "HEAD"], text=True).strip(), sha256={p.name: hashlib.sha256(p.read_bytes()).hexdigest()
            for p in [Path(__file__), *migrations]}, probes=[], writes={})
        for db in ("before", "same", "after"):
            query(f"CREATE DATABASE {db};")
            query("BEGIN;\n" + helpers["production"]("\n".join(p.read_text() for p in migrations)) +
                  ("\n" + extra if db == "after" else "") +
                  "\nALTER TABLE runwick.wf_runs SET (autovacuum_enabled = false);\nCOMMIT;", db)
            query(seed.format(start=-9, end=105000), db)
        result["probes"].append(probe(query, 0, False))
        for db in ("before", "same", "after"):
            query(seed.format(start=105001, end=205000), db)
        result["probes"].append(probe(query, 100000, False))
        for db in ("before", "same", "after"):
            query("VACUUM (ANALYZE) runwick.wf_runs;", db)
        result["probes"].append(probe(query, 100000, True))
        for state, start in (("running", 100001), ("eligible", 105001)):
            result["writes"][state] = []
            for i in range(7):
                row = {}
                for db in (("before", "same", "after") if i % 2 == 0 else ("after", "same", "before")):
                    updates, hot, wal = json.loads(query(write.format(start=start,end=start+4999),db))
                    if updates != 1000:
                        raise ValueError(updates)
                    row[db] = dict(updates=updates, hot=hot, wal=wal)
                result["writes"][state].append(row)
        result["probes"].append(probe(query, 100000, False, after_updates=True))
        result["extraIndexBytes"] = int(query("SELECT pg_relation_size('runwick.wf_runs_oldest_ix');", "after"))
        print(json.dumps(result, indent=2))
