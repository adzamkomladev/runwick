Stage 7 G1 (PostgreSQL layout 2) test run. Release build at 131de7b8, clean (0 warn/0 err). HEAD moved to a86e0b7d during the run (docs-only commits by someone else); conformance.sh rebuilt Debug and ran at 6a0034ac.
Host load: start load average: 0.85, 0.94, 1.85; end load average: 1.27, 2.46, 3.93.
Env: PG18 = bench-pg on 55499 (external), PG16 = postgres:16 container g1-pg16 on 55416 (started and removed), Redis = runwick-test-redis (redis:8.2, appendfsync always) on 56379.

Suite | Passed | Failed | Skipped | Duration
Core | 488 | 0 | 0 | 4m14s
Postgres PG18 (external server) | 348 | 3* | 2* | 7m21s
Postgres16 (external server) | 348 | 3* | 2* | 7m35s
Postgres PG18 (Docker-managed, RUNWICK_TEST_PG empty) | 353 | 0 | 0 | 11m13s
Postgres16 (Docker-managed, image postgres:16) | 353 | 0 | 0 | 10m54s
Contract | 533 | 0 | 0 | 9m18s
Outbox | 79 | 0 | 2 | 1m59s
Cli | 21 | 0 | 0 | 18s
AspNetCore | 20 | 0 | 0 | 9s
Dashboard | 57 | 0 | 0 | 20s
Sqlite | 86 | 0 | 0 | 2m21s
Redis (aof always) | 158 | 0 | 0 | 14m44s
Redis.Prototype | 19 | 0 | 0 | 1m41s

* The 3 failures and 2 skips in the external-server runs are environment artifacts, not product bugs: CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound, ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes ("RestartStore needs a container; RUNWICK_TEST_PG points at an external server") and StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay ("WRK-08 needs a Docker-managed server"); skips are the two restart/clock tests. With RUNWICK_TEST_PG empty (as in the earlier p1d-b run) all 353 pass on PG18 and PG16. Those two rows are the real result for the Postgres suite.

Conformance (eng/conformance.sh postgres, 06:20-06:44, exit 1): postgres G-4 NOT PASSED, pass=286 fail=1 partial=1 N/A=34 missing-mandatory=2.
 - RAB-04 (fail) = ReserveAndBeginTests.Cancellation_inside_a_batch_reaches_only_its_own_job: StoreNotAppliedException transient_conflict_exhausted, inner 55P03 "canceling statement due to lock timeout" in PgStore.LockJobAsync (CancelAsync). Rerun alone x3 (Release, PG18): pass, pass, pass. Also passed in the full Postgres runs above (6 runs). So a lock-timeout flake under conformance load; worth a look but not reproducible alone.
 - DASH-07 (partial): WebKit smoke not run (known).
 - Contract run with RUNWICK_TEST_STORES=Postgres shows 9 "No data found for ..." failures (Staging_is_a_stage_span, Redis_stores_each_ended_job_s_stats_row..., With_every_wake_dropped_polling..., Cln01, Cln03, Obs10, A_migrator_refuses_a_store_that_is_ahead..., A_refused_call_stops_the_option..., A_lost_reply_resolves_each_command...). These are Theory tests whose MemberData (e.g. SqliteOnly) is empty for the Postgres-only filter; harness artifact. Rerun of Staging_is_a_stage_span alone x3 with stores=Postgres: fail, fail, fail (same message). The same tests pass in the full Contract run (533/0).
 - Report path: /root/work/Spindle/.claude/worktrees/stage7-main-b242e9/docs/conformance/postgres.md (also regenerated docs/conformance/sqlite.md and redis.md, now showing NOT PASSED because only postgres was run). The script overwrote these tracked files; the worktree is dirty (3 files), uncommitted. Raw TRX/results: /tmp/claude-0/-root-work-Spindle--claude-worktrees-stage7-main-b242e9/306a1228-52f3-4948-bbfb-be497c304614/scratchpad/g1-run/conformance-out
 - The conformance.sh docker step (postgres/docker) passed 7/7.

Deadlocks / orphans: no log in /tmp/claude-0/-root-work-Spindle--claude-worktrees-stage7-main-b242e9/306a1228-52f3-4948-bbfb-be497c304614/scratchpad/g1-run mentions "deadlock", "deadlock detected", 40P01 or "orphan".
Logs: /tmp/claude-0/-root-work-Spindle--claude-worktrees-stage7-main-b242e9/306a1228-52f3-4948-bbfb-be497c304614/scratchpad/g1-run/*.log, *.exit, conformance.log, rerun-RAB04-{1,2,3}.log, rerun-Staging-{1,2,3}.log.
