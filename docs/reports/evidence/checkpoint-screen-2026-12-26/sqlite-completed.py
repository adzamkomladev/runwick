"""From the repository root, run with the workload's libe_sqlite3.so preloaded. CSV goes to stdout."""
import csv
from pathlib import Path
import sqlite3
import sys
import tempfile
import time

source = Path("src/Runwick.Sqlite/Store/SqliteWorkflowStore.Management.cs").read_text()
columns = source.split('const string HeadColumns = """')[1].split('"""')[0]
schema = Path("src/Runwick.Sqlite/Sql/0005_workflows.sql").read_text().split("CREATE TABLE runwick_management_audit_next")[0]
where = "r.application = 'a' AND coalesce(r.prior_state, r.state) = 'completed'"
order = "ORDER BY r.created_at DESC, r.run_id DESC LIMIT 201"
select = f"SELECT {columns} FROM runwick_wf_runs r WHERE {where}"
original = f"{select} {order}"
bounded = f"""{select} AND (r.created_at, r.run_id) >= (
    SELECT created_at, run_id FROM runwick_wf_runs WHERE application = 'a'
    ORDER BY created_at DESC, run_id DESC LIMIT 1 OFFSET 2047
) {order}"""
fallback = f"""
    WITH page AS MATERIALIZED (
        SELECT r.run_id FROM runwick_wf_runs r INDEXED BY runwick_wf_runs_stats
        WHERE {where} {order}
    )
    SELECT {columns} FROM page CROSS JOIN runwick_wf_runs r
    WHERE r.run_id = page.run_id ORDER BY r.created_at DESC, r.run_id DESC
"""
writer = csv.writer(sys.stdout, lineterminator="\n")
writer.writerow(["version", "completed", "phase", "pair", "position", "query", "pages", "msPerPage", "load"])


def measure(conn, count, pages):
    conn.executescript(schema)
    conn.execute("""
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < 100000)
        INSERT INTO runwick_wf_runs(run_id, application, name, version, queue, business_id, state, revision,
            activation_seq, input, created_at, updated_at, chain_depth, generation)
        SELECT randomblob(16), 'a', 'test', 1, 'default', 'w-' || i,
            CASE WHEN i <= ? THEN 'completed' ELSE 'waiting' END, 2, 2, zeroblob(1024), i, i, 0, 1 FROM n
    """, (count,))
    conn.commit()
    expected = conn.execute(original).fetchall()
    for phase, pairs in (("control", 5), ("screen", 5), ("confirmation", 7)):
        for pair in range(pairs):
            for position in range(2):
                use_bound = (pair + position) % 2 and phase != "control"
                load = Path("/proc/loadavg").read_text().split()[0]
                start = time.perf_counter()
                for _ in range(pages):
                    conn.execute("BEGIN")
                    rows = conn.execute(bounded if use_bound else original).fetchall()
                    if use_bound and len(rows) < 201:
                        rows = conn.execute(fallback).fetchall()
                    conn.commit()
                    if rows != expected:
                        raise ValueError("Completed heads or ordering changed")
                elapsed = 1000 * (time.perf_counter() - start) / pages
                writer.writerow([sqlite3.sqlite_version, count, phase, pair + 1, position + 1,
                                 "bounded" if use_bound else "original", pages, round(elapsed, 4), load])
                sys.stdout.flush()


for completed, repeats in ((120, 1), (99000, 25), (100000, 150)):
    with tempfile.TemporaryDirectory() as folder:
        connection = sqlite3.connect(Path(folder) / "scale.db")
        try:
            measure(connection, completed, repeats)
        finally:
            connection.close()
