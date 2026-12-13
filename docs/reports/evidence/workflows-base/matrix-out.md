# WF01–WF44 coverage matrix (read-only mapping)

Branch workflows/b0 at d5c00c91. Built by reading the tests, csproj files and scripts. Nothing was built or run, so "covered" means "a test exists whose body checks this", not "it passes today".

## How to read this

Status per clause: **C** covered, **P** partial (exists but narrower than the clause, or only on some stores, or only in the in-memory engine), **M** missing (no test found).

Store verdict per case follows one rule: covered = every clause has a real-store test on that store; partial = some do; missing = none do. The "Core" in-memory store (Runwick.Testing harness) is **not** a provider. It is listed as "core" and never counts toward a store verdict, except for engine-only behaviour that does not touch a store (noted per case).

### Where tests actually run (this decides most verdicts)

| Test group | PostgreSQL | SQLite | Redis |
|---|---|---|---|
| WT = WorkflowTestsBase (first proof, fence, signal race, timer, mismatch, WF03, WF04) | yes | yes | **no** (own RW copies of most) |
| WS = WorkflowSafetyTestsBase | yes | yes | yes |
| WL = WorkflowLifecycleTestsBase (any/all/FIFO, cancel, deadline, children, version filter, patch, continue, recovery x4) | yes | yes | **no** (own RW subset) |
| WC = WorkflowControlTestsBase (pause, retry, supply, rerun, fork, edit, compensation x3, bulk, attributes) | yes | yes | **no** (only RW.Controls_pause_resume_retry_and_cancel) |
| WM = WorkflowManagementTestsBase (session, grants, signals binding, fork queues, retention) | yes | yes | yes |
| WTel = WorkflowTelemetryTestsBase (+ BoundedReads) | yes | yes | yes |
| WSD = WorkflowStoreDataTestsBase | yes | yes | yes |
| API = WorkflowApiTests, CLI = CliWorkflowTests, DASH = WorkflowPageTests, E2E = e2e/workflows.js | **PostgreSQL only** (DriverFixture default; e2e needs RUNWICK_DASH_PG) | no | no |
| Contract.Tests | no workflow test at all | no | no |
| ReferenceModel | no workflow model | no | no |
| Harness.Peer (real process kill) and PgFaultProxy / Cx.ReplyLoss | used by no workflow test | | |

Other abbreviations. Core: CH = WorkflowHarnessTests.Fixture, CS = WorkflowSuspensionTests (MemoryStore and Probe classes), AN = WorkflowAnalyzerTests, TEL = TelemetryTests, OPS = OpsAssetTests. Providers: RW = RedisWorkflowTests, RWI = RedisWorkflowIndexTests, SQT = SqliteWorkflowTransactionTests, PGT = WorkflowTransactionStepTests, PSP = WorkflowStartPathTests (PG only), OB = WorkflowOutboxTests (destination PG only). Test names are given as `Group.Method`, shortened with `…` only where long; every name is unique inside its file.

Note on trait names: the tests carry `Case` traits (WF08, WF35, WF36 …) but the author's numbers do not follow the plan (trait WF35 is on pause/resume, WF36–38 on any/all/FIFO, which the plan numbers WF36, WF37 and WF25). This matrix maps by behaviour, not by trait.

Kill points in tests are in-process (a worker host is stopped or blocked). No workflow test kills a process, power-cuts Redis, or injects a lost reply. The one Redis write-interruption test covers signals only.

---

## Per-case clause tables

### WF01 contracts and registration (also the imperative-authoring WF01 check)

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Compile guide and syntax samples | P | docs snippet compile check (samples/Runwick.Docs.Snippets, sync-snippets.mjs), samples/Runwick.Samples.Workflows | Build-time only. Not a test, not in any test project, no CI step. |
| Two versions coexist, only the matching handler runs; unsupported workers cannot claim | C (PG, SQ) / M (RD) | WL.A_worker_never_claims_an_unregistered_version… | Redis does not run WL; RW has no capability-filter test. Core cannot test it (spec 24 §20.3). |
| Duplicate names, invalid keys, ambiguous types, unsupported serializers, no handler | M | none (nothing references InvalidWorkflow, EarlyErrors, the capability-number clash or [WorkflowTimeout] validation) | All registration errors in WorkflowDefinition.cs are untested. |
| Producer-only and management-only hosts | P | WM.A_host_that_runs_no_workflows… (refusal), WM.Session_reads_commands… (management-only host), PSP/RW start-intent via producer | No assertion that a producer-only host cannot claim. |
| Wire vectors round-trip; size and count boundaries | P | tests/vectors has no workflow vectors. Limits: API.Workflow_routes… (413 on start), WC.Attributes_… (17th attribute, long value), RW.A_fork_larger_than_one_script…, CS.The_serializer_stops_at_its_limit…, CS.A_wide_fan_out_records_at_most_the_dependency_limit | No vectors; no boundary test for input, step result, signal payload, steps per run, parallel bodies at limit −1/limit/+1. |
| Unknown data never silently defaults | P | CS.A_successful_saved_step_without_a_stored_result_is_a_store_fault…, CS.A_child_or_successor_whose_newest_version_returns_another_type_is_refused, WM.Supply_result_binds_to_the_steps_type… | No unknown-contract-version read test. |
| Imperative: management API accepts registered name and valid input, rejects submitted executable definitions | P | API.Workflow_routes… (start by name), WM.Session_reads_commands… | No test posts a graph or definition body and expects refusal; unknown workflow name on start not asserted. |

Verdict: PG P, SQLite P, Redis P (Redis also lacks the version-filter test).

### WF02 replay and imperative fan-out

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Replay serial, repeated-key, parallel with reversed completion order | C (core, PG, SQ) / P (RD) | CS.Unchanged_parallel_branches_replay_without_a_mismatch…, CS.A_crash_before_a_slow_sibling_saved…, CS.Parallel_replay_shares_its_reads…; real store: WT.Suspension_cases_on_the_real_store… (PG, SQ) | Redis has no real-store parallel body; engine behaviour is covered in core. |
| Rename, remove, reorder, change result type | P | WT.Renaming_a_step… (PG, SQ), RW.Renaming_a_step… (RD), CS.A_removed_saved_step_or_wait…, CS.A_changed_sleep_or_event_type…, CS.A_group_whose_payload_types_moved… | Reorder and step result-type change not asserted separately. |
| Broad catch, finally, ignored tasks, concurrent parking | C | CS.A_catch_all_around_a_wait…, CS.A_finally_after_a_suspended_wait…, CS.Queued_step_bodies_never_start…, WT.Suspension_cases… (PG, SQ), CH.Suspension_cases… | – |
| Middleware short-circuits | M | none | – |
| Imperative: both branches, zero/one/many items, crash after decision, changed external source, reversed sibling completion | P | WL.Child_jobs_and_workflows… (parallel children), CS.A_crash_before_a_slow_sibling_saved…, WTel.A_fan_out_and_join… | No test with a saved routing decision whose external source changes before resume; zero/one/many not swept. |
| Stable operation identities and recorded dependencies across workers and providers | C | WTel.A_fan_out_and_join_records_its_dependency_edges… (PG, SQ, RD), WSD.A_retry_due_time_a_pending_step_and_a_wait_digest_survive_a_reload (all) | – |

Verdict: PG P, SQLite P, Redis P.

### WF03 start races

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| 32 identical starts; one run, one activation, one binding | C | WT.Concurrent_identical_starts… (PG, SQ), RW.Concurrent_identical_starts… (RD), CH | All 32 go through one client and one host; "different clients" not exercised. |
| Changed payload under one business key conflicts | C | same tests; PSP.A_start_intent_job… (PG) | – |
| Reuse a command ID for a different request | M | none for workflow commands (command_conflict is tested for jobs only: DispatchTests, ControlTests, CliTests) | – |
| Retry across receipt expiry and history discontinuity | M | none for workflows (job-level discontinuity tests exist in RedisHistoryTests) | – |
| Cancelling a result waiter leaves the run active | C (PG, SQ, core) / M (RD) | WT.Concurrent_identical_starts… tail | Not in RW copy. |

Verdict: PG P, SQLite P, Redis P.

### WF04 steps, retries, failures

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Inline, void, keyed, Try variants; success, final failure, retry delay, exception, exhausted retry | C | WT.Step_results_retries_and_failures… (PG, SQ), RW.Step_results… (RD), CH, CS.A_parked_retry_saves_its_due_time… | Step timeout variant and reusable-step variant not found. Marked P below. |
| Restart in backoff | C | WSD.A_retry_due_time… (all), WTel.A_timer_that_fires_while_paused… | – |
| Compensate a rejected shipment | C | WC.Compensation_runs_one_checkpointed_undo… (PG, SQ), WM.A_compensation_keeps_its_waits… (all) | – |
| Attempt counts and stored due time match policy; handled failure same code on replay; unhandled step failure parks; exhaustion fails run; budgets separate | C | WT.Step_results… (PG, SQ), RW (RD) | – |
| Step timeout | M | none found | – |

Verdict: PG P, SQLite P, Redis P (one clause missing; otherwise strong).

### WF05 kill points

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Kill after checkpoint (first proof) | C | WT.First_proof… (PG, SQ), RW.First_proof… (RD), CH | In-process kill only; no real process death. |
| Kill before body | M | none | – |
| After external success, before checkpoint (repeat allowed, same idempotency key) | P | CS.A_step_whose_commit_outcome_is_unknown… (CH.…ends_the_activation…), SQT/PGT unknown-commit tests (caller-tx steps only) | Not for plain steps; not for the idempotent-service drill step 5. |
| After checkpoint before reply; before next step; during final settlement | M | none | – |
| Expire first lease, peer returns late; stale saves fail | C | WS.An_attempt_whose_lease_expired… (all), WT.A_stale_attempt… (PG, SQ), RW.A_stale_attempt… (RD) | – |
| Unknown commands resolve without a second durable decision | P | PGT/SQT unknown-commit tests, receipt replay in WC | Not for step/finish/park generally. |
| Terminal status matches result | C | WT.Step_results…, WL.Cancellation… | – |

Verdict: PG P, SQLite P, Redis P.

### WF06 events and inbox

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Event before wait; during park | C | WT.A_signal_while_running_is_consumed… (PG, SQ), RW.A_signal_while_running… and RW.An_early_signal_racing_a_park… (24 runs, RD), CS.An_event_already_in_the_inbox… | PG and SQLite single-run race only; the 24-run sweep is Redis-only. |
| While paused | C | WC.Pause_holds_a_signal_and_a_due_timer… (PG, SQ), RW.Controls_pause… (RD) | – |
| After expiry | C | WT.A_wait_times_out_and_an_early_event…, WL.Fifo_reads…timed_out_read_consumes_nothing (PG, SQ), RW.A_wait_times_out… | – |
| At deadline equality, timeout wins | M | none | – |
| Duplicate, reorder, changed bodies | C | CH.A_signal_while_running… (duplicate with changed body), WL.An_any_group… (reverse order) | Redis: no FIFO or reorder body (WL not run). |
| Two waits for one name; wrong run; invalid schema | C | WM.A_signal_is_checked_against_its_own_member_contract…, WM.A_bound_signal_is_refused_while_the_run_is_ready…, WM.New_run_ids_on_hidden_queues… (all stores) | – |
| Inbox full | M | none | – |
| Silent notifications and missed wake after poll recovery | P | WL.Recovery_* (PG, SQ), RW.Recovery_wraps… (RD) | No test drops the wake notification of a live signal on all three stores (see WF26). |
| Typed timeout distinct from legitimate default | P | WL.Fifo_reads… | Only FIFO. |

Verdict: PG P, SQLite P, Redis P.

### WF07 first proof at concurrency one

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Waiting frees slot and permit; other jobs progress; one ready activation after wake | C | WT.First_proof… (PG, SQ), RW.First_proof… (RD), WL.Child_jobs… (one slot), RW.Child_jobs… | – |
| Empty worker interval, two competing wakers | M | none | – |
| Sleep/wake race | P | WT.A_wait_times_out_and_an_early_event… (stale timer no-op) | No race. |
| Queue pause, rate limit, claim-ahead, buffered finish | M | none | – |
| Shutdown and restart | P | WT.First_proof… (stop worker A, start B) | No shutdown during a wake. |
| No drain-time admission, no false failure or failure-budget consumption | P | RW.A_signal_during_drain…, RW.During_drain… (Redis only) | PG and SQLite drain not tested for workflows. |

Verdict: PG P, SQLite P, Redis P.

### WF08 cancel, pause, timeout races

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Cancel runs checkpointed cleanup once; stable winner | C | WL.Cancellation… (PG, SQ), RW.Cancellation… (RD), CH | – |
| Body that ignores cancellation drains, slot held, no late success | C (PG, SQ, core) / M (RD) | WL.Cancellation… | Not in RW copy. |
| Deadline on parked, running, needs-attention; deadline before claim | C (PG, SQ) / P (RD) | WL.A_due_deadline… (PG, SQ), WS.A_deadline_due_before_the_claim… (all), RW (parked only) | – |
| Races with pause, checkpoint, pending retry, manual resume, normal finish | P | WS.Cancelling_a_parked_run_retires_its_open_waits…, WM.A_compensation_keeps_its_waits… (cancel while compensation parked), WM paused-retry test | No race matrix; pause-vs-cancel and finish-vs-cancel not raced. |
| Kill during cleanup | M | none (spec 24 says retake rule only) | – |
| Exhaust cleanup retries; visible beside original outcome | C (PG, SQ, core) / M (RD) | WL.Cancellation… (exhausted cleanup), WS.A_renamed_cleanup_step… (all) | – |

Verdict: PG P, SQLite P, Redis P.

### WF09 fan-out and children

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Fan out at limit −1, limit, +1; peak bodies obey limit | M | none (CS wide fan-out records dependency limit only) | – |
| Completed, retrying, waiting siblings; job and workflow children on other queues | P | WL.Child_jobs_and_workflows… (PG, SQ), RW.Child_jobs… (RD) | Same queue only; no retrying or waiting sibling mix. |
| No parent/child deadlock at one slot; one child per logical request; no lost join | C | WL.Child_jobs…, RW.Child_jobs… | – |
| Lose dispatch and completion replies | M | none | – |
| Cancel parent; old child returns after rerun | M | none | – |
| Sibling successes preserved | P | WL.Child_jobs… (Try forms), CH.A_child_given_an_older_versions_input… | – |
| Child access follows independent grants | C | WM.Queue_scoped_grants_hold… (rerun preview names only visible children), AN.A_child_the_caller_may_not_see… | – |

Verdict: PG P, SQLite P, Redis P.

### WF10 versions, patches, continuation

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Pin v1, install v2, withdraw and restore v1; missing capability visible | C (PG, SQ) / M (RD) | WL.A_worker_never_claims_an_unregistered_version… | Single registry in core; not run on Redis. |
| Both patch branches; old history | C (PG, SQ, core) / M (RD) | WL.Patched_is_false…, CH | – |
| Step cap; continuation at the cap | M | none | – |
| Concurrent business-ID signal, continuation reply loss | C | WS.A_message_consumed_before_continue_as_new… (all), WL.Continue_as_new… (PG, SQ), RW.Continue_as_new… (RD) | Reply loss is the resend case, not an injected loss. |
| One successor, correct binding, once-only delivery; result waits follow chain | C | same | – |

Verdict: PG P, SQLite P, Redis P.

### WF11 store atomicity and faults

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Rollback, reply loss, client restart, same-command replay for each new command | P | Replay: WC.Pause_holds_a_signal… (receipt replay), WC.Bulk…, RW.Controls… ; rollback: PGT/SQT (caller-tx only) | No injected reply loss (Cx.ReplyLoss, PgFaultProxy) for any workflow command; no client restart. |
| Conditional write races | M | none | – |
| PostgreSQL lock order | M | none | – |
| SQLite writer contention | P | SQT.A_control_behind_a_held_write_lock_answers_command_expired…, SQT.A_step_whose_body_holds_the_writer… | – |
| Redis: prefix interruption at each write, pending reads, script reload, AOF restart | P | RW.A_signal_commit_interrupted_after_each_write… (signal only), RW.A_fork_larger_than_one_script… | No interruption for start, step, park, finish, controls; no script reload; no AOF restart with workflows (RedisCrashTests is jobs). |
| Genuine lost final Redis reply after full publication | M | none | – |
| Compare accepted history and error codes to the oracle | M | ReferenceModel has no workflow model | – |

Verdict: PG P, SQLite P, Redis P.

### WF12 transactions, outbox, schedules

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Staged start commits or rolls back with business write | C (PG, SQ) | PSP.A_staged_start_commits_or_rolls_back… (PG), SQT.A_staged_start_commits_or_rolls_back… (SQ) | – |
| Step and checkpoint commit or roll back together; stale fence; lost commit acknowledgment | C (PG, SQ) | PGT.*, SQT.* (stale owner, rolled-back commit, unknown commit, lease expiry) | Commit ack loss is simulated, not a real proxy drop. |
| Outbox receipt loss, both SQL sources to all three destinations (six combinations) | P | OB.A_start_staged_twice_in_the_outbox_starts_one_run (2 sources, PostgreSQL destination only, theory over SourceKind) | Four combinations missing (SQLite and Redis destinations); no lost acknowledgment, only a double stage. |
| Start intent job, one run per business ID | C (PG, RD) / M (SQ) | PSP.A_start_intent_job… (PG), RW.A_start_intent_job… (RD) | SQLite missing. |
| Scheduled occurrence starts one run; misfire, catch-up, manual trigger | P (PG) / M (SQ, RD) | PSP.A_schedule_occurrence_starts_one_run… (run-once catch-up only) | No manual trigger; SQLite and Redis missing. |
| Direct Redis caller transactions refused | P | RedisUnsupportedTests.Caller_enlistment_is_not_offered… (registration absence, not workflow-specific) | No assertion of the refusal error or no-side-effects. |
| Outbox retries preserve identity | P | OB | – |

Verdict: PG P, SQLite P, Redis P.

### WF13 retention

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Expire finished detail, keep open runs; no required record disappears | C | WM.Retention_expires_finished_run_detail_and_keeps_open_runs (all), RW.Workflow_detail_expiry… (RD) | – |
| Batches over live, paused, attention, linked, continued, rerun, terminal runs | P | WM retention tests (finished and open) | Only finished versus open; no paused, attention, continued, linked, rerun mix. |
| Interrupt cleanup; resume pruning | C | WM.Retention_purges_an_oversized_run_in_chunks…, RW (interrupted batch keeps its count) | – |
| Race a reveal, outbox retry, rerun with pruning | P | WM.A_run_marked_expired_refuses_rerun_fork_and_compensation… | No reveal or outbox-retry race. |
| Expire binding proof and receipts; audit preserved | M | none | – |
| Reclaim unused values and indexes | P | RW (counts every record byte) | PG and SQLite: not asserted. |

Verdict: PG P, SQLite P, Redis P.

### WF14 access matrix

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Drive every route anonymously, with read only, each single grant | M | DASH.Workflow_permissions_are_explicit…, API.Workflow_routes… (admin and jobs-only user only) | No anonymous 401 route sweep; no per-grant sweep over the route table. BuildAndPermissionTests maps routes to permissions (PG only, lists not drives). |
| Out of queue and application scope | C | WM.Queue_scoped_grants_hold… (all stores) | – |
| Unrelated child grant | C | WM (rerun preview), AN | – |
| Standalone host | P | API (MgmtHost) | One route family. |
| Forged activation dispatch; job bulk controls; generic reveal URLs | P | WM.…job_grants_cannot_dispatch_a_start_intent, WM.…activation_attempt_error_reveal_refused, API (retry on activation job 409) | Job bulk controls on activation jobs not tested. |
| Worker details, event feeds, audit | P | WM (audit queue filter) | Worker details and event feeds not checked for workflow leakage. |
| Count, timing, link, raw value escapes | P | API ("no business values outside a reveal"), DASH.Pages_carry_exact_props… | No timing/count side-channel test. |
| Missing contract disables typed input; presets cannot expand privileges | M | none | – |

Verdict: PG P, SQLite P (session/store layer only), Redis P (session/store layer only).

### WF15 command safety

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Duplicate IDs replay | C | WM.Session_reads_commands…, API (start 201 then 200), CLI (reuse command ID), DASH (resend), WC.Pause… | PG only for HTTP, CLI, UI. |
| Changed intent under the same ID | M | none for workflows | – |
| Stale generation, revision, wait | C | API (409 stale_revision, stale_wait), DASH, WM.A_bound_signal…, WC | – |
| Simultaneous operators | M | none | – |
| Dropped replies | P | DASH (lost-response resend), WM.A_signal_resend_is_a_duplicate… | No transport-level drop. |
| Revoked grants | M | none | – |
| Antiforgery, content type, over-limit or chunked JSON, invalid cursor, rate exhaustion | P | API (413 on start), DASH (refused steps cursor) | No antiforgery, content-type, chunked, rate-limit test on workflow routes. |
| Single applied change and audit; replay and safe error bodies | C | API.Audits, CLI.Audits, WM | – |

Verdict: PG P, SQLite P, Redis P.

### WF16 four-surface equivalence

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Same state changes through session, HTTP, CLI, UI against fresh fixtures, normalized compare | P | CLI.Workflow_commands_match_the_api… (CLI against API body) | No test runs one scenario through all four and compares status, generations, history, actor, command ID, audit. |
| Start, signal, pause/resume, cancel, reveal | C (PG) | API, CLI, DASH | – |
| Early wake, retry, typed supply, void skip, rerun | P | session only (WC, WM) | Not through HTTP, CLI, UI. |
| Paging, stats, agent commands, exit codes, stdin | C (PG) | CLI | – |
| CLI sends no raw secrets in argv; reveal granted, audited, non-cacheable | C | CLI (values out of argv), API (no-store), DASH | – |
| Disallowed states fail consistently | P | WC (session) | – |

Verdict: PG P, SQLite P (session only), Redis P (session only).

### WF17 operator dashboard

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Operator drill in a browser | P | E2E workflows.js (Chromium: start, wait, waterfall, graph, table, reveal, pause/resume, signal, lookup, viewer 403, CSP, no dialogs) | One identity at a time; no disclosure principal; no stale tab. |
| HTML and Inertia JSON carry no hidden payload | C | DASH.Pages_carry_exact_props…, E2E (no input in content or history state) | PG only. |
| Hidden tab stops polling; bfcache; partial reload; multiple mounts; expired session; stale tab; offline recovery | M | none (no ClientApp unit tests either) | – |
| Hostile labels, CSP, navigation | P | E2E (CSP only) | – |
| Workerless and mounted host agree | M | none | – |

Verdict: PG P, SQLite M, Redis M.

### WF18 graph and rendering (also the imperative graph check)

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Graph and API agree on observed nodes and joins | C | WTel.A_fan_out_and_join_records_its_dependency_edges… (all), E2E (graph drawn from recorded dependencies, PG) | – |
| Before execution, parked, completed; two runs on different branches; no inferred future branch; no graph editing | M | none | – |
| No steps, 1,000 steps, 100 parallel keys, long labels, days of waiting, many generations | M | none | – |
| Expired detail, missing trace backend | P | WM retention (410); WTel (exporters not configured in tests) | No UI check. |
| Keyboard, screen reader, narrow viewport, zoom | M | none | – |
| Selecting a step reveals one generation only; bounded pages | P | WM.Dashboard_reads…step_alignment, BoundedReads (all), RWI | No UI check. |

Verdict: PG P, SQLite P (store reads only), Redis P (store reads only).

### WF19 telemetry

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| ActivityListener and MeterListener on success, backoff, replay, cancellation, restart, child work | P | WTel.A_run_emits_bounded_metrics_linked_spans… (all stores: names, labels, links, no baggage, nothing open across a wait), TEL (span names), WTel.A_timer_that_fires_while_paused… | No cancellation, child, failed-settlement, late-loss capture. |
| SDK export, structured logs | M | none | – |
| Units, kinds, span closure, duplicate transitions, process overlap labels | P | WTel | – |
| Crash between commit and emission | M | none | – |
| Resource recording off/on; concurrent bodies | M | none | – |
| Missing observations do not affect control flow | P | CS.A_committed_rerun_is_reported_applied_when_the_telemetry_read_fails | – |

Verdict: PG P, SQLite P, Redis P.

### WF20 telemetry safety

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Secrets in keys, payloads, results, event names, reasons, errors; scan all default surfaces and exports | M | none | – |
| Million measurements with random IDs; excessive registered names; series cap and overflow | P | TEL (overflow and `_other` for jobs) | Not for workflow names or step labels. |
| Throwing or blocking listeners; stalled store sampling; two collectors; collector removal; stale gauges after three periods | M | none | – |
| No store I/O in observable callbacks | P | WTel.Registered_but_unused_workflows_add_no_store_calls… | – |
| Alerts fire and clear against fixtures | P | OPS.Workflow_alerts_stay_quiet_on_idle_queues_and_long_sleeps (syntax, quiet rules, runbook anchors) | No fire-and-clear evaluation. |

Verdict: PG P (thin), SQLite P (thin), Redis P (thin).

### WF21 upgrade (evidence case; tests that feed it)

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Migrate from supported prior layout with ordinary jobs | P | PG: MigrationTests (0002_workflows expand, validate, activate; revisions 33 → 34). SQLite: SQLite upgrade (SqliteStoreTests, SQT.A_revision_4_store_upgrades_in_place_and_keeps_its_jobs). Redis: RW.A_layout_3_store_upgrades_in_place_to_layout_4_and_then_runs_workflows | – |
| Drain, backup, failed migration, incompatible reader, maintenance, restore rehearsal | M | none; docs/runbooks/upgrade.md and run-runbooks.sh are for jobs (transcript 2026-11-08) | – |
| Upgrade a fixture with parked and active-version runs | M | none | – |
| Old binary rejected on incompatible revision; rollback and discontinuity | P | existing job-level tests only | – |

Verdict: PG P, SQLite P, Redis P.

### WF22 benchmarks (evidence case)

No test. Harness exists: tests/Runwick.Workloads/WorkflowBench.cs (scenarios a–g) and eng/bench-compare/wf22.sh with wf22-summary.py, all three stores, `--quick` smoke only. No results exist in docs/reports or eng. Verdict: PG M, SQLite M, Redis M (harness built, nothing measured).

### WF23 clean install (evidence case)

No test. eng/smoke-package-install.sh and smoke-cli-publish.sh contain no workflow content (0 matches). Pieces that exist: samples/Runwick.Samples.Workflows (run by hand), docs snippet compile check, OPS asset tests (Grafana, Prometheus files exist and parse). Verdict: PG M, SQLite M, Redis M.

### WF24 suspension semantics

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Same handler through consumer harness and production worker; sync and async awaits; caught suspension; sibling finishing during park; new operation in finally; ignored task; pending task alone never parks | C | CS.* (about 45 cases incl. A_catch_all…, A_finally…, Calls_after_the_latch…, A_callback_posted…, Probe.*), CH.Suspension_cases…, WT.Suspension_cases… (PG, SQ) | An "untracked delay" variant is not named. Engine-level, so recorded once. |

Verdict: PG C, SQLite C, Redis C (engine-level; Redis has no real-store body, which does not matter for this case).

### WF25 FIFO and one-shot approvals

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Timeout consumes nothing; read 2 gets message 1, read 3 gets message 2 | C (PG, SQ, core) / M (RD) | WL.Fifo_reads…, CH.Fifo_reads… | Redis has no FIFO test. |
| Restart with a null value permitted | M | none | – |
| Deduplication across continuation with lost reply | C | WS.A_message_consumed_before_continue_as_new… (all) | – |
| Approval between address reservation and the wait; crash and resume | P | WM.A_bound_signal_is_refused_while_the_run_is_ready… (all) | No crash. |
| Replacement after expiry; old approval cannot satisfy it | P | WM.A_signal_resend…, WM.…bound_to_the_wait_it_names (all) | Not framed as expiry. |
| Unknown addresses create nothing | C | WM.New_run_ids_on_hidden_queues_stay_unconfirmed… | – |

Verdict: PG P, SQLite P, Redis P.

### WF26 wake recovery

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Indexed pending fact survives dropped notifications and restart | P | WL.Recovery_restages_a_lost_timer… (PG, SQ), RW.Recovery_wraps…x2 (RD), WL.Recovery_repairs_a_ready_run_without_an_activation… | Recovery repairs the run, but no test sends a live signal with notifications dropped and asserts it still wakes. |
| Two scanners compete; one eligible activation | M | none | – |
| Second sweep is empty | C | WL.Recovery_repairs_a_ready_run… (PG, SQ) | Redis: wrap tests only. |
| Obsolete timer cannot close a new wait of the same name | P | WT.A_wait_times_out_and_an_early_event… (stale timer), WS.A_renamed_cleanup_step… | No reverse-order delivery; no cancelled-timer failure. |
| Paused and draining retain fact | P | WC.Pause_holds_a_signal_and_a_due_timer… (PG, SQ), RW.A_signal_during_drain… and RW.During_drain… (RD) | Drain and reopen not tested on PG or SQLite. |

Verdict: PG P, SQLite P, Redis P.

### WF27 declared-intent digests

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Equivalent intent reuses the result (trace context, JSON field order, parallel order, later clock) | C | CS.A_child_input_is_digested_under_its_limit_and_equal_inputs_digest_equally_in_any_property_order, CS.Unchanged_parallel_branches_replay…, WSD.A_retry_due_time… (digest survives reload, all) | Trace-context change not asserted. |
| Changed child input, duration, result schema, target, step kind park before a new effect | P | CS.A_changed_sleep_or_event_type…, CS.A_group_whose_payload_types_moved…, WL.An_all_group… (changed membership parks), WT.Renaming… | Child input, target and step-kind changes not asserted individually. |
| Error and timeline name only the differing category | M | none | – |

Verdict: PG P, SQLite P, Redis P.

### WF28 rerun

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Preview then submit; stale preview conflicts | C | WC.Rerun_previews_then_advances… (PG, SQ), WM.…bulk preview checks the expected generation (all) | – |
| Unsafe or unverifiable cuts refused (correlated request/response, active child, uncertain outcome, expired source) | P | WC (ambiguous parallel cut), WM.A_fork_cut_after_a_pending_compensatable_effect_is_blocked…, WM.A_run_marked_expired_refuses_rerun… | Cut between a correlated request and its response not found. |
| Inherited charge points to original generation; rerun from approval needs fresh authorization; replayed approval a duplicate | C | WC.Rerun… | Not on Redis (WC not run). |
| Two reruns from different steps; revisit every generation | P | WC | – |
| Restricted queue | C | WM.Queue_scoped_grants… (all) | – |
| One audit per accepted command; session, UI, HTTP and CLI agree on impact | P | audit in WM; surfaces not compared | – |

Verdict: PG P, SQLite P, Redis P (WM only).

### WF29 cancel and refund

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Stable key available before the charge; pending row saved before the body | C | CS.A_compensatable_step_is_saved_pending_before_its_body_runs, WSD (pending row, all) | – |
| Charge exists / absent / cannot be verified fixtures; refund once, skip, mark unresolved | P | CS (unresolved effect becomes NeedsAttention, A_pending_effect_that_was_compensated…) | Core only; no three-provider fixture on a real store. |
| Interrupt cleanup after refund, before checkpoint | C (PG, SQ) | WC.Compensation_runs_one_checkpointed_undo… (fault after undo) | Redis not run. |
| Original reason and each cleanup attempt visible; no second charge | P | WL.Cancellation… (exhausted cleanup visible) | – |

Verdict: PG P, SQLite P, Redis P.

### WF30 caller transaction plus receipt

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Rollback leaves no proof that suppresses a retry; commit leaves one complete decision | C (PG, SQ) | PGT.A_step_commits_its_business_write…, SQT same, PSP/SQT staged start | – |
| Redeliver successfully, third duplicate changes nothing | P | PSP (start intent duplicate), OB | No step-level triple delivery. |
| Void step; no other business write; crash after commit before callback | P | PGT.An_unknown_commit…, SQT same | Void and no-write variants not named. |
| Redis analogous receipt/intent fault | P | RW.A_signal_commit_interrupted…, RW.A_start_intent_job… | Signal and start only. |

Verdict: PG P, SQLite P, Redis P.

### WF31 progress, bounded history

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| UI distinguishes received, pending, queued, running; wake scanner stalled; queue saturated | P | WM.Dashboard_reads_carry_due_times_group_counts…, WTel.A_timer_that_fires_while_paused_is_reported_by_the_claim… | No stall or saturation scenario. |
| Last progress unchanged on lease renewal | M | none | – |
| Page bytes and rows bounded; restricted children hidden; large rows, many generations | C | BoundedReads (all stores), RWI.A_steps_or_history_page_reads…, SQT.Steps_and_history_pages_read_their_rows_in_index_order…, WM | – |
| Expire a detail during paging | P | WM.Retention… (410 after expiry) | Not mid-page. |
| Recovery and mismatch metrics bounded labels; no repair count from stale commands | P | WTel (labels bounded) | Stale or repeated command repair count not asserted. |

Verdict: PG P, SQLite P, Redis P.

### WF32 fork

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Fork older generation; correct ancestry; protected results; source intact; no inherited approval | C | WC.Fork_inherits_the_prefix_without_the_approval… (PG, SQ), WM.A_fork_lands_on_the_acting_hosts_queue…, WM.A_fork_cut_after_a_pending… (all) | – |
| Drop the reply and retry | C | WC (receipt replay), WM | – |
| Advance, cancel and prune the two runs independently | M | none | – |
| Unsafe and expired checkpoints | C | WM.A_fork_cut_after…, WM.A_run_marked_expired_refuses… | – |
| Through session, HTTP, CLI, dashboard on all three providers | P | session on all; no fork route test in API, CLI or DASH | – |

Verdict: PG P, SQLite P, Redis P.

### WF33 edit and rerun

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| New run from the beginning; original untouched | C | WC.Fork_inherits… (edit-and-rerun part), WM.New_run_ids_on_hidden_queues… (all) | – |
| Invalid input | M | none | – |
| Denied source reveal; denied destination start | P | WM.Queue_scoped_grants… (start must cover the acting host's queue) | Source-reveal denial not asserted. |
| Conflicting business ID; duplicate submission | P | WC (fork business-ID conflict), receipt replay | Edit-and-rerun conflict path not named. |
| Four surfaces | M | none | – |

Verdict: PG P, SQLite P, Redis P.

### WF34 compensation

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| One logical undo per eligible effect; stable key; separate recovery history | C | WC.Compensation_runs_one_checkpointed_undo… and …Compensating_two_targets…, WM.A_compensation_keeps_its_waits… | WC not on Redis; WM covers Redis in part. |
| Race with automatic cleanup | C | WM.A_compensation_keeps_its_waits…cancel (all) | – |
| Kill after undo before acknowledgment, then resume | C (PG, SQ) | WC.Compensation… (fault after undo), WC.Recovery_repairs_a_compensation_whose_activation_is_gone | Redis M. |
| Unregistered action refused | M | none | – |

Verdict: PG P, SQLite P, Redis P.

### WF35 bulk

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Bulk pause, resume, cancel, retry across permitted, hidden, stale, settled items; ordered results; independent authorization | C | WC.Bulk_applies_each_item… (PG, SQ), WM.Queue_scoped_grants… (bulk previews), WM.Supply_result_binds…bulk (all), DASH.Bulk_preview_keeps_the_dashboard_cap… (PG) | – |
| Fixed target set when the live filter changes | M | none | – |
| Interrupt and replay; one audit per applied item; no repeated effects | P | WC.Bulk… replay; WM bulk under a cancelled token | Audit count per item not asserted. |
| Through four surfaces | P | session and DASH preview only | – |

Verdict: PG P, SQLite P, Redis P.

### WF36 any group

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Two members at the same store timestamp; acceptance sequence winner; reverse delivery; early signals | C | WL.An_any_group… (PG, SQ), RW.An_any_group… (RD), CH | Same-timestamp is asserted by acceptance sequence only; not forced on every store. |
| Drop the winner's reply and restart | M | none | – |
| Signal exactly at cutoff; equality favours timeout | M | none | – |
| Late loser cannot satisfy a replacement wait or consume inbox data | P | WL.An_any_group… (late delivery to loser refused) | Replacement wait not covered. |

Verdict: PG P, SQLite P, Redis P.

### WF37 all group

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Out of order, duplicate member, partial progress survives restart, one complete result | C (PG, SQ, core) / P (RD) | WL.An_all_group_records_partial_progress_across_a_restart…, RW.An_any_group…and_an_all_group… (no restart) | Redis lacks the restart body. |
| Pause during partial progress | M | none | – |
| Race last member with expiry | M | none | – |
| Duplicate addresses, changed membership on replay, over cap | C (PG, SQ, core) / M (RD) | WL.An_all_group… | – |
| One duration observation per resolved group | P | WTel (single wait only) | – |

Verdict: PG P, SQLite P, Redis P.

### WF38 sleeps, signals, management

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Relative sleep across restart; absolute instants; past deadlines; early wake | P | WT.A_wait_times_out…, WTel (nap), WC.Pause_holds… | Absolute instants with offsets and past deadlines not found. |
| Group progress in dashboard, CLI, HTTP without payloads | P | WM.Dashboard_reads_carry…group_counts (session, all), DASH | CLI and HTTP not checked. |
| Signals permitted, denied, invalid, stale | C | WM.* signal tests (all), DASH.Bulk_preview…signal_goes_only_to_the_wait_at_its_address, API stale_wait | – |
| Application-defined approval and webhook payloads; same grant and audit path | P | WM, API | No webhook case. |
| Disallowed management signal cannot bypass application policy | M | none | – |
| No event or correlation ID in metric labels | P | WTel (no run IDs) | – |

Verdict: PG P, SQLite P, Redis P.

### WF39 comparison

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Two periods; single run vs baseline; two versions | P | WM.Dashboard_reads…(CompareWorkflowsAsync, all), API (compare, analysis?baseline), CLI (compare), DASH (comparison runs counted) | Only a few counts asserted. |
| Changed step contracts, added and removed steps, retries, inherited results, ongoing, zero baseline, sparse, unequal retention | M | none | – |
| Percentiles, durations, deltas against hand-calculated fixtures | P | AN.Percentiles_use_the_raw_sample_and_need_five_values | Store compare not hand-calculated. |

Verdict: PG P, SQLite P, Redis P.

### WF40 critical path

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Overlapping children, queueing delay, 9 s total | P | AN.Totals_are_unions…, WTel.A_fan_out_and_join… (all) | Literal 2 s / 8 s / 1 s with 6 s queue not present; AN uses another fixture. |
| Ties; late wake; missing edges; hidden child | C | AN.A_join_whose_branches_end_together_is_a_tie…, AN.Without_activation_timings…, AN.A_child_the_caller_may_not_see… | – |
| Nested children; retries; planned sleep not blamed | P | AN (back-off, event wait not ranked) | Nested children and long planned sleep not covered. |

Verdict: PG P, SQLite P, Redis P (analysis is provider-independent; store edges tested on all).

### WF41 dashboard analysis flow

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Version comparison → slow run → highlighted path → children → failed attempts | M | E2E covers run detail only | – |
| Exporters disabled | P | all tests run without exporters; not asserted | – |
| Restricted grants; usage recording off | P | WM, AN (hidden child) | Usage-off not found. |
| Keyboard navigation, filters aligned | M | none | – |

Verdict: PG P, SQLite M, Redis M.

### WF42 analysis under load

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Byte, page, time budgets | P | BoundedReads (all), RWI, SQT index-order | No time budget or forced query timeout. |
| Concurrent writes, large fan-out, pruning with analysis | M | none | – |
| OpenTelemetry on; replay receipts do not emit twice | M | none | – |
| Lease margins and WF22 overhead gate | M | none | – |

Verdict: PG P, SQLite P, Redis P.

### WF43 open-source install (evidence case)

No test. Spec 24 changelog (2026-12-12) says WF43 ran from locally packed packages on SQLite with no network; no log or script is kept in the repo. PostgreSQL and Redis: nothing. Verdict: PG M, SQLite P (claimed, unevidenced), Redis M.

### WF44 run attributes

| Clause | St | Covering tests | Gap |
|---|---|---|---|
| Set at start and from the handler; replace; limits (17th, long value); nothing cut short | C (PG, SQ) | WC.Attributes_are_set_at_start_and_in_the_handler… | Redis: WC not run. |
| Replay across crash with no extra store call when unchanged | P | WC (unchanged SetAttribute writes nothing) | No crash. |
| Filter lists, stats, Compare by one and two attributes, authorized runs only, uses the index | P | WC (FindByAttributes), WM.Queue_scoped_grants… (attribute lookup queue predicate, all), RWI (cell indexes) | List/stats/Compare filters not tested; HTTP, CLI, dashboard not tested. |
| Continue as new, fork, edit and rerun carry attributes | P | WM (fork keeps), WM.A_run_marked_expired…keeps_its_attributes | Continue-as-new not asserted. |
| Prune | C | WM.A_run_marked_expired…purged_even_once_kept_forever (all) | – |
| Secret-shaped attribute: metrics, spans, logs | M | none | – |
| One million runs filtered within the query budget | M | none | – |

Verdict: PG P, SQLite P, Redis P.

---

## Per-store verdicts

C = covered, P = partial, M = missing. "n/a" does not occur. Evidence cases are marked E.

| Case | PG | SQLite | Redis | Main reason |
|---|---|---|---|---|
| WF01 | P | P | P | no registration-error tests; no vectors |
| WF02 | P | P | P | no middleware short-circuit; no routing-decision source change |
| WF03 | P | P | P | no changed-intent command, no receipt expiry, one client |
| WF04 | P | P | P | step timeout missing (otherwise strong) |
| WF05 | P | P | P | only the after-checkpoint kill |
| WF06 | P | P | P | no equality, inbox full |
| WF07 | P | P | P | only the first proof |
| WF08 | P | P | P | no race matrix; no kill in cleanup |
| WF09 | P | P | P | no limit boundary, no reply loss |
| WF10 | P | P | P | no step cap; Redis no capability or patch |
| WF11 | P | P | P | no reply loss, no oracle |
| WF12 | P | P | P | outbox 2 of 6; SQLite start/schedule; Redis refusal |
| WF13 | P | P | P | mix of run states, receipts |
| WF14 | P | P | P | no route sweep; surfaces PG only |
| WF15 | P | P | P | no antiforgery, rate, revoked grant |
| WF16 | P | P | P | no four-surface comparison |
| WF17 | P | M | M | browser flow PG only |
| WF18 | P | P | P | UI cases missing |
| WF19 | P | P | P | no export, logs, crash |
| WF20 | P | P | P | no secret scan, cardinality |
| WF21 E | P | P | P | migration tests only, no rehearsal |
| WF22 E | M | M | M | harness only |
| WF23 E | M | M | M | nothing in smoke scripts |
| WF24 | C | C | C | engine-level |
| WF25 | P | P | P | Redis no FIFO |
| WF26 | P | P | P | no dropped-notification, no scanners race |
| WF27 | P | P | P | no category message |
| WF28 | P | P | P | no correlated cut |
| WF29 | P | P | P | no three-provider fixture |
| WF30 | P | P | P | step triple delivery |
| WF31 | P | P | P | no renewal, no stall |
| WF32 | P | P | P | independent two-run test |
| WF33 | P | P | P | invalid, denied reveal |
| WF34 | P | P | P | unregistered action |
| WF35 | P | P | P | live filter |
| WF36 | P | P | P | restart, cutoff |
| WF37 | P | P | P | pause, expiry race |
| WF38 | P | P | P | webhook, absolute instants |
| WF39 | P | P | P | no fixtures for edge cases |
| WF40 | P | P | P | fixture is not the literal one |
| WF41 | P | M | M | UI flow PG only |
| WF42 | P | P | P | no load or timeout |
| WF43 E | M | P | M | claimed on SQLite, no log |
| WF44 | P | P | P | no surface filters, no secret check |

Verdict counts (44 cases): PostgreSQL C 1, P 40, M 3. SQLite C 1, P 39, M 4. Redis C 1, P 38, M 5. (C is WF24. There is no store-dependent case that is fully covered on any store.)

---

## Evidence cases (not tests): what exists now

| Case | Evidence in the repo now | What is missing |
|---|---|---|
| WF21 upgrade rehearsal | Migration tests: PostgreSQL MigrationTests (0002_workflows phases, revisions 33→34), SQLite revision 4→5 test, Redis layout 3→4 test (RW.A_layout_3_store_upgrades…). Runbooks docs/runbooks/upgrade.md, workflows.md; docs/Runwick.Docs upgrading-to-workflows.mdx; spec 23. | No rehearsal log from v0.3.0 layouts (PG 33, SQLite 4, Redis 3); no parked or active-version fixture; no failed-migration, old-binary rejection, maintenance or restore run for workflows; no rollback and discontinuity reconcile. |
| WF22 benchmarks | tests/Runwick.Workloads/WorkflowBench.cs (scenarios A–G), eng/bench-compare/wf22.sh, wf22-summary.py. Only `--quick` smokes were run (not results). No docs/reports file, no scorecard, no B0 budget freeze found. | Every measurement, per store; control build comparison; budgets file; listeners-off/on arm; a worker interrupt during load. |
| WF23 clean install | samples/Runwick.Samples.Workflows (runs on SQLite), docs snippet compile check, OPS asset tests for Grafana and Prometheus files. | A packed workflow consumer in eng/smoke-package-install.sh and smoke-cli-publish.sh (no workflow content in either), a clean-consumer run, embedded dashboard without Node check, Grafana/Prometheus package contents check. |
| WF43 open-source install | Spec 24 changelog line says it ran on SQLite from locally packed packages with no network. | No log; PostgreSQL and Redis not run; egress capture, local telemetry receiver, webhook signal, drills and WF32–41 inside the isolated install not shown. |
| Drill 1: recovery at one slot | Pieces only: WT.First_proof… (PG, SQ), RW.First_proof… (RD): kill after checkpoint, one slot, ordinary job, one charge, signal. | Duplicate approval with lost ack racing a timer poll; two keyed shipments with one retry; child receipt at one slot; model comparison of full history; dashboard link walk with export off; crash before checkpoint with an idempotent service and non-idempotent probe; fake service with append-only invocation log and effects ledger; two peers as separate processes. |
| Drill 2: operator recovery, three identities | E2E workflows.js (Chromium, PG): admin start, wait, graph, reveal, pause/resume, signal, lookup, viewer 403. API, CLI, DASH tests for the same on PG. | Three identities (viewer, controller, disclosure principal); two tabs at one revision; invalid then valid supplied result; event while paused; rerun of a safe suffix; cancel during a body; expired-detail reveal; secret-fixture search of pages, logs and exports; dropped reply after an accepted command. |
| Firefox and WebKit | e2e/browser.sh runs smoke and workflows.js on all three browsers when asked. | No recorded run; needs playwright-cli 0.1.22 and RUNWICK_DASH_PG. |

None of the above has a run report under docs/reports or a log under eng. The plan's target docs/reports/workflows-base.md does not exist yet. Scratchpad logs of earlier test runs exist but are not durable evidence.

---

## Missing clauses grouped into batches (highest risk first)

Sizes: S = under half a day for one coder, M = about a day or two, L = several days or needs new infrastructure.

| # | Batch | Risk | Size | Contents |
|---|---|---|---|---|
| 1 | Crash and fault injection on all three stores | data loss | L | Real process kill (Harness.Peer / RedisNode) at each WF05 point (before body, after external success before checkpoint, after checkpoint before reply, before next step, during settlement); Cx.ReplyLoss and PgFaultProxy for start, step, park, finish, signal, every control; Redis write-prefix interruption for every transition, script reload, AOF restart with workflows, genuine lost final reply; WF11 rollback and lock order; receipt expiry and history discontinuity for workflow commands; drill 1 steps 2–5 (idempotent service ledger, non-idempotent probe). |
| 2 | Reference model and seeded race sweeps | data loss, double resolution | L | Workflow state machine in ReferenceModel (runs, activations, steps, waits, inbox, generations, receipts); seeded histories; 100-schedule sweeps per critical race; snapshot readers for every store. This is plan item 1 and WF11's oracle clause. |
| 3 | Run the shared bodies on Redis, and stuck-run races | stuck run | M | Link WT, WL, WC into Redis.Tests (Kind overrides exist; only the SQL probes need Redis equivalents). That alone moves about 25 Redis clauses from M to C. Add: drain and reopen on PG and SQLite, dropped wake notification with a live signal on all stores, two competing scanners and wakers, obsolete timer in reverse order, kill during cleanup, cleanup retry exhaustion on Redis, queue pause, rate limit, claim-ahead, buffered finish, shutdown during wake, empty worker interval (WF07), fan-out at limit −1/0/+1 and children on other queues with lost dispatch or completion replies (WF09), step cap and continuation at the cap, withdraw and restore a version (WF10). |
| 4 | Double-resolution and ordering races | double resolution | M | Deadline and cutoff equality (WF06, WF36); inbox full; any-group winner at an identical timestamp with lost reply and restart; all-group last member versus expiry and pause; FIFO null value after restart; replacement wait versus old approval after expiry; two waits of one name; command ID reused for a different request, changed intent, simultaneous operators (WF03, WF15); fork then independent advance, cancel and prune (WF32); live filter change during bulk (WF35); 32 starts through separate clients. |
| 5 | Access-bypass matrix and surfaces on SQLite and Redis | access bypass | M | Route sweep driven from the route table: anonymous 401, read only, each single grant, out-of-scope queue, unrelated child grant, standalone host, event feeds, worker details, job bulk controls on activation jobs, generic reveal URLs, presets (WF14); antiforgery, content type, chunked and over-limit JSON, revoked grant, rate exhaustion (WF15); parametrize API, CLI and DASH tests by StoreKind so SQLite and Redis run them; denied source reveal and denied destination start for edit-and-rerun (WF33); unregistered compensation action and disallowed management signal (WF34, WF38). |
| 6 | Secret leakage and telemetry safety | access bypass (data exposure) | M | WF20: secrets planted in keys, payloads, results, event names, reasons, errors and scanned across every default surface and export; million-measurement cardinality cap with workflow names; throwing or blocking listeners; stalled store sampling; duplicate collectors; stale gauges after three periods; alert fire-and-clear fixtures. WF19: SDK export, structured logs, crash between commit and emission, cancellation, child and failed-settlement captures. WF44: attribute-shaped secret in metrics, spans, logs. |
| 7 | Registration, contracts, limits | rest | S–M | Invalid registration cases (duplicate name and version, capability clash, bad key, no handler, bad timeout, compensation mismatch, producer-only hosts); workflow wire vectors in tests/vectors and a Contract.Tests entry; size and count boundaries (input, result, signal payload, steps, parallel bodies, attributes, group size); executable definition submission refused; WF27 category-only mismatch messages and missing digest variants (child input, target, step kind); middleware short-circuit; step timeout (WF04). |
| 8 | Operator controls through every surface | rest | M–L | Run one scenario through session, HTTP, CLI and UI with normalized comparison (WF16); retry, supply, rerun, fork, edit-and-rerun, compensate, bulk through HTTP and CLI; WF28 correlated-request cut and stale-tab submit; WF29 three-provider charge fixtures on real stores; WF30 step-level triple delivery and void step; WF12 outbox to SQLite and Redis destinations (four missing combinations) with lost acknowledgments, SQLite start intent and schedule occurrences, manual trigger, Redis explicit refusal with no side effects. |
| 9 | Dashboard and browser | rest | M–L | Hidden-tab polling stop, bfcache, partial reload, multiple mounts, expired session, stale tab, offline recovery, hostile labels (WF17); no steps, 1,000 steps, 100 keys, many generations, keyboard, screen reader, narrow viewport, zoom, branch-aware definition view (WF18); version compare to slow run to highlighted path (WF41); dashboard tests on SQLite and Redis; extend e2e flows to three identities (drill 2). |
| 10 | Analysis and retention fixtures | rest | S–M | WF39 hand-calculated fixtures (zero baseline, sparse, unequal retention, ongoing, changed contracts); WF40 literal 2 s / 8 s / 1 s with 6 s queue, nested children, planned sleep; WF42 concurrent writes, large fan-out, forced query timeout, replay receipt emission; WF13 mixed run states, receipt and binding-proof expiry, reveal race; WF31 lease-renewal progress, stall, saturation, detail expiring mid-paging; WF44 list, stats and Compare filters by attribute on all surfaces, one million runs. |
| 11 | Evidence runs (not code) | release gate | L (mostly wall time) | WF21 rehearsal from v0.3.0 layouts, WF22 screens on a quiet host and one-hour mixed run per store, WF23 packed consumer (extend the two smoke scripts), WF43 on PG, SQLite, Redis with egress blocked, both drills, Firefox and WebKit, then docs/reports/workflows-base.md. |

Bigger leverage first: batch 3's Redis linking is the cheapest large gain, and batch 5's StoreKind parametrization is similar.

## Counts

Clause statuses in the per-case tables (counted by script over 219 clause rows; a clause that differs by store, written "C (PG, SQ) / M (RD)", counts as partial; a clause marked "C (PG, SQ)" alone counts as covered): covered 61, partial 98, missing 60. Evidence cases (WF21, WF22, WF23, WF43) and the two drills are tallied in the evidence table, not as test clauses, except the few migration tests listed under WF21.

Per-store case verdicts (44 cases): PostgreSQL C 1, P 40, M 3; SQLite C 1, P 39, M 4; Redis C 1, P 38, M 5. The only fully covered case is WF24 (engine-level). No store-dependent case is fully covered on any store.
