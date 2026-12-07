#!/usr/bin/env bash
# usage: run.sh tag n [extra flags]; commandstats reset after bench's own flush? bench flushes at start, so we reset via a watcher-free trick: diff before/after is impossible (flush) -> use RESETSTAT in a loop is racy; instead read stats after run and subtract setup measured by n=0-ish run.
B=/root/work/Spindle/.claude/worktrees/stage7-main-b242e9; E=$B/docs/reports/evidence/stage7/r2-step5
export PATH=$HOME/.dotnet:$PATH DOTNET_ROOT=$HOME/.dotnet
tag=$1; n=$2; shift 2
R="docker exec s5-redis redis-cli"
$R config resetstat >/dev/null
/usr/bin/time -v -o $E/$tag.time $B/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads bench --store redis --redis 127.0.0.1:56395 --mode bulk --n $n --batch-items 100 --calls 1 --out $E/$tag.json "$@" > $E/$tag.log 2>&1
$R info commandstats > $E/$tag.cstats
$R info persistence | grep -E "aof_(rewrites|current_size)" >> $E/$tag.cstats
