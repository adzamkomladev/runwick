#!/bin/bash
export PATH=$HOME/.dotnet:$PATH DOTNET_ROOT=$HOME/.dotnet
cd /root/work/Spindle/.claude/worktrees/stage7-main-b242e9
for N in 1 2; do
  uptime > /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-rerun/uptime-steady$N-before.txt
  python3 docs/reports/evidence/stage6/steady-kills/steady_kills.py --store postgres --rate 500 --no-load-gate --conn 'Host=127.0.0.1;Port=55499;Username=postgres;Password=pg;Database=postgres' --out /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-rerun/steady-run$N > /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-rerun/steady-run$N.console.log 2>&1
  echo $? > /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-rerun/steady-run$N.exit
  uptime > /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/reports/evidence/stage7/g1-rerun/uptime-steady$N-after.txt
done
