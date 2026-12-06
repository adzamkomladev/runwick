# Task: Stage 7 gate G1 long runs (PostgreSQL layout 2): G-2, then steady load with worker kills

This is a rerun: the first attempt was lost to a host reboot at about 12:48 UTC on 2026-12-06. Load is high right after boot; that is outside load, do not wait for it, just record `uptime`.

You only run things and report. Do not edit, rebuild-after-edit or commit code, and do not git add anything. Never use pgrep/pkill with a pattern; kill only PIDs you started.

- Worktree: /root/work/Spindle/.claude/worktrees/stage7-main-b242e9 (commit 0eac9039). Output folder: /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-long (put every log here; it is inside the worktree so a reboot cannot wipe it).
- Quiet-host rule: run one thing at a time; start nothing else CPU-heavy while a run is going. Record `uptime` before and after each run.

## 1. G-2 (about 5 hours)
- From the worktree: `nohup eng/run-g2.sh /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-long/g2 > /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-long/g2.log 2>&1 &` (it builds Release itself, unsets RUNWICK_TEST_PG, starts its own Docker PostgreSQL containers). Wait for it to exit; record the exit code in /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-long/g2.exit.
- Report: the G-2 case table / checklist verdict it writes under /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-long/g2 (quote the file path and the pass/fail lines), every failed case with its first error lines, and whether any output mentions a deadlock ("deadlock detected", 40P01) or orphan rows.

## 2. Steady load with kills, PostgreSQL only (two 30-minute runs, after G-2 has exited)
- Script: `docs/reports/evidence/stage6/steady-kills/steady_kills.py` (read its --help). Build first if needed: `dotnet build Runwick.slnx -c Release` (PATH needs $HOME/.dotnet).
- PostgreSQL: the local container bench-pg on 127.0.0.1:55499 (`docker start bench-pg` if stopped; never change its configuration). Pass `--conn 'Host=127.0.0.1;Port=55499;Username=postgres;Password=pg;Database=postgres'`.
- Runs, one after another: `--store postgres --rate 100`, then `--store postgres --rate 500`, each with `--out /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-long/steady`.
- If a run fails, record it and go on; if the container is down, start it and retry that run once.
- Report per run: passed or not, each check, offered/accepted, jobsRunMoreThanOnce, rerunsAfterCrash, offerToPickupMs p99, offerToFinishMs p99, durableCompletionsPerSec, and any orphan or deadlock mention. Quote numbers from the .summary.json; do not guess.

## Finish
Write /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-long/DONE as your LAST action with the whole report (also if something broke: say what). Then print the same report.
