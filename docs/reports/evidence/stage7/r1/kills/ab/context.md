# Task: Stage 7 gate R1, Redis 500/s steady load with kills, head against base, one after the other

Two 500/s runs on the same code gave very different results (refused 2.4% vs 8.7%, finish p99 1.8 s vs 19.9 s). Find out
whether the current code is worse than the code before the last Redis change: run base and head back to back, twice, in the
order head, base, base, head (4 runs, about 33 min each, about 2 h 15 min in all).

You only run things and report. Do not edit or commit code, and do not git add anything. Never use pgrep/pkill with a
pattern; kill only PIDs you started. Do not wait for a quiet host; record `uptime` before and after each run.

- `export PATH=$HOME/.dotnet:$PATH DOTNET_ROOT=$HOME/.dotnet`
- Head worktree: /root/work/Spindle/.claude/worktrees/stage7-main-b242e9 (already built Release; do not rebuild it).
- Base worktree: create it with `git -C /root/work/Spindle/.claude/worktrees/stage7-main-b242e9 worktree add --detach
  /root/work/Spindle/.claude/worktrees/r1-base 982a203b`, then in it `dotnet build Runwick.slnx -c Release` and
  `dotnet build-server shutdown`. Build only before the first run, never during a run.
- Output folder: /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/r1/kills/ab
- Redis: `docker start bench-redis` (never change its configuration). Before EVERY run, from the server side:
  `docker exec bench-redis redis-cli FLUSHALL`, then `docker exec bench-redis redis-cli BGREWRITEAOF`, wait until
  `docker exec bench-redis redis-cli INFO persistence` shows `aof_rewrite_in_progress:0`, and check `DBSIZE` is 0.
  Record `INFO persistence` lines aof_current_size and aof_base_size before each run in <out>/<name>.redis-before.txt.
- Each run uses the steady-kills script of the head worktree but the workloads DLL of the side being measured:
  `python3 /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage6/steady-kills/steady_kills.py
  --store redis --rate 500 --no-load-gate --redis 127.0.0.1:56392 --workloads-dll <side>/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll
  --out <out>/<name> > <out>/<name>.console.log 2>&1` with names head1, base1, base2, head2 in that order (check the DLL path
  exists for both sides first; read the script's --help). Exit code to <out>/<name>.exit.
- After all four: FLUSHALL, `docker stop bench-redis`, and
  `git -C /root/work/Spindle/.claude/worktrees/stage7-main-b242e9 worktree remove --force /root/work/Spindle/.claude/worktrees/r1-base`.

Report a table, one row per run: name, passed, each failed check, offered, refused and percent, jobsRunMoreThanOnce,
rerunsAfterCrash, offerToPickupMs p99, offerToFinishMs p99, durableCompletionsPerSec, per-segment completions/s, load
before/after. Quote numbers from each .summary.json; do not guess. Mention any lost job, orphan or error.

Finish: write <out>/DONE as your LAST action with the whole report. Then print it.
