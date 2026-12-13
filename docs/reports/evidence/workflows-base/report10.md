Runwick test-suite report
=====================
Repo:    /root/work/Spindle
Branch:  workflows/b0
Commit:  3a923494  ("Merge B8 coverage: reference model and race sweeps")
Build:   dotnet build Runwick.slnx -c Debug -> succeeded, 0 warnings, 0 errors
Env:     RUNWICK_TEST_REDIS=127.0.0.1:56410
         RUNWICK_TEST_PG="Host=127.0.0.1;Port=56510;Username=postgres;Password=***"
         RUNWICK_TEST_TEMPLATE=rw_template_r10
Logs:    /tmp/claude-0/-root-work-Spindle/4e0fca4c-863d-4c46-b89e-78afc8c3ba73/scratchpad/wf/logs10/

Per-project results (whole project, --no-build -c Debug, run one at a time)
----------------------------------------------------------------------------
Project                     Passed   Failed   Skipped   Total   Duration
Runwick.Core.Tests             598        0         0     598    4 m 39 s
Runwick.Contract.Tests         558        0         0     558   40 m 21 s
Runwick.Postgres.Tests         496        5         4     505   11 m 16 s
Runwick.Sqlite.Tests           233        0         1     234    5 m  6 s
Runwick.Redis.Tests            313        1         1     315   20 m 15 s
Runwick.AspNetCore.Tests        69        0         0      69    1 m 45 s
Runwick.Cli.Tests               36        0         0      36       30 s
Runwick.Outbox.Tests            87        0         2      89    2 m 10 s
Runwick.Dashboard.Tests        114        0         0     114    2 m  1 s
----------------------------------------------------------------------------
Totals                        2504        6         8    2518

Six failed tests in two projects (Postgres 5, Redis 1). Each was rerun once,
alone, with the same ENV and an exact FullyQualifiedName filter.


Failure 1 (Postgres) - FLAKY, passes alone
------------------------------------------
Full name:
Runwick.Postgres.Tests.PeerDeploymentModeTests.A_producer_only_process_feeds_three_worker_processes

First 15 lines of the error:
  Failed Runwick.Postgres.Tests.PeerDeploymentModeTests.A_producer_only_process_feeds_three_worker_processes [3 m 10 s]
  Error Message:
   Runwick.Harness.Peer.PeerCommandException : Peer command 'workerObserve' failed: TimeoutException: event queue_paused not observed through the cursor
  Stack Trace:
     at Runwick.Harness.Peer.PeerClient.SendAsync(String cmd, JsonObject args, Nullable`1 timeout) in /root/work/Spindle/tests/Runwick.Harness/Peer/PeerClient.cs:line 125
   at Runwick.Postgres.Tests.PeerDeploymentModeTests.PeerWorkerHandle.ObserveAsync(String kind, Nullable`1 job) in /root/work/Spindle/tests/Runwick.Postgres.Tests/PeerDeploymentModeTests.cs:line 80
   at Runwick.Postgres.Tests.PeerDeploymentModeTests.PauseAsync(DriverFixture f, IServiceProvider control, PeerWorkerHandle observer, String queue) in /root/work/Spindle/tests/Runwick.Postgres.Tests/PeerDeploymentModeTests.cs:line 138
   at Runwick.Postgres.Tests.PeerDeploymentModeTests.A_producer_only_process_feeds_three_worker_processes() in /root/work/Spindle/tests/Runwick.Postgres.Tests/PeerDeploymentModeTests.cs:line 224
   at Runwick.Postgres.Tests.PeerDeploymentModeTests.A_producer_only_process_feeds_three_worker_processes() in /root/work/Spindle/tests/Runwick.Postgres.Tests/PeerDeploymentModeTests.cs:line 230
   at Runwick.Postgres.Tests.PeerDeploymentModeTests.A_producer_only_process_feeds_three_worker_processes() in /root/work/Spindle/tests/Runwick.Postgres.Tests/PeerDeploymentModeTests.cs:line 230
  --- End of stack trace from previous location ---
  [xUnit.net 00:07:06.91]     Runwick.Postgres.Tests.DeploymentModeTests.A_control_only_process_steers_a_separate_worker [FAIL]

Step 4 rerun: PASSED (1 passed, 0 failed, 0 skipped, 7 s)
=> flaky under load; not a real failure.


Failure 2 (Postgres) - FLAKY, passes alone
------------------------------------------
Full name:
Runwick.Postgres.Tests.DeploymentModeTests.A_control_only_process_steers_a_separate_worker

First 15 lines of the error:
  Failed Runwick.Postgres.Tests.DeploymentModeTests.A_control_only_process_steers_a_separate_worker [1 m 35 s]
  Error Message:
   System.TimeoutException : event queue_paused not observed through the cursor
  Stack Trace:
     at Runwick.Postgres.Tests.DeploymentModeTests.ObserveAsync(IServiceProvider reader, String application, String kind, Nullable`1 job) in /root/work/Spindle/tests/Runwick.Postgres.Tests/DeploymentModeTests.cs:line 74
   at Runwick.Postgres.Tests.DeploymentModeTests.PauseAsync(DriverFixture f, IServiceProvider control, IServiceProvider reader, String queue) in /root/work/Spindle/tests/Runwick.Postgres.Tests/DeploymentModeTests.cs:line 89
   at Runwick.Postgres.Tests.DeploymentModeTests.A_control_only_process_steers_a_separate_worker() in /root/work/Spindle/tests/Runwick.Postgres.Tests/DeploymentModeTests.cs:line 213
   at Runwick.Postgres.Tests.DeploymentModeTests.A_control_only_process_steers_a_separate_worker() in /root/work/Spindle/tests/Runwick.Postgres.Tests/DeploymentModeTests.cs:line 250
   at Runwick.Postgres.Tests.DeploymentModeTests.A_control_only_process_steers_a_separate_worker() in /root/work/Spindle/tests/Runwick.Postgres.Tests/DeploymentModeTests.cs:line 250
   at Runwick.Postgres.Tests.DeploymentModeTests.A_control_only_process_steers_a_separate_worker() in /root/work/Spindle/tests/Runwick.Postgres.Tests/DeploymentModeTests.cs:line 250
  --- End of stack trace from previous location ---
  [xUnit.net 00:07:33.61]     Runwick.Postgres.Tests.HarnessSelfTests.Store_restart_keeps_data_and_clients_reconnect [SKIP]

Step 4 rerun: PASSED (1 passed, 0 failed, 0 skipped, 7 s)
=> flaky under load; not a real failure.


Failure 3 (Postgres) - REAL (environment-blocked: test needs a Docker-managed store)
---------------------------------------------------------------------------------
Full name:
Runwick.Postgres.Tests.StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay

First 15 lines of the error:
  Failed Runwick.Postgres.Tests.StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay [204 ms]
  Error Message:
   WRK-08 needs a Docker-managed server (no RUNWICK_TEST_PG)
  Stack Trace:
     at Runwick.Postgres.Tests.StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay() in /root/work/Spindle/tests/Runwick.Postgres.Tests/WorkerFaultTests.cs:line 618
   at Runwick.Postgres.Tests.StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay() in /root/work/Spindle/tests/Runwick.Postgres.Tests/WorkerFaultTests.cs:line 670
  --- End of stack trace from previous location ---
  [xUnit.net 00:09:37.32]     Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound [FAIL]

Step 4 rerun: FAILED, same error (1 failed, 0 passed, 0 skipped, 1 s)
=> real failure under the mandated external-PG environment; the test kills and
   restarts the database container, which requires the harness to own the
   container (Testcontainers), not an explicitly supplied RUNWICK_TEST_PG.


Failure 4 (Postgres) - REAL (environment-blocked: test needs a Docker-managed store)
---------------------------------------------------------------------------------
Full name:
Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound

First 15 lines of the error:
  Failed Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound [5 s]
  Error Message:
   System.InvalidOperationException : RestartStore needs a container; RUNWICK_TEST_PG points at an external server.
  Stack Trace:
     at Runwick.Harness.Store.TestDatabase.RestartAsync(RestartMode mode, TimeSpan downtime) in /root/work/Spindle/tests/Runwick.Harness/Store/TestDatabase.cs:line 195
   at Runwick.Harness.Store.DriverFixture.RestartStore(RestartMode mode, TimeSpan downtime) in /root/work/Spindle/tests/Runwick.Harness/Store/DriverFixture.cs:line 179
   at Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound() in /root/work/Spindle/tests/Runwick.Postgres.Tests/CapacityFaultTests.cs:line 386
   at Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound() in /root/work/Spindle/tests/Runwick.Postgres.Tests/CapacityFaultTests.cs:line 391
   at Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound() in /root/work/Spindle/tests/Runwick.Postgres.Tests/CapacityFaultTests.cs:line 403
   at Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound() in /root/work/Spindle/tests/Runwick.Postgres.Tests/CapacityFaultTests.cs:line 403
  --- End of stack trace from previous location ---
  [xUnit.net 00:09:43.96]     Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes [FAIL]

Step 4 rerun: FAILED, same error (1 failed, 0 passed, 0 skipped, 7 s)
=> real failure under the mandated external-PG environment (RestartStore requires
   a harness-owned container).


Failure 5 (Postgres) - REAL (environment-blocked: test needs a Docker-managed store)
---------------------------------------------------------------------------------
Full name:
Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes

First 15 lines of the error:
  Failed Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes [6 s]
  Error Message:
   System.InvalidOperationException : RestartStore needs a container; RUNWICK_TEST_PG points at an external server.
  Stack Trace:
     at Runwick.Harness.Store.TestDatabase.RestartAsync(RestartMode mode, TimeSpan downtime) in /root/work/Spindle/tests/Runwick.Harness/Store/TestDatabase.cs:line 195
   at Runwick.Harness.Store.DriverFixture.RestartStore(RestartMode mode, TimeSpan downtime) in /root/work/Spindle/tests/Runwick.Harness/Store/DriverFixture.cs:line 179
   at Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes() in /root/work/Spindle/tests/Runwick.Postgres.Tests/ScalerCaseTests.cs:line 466
   at Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes() in /root/work/Spindle/tests/Runwick.Postgres.Tests/ScalerCaseTests.cs:line 470
   at Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes() in /root/work/Spindle/tests/Runwick.Postgres.Tests/ScalerCaseTests.cs:line 483
   at Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes() in /root/work/Spindle/tests/Runwick.Postgres.Tests/ScalerCaseTests.cs:line 483
  --- End of stack trace from previous location ---
  Results File: .../logs10/trx/Runwick.Postgres.Tests.trx

Step 4 rerun: FAILED, same error (1 failed, 0 passed, 0 skipped, 8 s)
=> real failure under the mandated external-PG environment (RestartStore requires
   a harness-owned container).


Failure 6 (Redis) - FLAKY, passes alone
---------------------------------------
Full name:
Runwick.Redis.Tests.RedisWorkflowTelemetrySafetyTests.Success_backoff_replay_child_work_and_cancellation_emit_the_frozen_names_units_links_and_counts

First 15 lines of the error:
  Failed Runwick.Redis.Tests.RedisWorkflowTelemetrySafetyTests.Success_backoff_replay_child_work_and_cancellation_emit_the_frozen_names_units_links_and_counts [2 m 2 s]
  Error Message:
   System.TimeoutException : timed out waiting for every workflow span closed
  Stack Trace:
     at Runwick.Harness.Engine.WorkerHost.WaitUntil(Func`1 condition, TimeSpan timeout, String what) in /root/work/Spindle/tests/Runwick.Harness/Engine/WorkerHost.cs:line 184
   at Runwick.Harness.Workflows.WorkflowTelemetrySafetyTestsBase.Success_backoff_replay_child_work_and_cancellation_emit_the_frozen_names_units_links_and_counts() in /root/work/Spindle/tests/Runwick.Harness/Workflows/WorkflowTelemetrySafetyTests.cs:line 649
   at Runwick.Harness.Workflows.WorkflowTelemetrySafetyTestsBase.Success_backoff_replay_child_work_and_cancellation_emit_the_frozen_names_units_links_and_counts() in /root/work/Spindle/tests/Runwick.Harness/Workflows/WorkflowTelemetrySafetyTests.cs:line 667
   at Runwick.Harness.Workflows.WorkflowTelemetrySafetyTestsBase.Success_backoff_replay_child_work_and_cancellation_emit_the_frozen_names_units_links_and_counts() in /root/work/Spindle/tests/Runwick.Harness/Workflows/WorkflowTelemetrySafetyTests.cs:line 667
  --- End of stack trace from previous location ---
  [xUnit.net 00:13:06.77]     Runwick.Redis.Tests.RedisWorkflowAnalysisTests.Attribute_lookup_with_one_million_runs_stored_stays_inside_the_query_budget [SKIP]

Step 4 rerun: PASSED (1 passed, 0 failed, 0 skipped, 2 s)
=> flaky under load; not a real failure.

Note on the two known load flakes: PlanGuardTests.Only_driver_owned_function_calls_
run_the_guard (Core) and the Redis Kill_9 crash test (store_recovering) both passed
in their full-project runs, so neither was reported as a failure.


Step 5 results
--------------
1) node docs/Runwick.Docs/scripts/sync-snippets.mjs --check
   exit 0 (0 s). Output: "Snippets match their compiled regions."

2) bash eng/check-package-graph.sh
   exit 0 (1 s). Output: "package graph OK (13 packages built, 0 reserved)"

3) dotnet run --project samples/Runwick.Samples.Workflows   (with the test ENV)
   exit 0 (15 s). Output:
     started run 01a26b8f-4a12-7423-91ab-bad292ec09a8 (new: True)
     charged; the run is parked and waiting for approval
     approval signal: Accepted
     warn: Runwick.Samples.Workflows.SendReceiptHandler[0]
           Receipt sent for order d1fa96e4-dd28-4acf-a65b-0f16a2374616.
     Completed: shipped, parcels [parcel-bookx1, parcel-penx3]
     payment provider saw 1 charge


Cleanup
-------
Containers rw10-redis and rw10-pg removed (docker rm -f); no container whose
name starts with rw10 remains. dotnet build-server shutdown run afterwards.


Run notes
---------
- No product code, tests, or git state were modified; no commits, no branch changes.
- A very small amount of parallelism existed only in the sense that another
  unrelated agent session was running its own worktree tests on the same host
  during parts of this run (visible in host load); each Runwick project here was
  still run strictly one at a time.
- Contract.Tests took 40 m 21 s and produced no output until completion; this is
  the project's normal (slow) behavior, not a hang.
- On the very first attempt, the orchestration wrapper that launched the runner
  was terminated by its own 5-minute timeout while Contract.Tests was in flight.
  That partial attempt's store state was dropped (leftover databases and Redis
  keys cleared), Core.Tests' completed result was kept, and Contract.Tests was
  re-run from scratch; only the completed run above is reported.
- The three "RestartStore needs a container" / "WRK-08" failures are structural
  for any run that supplies RUNWICK_TEST_PG as an external server (as this task
  mandates): those tests restart the store and therefore require a
  harness-owned Docker container.
