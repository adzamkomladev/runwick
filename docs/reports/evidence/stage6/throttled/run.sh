#!/bin/bash
# Bounded behaviour (plan step 4): 100 jobs/s of ordinary load for 60 s, alone and next to a throttled tenant: 20,000 queued jobs of a type
# limited to 5 per 10 s on their own queue. The tenant must finish only its allowance and the ordinary load must not get slower.
cd "$(dirname "$0")"
DLL=/root/work/stage6-bench-bin2/Runwick.Workloads.dll
PG='Host=127.0.0.1;Port=55499;Username=postgres;Password=pg;Database=postgres'
for st in postgres redis sqlite; do for arm in alone throttled; do
  extra=(); [ $st = postgres ] && extra=(--conn "$PG"); [ $st = redis ] && extra=(--redis 127.0.0.1:56392)
  [ $st = redis ] && docker exec bench-redis redis-cli flushall >/dev/null
  [ $arm = throttled ] && extra+=(--throttled-backlog 20000 --throttle-per-window 5 --throttle-window-seconds 10)
  while read -r one five _ < /proc/loadavg; [ "${one%.*}" -ge 4 ]; do sleep 30; done
  echo "$(date +%T) $st $arm" >> results/all.log
  DOTNET_gcServer=1 dotnet $DLL bench --store $st --mode steady --seconds 60 --rate 100 --calls 16 --slots 16 --job-ms 50 "${extra[@]}" --out results/$st-$arm.json > results/$st-$arm.log 2>&1 || { echo "FAILED $st $arm" >> results/all.log; exit 1; }
done; done
echo ALLDONE >> results/all.log
