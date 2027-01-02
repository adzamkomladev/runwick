"""Measure the two ListRuns queries used by Compare separately on a disposable DB.

LD_PRELOAD=.../libe_sqlite3.so python3 wf-sqlite-compare.py > rows.csv
The baseline reads heads in creation order, falling back to the statistics
index for completed runs only. The alternative always uses that index first.
Both must return the exact same heads and order, including tied creation times.
"""
import csv
import fcntl
import os
from pathlib import Path
import sqlite3
import sys
import tempfile
import time

ROOT = Path(__file__).resolve().parents[2] / "src/Runwick.Sqlite"
SCHEMA = (ROOT / "Sql/0005_workflows.sql").read_text().split("CREATE TABLE runwick_management_audit_next")[0]
COLUMNS = (ROOT / "Store/SqliteWorkflowStore.Management.cs").read_text().split('const string HeadColumns = """')[1].split('"""')[0]
ORDER = "ORDER BY r.created_at DESC, r.run_id DESC LIMIT ?"
WHERE = "r.application = 'a' AND r.name = 'order' AND r.version = ?"


def statements(completed):
    where = WHERE + (" AND coalesce(r.prior_state, r.state) = 'completed'" if completed else "")
    current = f"SELECT {COLUMNS} FROM runwick_wf_runs r WHERE {where}"
    if completed:
        current += """ AND (r.created_at, r.run_id) >= (
            SELECT created_at, run_id FROM runwick_wf_runs WHERE application = 'a'
            ORDER BY created_at DESC, run_id DESC LIMIT 1 OFFSET 2047)"""
    indexed = f"""
        WITH page AS MATERIALIZED (
            SELECT r.run_id FROM runwick_wf_runs r INDEXED BY runwick_wf_runs_stats
            WHERE {where} {ORDER}
        )
        SELECT {COLUMNS} FROM page CROSS JOIN runwick_wf_runs r
        WHERE r.run_id = page.run_id ORDER BY r.created_at DESC, r.run_id DESC
    """
    return current + " " + ORDER, indexed


def seed(conn, count, new_ready):
    conn.executescript(SCHEMA)
    conn.execute("""
        WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i+1 FROM n WHERE i < ?)
        INSERT INTO runwick_wf_runs(run_id, application, name, version, queue, business_id, state, revision,
            activation_seq, input, created_at, updated_at, chain_depth, generation)
        SELECT CAST(printf('%016x', i * 104729 % 1000003) AS BLOB), 'a', 'order', 1 + i % 2, 'default', 'w-' || i,
            CASE WHEN i <= ? THEN 'completed' ELSE 'ready' END, 2, 2, zeroblob(1024), i / 5, i / 5, 0, 1 FROM n
    """, (count, count - new_ready))
    conn.commit()


def measure(conn, count, ready, completed, writer):
    current, indexed = statements(completed)
    limit = 20 if completed else 1000

    def read(candidate):
        sides = []
        for version in (1, 2):
            conn.execute("BEGIN")
            page = conn.execute(indexed if candidate else current, (version, limit)).fetchall()
            if not candidate and completed and len(page) < limit:
                page = conn.execute(indexed, (version, limit)).fetchall()
            conn.commit()
            sides.append(page)
        return sides

    expected = read(False)
    if any(len(side) != limit for side in expected) or expected != read(True):
        raise ValueError("Unexpected rows before timing")
    for phase, pairs in (("control", 5), ("screen", 5)):
        for pair in range(pairs):
            for position in range(2):
                use_index = phase == "screen" and (pair + position) % 2
                load = os.getloadavg()[0]
                start = time.perf_counter()
                rows = read(use_index)
                elapsed = (time.perf_counter() - start) * 1000
                if rows != expected:
                    raise ValueError("Different heads or ordering")
                writer.writerow([sqlite3.sqlite_version, count, ready, limit, phase, pair + 1, position + 1,
                                 "stats" if use_index else "current", round(elapsed, 4), round(load, 2)])
                sys.stdout.flush()


if __name__ == "__main__":
    with open("/tmp/runwick-bench.lock", "a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX)
        output = csv.writer(sys.stdout, lineterminator="\n")
        output.writerow(["sqlite", "runs", "newestReady", "limit", "phase", "pair", "position", "query", "msBothVersions", "load"])
        for total, ready in ((20000, 10000), (20000, 0), (100000, 90000)):
            with tempfile.TemporaryDirectory() as work:
                db = sqlite3.connect(Path(work) / "probe.db")
                try:
                    seed(db, total, ready)
                    measure(db, total, ready, False, output)
                    measure(db, total, ready, True, output)
                finally:
                    db.close()
