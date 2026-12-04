#!/bin/bash
S=${S:-$(pwd)}
B=/root/work/Spindle/.claude/worktrees/queue-speed-base/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll
N=/root/work/Spindle/.claude/worktrees/queue-speed/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll
waitload(){ local t=0; while [ $t -lt 90 ]; do l=$(cut -d' ' -f1 /proc/loadavg); awk "BEGIN{exit !($l<3)}" && return; sleep 20; t=$((t+1)); done; echo "# load wait gave up after 30 min, load=$l" >> $1; }
for r in 1 2 3 4; do
 L=$S/bench-pg.log; waitload $L; echo "# round $r $(date +%T) load=$(cut -d' ' -f1-3 /proc/loadavg)" >> $L
 WDLL=$B $S/ab.sh pg-base "" bulk enq enq16 drain drain1 >> $L
 WDLL=$N $S/ab.sh pg-new "" bulk enq enq16 drain drain1 >> $L
 WDLL=$N BENCHARGS="--combined-finish-claim --no-buffered-finish" $S/ab.sh pg-new-comb "" drain drain1 >> $L
 WDLL=$N BENCHARGS="--no-buffered-finish" $S/ab.sh pg-new-nobuf "" drain drain1 >> $L
done
for r in 1 2 3; do
 export STORE=redis CONTAINER=bench-redis BENCHARGS="--redis 127.0.0.1:56392"
 L=$S/bench-redis.log; waitload $L; echo "# round $r $(date +%T) load=$(cut -d' ' -f1-3 /proc/loadavg)" >> $L
 WDLL=$B $S/ab.sh redis-base "" bulk enq drain drain1 >> $L
 WDLL=$N $S/ab.sh redis-new "" bulk enq drain drain1 >> $L
 unset BENCHARGS CONTAINER
 export STORE=sqlite
 L=$S/bench-sqlite.log; waitload $L; echo "# round $r $(date +%T) load=$(cut -d' ' -f1-3 /proc/loadavg)" >> $L
 WDLL=$B $S/ab.sh sqlite-base "" bulk enq drain drain1 >> $L
 WDLL=$N $S/ab.sh sqlite-new "" bulk enq drain drain1 >> $L
 unset STORE
done
echo done > $S/rounds.done
