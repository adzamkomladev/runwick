WF22 attribute-order + SQLite group-commit verification (commit a3eae039)
==========================================================================
Worktree : /root/work/Spindle/.claude/worktrees/agent-a1408f9b8dfcac702
Commit   : a3eae039 "WF22 B review round 4: one attribute counter per attempt across reloads,
           applied-then-failed commit seam, exact identity and receipt assertions"
           (git log --oneline -1 confirmed a3eae039)
Build    : dotnet build Runwick.slnx -c Debug -> Build succeeded, 0 Warning(s), 0 Error(s),
           1m36s. dotnet build-server shutdown run before and after testing.
Env      : RUNWICK_TEST_REDIS=127.0.0.1:56411
           RUNWICK_TEST_PG="Host=127.0.0.1;Port=56511;Username=postgres;Password=***"
           RUNWICK_TEST_TEMPLATE=rw_template_r11
           rw11-redis = redis:8.2 (appendonly yes, appendfsync always, no-appendfsync-on-rewrite no,
           maxmemory-policy noeviction, aof-load-truncated no); rw11-pg = postgres:18 (max_connections=500).
           All suites and reruns run with --no-build -c Debug, strictly one at a time.
Logs     : /tmp/claude-0/-root-work-Spindle/4e0fca4c-863d-4c46-b89e-78afc8c3ba73/scratchpad/wf/logs11/

Runs
----
| # | Run                                                              | Pass | Fail | Skip | Duration |
|---|------------------------------------------------------------------|------|------|------|----------|
| 3a| Sqlite.Tests, filter FullyQualifiedName~SqliteWorkflowGroupTests   |   13 |    1 |    0 | 17 s     |
| 3b| Sqlite.Tests, filter Case=WF44|Case=WF-ATTRIBUTE-ORDER            |   10 |    0 |    1 | 1 m 56 s |
| 3b| Postgres.Tests, filter Case=WF44|Case=WF-ATTRIBUTE-ORDER          |   10 |    0 |    1 | 5 m 56 s |
| 3b| Redis.Tests, filter Case=WF44|Case=WF-ATTRIBUTE-ORDER             |    9 |    0 |    1 | 4 s      |
| 3c| Core.Tests (whole project)                                        |  599 |    0 |    0 | 4 m 26 s |
| 3c| Sqlite.Tests (whole project)                                      |  249 |    1 |    1 | 5 m 38 s |
| 3c| Postgres.Tests (whole project)                                    |  497 |    7 |    4 | 12 m 41 s|
| 3c| Redis.Tests (whole project)                                       |  316 |    1 |    1 | 19 m 6 s |
| 3c| Contract.Tests (whole project)                                    |  558 |    0 |    0 | 43 m 7 s |

Totals (whole projects, 3c): 2219 passed, 9 failed, 6 skipped.
Attribute-order work (3b): 29 passed, 0 failed, 3 skipped (the skip in each store is the
one-million-runs query-budget test, which is skipped by design).

Isolated reruns (step 4, filter on the exact full name, same ENV)
----------------------------------------------------------------
| Test (key)                     | Run 1        | Run 2        | Run 3        |
|--------------------------------|--------------|--------------|--------------|
| pg-oneprocess                  | PASS 3 s     | PASS 2 s     | PASS 3 s     |
| pg-workeronly                  | PASS 3 s     | PASS 3 s     | PASS 4 s     |
| pg-peer                        | PASS 4 s     | PASS 4 s     | PASS 4 s     |
| pg-producer                    | PASS 6 s     | PASS 4 s     | PASS 7 s     |
| sqlite-group                   | PASS 2 s     | PASS 1 s     | PASS 1 s     |
| redis-resolve                  | PASS 21 s    | PASS 20 s    | PASS 20 s    |
| pg-outage-finish (PG unset)    | PASS 31 s    | PASS 30 s    | PASS 30 s    |
| pg-outage-scaler (PG unset)    | PASS 1 m 9 s | PASS 1 m 10 s| PASS 1 m 9 s |
| pg-outage-capacity (PG unset)  | PASS 1 m 36 s| PASS 1 m 34 s| PASS 1 m 37 s|

All 27 isolated reruns passed. No failure reproduced outside the suite runs.

Failures, error output and rerun outcome
----------------------------------------
[1] Runwick.Sqlite.Tests.SqliteWorkflowGroupTests.Finishes_of_several_runs_share_one_commit_and_a_lost_finish_reply_is_settled_by_its_receipt
Failed in: 3a (expected 22 commits, actual 23) and 3c whole project (expected 21, actual 22).
Both failures are the same assertion, line 413: Assert.Equal(commits + 1, runner.Commits).
First 25 lines of error output (3a):
  Failed Runwick.Sqlite.Tests.SqliteWorkflowGroupTests.Finishes_of_several_runs_share_one_commit_and_a_lost_finish_reply_is_settled_by_its_receipt [210 ms]
  Error Message:
   Assert.Equal() Failure: Values differ
Expected: 22
Actual:   23
  Stack Trace:
     at ...SqliteWorkflowGroupTests.Finishes_of_several_runs_share_one_commit_and_a_lost_finish_reply_is_settled_by_its_receipt() in .../tests/Runwick.Sqlite.Tests/SqliteWorkflowGroupTests.cs:line 413
     at ... same method ... line 445
     at ... same method ... line 445
--- End of stack trace from previous location ---
(3c error output is identical apart from Expected: 21 / Actual: 22 and [239 ms].)
Reruns: PASS, PASS, PASS (2 s / 1 s / 1 s). Reproduced twice with other tests running, never
alone. Off-by-one extra commit inside the group window, so not "one commit for four finishes";
this is the only failure that looks like a possible real (timing-sensitive) issue in the change
and is worth a look, but it does not reproduce in isolation.

[2] Runwick.Postgres.Tests.DeploymentModeTests.One_process_produces_works_and_controls
Failed in 3c (1 m 31 s).
First 25 lines of error output:
  Failed Runwick.Postgres.Tests.DeploymentModeTests.One_process_produces_works_and_controls [1 m 31 s]
  Error Message:
   System.TimeoutException : event queue_paused not observed through the cursor
  Stack Trace:
     at Runwick.Postgres.Tests.DeploymentModeTests.ObserveAsync(IServiceProvider reader, String application, String kind, Nullable`1 job) in .../DeploymentModeTests.cs:line 74
     at Runwick.Postgres.Tests.DeploymentModeTests.PauseAsync(DriverFixture f, IServiceProvider control, IServiceProvider reader, String queue) in .../DeploymentModeTests.cs:line 89
     at Runwick.Postgres.Tests.DeploymentModeTests.One_process_produces_works_and_controls() in .../DeploymentModeTests.cs:line 107
     at ... same method ... line 119
     at ... same method ... line 119
--- End of stack trace from previous location ---
Reruns: PASS, PASS, PASS (3 s / 2 s / 3 s). Load flake.

[3] Runwick.Postgres.Tests.DeploymentModeTests.Worker_only_processes_on_disjoint_queues_take_only_their_own_lane
Failed in 3c (1 m 32 s).
First 25 lines of error output:
  Failed Runwick.Postgres.Tests.DeploymentModeTests.Worker_only_processes_on_disjoint_queues_take_only_their_own_lane [1 m 32 s]
  Error Message:
   System.TimeoutException : event queue_paused not observed through the cursor
  Stack Trace:
     at Runwick.Postgres.Tests.DeploymentModeTests.ObserveAsync(...) in .../DeploymentModeTests.cs:line 74
     at Runwick.Postgres.Tests.DeploymentModeTests.PauseAsync(...) in .../DeploymentModeTests.cs:line 89
     at Runwick.Postgres.Tests.DeploymentModeTests.Worker_only_processes_on_disjoint_queues_take_only_their_own_lane() in .../DeploymentModeTests.cs:line 188
     at ... same method ... line 198 (x5)
--- End of stack trace from previous location ---
Reruns: PASS, PASS, PASS (3 s / 3 s / 4 s). Load flake.

[4] Runwick.Postgres.Tests.PeerDeploymentModeTests.One_peer_process_produces_works_and_controls
Failed in 3c (3 m 5 s).
First 25 lines of error output:
  Failed Runwick.Postgres.Tests.PeerDeploymentModeTests.One_peer_process_produces_works_and_controls [3 m 5 s]
  Error Message:
   Runwick.Harness.Peer.PeerCommandException : Peer command 'workerObserve' failed: TimeoutException: event queue_paused not observed through the cursor
  Stack Trace:
     at Runwick.Harness.Peer.PeerClient.SendAsync(String cmd, JsonObject args, Nullable`1 timeout) in .../Runwick.Harness/Peer/PeerClient.cs:line 125
     at Runwick.Postgres.Tests.PeerDeploymentModeTests.PeerWorkerHandle.ObserveAsync(String kind, Nullable`1 job) in .../PeerDeploymentModeTests.cs:line 80
     at Runwick.Postgres.Tests.PeerDeploymentModeTests.One_peer_process_produces_works_and_controls() in .../PeerDeploymentModeTests.cs:line 156
     at ... same method ... line 177
--- End of stack trace from previous location ---
Reruns: PASS, PASS, PASS (4 s / 4 s / 4 s). Load flake (same queue_paused observation timeout).

[5] Runwick.Postgres.Tests.DeploymentModeTests.A_producer_only_process_feeds_separate_workers
Failed in 3c (1 m 31 s).
First 25 lines of error output:
  Failed Runwick.Postgres.Tests.DeploymentModeTests.A_producer_only_process_feeds_separate_workers [1 m 31 s]
  Error Message:
   System.TimeoutException : event queue_paused not observed through the cursor
  Stack Trace:
     at Runwick.Postgres.Tests.DeploymentModeTests.ObserveAsync(...) in .../DeploymentModeTests.cs:line 74
     at Runwick.Postgres.Tests.DeploymentModeTests.PauseAsync(...) in .../DeploymentModeTests.cs:line 89
     at Runwick.Postgres.Tests.DeploymentModeTests.A_producer_only_process_feeds_separate_workers() in .../DeploymentModeTests.cs:line 151
     at ... same method ... line 154 (x4)
--- End of stack trace from previous location ---
Reruns: PASS, PASS, PASS (6 s / 4 s / 7 s). Load flake (same family as the known
A_producer_only... flake, different test name).

[6] Runwick.Postgres.Tests.StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay
Failed in 3c (318 ms) because RUNWICK_TEST_PG was set to the external rw11-pg.
First 25 lines of error output:
  Failed Runwick.Postgres.Tests.StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay [318 ms]
  Error Message:
   WRK-08 needs a Docker-managed server (no RUNWICK_TEST_PG)
  Stack Trace:
     at Runwick.Postgres.Tests.StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay() in .../WorkerFaultTests.cs:line 618
     at ... same method ... line 670
--- End of stack trace from previous location ---
Rerun with RUNWICK_TEST_PG unset: PASS, PASS, PASS (31 s / 30 s / 30 s). Environmental,
not a product failure.

[7] Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes
Failed in 3c (6 s), same cause (external PG).
First 25 lines of error output:
  Failed Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes [6 s]
  Error Message:
   System.InvalidOperationException : RestartStore needs a container; RUNWICK_TEST_PG points at an external server.
  Stack Trace:
     at Runwick.Harness.Store.TestDatabase.RestartAsync(RestartMode mode, TimeSpan downtime) in .../Runwick.Harness/Store/TestDatabase.cs:line 195
     at Runwick.Harness.Store.DriverFixture.RestartStore(RestartMode mode, TimeSpan downtime) in .../Runwick.Harness/Store/DriverFixture.cs:line 179
     at Runwick.Postgres.Tests.ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes() in .../ScalerCaseTests.cs:line 466
     at ... same method ... line 470
     at ... same method ... line 483 (x2)
--- End of stack trace from previous location ---
Rerun with RUNWICK_TEST_PG unset: PASS, PASS, PASS (1 m 9 s / 1 m 10 s / 1 m 9 s).

[8] Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound
Failed in 3c (5 s), same cause (external PG).
First 25 lines of error output:
  Failed Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound [5 s]
  Error Message:
   System.InvalidOperationException : RestartStore needs a container; RUNWICK_TEST_PG points at an external server.
  Stack Trace:
     at Runwick.Harness.Store.TestDatabase.RestartAsync(...) in .../TestDatabase.cs:line 195
     at Runwick.Harness.Store.DriverFixture.RestartStore(...) in .../DriverFixture.cs:line 179
     at Runwick.Postgres.Tests.CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound() in .../CapacityFaultTests.cs:line 386
     at ... same method ... line 391
     at ... same method ... line 403 (x2)
--- End of stack trace from previous location ---
Rerun with RUNWICK_TEST_PG unset: PASS, PASS, PASS (1 m 36 s / 1 m 34 s / 1 m 37 s).

[9] Runwick.Redis.Tests.RedisWorkflowResolutionTests.An_all_group_paused_with_partial_progress_gives_one_complete_result_or_an_explicit_timeout_when_its_last_member_races_expiry
Failed in 3c (17 s).
First 25 lines of error output:
  Failed Runwick.Redis.Tests.RedisWorkflowResolutionTests.An_all_group_paused_with_partial_progress_gives_one_complete_result_or_an_explicit_timeout_when_its_last_member_races_expiry [17 s]
  Error Message:
   stale_revision
  Stack Trace:
     at Runwick.Harness.Workflows.WorkflowResolutionTestsBase.An_all_group_paused_with_partial_progress_gives_one_complete_result_or_an_explicit_timeout_when_its_last_member_races_expiry() in .../Runwick.Harness/Workflows/WorkflowResolutionTests.cs:line 485
     at ... same method ... line 512
     at ... same method ... line 512
--- End of stack trace from previous location ---
Reruns: PASS, PASS, PASS (21 s / 20 s / 20 s). Load flake (single stale_revision under
concurrent suite load; the contract/Sqlite/Postgres variants of the same test passed).

Cleanup
-------
docker rm -f rw11-redis rw11-pg done; no container named rw11* remains. The testcontainers
resource reaper cleaned up the Docker-managed PostgreSQL it created for the three unset-PG
outage reruns (an orphan "epic_mclean" postgres:18 had already been reaped by the time cleanup
ran). dotnet build-server shutdown run afterwards. Working tree left unmodified
(git status --porcelain empty); no commits, no branch changes.

Summary
-------
The commit builds clean. Attribute-order tests (WF44 / WF-ATTRIBUTE-ORDER) pass on all three
stores with no failures. Whole-project runs: 2219 passed, 9 failed, 6 skipped; every one of the
9 failures passed 3/3 when rerun alone. Eight are known-style load/environment issues (4 PG
deployment-mode queue_paused observation timeouts, 1 Redis stale_revision, 3 PostgreSQL outage
tests that need RUNWICK_TEST_PG unset). The one item worth investigating is the SQLite group
test: it failed the "finishes of several runs share one commit" assertion twice whenever other
tests were running (one extra commit observed in the group window) and passed 3/3 alone.
