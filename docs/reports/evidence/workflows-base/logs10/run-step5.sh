#!/usr/bin/env bash
set -u
LOGS=/tmp/claude-0/-root-work-Spindle/4e0fca4c-863d-4c46-b89e-78afc8c3ba73/scratchpad/wf/logs10
cd /root/work/Spindle || exit 1
ENVV=(RUNWICK_TEST_REDIS=127.0.0.1:56410 RUNWICK_TEST_PG="Host=127.0.0.1;Port=56510;Username=postgres;Password=***" RUNWICK_TEST_TEMPLATE=rw_template_r10)

s=$(date +%s)
node docs/Runwick.Docs/scripts/sync-snippets.mjs --check > "$LOGS/step5-sync-snippets.log" 2>&1
echo "sync-snippets exit=$? secs=$(( $(date +%s) - s ))" | tee -a "$LOGS/step5-results.txt"

s=$(date +%s)
bash eng/check-package-graph.sh > "$LOGS/step5-package-graph.log" 2>&1
echo "check-package-graph exit=$? secs=$(( $(date +%s) - s ))" | tee -a "$LOGS/step5-results.txt"

s=$(date +%s)
env "${ENVV[@]}" dotnet run --project samples/Runwick.Samples.Workflows > "$LOGS/step5-sample-workflows.log" 2>&1
echo "sample-workflows exit=$? secs=$(( $(date +%s) - s ))" | tee -a "$LOGS/step5-results.txt"
echo "STEP5 DONE"
