#!/bin/bash
# S1/S2 SQLite A/B on codex/stage4-sqlite (07f13a5)
cd /root/work/Spindle-stage4-sqlite
OUT=/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/sq
for S in 16 64; do
 for FP in sqlite-one-read sqlite-direct-run; do
  echo "=== $S $FP $(date) load: $(cut -d' ' -f1-3 /proc/loadavg)"
  python3 eng/bench-compare/stage2.py worker --store sqlite --tmpfs --slots $S --rounds 7 --n 20000 --fast-path $FP --out $OUT/s$S 2>&1 | tail -6
 done
done
echo ALLDONE
