#!/usr/bin/env bash
cd /root/work/Spindle/.claude/worktrees/stage7-phase0
O=docs/reports/evidence/stage7/phase0
DLL=$PWD/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll
waitok() { until [ -e /tmp/claude-0/-root-work-Spindle--claude-worktrees-stage7-main-b242e9/306a1228-52f3-4948-bbfb-be497c304614/scratchpad/timing-ok ]; do sleep 20; done; }
quiet() { waitok; echo "block start $1 load $(cut -d" " -f1-3 /proc/loadavg) $(date -u +%T)"; }
export BENCH_ROUNDS=5
for s in postgres redis sqlite; do
  quiet $s
  BENCH_START_ROUND=$([ $s = postgres ] && echo 3 || echo 1) BENCH_STORE=$s BENCH_TESTS="enqueue-c1 enqueue-c16 bulk drain-w16 drain-w1" eng/bench-compare/ab.sh $DLL $DLL $O/$s
  echo "block end $s load $(cut -d' ' -f1-3 /proc/loadavg)"
done
quiet pg-bulk1000
BENCH_STORE=postgres BENCH_EXTRA="--batch-items 1000" BENCH_TESTS="bulk" eng/bench-compare/ab.sh $DLL $DLL $O/postgres-bulk1000
echo ALLDONE
