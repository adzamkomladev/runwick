#!/usr/bin/env python3
"""L2 ceiling probe (PostgreSQL): the job-row part of one claim and one finish, with today's wide row and its 9 indexes against a narrow
mutable row. 100,000 jobs, batches of 32 like claim-ahead, claim then finish for every job, WAL and wall time per job; the immutable columns
and their three listing indexes sit in a separate insert-only table in the narrow arm. Nothing else (attempts, events, receipts) is written,
so this is an upper bound on what splitting the row can save inside the claim and finish statements. Run on trace-pg (start-trace-pg.sh)."""
import json, os, statistics, subprocess, sys, time
PORT = os.environ.get("PGPORT", "32789"); ENV = dict(os.environ, PGPASSWORD="pg")
def psql(sql, db="l2probe"):
    r = subprocess.run(["psql", "-X", "-q", "-A", "-t", "-v", "ON_ERROR_STOP=1", "-h", "127.0.0.1", "-p", PORT, "-U", "postgres", "-d", db, "-c", sql], env=ENV, capture_output=True, text=True)
    if r.returncode: raise RuntimeError(r.stderr + sql[:300])
    return r.stdout.strip()
N = int(os.environ.get("N", "100000")); B = 32
psql("DROP DATABASE IF EXISTS l2probe WITH (FORCE)", "postgres"); psql("CREATE DATABASE l2probe TEMPLATE tmpl_retained_200k", "postgres")

def setup(arm):
    psql(f"DROP TABLE IF EXISTS runwick.p_{arm}, runwick.p_imm")
    if arm == "wide":
        psql("CREATE TABLE runwick.p_wide (LIKE runwick.jobs INCLUDING DEFAULTS INCLUDING INDEXES) WITH (autovacuum_enabled = false)")
        psql(f"""INSERT INTO runwick.p_wide (application, job_id, job_name, payload_version, serializer_profile_id, serializer_profile_version, queue, priority, state, eligible_at, created_at, updated_at)
                 SELECT 'bench', gen_random_uuid(), 'wl.load', 1, 'json', 1, 'load', 'medium', 'pending', now(), now() + g * interval '1 ms', now() FROM generate_series(1,{N}) g""")
    else:
        psql("""CREATE TABLE runwick.p_imm (application runwick.rw_identifier, job_id uuid, job_name runwick.rw_job_name, payload_version int, serializer_profile_id runwick.rw_identifier,
                serializer_profile_version int, queue runwick.rw_identifier, created_at timestamptz, PRIMARY KEY (application, job_id)) WITH (autovacuum_enabled = false)""")
        psql("CREATE INDEX p_imm_created ON runwick.p_imm (application, created_at DESC, job_id DESC); CREATE INDEX p_imm_name ON runwick.p_imm (application, queue, job_name); CREATE INDEX p_imm_queue ON runwick.p_imm (application, queue, created_at, job_id)")
        psql("""CREATE TABLE runwick.p_narrow (application runwick.rw_identifier NOT NULL, job_id uuid NOT NULL, queue runwick.rw_identifier NOT NULL, priority text COLLATE "C" NOT NULL, state text COLLATE "C" NOT NULL,
                eligible_at timestamptz NOT NULL, created_at timestamptz NOT NULL, updated_at timestamptz NOT NULL, generation int NOT NULL DEFAULT 1, revision bigint NOT NULL DEFAULT 1,
                reservation_count bigint NOT NULL DEFAULT 0, execution_count bigint NOT NULL DEFAULT 0, current_attempt_id uuid, worker_instance_id uuid, ownership_token uuid,
                lease_expires_at timestamptz, terminal_at timestamptz, terminal_reason text COLLATE "C", PRIMARY KEY (application, job_id)) WITH (autovacuum_enabled = false)""")
        psql("""CREATE INDEX p_n_ready ON runwick.p_narrow (application, queue, priority, eligible_at, job_id) WHERE state IN ('pending','retrying');
                CREATE INDEX p_n_lease ON runwick.p_narrow (application, lease_expires_at, job_id) WHERE state IN ('reserved','running');
                CREATE INDEX p_n_state ON runwick.p_narrow (application, state, created_at DESC, job_id DESC);
                CREATE INDEX p_n_detail ON runwick.p_narrow (application, state, terminal_at, job_id) WHERE state IN ('succeeded','failed','cancelled')""")
        psql(f"""CREATE TEMP TABLE g AS SELECT gen_random_uuid() id, g, now() + g * interval '1 ms' c FROM generate_series(1,{N}) g;""")
    return

def seed_narrow():
    psql(f"""INSERT INTO runwick.p_imm SELECT 'bench', gen_random_uuid(), 'wl.load', 1, 'json', 1, 'load', now() + g * interval '1 ms' FROM generate_series(1,{N}) g;
             INSERT INTO runwick.p_narrow (application, job_id, queue, priority, state, eligible_at, created_at, updated_at)
             SELECT application, job_id, queue, 'medium', 'pending', now(), created_at, now() FROM runwick.p_imm""")

def run(arm):
    t = f"runwick.p_{arm}"
    setup(arm)
    if arm == "narrow": seed_narrow()
    psql("CHECKPOINT"); psql("VACUUM ANALYZE " + t)
    ids = psql(f"SELECT string_agg(job_id::text, ',') FROM (SELECT job_id FROM {t} ORDER BY created_at LIMIT {N}) s")  # claim order
    idl = ids.split(","); out = {}
    for phase in ("claim", "finish"):
        lsn0 = psql("SELECT pg_current_wal_lsn()"); t0 = time.time()
        for i in range(0, N, B):
            arr = "ARRAY['" + "','".join(idl[i:i + B]) + "']::uuid[]"
            if phase == "claim":
                psql(f"""UPDATE {t} SET state='running', current_attempt_id=gen_random_uuid(), worker_instance_id=gen_random_uuid(), ownership_token=gen_random_uuid(),
                         lease_expires_at=date_trunc('milliseconds', now()+interval '5 min'), reservation_count=reservation_count+1, execution_count=execution_count+1, revision=revision+2, updated_at=now()
                         WHERE application='bench' AND job_id = ANY({arr}) AND state='pending'""")
            else:
                psql(f"""UPDATE {t} SET state='succeeded', terminal_at=date_trunc('milliseconds', now()), terminal_reason='succeeded', current_attempt_id=NULL, worker_instance_id=NULL,
                         ownership_token=NULL, lease_expires_at=NULL, revision=revision+1, updated_at=now() WHERE application='bench' AND job_id = ANY({arr}) AND state='running'""")
        sec = time.time() - t0; wal = int(psql(f"SELECT pg_wal_lsn_diff(pg_current_wal_lsn(), '{lsn0}')"))
        out[phase] = {"usPerJob": sec / N * 1e6, "walBytesPerJob": wal / N}
    out["hotUpdates"] = int(psql(f"SELECT n_tup_hot_upd FROM pg_stat_user_tables WHERE relname = 'p_{arm}'"))
    return out

res = {"wide": [], "narrow": []}
for rnd in range(3):
    for arm in (("wide", "narrow") if rnd % 2 == 0 else ("narrow", "wide")):
        while float(open("/proc/loadavg").read().split()[0]) > 4: time.sleep(10)
        res[arm].append(run(arm)); print(arm, rnd, json.dumps(res[arm][-1]), flush=True)
summary = {a: {ph: {k: round(statistics.median(r[ph][k] for r in v), 1) for k in ("usPerJob", "walBytesPerJob")} for ph in ("claim", "finish")} for a, v in res.items()}
json.dump({"rounds": res, "median": summary, "n": N, "batch": B}, open(sys.argv[1] if len(sys.argv) > 1 else "l2-probe.json", "w"), indent=1); print(json.dumps(summary, indent=1))
