#!/bin/bash
# R1 Redis worker-settings screen on codex/stage4-drain (417363f), disk AOF
cd /root/work/Spindle
OUT=/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/r1
while awk '{exit !($1>4)}' /proc/loadavg; do sleep 20; done
for S in 16 64; do
 while read name settings; do
  echo "=== $S $name $(date) load: $(cut -d' ' -f1-3 /proc/loadavg)"
  python3 eng/bench-compare/stage2.py worker --store redis --slots $S --rounds 5 --n 20000 --fast-path $name $settings --out $OUT/s$S 2>&1 | tail -6
 done <<L
buf --buffered-finish
ca16 --claim-ahead 16
ca16buf --claim-ahead 16 --buffered-finish
ca16bufcif2 --claim-ahead 16 --buffered-finish --claims-in-flight 2
ca32bufcif2 --claim-ahead 32 --buffered-finish --claims-in-flight 2
L
done
echo ALLDONE
