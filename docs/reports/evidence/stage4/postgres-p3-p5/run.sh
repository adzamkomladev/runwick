#!/bin/bash
SP=/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/pab2
quiet(){ while :; do read a b _ < /proc/loadavg; awk "BEGIN{exit !($a<=4 && $b<=5)}" && break; sleep 30; done; echo "=== $1 $(date) load: $(cat /proc/loadavg)"; }
cd /root/work/Spindle-stage4-p3 && dotnet build -c Release 2>&1 | grep -E "Error\(s\)"
quiet p3; python3 eng/bench-compare/stage2.py worker --store postgres --tmpfs --slots 16 --rounds 7 --n 20000 --fast-path pg-usage-at-close --out $SP/p3
cd /root/work/Spindle-stage4-p5 && dotnet build -c Release 2>&1 | grep -E "Error\(s\)"
quiet p5; python3 eng/bench-compare/stage2.py worker --store postgres --tmpfs --slots 16 --rounds 7 --n 20000 --fast-path pg-receipt-plan --out $SP/p5
quiet p5-fast; python3 eng/bench-compare/stage2.py worker --store postgres --tmpfs --slots 16 --rounds 7 --n 20000 --claim-ahead 32 --claims-in-flight 2 --fast-path pg-receipt-plan --out $SP/p5-fast
echo ALLDONE
