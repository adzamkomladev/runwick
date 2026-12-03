#!/bin/bash
# Transactional run (plan step 4): an application row and its job are committed in one PostgreSQL transaction through the outbox,
# next to 100 jobs/s of ordinary load, with two worker kills. Afterwards the application rows, outbox messages and jobs must agree.
cd "$(dirname "$0")"
PG='Host=127.0.0.1;Port=55499;Username=postgres;Password=pg;Database=postgres'
python3 ../recoverable/recoverable.py --store postgres --profile default --out results --seconds 120 --workloads-dll /root/work/stage6-bench-bin2/Runwick.Workloads.dll --conn "$PG" --extra --outbox-rate 50 > results/all.log 2>&1 || { echo FAILED >> results/all.log; exit 1; }
q() { docker exec bench-pg psql -U postgres -d "$1" -At -c "$2"; }
python3 - "$(q bench_runwick_src 'select count(*) from business_rows')" "$(q bench_runwick_src "select state||'='||count(*) from runwick_outbox.outbox_messages group by state" | tr '\n' ',')" "$(q bench_runwick "select state||'='||count(*) from runwick.jobs where queue='outbox' group by state" | tr '\n' ',')" "$(q bench_runwick "select count(*) from runwick.jobs where queue='outbox' and execution_count>1")" <<'PY' > results/check.json
import json,sys
rows,msgs,jobs,reruns=sys.argv[1:5]
m=dict(x.split("=") for x in msgs.strip(",").split(",") if x); j=dict(x.split("=") for x in jobs.strip(",").split(",") if x)
print(json.dumps({"applicationRows":int(rows),"messagesByState":m,"outboxJobsByState":j,"outboxJobsRunMoreThanOnce":int(reruns),
 "rowsEqualMessages":int(rows)==sum(map(int,m.values())),"allDeliveredAndSucceeded":set(m)=={"delivered"} and set(j)=={"succeeded"} and int(m["delivered"])==int(j["succeeded"])==int(rows)},indent=1))
PY
cat results/check.json
grep -q '"allDeliveredAndSucceeded": true' results/check.json && grep -q '"rowsEqualMessages": true' results/check.json
