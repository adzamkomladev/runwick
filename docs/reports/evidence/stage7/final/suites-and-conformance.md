# Phase 5 final suites and conformance (4d677fdf)

Build (Release): succeeded, 0 warnings, 0 errors, 2m12s.
Note: step 3 logs (/tmp/claude-0/-root-work-Spindle/bac08eb5-8cb8-482e-8771-e6596c657e98/scratchpad/p5/suites/<name>.log) came out empty because of my `tee | tail -0` pipe; the .trx files in /tmp/claude-0/-root-work-Spindle/bac08eb5-8cb8-482e-8771-e6596c657e98/scratchpad/p5/suites/trx are authoritative and the numbers below come from them.

## Suites (trx: total / passed / failed / not-executed, wall time)
| Suite | Result | Time |
|---|---|---|
| Sqlite.Tests | 87 / 87 / 0 / 0 | 2m10s |
| Core.Tests | 488 / 488 / 0 / 0 (meets 488+) | 4m34s |
| Contract.Tests, STORES=Sqlite | 190 total, 181 pass, 4 "fail", 5 skipped | 3m32s |
| Outbox.Tests | 81 total, 79 pass, 0 fail, 2 skipped | 2m27s |
| Cli.Tests | 21 / 21 / 0 | 29s |
| AspNetCore.Tests | 20 / 20 / 0 | 15s |
| Dashboard.Tests | 57 / 57 / 0 | 33s |
| Postgres.Tests | 355 total, 349 pass, 3 fail, 3 skipped (353+ met) | 9m32s |
| Contract.Tests, STORES=Redis | 191 total, 182 pass, 4 "fail", 5 skipped | 6m29s |
| Redis.Tests | 158 / 158 / 0 (meets 158+) | 35m24s (busy host) |

## Failing tests
Contract (Sqlite, 4) and Contract (Redis, 4): every one is the message "No data found for <test>". These are theories whose data rows are all for the other store kind, so the RUNWICK_TEST_STORES filter leaves them empty. They are not behaviour failures.
- Sqlite run: JobStatsContractTests.Redis_stores_each_ended_job_s_stats_row_when_it_ends; ManagementContractTests.A_read_the_caller_cancels_is_a_cancellation_not_an_unavailable_store; FinishAndClaimContractTests.A_lost_reply_resolves_each_command_by_its_own_id_and_nothing_runs_twice; FinishAndClaimContractTests.A_refused_call_stops_the_option_and_separate_calls_finish_everything
- Redis run: ScheduleContractTests.A_lost_materialization_reply_keeps_the_same_command; ManagementContractTests.A_read_the_caller_cancels_...; TelemetryContractTests.Staging_is_a_stage_span; UpgradeContractTests.A_new_store_identity_refuses_everything_bound_to_the_old_one
- The same "No data found" rows reproduced in the conformance run (Redis: same 4). I did not rerun these (deterministic, filter artifact).

Postgres (3 failures) were caused by my setup: I set RUNWICK_TEST_PG to the s7-pg container, but these tests restart the store and need a Docker-managed server ("RestartStore needs a container" / "WRK-08 needs a Docker-managed server").
Rerun 3 times each with RUNWICK_TEST_PG unset (Testcontainers), all three tests together:
- StoreOutageTests.Store_outage_after_handler_success_resolves_every_finish_without_replay: pass, pass, pass
- CapacityOutageTests.Outage_under_load_keeps_every_queue_within_its_bound: pass, pass, pass
- ScalerOutageTests.A_store_outage_freezes_automatic_targets_with_pending_finishes: pass, pass, pass
(Each rerun: 3/3 passed, about 3m each.) RAB-04 and CAP-10 did not fail.

## Conformance (eng/conformance.sh, fresh artifacts/conformance; log in conformance.log and conformance-full.log)
- sqlite: G-4 PASS, pass=163 fail=0 partial=0 not-run=0 N/A=159. No non-pass cases.
- redis: G-4 PASS, pass=162 fail=0 partial=0 not-run=0 N/A=160. No non-pass cases.
- postgres: G-4 NOT PASSED, pass=287 fail=0 partial=1 not-run=0 N/A=34, missing-mandatory=1, problems=1.
  - Non-pass case: DASH-07 partial (Chromium and Firefox pass, WebKit not run, SP-024) - the expected one.
  - The "problems=1" hidden-skip/registry entry: RetentionCleanupContractTests.Cln03_a_failed_batch_records_its_error_and_the_next_resumes_without_double_counting ("Data is NonPostgres: SQLite and Redis"). This is the only thing besides DASH-07 blocking G-4 for postgres. It is not a failing test; it is a registry check on a theory with no PostgreSQL rows (CLN-03 itself shows pass via RetentionTests.Cln03_...).
- Conformance suite-level lines: contract Redis 182 pass / 4 "No data found" / 5 skip; Redis.Tests 158 pass.
- Side effect: docs/conformance/{postgres,redis,sqlite}.md are modified in the worktree (expected).

## Uptime / load
Load average (1 min) ranged from about 6 to 28 across steps (start 15.95/28.11/32.37; later 5-25), host busy with other tix4u containers throughout. Full log: /tmp/claude-0/-root-work-Spindle/bac08eb5-8cb8-482e-8771-e6596c657e98/scratchpad/p5/suites/uptime.log.

Databases s7-pg and s7-redis removed. dotnet build-server shut down.

## Correction (main session)
The PostgreSQL "problems=1" entry was not the CLN-03 theory (that row is in norows.csv). It was the opt-in
ProtocolDesyncStressTests run, skipped without an exemption row. The row was added to docs/conformance/exemptions.csv and
`eng/conformance.sh --report-only` rebuilt the reports: postgres pass=287 fail=0 partial=1 (DASH-07 WebKit) problems=0;
sqlite and redis G-4 PASS.
