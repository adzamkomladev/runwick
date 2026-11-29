#!/bin/bash
# R3 A/B on codex/stage4-r3 (6339397): disk AOF, then tmpfs; fresh and 40-attempt history
cd /root/work/Spindle-stage4-r3
OUT=/tmp/claude-0/-root-work-Spindle/ef086f6f-0c5c-4179-afc1-39218b88b4b6/scratchpad/r3ab
dotnet build Runwick.slnx -c Release -v q 2>&1 | grep -E " error |Error\(s\)"
redis() { docker rm -f bench-redis >/dev/null; docker run -d --name bench-redis $1 -p 127.0.0.1:56392:6379 redis:8.2-alpine redis-server --appendonly yes --appendfsync always --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no --save "" >/dev/null; sleep 2; }
quiet() { while awk '{exit !($1>4)}' /proc/loadavg; do sleep 20; done; }
for ST in disk tmpfs; do
 if [ $ST = disk ]; then redis ""; T=""; else redis "--tmpfs /data"; T="--tmpfs"; fi
 quiet; echo "=== $ST fresh $(date) load: $(cut -d' ' -f1-3 /proc/loadavg)"
 python3 eng/bench-compare/stage2.py worker --store redis $T --slots 16 --rounds 7 --n 20000 --fast-path redis-narrow-finish --out $OUT/$ST-fresh 2>&1 | tail -4
 quiet; echo "=== $ST history40 $(date) load: $(cut -d' ' -f1-3 /proc/loadavg)"
 python3 eng/bench-compare/stage2.py worker --store redis $T --slots 16 --rounds 5 --n 5000 --history 40 --fast-path redis-narrow-finish --out $OUT/$ST-h40 2>&1 | tail -4
done
echo ALLDONE
