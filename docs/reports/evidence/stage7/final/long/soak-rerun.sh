#!/usr/bin/env bash
# SP-029 rerun of P-06s and the 24-hour P-10 soak on s7-soak-pg (not a Testcontainers server: a reaper cannot delete it).
# Attempt 1 lost its Testcontainers database at 11:14 CET on 2026-12-09, 7 h into the soak (sp029-attempt1/).
W=/root/work/Spindle/.claude/worktrees/stage7-main-b242e9
E=$W/docs/reports/evidence/stage7/final/long
cd "$W" || exit 1
export PATH=$HOME/.dotnet:$PATH
export SP029_PG='Host=127.0.0.1;Port=55499;Username=postgres;Password=pg;Database=postgres'
export SP029_CASES='P-06s P-10' SP029_SOAK_MIN=1440 SP029_SOAK_RATE=280
echo "=== before sp029-rerun $(date -u +%FT%TZ) $(uptime)" >> "$E/uptime.log"
eng/run-sp029.sh "$E/sp029" > "$E/sp029.log" 2>&1; echo $? > "$E/sp029.exit"
echo "=== after sp029-rerun $(date -u +%FT%TZ) $(uptime)" >> "$E/uptime.log"
dotnet build-server shutdown >/dev/null 2>&1
date -u +%FT%TZ > "$E/DONE"
