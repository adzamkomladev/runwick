#!/usr/bin/env bash
# usage: run.sh <name> <samplers: comma list of tcpdump,perf,counters,none> <bench args...>
set -uo pipefail
name=$1; samp=$2; shift 2
S=/tmp/claude-0/-root-work-Spindle--claude-worktrees-stage7-main-b242e9/306a1228-52f3-4948-bbfb-be497c304614/scratchpad/p1-drain-profile
W=/root/work/Spindle/.claude/worktrees/stage7-main-b242e9
export NUGET_PACKAGES=/root/.nuget/packages-stage7 PATH=$HOME/.dotnet:$HOME/.dotnet/tools:$PATH DOTNET_ROOT=$HOME/.dotnet DOTNET_NOLOGO=1
CG="/sys/fs/cgroup/system.slice/docker-$(docker inspect -f '{{.Id}}' bench-pg).scope"
export RUNWICK_BENCH_STORE_CGROUP=$CG
O=$S/$name; mkdir -p $O
cat /proc/loadavg > $O/load-before.txt
if [[ $samp == *tcpdump* ]]; then (timeout ${TDSEC:-90} tcpdump -i lo -n -s 0 -w $O/lo.pcap "tcp port 55499" > $O/tcpdump.log 2>&1 &) ; sleep 1; fi
dotnet $W/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll bench --store postgres --db prof_$name --mode drain --out $O/result.json "$@" > $O/bench.log 2>&1 &
BP=$!
# wait for timed-start
for i in $(seq 1 600); do grep -q 'PHASE timed-start' $O/bench.log 2>/dev/null && break; sleep 0.2; done
sleep 2
BENCHPID=$(pgrep -f "Runwick.Workloads.dll bench.*prof_$name" | head -1)
echo $BENCHPID > $O/benchpid
PGPIDS=$(docker exec bench-pg ps -eo pid,args | grep "postgres: postgres prof_$name" | awk '{print $1}' | tr '\n' ' ')
# host pids of backends
HPIDS=$(for p in $(pgrep -f "postgres: postgres prof_$name"); do echo -n "$p,"; done | sed 's/,$//')
echo "$HPIDS" > $O/backend-hostpids
cp $CG/cpu.stat $O/cgcpu-before.txt; cat /proc/$BENCHPID/stat > $O/benchstat-before.txt; cat /proc/$BENCHPID/status | grep -i 'vmrss\|threads' > $O/benchstatus.txt
date +%s.%N > $O/win-start
snap() { docker exec bench-pg psql -U postgres -d prof_$name -Atc "select 'T',relname,n_tup_ins,n_tup_upd,n_tup_del,n_tup_hot_upd from pg_stat_user_tables union all select 'F',funcname,calls,round(total_time::numeric,1),round(self_time::numeric,1),0 from pg_stat_user_functions" > $1 2>&1; }
snap $O/stats-before.txt
thr() { for t in /proc/$BENCHPID/task/*; do echo "$(cat $t/comm | tr " " "_") $(sed 's/.*) //' $t/stat 2>/dev/null | awk '{print $12, $13}')"; done > $1; }
thr $O/threads-before.txt
if [[ $samp == *dtrace* ]]; then (dotnet-trace collect -p $BENCHPID --profile dotnet-sampled-thread-time --duration 00:00:08 -o $O/trace.nettrace > $O/dtrace.log 2>&1 &); fi
if [[ $samp == *counters* ]]; then (dotnet-counters collect -p $BENCHPID --refresh-interval 1 --counters System.Runtime --format csv -o $O/counters.csv > $O/counters.log 2>&1 &); sleep 0; fi
if [[ $samp == *perf* && -n "$HPIDS" ]]; then perf record -F 1999 -g -p "$HPIDS" -o $O/perf.data -- sleep 10 > $O/perf.log 2>&1 & fi
if [[ $samp == *perfclient* ]]; then :; fi
sleep 10
thr $O/threads-after.txt; cp $CG/cpu.stat $O/cgcpu-after.txt; cat /proc/$BENCHPID/stat > $O/benchstat-after.txt
date +%s.%N > $O/win-end
cat /proc/loadavg > $O/load-mid.txt
wait $BP
snap $O/stats-after.txt
pkill -f "dotnet-counters collect" ; cat /proc/loadavg > $O/load-after.txt
wait
