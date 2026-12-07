# Task: Stage 7 gate R1, steady load with worker kills on Redis (100/s, then 500/s)

You only run things and report. Do not edit, rebuild-after-edit or commit code, and do not git add anything. Never use
pgrep/pkill with a pattern; kill only PIDs you started. The host may be busy from outside work: do not wait for it, pass
`--no-load-gate`, and record `uptime` before and after each run.

- Worktree: /root/work/Spindle/.claude/worktrees/stage7-main-b242e9 (commit 97dcc41d or later; code is the same as f38a61c3).
- Output folder: /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/r1/kills (every log here).
- Build first: `export PATH=$HOME/.dotnet:$PATH DOTNET_ROOT=$HOME/.dotnet; dotnet build Runwick.slnx -c Release`, then
  `dotnet build-server shutdown`. Do not build again while a run is going.
- Redis: the local container bench-redis on 127.0.0.1:56392. Start it with `docker start bench-redis` (never change its
  configuration). Check it answers: `docker exec bench-redis redis-cli ping`.
- Script: `docs/reports/evidence/stage6/steady-kills/steady_kills.py` (read its --help). Runs, one after another:
  1. `--store redis --rate 100 --no-load-gate --redis 127.0.0.1:56392 --out <output folder>/steady-100`
  2. `--store redis --rate 500 --no-load-gate --redis 127.0.0.1:56392 --out <output folder>/steady-500`
  Send each run's console to `<output folder>/steady-<rate>.console.log` and its exit code to `steady-<rate>.exit`.
  If a run fails, record it and go on; if Redis is down, start it and retry that run once.
- After both runs: `docker stop bench-redis` (the host has little memory; it must not stay up).

Report per run: passed or not, each check, offered/accepted, jobsRunMoreThanOnce, rerunsAfterCrash, offerToPickupMs p99,
offerToFinishMs p99, durableCompletionsPerSec, and any lost job, orphan or error mention. Quote numbers from the
.summary.json; do not guess.

Finish: write <output folder>/DONE as your LAST action with the whole report (also if something broke: say what). Then print
the same report.
