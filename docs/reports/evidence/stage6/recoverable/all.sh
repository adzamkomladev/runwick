#!/bin/bash
# One timing run at a time: default and tuned on each store. Uses a copy of the build so the source tree can change meanwhile.
cd "$(dirname "$0")"
DLL=/root/work/stage6-bench-bin/Runwick.Workloads.dll
PG='Host=127.0.0.1;Port=55499;Username=postgres;Password=pg;Database=postgres'
for st in redis postgres sqlite; do for pr in default tuned; do
  extra=(); [ $st = postgres ] && extra=(--conn "$PG")
  [ $st = redis ] && docker exec bench-redis redis-cli flushall >/dev/null
  python3 recoverable.py --store $st --profile $pr --out results --workloads-dll $DLL "${extra[@]}" >> results/all.log 2>&1 || { echo "FAILED $st-$pr" >> results/all.log; exit 1; }
done; done
echo ALLDONE >> results/all.log
