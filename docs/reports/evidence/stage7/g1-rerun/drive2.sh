#!/bin/bash
# Two extra PostgreSQL 500/s steady runs with worker kills, busy-host (--no-load-gate), one after the other.
export PATH=$HOME/.dotnet:$PATH DOTNET_ROOT=$HOME/.dotnet
B=/root/work/Spindle/.claude/worktrees/stage7-main-b242e9; E=$B/docs/reports/evidence/stage7/g1-rerun
cd $B
for N in a b; do
  uptime > $E/uptime-steady-$N-before.txt
  python3 docs/reports/evidence/stage6/steady-kills/steady_kills.py --store postgres --rate 500 --no-load-gate --conn 'Host=127.0.0.1;Port=55499;Username=postgres;Password=pg;Database=postgres' --out $E/steady-$N > $E/steady-$N.console.log 2>&1
  echo $? > $E/steady-$N.exit
  uptime > $E/uptime-steady-$N-after.txt
done
date > $E/DONE
