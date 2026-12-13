#!/usr/bin/env bash
set -u
W=/root/work/Spindle/.claude/worktrees/agent-a1408f9b8dfcac702
L=/tmp/claude-0/-root-work-Spindle/4e0fca4c-863d-4c46-b89e-78afc8c3ba73/scratchpad/wf/logs11
REDIS=127.0.0.1:56411
PG="Host=127.0.0.1;Port=56511;Username=postgres;Password=***"
cd "$W" || exit 1

run() { # $1=tag $2=project $3=testname $4=pg(yes|no)
  local tag=$1 proj=$2 name=$3 pg=$4
  for k in 1 2 3; do
    if [ "$pg" = yes ]; then
      RUNWICK_TEST_REDIS=$REDIS RUNWICK_TEST_PG="$PG" RUNWICK_TEST_TEMPLATE=rw_template_r11 \
        dotnet test tests/Runwick.$proj.Tests --no-build -c Debug --filter "FullyQualifiedName=$name" \
        > "$L/rerun-$tag-$k.log" 2>&1
    else
      env -u RUNWICK_TEST_PG RUNWICK_TEST_REDIS=$REDIS RUNWICK_TEST_TEMPLATE=rw_template_r11 \
        dotnet test tests/Runwick.$proj.Tests --no-build -c Debug --filter "FullyQualifiedName=$name" \
        > "$L/rerun-$tag-$k.log" 2>&1
    fi
    echo "### $tag run $k exit=$? $(date +%T) $(grep -E '^(Passed!|Failed!)' "$L/rerun-$tag-$k.log" | tail -1)"
  done
}

run pg-oneprocess  Postgres "Runwick.Postgres.Tests.DeploymentModeTests.One_process_produces_works_and_controls" yes
run pg-workeronly  Postgres "Runwick.Postgres.Tests.DeploymentModeTests.Worker_only_processes_on_disjoint_queues_take_only_their_own_lane" yes
run pg-peer        Postgres "Runwick.Postgres.Tests.PeerDeploymentModeTests.One_peer_process_produces_works_and_controls" yes
run pg-producer    Postgres "Runwick.Postgres.Tests.DeploymentModeTests.A_producer_only_process_feeds_separate_workers" yes
run sqlite-group   Sqlite   "Runwick.Sqlite.Tests.SqliteWorkflowGroupTests.Finishes_of_several_runs_share_one_commit_and_a_lost_finish_reply_is_settled_by_its_receipt" yes
run redis-resolve  Redis    "Runwick.Redis.Tests.RedisWorkflowResolutionTests.An_all_group_paused_with_partial_progress_gives_one_complete_result_or_an_explicit_timeout_when_its_last_member_races_expiry" yes
run pg-outage-finish Postgres "Runwick.Postgres.Tests.StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay" no
run pg-outage-scaler Postgres "Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes" no
run pg-outage-capacity Postgres "Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound" no
echo "RERUNS DONE $(date +%T)"
