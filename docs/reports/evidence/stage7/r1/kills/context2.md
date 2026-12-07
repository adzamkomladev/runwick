# Task: Stage 7 gate R1, rerun of the Redis 500/s steady load with worker kills

The first 500/s run is invalid: its first segment died 7.5 s in on a client timeout while flushing the 3.8 GB the 100/s
run left in Redis (files moved to invalid-flush-timeout/). Rerun it on an emptied Redis.

You only run things and report. Do not edit, rebuild or commit code, and do not git add anything. Never use pgrep/pkill
with a pattern; kill only PIDs you started. The host may be busy: do not wait for it; record `uptime` before and after.

- Worktree: /root/work/Spindle/.claude/worktrees/stage7-main-b242e9 (already built in Release; do not build).
- Output folder: /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/r1/kills
- `export PATH=$HOME/.dotnet:$PATH DOTNET_ROOT=$HOME/.dotnet`
- `docker start bench-redis` (never change its configuration), then empty it from the server side, which has no client
  timeout: `docker exec bench-redis redis-cli FLUSHALL`, and check `docker exec bench-redis redis-cli DBSIZE` prints 0.
- Run once: `python3 docs/reports/evidence/stage6/steady-kills/steady_kills.py --store redis --rate 500 --no-load-gate
  --redis 127.0.0.1:56392 --out <output folder>/steady-500 > <output folder>/steady-500.console.log 2>&1`, exit code to
  `<output folder>/steady-500.exit`. If it fails, record it; retry once only if Redis was down.
- Afterwards: `docker exec bench-redis redis-cli FLUSHALL` and `docker stop bench-redis`.

Report: passed or not, each check, offered/accepted/refused (with refusal reasons and percent), jobsRunMoreThanOnce,
rerunsAfterCrash, offerToPickupMs p99, offerToFinishMs p99, durableCompletionsPerSec, each segment's exit and rate, and any
lost job, orphan or error mention. Quote numbers from the .summary.json; do not guess.

Finish: write <output folder>/DONE as your LAST action with the whole report. Then print it.
