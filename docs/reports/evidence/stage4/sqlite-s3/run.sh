#!/bin/bash
OUT=/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/s3ab
quiet(){ while :; do read a b _ < /proc/loadavg; awk "BEGIN{exit !($a<=4 && $b<=5)}" && break; sleep 30; done; echo "=== $1 $(date) load: $(cat /proc/loadavg)"; }
cd /root/work/Spindle-stage4-s3 && dotnet build -c Release 2>&1 | grep -E "Error\(s\)"
for S in 16 64; do quiet "tmpfs $S"; python3 eng/bench-compare/stage2.py worker --store sqlite --tmpfs --slots $S --rounds 7 --n 20000 --fast-path sqlite-bulk-finish --out $OUT/t$S 2>&1 | tail -4; done
quiet "disk 16"; python3 eng/bench-compare/stage2.py worker --store sqlite --slots 16 --rounds 3 --n 20000 --fast-path sqlite-bulk-finish --out $OUT/d16 2>&1 | tail -4
echo ALLDONE
