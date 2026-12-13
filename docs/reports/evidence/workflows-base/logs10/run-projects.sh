#!/usr/bin/env bash
# Sequential runner for all Runwick test projects.
set -u
LOGS=/tmp/claude-0/-root-work-Spindle/4e0fca4c-863d-4c46-b89e-78afc8c3ba73/scratchpad/wf/logs10
cd /root/work/Spindle || exit 1
ENVV=(RUNWICK_TEST_REDIS=127.0.0.1:56410 RUNWICK_TEST_PG="Host=127.0.0.1;Port=56510;Username=postgres;Password=***" RUNWICK_TEST_TEMPLATE=rw_template_r10)
PROJECTS="Runwick.Core.Tests Runwick.Contract.Tests Runwick.Postgres.Tests Runwick.Sqlite.Tests Runwick.Redis.Tests Runwick.AspNetCore.Tests Runwick.Cli.Tests Runwick.Outbox.Tests Runwick.Dashboard.Tests"
for p in $PROJECTS; do
  short=${p%.Tests}
  start=$(date +%s)
  env "${ENVV[@]}" dotnet test "tests/$p" --no-build -c Debug \
      --logger "trx;LogFileName=$p.trx" \
      --results-directory "$LOGS/trx" \
      > "$LOGS/$p.log" 2>&1
  code=$?
  end=$(date +%s)
  echo "$p exit=$code secs=$((end-start))" >> "$LOGS/durations.txt"
done
echo "ALL PROJECTS DONE"
