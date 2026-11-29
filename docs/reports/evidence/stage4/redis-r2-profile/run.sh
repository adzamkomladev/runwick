#!/bin/bash
S=/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/r2prof
cd /root/work/Spindle-stage4-r2/eng/bench-compare/redis-group
quiet(){ while [ "$(awk '{print ($1>3)}' /proc/loadavg)" = 1 ]; do sleep 15; done; }
for r in 1 2 3; do for st in disk:57411 tmpfs:57412; do n=${st%%:*}; p=${st##*:}
 for mode in lean gen; do quiet
  if [ $mode = lean ]; then a="--lua $S/lua --lean-marks"; else a=""; fi
  echo "== $n round $r load $(cut -d' ' -f1 /proc/loadavg) start $(date +%T)" > $S/$mode-$n-$r.txt
  python3 profile_worker.py --port $p $a --k 1,8,32 --calls 40 >> $S/$mode-$n-$r.txt 2>&1
  echo "== end $(date +%T) load $(cut -d' ' -f1 /proc/loadavg)" >> $S/$mode-$n-$r.txt
 done; done; done; echo done > $S/DONE
