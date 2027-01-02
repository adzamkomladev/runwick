#!/usr/bin/env bash
# Probe: cost of one workflow checkpoint on PostgreSQL 18. Real wf_* tables and indexes, stand-in jobs and gate tables. ~75 s.
set -euo pipefail
cd "$(dirname "$0")"; c=rw-ckpt-probe
docker run -d --rm --name $c -e POSTGRES_HOST_AUTH_METHOD=trust -v "$PWD:/p:ro" postgres:18 -c max_wal_size=8GB -c checkpoint_timeout=30min -c full_page_writes=off -c autovacuum=off >/dev/null
trap 'docker stop -t 2 $c >/dev/null' EXIT
q() { docker exec $c psql -U postgres -XqAt -v ON_ERROR_STOP=1 "$@"; }
until docker exec $c pg_isready -U postgres -h 127.0.0.1 >/dev/null 2>&1; do sleep .5; done
q -f /p/schema.sql; q -f /p/standins.sql
echo "arm,mode,clients,ckpt_per_s,latency_ms,wal_bytes_per_ckpt,hot_pct,load1"
arm() { # label file mode clients per_tx
  q -c 'SELECT runwick.seed()' >/dev/null; q -c 'VACUUM ANALYZE' -c CHECKPOINT; q -c 'SELECT pg_stat_reset()' >/dev/null
  local a b out tps n
  a=$(q -c 'SELECT pg_current_wal_lsn()')
  out=$(docker exec $c pgbench -U postgres -n -M $3 -c $4 -j 4 -T ${SECS:-6} -f /p/$2 postgres)
  b=$(q -c "SELECT pg_current_wal_lsn() - '$a'::pg_lsn")
  tps=$(sed -n 's/^tps = \([0-9.]*\).*/\1/p' <<<"$out"); n=$(q -c 'SELECT count(*) FROM runwick.wf_steps')
  sleep 1.2
  echo "$1,$3,$4,$(awk "BEGIN{printf \"%.0f\", $tps*$5}"),$(sed -n 's/^latency average = \([0-9.]*\).*/\1/p' <<<"$out"),$((b/n)),$(q -c "SELECT round(100.0*n_tup_hot_upd/nullif(n_tup_upd,0)) FROM pg_stat_user_tables WHERE relname='wf_runs'"),$(cut -d' ' -f1 /proc/loadavg)"
}
arm "today: 6 trips" today.sql extended 16 1
arm "prepared: 6 trips" today.sql prepared 16 1
arm "one call" onecall.sql extended 16 1
arm "grouped 16 per commit" grouped.sql extended 2 16
q -c 'DROP INDEX runwick.wf_runs_active_ix' -c 'CREATE INDEX wf_runs_active_ix ON runwick.wf_runs (application, queue, state) WHERE state = ANY (ARRAY['"'ready'::text,'running'::text,'waiting'::text,'needs_attention'::text"'])' -c 'ALTER TABLE runwick.wf_runs SET (fillfactor = 70)'
arm "today + index fix" today.sql extended 16 1
arm "one call + index fix" onecall.sql extended 16 1
arm "grouped + index fix" grouped.sql extended 2 16
