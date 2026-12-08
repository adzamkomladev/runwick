#!/usr/bin/env bash
# Phase 5 long runs, one after another: G-2, steady load with worker kills (3 stores x 100 and 500/s), SP-029 with the 24-hour soak.
# Start detached: setsid nohup docs/reports/evidence/stage7/final/long/drive.sh > docs/reports/evidence/stage7/final/long/drive.log 2>&1 &
# Each step writes <step>.exit; the chain writes DONE at the end. Rerun skips steps that already have an .exit file.
set -u
W=/root/work/Spindle/.claude/worktrees/stage7-main-b242e9
E=$W/docs/reports/evidence/stage7/final/long
PG='Host=127.0.0.1;Port=55499;Username=postgres;Password=pg;Database=postgres'
export PATH=$HOME/.dotnet:$PATH
cd "$W" || exit 1
unset RUNWICK_TEST_PG

stamp() { echo "=== $1 $(date -u +%FT%TZ) $(uptime)" >> "$E/uptime.log"; }
step() { # name command...
  local n=$1; shift
  [ -f "$E/$n.exit" ] && return
  stamp "before $n"; "$@" > "$E/$n.log" 2>&1; echo $? > "$E/$n.exit"; stamp "after $n"
}

# G-2 (about 5 h): its Outbox Redis cases need the test Redis.
docker rm -f s7-redis >/dev/null 2>&1
docker run -d --name s7-redis -p 127.0.0.1:56379:6379 redis:8.2 redis-server --appendonly yes --appendfsync always \
  --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no --save "" >/dev/null
step g2 eng/run-g2.sh "$E/g2"
docker rm -f s7-redis >/dev/null 2>&1
dotnet build-server shutdown >/dev/null 2>&1

# Steady load with worker kills (about 35 min each).
for rate in 100 500; do step "steady-sqlite-$rate" python3 docs/reports/evidence/stage6/steady-kills/steady_kills.py --store sqlite --rate $rate --no-load-gate --out "$E/steady-sqlite-$rate"; done
docker start bench-pg >/dev/null; sleep 5
for rate in 100 500; do step "steady-postgres-$rate" python3 docs/reports/evidence/stage6/steady-kills/steady_kills.py --store postgres --rate $rate --no-load-gate --conn "$PG" --out "$E/steady-postgres-$rate"; done
docker stop bench-pg >/dev/null
docker start bench-redis >/dev/null; sleep 5
for rate in 100 500; do
  docker exec bench-redis redis-cli FLUSHALL >/dev/null
  step "steady-redis-$rate" python3 docs/reports/evidence/stage6/steady-kills/steady_kills.py --store redis --rate $rate --no-load-gate --redis 127.0.0.1:56392 --out "$E/steady-redis-$rate"
done
docker stop bench-redis >/dev/null

# SP-029 P-cases, then the 24-hour soak (verdicts INFORMATIONAL on this host).
export SP029_SOAK_MIN=1440
step sp029 eng/run-sp029.sh "$E/sp029"
dotnet build-server shutdown >/dev/null 2>&1
date -u +%FT%TZ > "$E/DONE"
