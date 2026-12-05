#!/usr/bin/env bash
# Traced runs (2 per test per store) for the per-call cost budgets, after the baseline finished.
cd /root/work/Spindle/.claude/worktrees/stage7-phase0
O=$PWD/docs/reports/evidence/stage7/phase0
DLL=$PWD/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll
export PATH="$HOME/.dotnet:$PATH" DOTNET_ROOT="$HOME/.dotnet"
waitok() { until [ -e /tmp/claude-0/-root-work-Spindle--claude-worktrees-stage7-main-b242e9/306a1228-52f3-4948-bbfb-be497c304614/scratchpad/timing-ok ]; do sleep 20; done; }
quiet() { waitok; echo "block start $1 load $(cut -d" " -f1-3 /proc/loadavg) $(date -u +%T)"; }
export BENCH_ROUNDS=1 BENCH_TRACE=1
T="enqueue-c1 bulk drain-w1"
quiet pg-trace;     BENCH_STORE=postgres BENCH_TESTS="$T" eng/bench-compare/ab.sh $DLL $DLL $O/trace-postgres
quiet sqlite-trace; BENCH_STORE=sqlite BENCH_EXTRA="--sqlite-profile-statements" BENCH_TESTS="$T" eng/bench-compare/ab.sh $DLL $DLL $O/trace-sqlite
quiet redis-trace;  BENCH_STORE=redis BENCH_TESTS="$T" eng/bench-compare/ab.sh $DLL $DLL $O/trace-redis
# Redis commands per call: INFO commandstats delta over one single-add run and one drain-w1 run.
quiet redis-cmds
mkdir -p $O/redis-cmds
R="docker exec bench-redis redis-cli"
for t in "enqueue-c1|--mode enqueue --n 2000 --calls 1" "bulk|--mode bulk --n 20000 --calls 1" "drain-w1|--mode drain --n 3000 --workers 1 --calls 8"; do
  n=${t%%|*}; $R CONFIG RESETSTAT >/dev/null
  dotnet $DLL bench --store redis --redis 127.0.0.1:56392 --db bench_cmds ${t#*|} --out $O/redis-cmds/$n.json > $O/redis-cmds/$n.log 2>&1
  $R INFO commandstats > $O/redis-cmds/$n.commandstats
  $R INFO stats | grep -E "total_commands_processed|total_net" > $O/redis-cmds/$n.stats
done
# PostgreSQL bulk at 1,000 per call (needs the chunk fix 6c6661c), A/A 5 rounds.
quiet pg-bulk1000; rm -rf $O/postgres-bulk1000
BENCH_TRACE=0 BENCH_ROUNDS=5 BENCH_STORE=postgres BENCH_EXTRA="--batch-items 1000" BENCH_TESTS=bulk eng/bench-compare/ab.sh $DLL $DLL $O/postgres-bulk1000
echo BUDGETSDONE
