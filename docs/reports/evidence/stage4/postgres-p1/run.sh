#!/bin/bash
# P1 quiet-host re-screen on codex/stage4-drain (c857c86)
cd /root/work/Spindle
OUT=/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/p1q
for S in 16 64; do
 while read name settings; do
  echo "=== $S $name $(date) load: $(cut -d' ' -f1-3 /proc/loadavg)"
  python3 eng/bench-compare/stage2.py worker --store postgres --tmpfs --slots $S --rounds 7 --n 20000 --fast-path $name $settings --out $OUT/s$S 2>&1 | tail -6
 done <<L
cif2 --claims-in-flight 2
ca16cif2 --claim-ahead 16 --claims-in-flight 2
ca32cif2 --claim-ahead 32 --claims-in-flight 2
L
done
echo ALLDONE
