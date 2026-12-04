#!/bin/bash
# ab.sh <label> "" [tests...]  tests: bulk enq enq16 drain drain1 (default bulk enq drain). Prints rate + store/client CPU ms per job.
# Env: WDLL (bench dll), STORE (postgres|redis|sqlite), CONTAINER (for store CPU), BENCHARGS (extra bench args).
W=${WDLL:-/root/work/Spindle/.claude/worktrees/queue-speed/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll}
export DOTNET_gcServer=1
export S=${S:-$(pwd)}
CG=$(ls -d /sys/fs/cgroup/system.slice/docker-$(docker inspect -f '{{.Id}}' ${CONTAINER:-bench-pg}).scope 2>/dev/null)
label=$1; shift; shift
for name in ${@:-bulk enq drain}; do
  case $name in
    bulk) t="bulk --n 20000 --workers 1 --calls 1";;
    enq) t="enqueue --n 2000 --workers 1 --calls 1";;
    enq16) t="enqueue --n 10000 --workers 1 --calls 16";;
    drain) t="drain --n 20000 --workers 16 --calls 8 --max-seconds 300";;
    drain1) t="drain --n 3000 --workers 1 --calls 8 --max-seconds 300";;
    drain64) t="drain --n 20000 --workers 64 --calls 8 --max-seconds 300";;
  esac
  c0=$(awk '/usage_usec/{print $2}' $CG/cpu.stat 2>/dev/null || echo 0)
  /usr/bin/time -f "%U %S" -o $S/ab-time.txt dotnet $W bench --store ${STORE:-postgres} --mode $t $BENCHARGS 2>$S/ab-err.txt > $S/ab-last.json
  c1=$(awk '/usage_usec/{print $2}' $CG/cpu.stat 2>/dev/null || echo 0)
  python3 - "$label" "$name" ${c0:-0} ${c1:-0} "$(cat $S/ab-time.txt)" <<'P'
import json,sys
try:
    d=json.load(open(__import__('os').environ['S']+'/ab-last.json'))
except Exception as e:
    print(f"{sys.argv[1]:16s} {sys.argv[2]:8s} FAILED ({e}); see ab-err.txt", flush=True); sys.exit(0)
r=d.get('insertsPerSec') if d['mode']!='drain' else d.get('completionsPerSec')
o=d.get('outcome',{}); n=d['jobs']
u,s=map(float,sys.argv[5].split())
comb=d.get('combinedCalls')
print(f"{sys.argv[1]:16s} {sys.argv[2]:8s} {r:9.1f} jobs/s  storeCPU {(int(sys.argv[4])-int(sys.argv[3]))/1000/n:6.3f} ms/job  clientCPU {(u+s)*1000/n:6.3f} ms/job  load={open('/proc/loadavg').read().split()[0]}  p={o.get('pending')} s={o.get('succeeded')} combined={comb}", flush=True)
P
done
