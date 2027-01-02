"""From the repository root, python3 -B docs/reports/evidence/checkpoint-screen-2026-12-26/pg-oldest.py > oldest.json

Diagnostic for the second query in PgWorkflowStore.SampleAsync.
Keep 100,000 waiting runs while adding eligible rows. Compare fresh pages
and the best case for an index-only scan, immediately after VACUUM.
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
gauge = """
SELECT r.queue, r.state, min(r.updated_at) FROM runwick.wf_runs AS r
WHERE r.application = 'bench' AND r.state = ANY (ARRAY['ready', 'running', 'waiting', 'needs_attention'])
AND r.state IN ('ready', 'needs_attention') GROUP BY 1, 2
"""
fixture = """
INSERT INTO runwick.wf_runs(run_id, application, name, version, queue, business_id, state, revision,
   activation_seq, input, created_at, updated_at, chain_depth, generation)
SELECT md5(i::text)::uuid, 'bench', 'sample', 1, 'q' || (i % 5), i::text,
   CASE WHEN i <= 100000 THEN 'waiting' WHEN i % 2 = 0 THEN 'ready' ELSE 'needs_attention' END,
   1, 1, repeat('x', 128)::bytea, timestamp '2026-01-01', timestamp '2026-01-01' + i * interval '1 second', 0, 0
FROM generate_series({start}, {end}) AS i;
ANALYZE runwick.wf_runs;
"""


def probe(query, eligible, vacuum):
    rows = [query(gauge + " ORDER BY 1, 2;", db) for db in ("before", "after")]
    if rows[0] != rows[1] or len(rows[0].splitlines()) != (10 if eligible else 0):
        raise ValueError(f"mismatched gauge rows: {rows}")
    # Discard one warmup, then alternate two independent identical schemas
    # five times before measuring seven pairs across revisions.
    data = {}
    explain = "EXPLAIN (ANALYZE, BUFFERS, TIMING OFF, FORMAT JSON) " + gauge + ";"
    for label, other, count in (("control", "same", 5), ("change", "after", 7)):
        if query(gauge + " ORDER BY 1, 2;", other) != rows[0]:
            raise ValueError(other)
        for db in ("before", other):
            query(explain, db)
        series = {"before": [], other: []}
        for i in range(count):
            for db in (("before", other) if i % 2 == 0 else (other, "before")):
                plan = json.loads(query(explain, db))[0]
                root = plan["Plan"]
                nodes = []
                while True:
                    nodes.append(root.get("Index Name", root["Node Type"]))
                    if not root.get("Plans"):
                        break
                    root = root["Plans"][0]
                series[db].append(dict(ms=plan["Execution Time"], plan=nodes,
                                       hits=plan["Plan"]["Shared Hit Blocks"], reads=plan["Plan"]["Shared Read Blocks"]))
        ratios = [b["ms"] / a["ms"] for a, b in zip(series["before"], series[other])]
        data[label] = dict(series=series, pairedMedian=statistics.median(ratios),
                           medians={k: statistics.median(r["ms"] for r in v) for k, v in series.items()})
    return dict(waiting=100000, eligible=eligible, vacuum=vacuum, load=os.getloadavg(), **data)


with open("/tmp/runwick-bench.lock", "a") as lock:
    fcntl.flock(lock, fcntl.LOCK_EX)
    with helpers["private_postgres"]() as (query, _, image):
        result = dict(image=image, server=query("SHOW server_version;"), commit=subprocess.check_output(
            ["git", "rev-parse", "HEAD"], text=True).strip(), sha256={p.name: hashlib.sha256(p.read_bytes()).hexdigest()
            for p in [Path(__file__), *migrations]}, probes=[])
        for db in ("before", "same", "after"):
            query(f"CREATE DATABASE {db};")
            scripts = migrations if db == "after" else migrations[:2]
            query("BEGIN;\n" + helpers["production"]("\n".join(p.read_text() for p in scripts)) +
                  "\nALTER TABLE runwick.wf_runs SET (autovacuum_enabled = false);\nCOMMIT;", db)
        start = 1
        for eligible in (0, 100, 10000, 100000):
            for db in ("before", "same", "after"):
                query(fixture.format(start=start, end=100000+eligible), db)
            start = 100001 + eligible
            result["probes"].append(probe(query, eligible, False))
            for db in ("before", "same", "after"):
                query("VACUUM (ANALYZE) runwick.wf_runs;", db)
            result["probes"].append(probe(query, eligible, True))
        print(json.dumps(result, indent=2))
