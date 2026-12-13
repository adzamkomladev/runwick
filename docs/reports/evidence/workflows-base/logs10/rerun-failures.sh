#!/usr/bin/env bash
# Step 4: rerun each failing test alone with the same ENV.
set -u
LOGS=/tmp/claude-0/-root-work-Spindle/4e0fca4c-863d-4c46-b89e-78afc8c3ba73/scratchpad/wf/logs10
cd /root/work/Spindle || exit 1
ENVV=(RUNWICK_TEST_REDIS=127.0.0.1:56410 RUNWICK_TEST_PG="Host=127.0.0.1;Port=56510;Username=postgres;Password=***" RUNWICK_TEST_TEMPLATE=rw_template_r10)

run() { # $1 project  $2 test full name  $3 logfile
  local proj=$1 name=$2 log=$3 start end code
  start=$(date +%s)
  env "${ENVV[@]}" dotnet test "tests/$proj" --no-build -c Debug \
      --filter "FullyQualifiedName=$name" \
      --logger "trx;LogFileName=rerun-$log.trx" \
      --results-directory "$LOGS/trx" \
      > "$LOGS/rerun-$log.log" 2>&1
  code=$?
  end=$(date +%s)
  echo "$name exit=$code secs=$((end-start))" >> "$LOGS/rerun-durations.txt"
}

run Runwick.Postgres.Tests Runwick.Postgres.Tests.PeerDeploymentModeTests.A_producer_only_process_feeds_three_worker_processes pg-peer-deploy
run Runwick.Postgres.Tests Runwick.Postgres.Tests.DeploymentModeTests.A_control_only_process_steers_a_separate_worker pg-deploy
run Runwick.Postgres.Tests Runwick.Postgres.Tests.StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay pg-store-outage
run Runwick.Postgres.Tests Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound pg-capacity-outage
run Runwick.Postgres.Tests Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes pg-scaler-outage
run Runwick.Redis.Tests Runwick.Redis.Tests.RedisWorkflowTelemetrySafetyTests.Success_backoff_replay_child_work_and_cancellation_emit_the_frozen_names_units_links_and_counts redis-telemetry-safety
echo "RERUNS DONE"
