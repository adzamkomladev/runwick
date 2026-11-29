#!/bin/bash
SP=/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/fcap
quiet(){ while :; do read a b _ < /proc/loadavg; awk "BEGIN{exit !($a<=4 && $b<=5)}" && break; sleep 30; done; echo "=== $1 $(date) load: $(cat /proc/loadavg)"; }
cd /root/work/Spindle-stage4-fcap && dotnet build -c Release 2>&1 | grep -E "Error\(s\)"
export RUNWICK_EXPERIMENT_FINISH_BATCH=64
for s in 16 64; do for c in 32 64; do
  quiet "slots$s cap$c"
  python3 eng/bench-compare/stage2.py worker --store postgres --tmpfs --slots $s --rounds 7 --n 20000 --fast-path fcap$c --claim-ahead 32 --claims-in-flight 2 --finish-cap $c --out $SP/s$s-c$c
done; done
echo ALLDONE
