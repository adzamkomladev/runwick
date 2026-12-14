# Runwick Workflows: base handoff report (B8)

13 December 2026 · Handoff version, 14 December · Branch `workflows/b0`

This report hands the integrated Workflows base (milestones B0–B8 and D0) to the independent reviewer, GPT Sol 6.2, for P0. It follows the "Base handoff" section of the [delivery plan](../plans/durable-workflows-plan.md#base-handoff) and the [test and qualification plan](../plans/durable-workflows-test-plan.md).

WF21, WF23 and WF43 ran on the final code on 13 December and pass. WF22 ran on every store from 13 December 11:03 to 14 December 04:15 UTC and **fails its performance budgets on all three stores**; see [section 12](#12-wf22-performance). This version is handed off with the gaps listed in [section 18](#18-known-gaps-and-residual-risks), on the owner's decision.

## Contents

1. [Summary](#1-summary)
2. [What is handed over](#2-what-is-handed-over)
3. [Who did what](#3-who-did-what)
4. [Specs and contract versions](#4-specs-and-contract-versions)
5. [Migration identifiers](#5-migration-identifiers)
6. [Environment](#6-environment)
7. [Test runs and artifacts](#7-test-runs-and-artifacts)
8. [Conformance verdicts per store, WF01–WF44](#8-conformance-verdicts-per-store-wf01wf44)
9. [The two end-to-end drills](#9-the-two-end-to-end-drills)
10. [The eleven observability features](#10-the-eleven-observability-features)
11. [WF21: migration and recovery rehearsal](#11-wf21-migration-and-recovery-rehearsal)
12. [WF22: performance](#12-wf22-performance)
13. [WF23: cold package install](#13-wf23-cold-package-install)
14. [WF43: no Cloud, no egress](#14-wf43-no-cloud-no-egress)
15. [Measurements available now](#15-measurements-available-now)
16. [Exclusions, with reasons](#16-exclusions-with-reasons)
17. [Review gate history (Astra)](#17-review-gate-history-astra)
18. [Known gaps and residual risks](#18-known-gaps-and-residual-risks)
19. [Reproduction commands](#19-reproduction-commands)

---

## 1. Summary

- **Code under review:** `fa6c1df7` on `workflows/b0` (local branch, not pushed). It is the merge of the last SQLite and attribute-order fix (`fa65c7bf`) into the B8 coverage work. The frozen base commit is the one that adds this report version and the WF22 evidence; its hash is given in the commit message and in the handoff note, since a commit cannot name itself.
- **All three stores run the same shared test bodies.** Fourteen shared test bases in `tests/Runwick.Harness/Workflows` run on PostgreSQL and Redis; thirteen run on SQLite (the query-budget base has no SQLite class). The HTTP, CLI and dashboard workflow tests run on all three stores through `StoreKinds.All`. The browser flows ran on all three stores.
- **Latest whole-project results.** On `a3eae039` (the code just before the final SQLite-only fix): 2,219 passed, 9 failed, 6 skipped. All 9 failures passed 3 of 3 when run alone; 8 are known load or environment issues and 1 was the SQLite group-commit count, fixed afterwards. On the final code, SQLite passed whole-project runs three times (250 passed, 1 skipped by design). See [section 7](#7-test-runs-and-artifacts).
- **Per-store verdicts.** 10 of the 40 test-based cases pass on all three stores. A further 3 store verdicts pass (WF10 on SQLite, WF44 on PostgreSQL and SQLite). The rest are **partial**: their tests pass, but at least one clause the test plan names has no test I could find. WF21 and WF23 pass on every store; WF43 is partial. **WF22 fails** its budgets on every store (no failing test; the failures are performance budgets, plus one open completion-count defect).  See [section 8](#8-conformance-verdicts-per-store-wf01wf44).
- **Review gate.** GPT 6.3 Astra (high) reviewed the base in six rounds and said yes to P0–P3 at round 6. The later SQLite group-commit and attribute-order fix went through seven more Astra rounds; round 7 passed. See [section 17](#17-review-gate-history-astra).
- **Plan checklist status.** Not every box in the "Base handoff" checklist is ticked. Handed off with these open: WF22 budget failures and the open completion-count defect in C, the one-hour mixed run per store (not run), the gaps in [section 18](#18-known-gaps-and-residual-risks) and the CI extension.

## 2. What is handed over

| Item | Where |
|---|---|
| Engine, contracts, test helper | `src/Runwick/Workflows/`, `src/Runwick.Testing/` |
| PostgreSQL store | `src/Runwick.Postgres/` (`Sql/0002_workflows.sql`, `Store/PgWorkflowStore.cs`) |
| SQLite store | `src/Runwick.Sqlite/` (`Sql/0005_workflows.sql`, `Store/SqliteWorkflowStore*.cs`, `Store/SqExecutor.cs`) |
| Redis store | `src/Runwick.Redis/` (`Store/RedisWorkflowStore.cs`, Lua scripts, layout 4) |
| Management session, HTTP API, CLI | `src/Runwick/Management/`, `src/Runwick.AspNetCore/`, `src/Runwick.Cli/` |
| Dashboard | `src/Runwick.Dashboard/` (client source and prebuilt `dist/`) |
| Telemetry and ops assets | spec 18 §2.1, §3.1, §5, §9; alert fixtures in `tests/Runwick.Core.Tests/Alerts/workflow-alerts.test.yml` |
| Docs | `docs/Runwick.Docs/content/docs/workflows*.mdx`, `writing-workflows.mdx`, `operating-workflows.mdx`, `testing-workflows.mdx`, `workflow-limits.mdx`, `upgrading-to-workflows.mdx`; runbooks `docs/runbooks/upgrade.md`, `restore.md`, `workflows.md` |
| Sample | `samples/Runwick.Samples.Workflows` |
| Evidence scripts | `eng/rehearse-wf21.sh`, `eng/smoke-package-install.sh wf23`, `eng/wf43.sh`, `eng/bench-compare/wf22.sh` (+ `wf22-summary.py`), `eng/evidence/` |
| Benchmark harness | `tests/Runwick.Workloads/WorkflowBench.cs` (scenarios A–G) |
| Reference model and race sweeps | `tests/Runwick.ReferenceModel` (workflow model, `WfExplorer`), `tests/Runwick.Contract.Tests/WorkflowRaceSweepContractTests.cs` |
| Wire vectors | `tests/vectors/wire/workflow.json`, checked by `tests/Runwick.Contract.Tests/WorkflowVectorContractTests.cs` |

`Directory.Build.props` still says version 0.3.0. The bump to 0.4.0 belongs to release preparation (P3), not to this base.

## 3. Who did what

All 112 commits on the branch carry the repository owner's git identity, because the agents commit under it. The table records which model did each kind of task. The brief files named in the last column are in the session scratchpad ([section 7](#7-test-runs-and-artifacts) explains where).

| Task | Model | Evidence |
|---|---|---|
| Plan, test plan, spec 24, B0 decisions | Opus 5.5 | commit `db4d3e1f` |
| All product code and tests: B1/B2 (`7cd74f58`), B3 (`fcea2118`, `bc091564`), B4 SQLite and Redis (`adfa96a7`, `932b7050`), B5 (`a9fa2258`), B6 (`f53a17e9`), B7 (`003f1409`), B8 docs, sample, test helper and WF22 harness (`68e2154f`, `589bfaa7`, `719dbfc3`), D0 (`0ec2aee9`) | Opus 5.5, as the main session and as coder agents in worktrees | `git log --first-parent main..d5c00c91` |
| Astra fix rounds (review, re-check, final check, rounds 3–6) | Opus 5.5 coders | merges `ed593b86` … `d5c00c91` |
| B8 coverage batches 1–10, attribute filters, drain fix, browser fixes | Opus 5.5 coders | merges `e65c073b` … `e1ce8cfc`; briefs `cov-1.md` … `cov-10.md` |
| Evidence scripts | Opus 5.5 coder | `432cb066`, `b95a9637` |
| SQLite group commit and attribute order (WF22 B fix) | Opus 5.5 coder | `4568c089` … `fa65c7bf`, merged as `fa6c1df7` |
| Running tests for each coverage batch | Sonnet 5.5 or Haiku 5.5, as named in each brief | `run-c1.md` … `run-c10b.md`, `run-attr*.md`, `run-sq*.md`, `run-dr.md`, `run-drain.md`, `run-outage.md` |
| Browser runs (Chromium, Firefox, WebKit) | Sonnet 5.5 | `run-wk.md` … `run-wk5.md`, `run-c9*.md` |
| Whole-project runs on `3a923494` and `a3eae039` | DeepSeek V4.1 Flash (opencode) | `run10.md`/`report10.md`, `run11.md`/`report11.md`, `run10-opencode.log`, `run11-opencode.log` |
| Evidence runs WF21, WF23, WF43 on `fa6c1df7` | DeepSeek V4.1 Flash (opencode) | `run-evid2.md` (running) |
| WF22 screens on `fa6c1df7` | a shell driver, no model | `run-all-wf22.sh`, 3 pairs per screen, started 13 December 12:05 |
| Gate reviews | GPT 6.3 Astra (high) via `codex exec` | `astra/*.log` (outputs), `astra/brief*.md` |
| Earlier whole-suite runs `run.md` … `run9.md` | not named in the briefs | — |

Opus wrote and never ran tests. Separate Sonnet, Haiku and DeepSeek runners ran every test. That is the project's rule.

## 4. Specs and contract versions

| Spec | Version used | What it fixes for Workflows |
|---|---|---|
| `docs/spec/24-workflows.md` | Changes list through 2026-12-13 ("attribute order, every store") | The whole feature: B0 decisions (§2), contracts (§3), run states (§4), each store (§5, §15, §16), waits and signals (§7), cancellation (§8), children (§9), versions (§10), recovery (§11), controls (§13), start paths and attributes (§14), management (§17), dashboard (§18), telemetry (§19), test helper (§20) |
| `docs/spec/18-telemetry.md` | 2026-12-12 B7 entry | Frozen names: 19 local instruments and 3 global gauges under `runwick.workflow.`, six spans, logs 1801–1806, alerts (§9) |
| `docs/spec/20-sqlite.md` | 2026-12-13 entry | Settlement-lane group commit (at most 16 writes, 16 permits) |
| `docs/spec/05-worker-engine.md` | 2026-12-12 entry | A worker keeps claiming after an operator drain reopens |
| `docs/spec/19-cli.md`, `16-management.md`, `21-dashboard.md`, `22-redis.md`, `23-upgrades.md` | current on the branch | CLI `workflows` commands and `--attr`, management caller and grants, dashboard pages, Redis keys, upgrade runbook |
| Wire vectors | `tests/vectors/wire/workflow.json` | Digest encodings, produced by the independent Node encoder `tests/vectors/tools/canonical.mjs` |
| Limits (spec 24 §2, from spec 06) | first cut | input 256 KiB, step result 256 KiB, signal payload 64 KiB, 10,000 steps per run, 32 parallel step bodies, 16 attributes (name 64 B, value 256 B) |

Histories written before Astra round 3 (12 December) are documented as unsupported. The project has a no-backwards-compatibility rule for unreleased layouts.

## 5. Migration identifiers

All three layouts are unreleased and were edited in place during B8 (no extra migrations).

| Store | From (v0.3.0) | To | Migration | Last in-place edits |
|---|---|---|---|---|
| PostgreSQL | schema revision 33 | **revision 34** | `src/Runwick.Postgres/Sql/0002_workflows.sql` | start receipts `wf_start_commands` (batch 4); `wf_runs.attr_attempt`, `attr_seq` (2026-12-13) |
| SQLite | revision 4 | **revision 5** | `src/Runwick.Sqlite/Sql/0005_workflows.sql` | `runwick_wf_start_commands`; `runwick_wf_runs.attr_attempt`, `attr_seq` |
| Redis | layout 3 | **layout 4** (`RedisMigrator.CurrentLayout`, `src/Runwick.Redis/RunwickRedisMigrations.cs:51`) | add-only workflow keys | hash `wf:startcmd`; run doc fields `AttrAttempt`, `AttrSeq` |

Upgrade tests: `Postgres.Tests/MigrationTests.cs: A_revision_33_store_upgrades_in_place_and_keeps_its_jobs`, `Sqlite.Tests/SqliteWorkflowTests.cs: A_revision_4_store_upgrades_in_place_and_keeps_its_jobs`, `Redis.Tests/RedisWorkflowTests.cs: A_layout_3_store_upgrades_in_place_to_layout_4_and_then_runs_workflows`. The released-binary rehearsal is WF21 ([section 11](#11-wf21-migration-and-recovery-rehearsal)).

## 6. Environment

| Item | Value |
|---|---|
| Host | one shared VM: Ubuntu 24.04.5 LTS, kernel 6.8.0-155, 8 vCPU AMD EPYC, 24 GB RAM, no swap |
| Load | shared with other agents' work. Test results are valid; any timing in this report is diagnostic, not a reference-host measurement |
| .NET | SDK 10.0.403 (`global.json`, roll-forward disabled), Debug builds for tests |
| PostgreSQL | `postgres:18 -c max_connections=500` in Docker; outage tests use a harness-owned Testcontainers server |
| Redis | `redis:8.2 redis-server --appendonly yes --appendfsync always --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no` |
| SQLite | file-backed, `Microsoft.Data.Sqlite` 10.0.14 |
| Client libraries | Npgsql 10.0.3, StackExchange.Redis 3.4.20, OpenTelemetry 1.20.1 (+ InMemory exporter in tests) |
| Browsers | playwright-cli 0.1.22 (`src/Runwick.Dashboard/ClientApp/e2e/browser.sh`), Chromium, Firefox, WebKit; WebKit system libraries installed with Playwright `install-deps` |
| Not covered | PostgreSQL 16 and 17, other Redis profiles, Windows and macOS hosts, the reference host |

No customer data, real credentials or Cloud credentials appear in the tests or evidence. The test PostgreSQL password is the container default for disposable local containers.

## 7. Test runs and artifacts

### Where the artifacts are

The run logs and review outputs are copied into the repository at `docs/reports/evidence/workflows-base/` (called `$WF` below). Passwords of the throwaway test containers and the owner's e-mail address are masked; crash dumps were left out. The evidence scripts write into `docs/reports/evidence/<wf21|wf22|wf23|wf43>/`.

### Runs on the final code or the code just before it

| Run | Commit | Scope | Result | Log |
|---|---|---|---|---|
| R11 whole projects | `a3eae039` | Core, Contract, PostgreSQL, SQLite, Redis | 2,219 passed, 9 failed, 6 skipped. All 9 passed 3/3 alone (below) | `$WF/report11.md`, `$WF/logs11/` |
| R11 attribute order | `a3eae039` | `Case=WF44\|Case=WF-ATTRIBUTE-ORDER` per store | 29 passed, 3 skipped (the gated million-run test) | `$WF/logs11/3b-*.log` |
| SQLite after round 5 | `47b94082` (inferred from timestamps) | SQLite whole project ×2, group tests ×5, stress ×2 | all green: 250 passed, 1 skipped; group 14/14 | `$WF/logs12/` |
| SQLite final | `fa65c7bf` (= `fa6c1df7` in `src` and `tests`) | SQLite whole project ×2 + 1 stress, group tests ×3 | all green: 250 passed, 1 skipped; group 19/19 | `$WF/logs13/full*.log`, `group*.log`, `stress_*.log` |
| Pause sweep alone | `fa65c7bf` | `WorkflowRaceSweepContractTests.A_pause_racing_a_timer`, SQLite, 100 seeds | passed in 3 min 13 s | `$WF/logs15/step2.log` |

`git diff a3eae039 fa6c1df7 -- src tests` touches only `SqExecutor.cs`, `SqliteWorkflowStore.cs` and `SqliteWorkflowGroupTests.cs`. So R11's PostgreSQL, Redis, Core and Contract results stand for the final PostgreSQL and Redis code.

The nine R11 failures and their reruns ([`$WF/report11.md`](#where-the-artifacts-are)):

| Test | Cause | Rerun alone |
|---|---|---|
| 4 × PostgreSQL `DeploymentModeTests` / `PeerDeploymentModeTests` (`queue_paused not observed`) | job-level, load flake | 3/3 pass each |
| 3 × PostgreSQL outage tests (`StoreOutageTests`, `ScalerOutageTests`, `CapacityOutageTests`) | job-level; need a harness-owned container, so they fail whenever `RUNWICK_TEST_PG` is set | 3/3 pass each with `RUNWICK_TEST_PG` unset |
| Redis `WorkflowResolutionTestsBase.An_all_group_paused_with_partial_progress_…_races_expiry` (`stale_revision`) | load flake (WF37, Redis) | 3/3 pass |
| SQLite `SqliteWorkflowGroupTests.Finishes_of_several_runs_share_one_commit_…` (one extra commit counted) | the test counted lease renewals too; round 5 (`47b94082`) counts workflow commits only | 3/3 pass; green in every later SQLite run |

Two runs on the final code are not clean results and are listed so nobody mistakes them for passes or failures:

- `$WF/logs13/contract2.log`: the Contract project was aborted by the `blame-hang` collector (90 s without output) while `A_pause_racing_a_timer` ran. That sweep is silent for about 190 s at 100 seeds. Run alone it passed (`logs15/step2.log`). Bisecting the four fix commits with a 150 s limit timed out on all four (`$WF/logs14/summary.txt`), so the slowness predates the last commits.
- `$WF/logs15/step3.log`: the Contract project with `RUNWICK_TEST_STORES=Sqlite`. 187 passed, 7 failed, 5 skipped. All 7 are job-level tests that the store filter breaks: 4 theories with no SQLite row report "No data found", and 3 Redis-kind cases try to reach a Redis that was not running. No workflow test failed.

### Earlier runs still relevant

| Run | Commit | Scope | Result | Log |
|---|---|---|---|---|
| R10 every project | `3a923494` | Core, Contract, PostgreSQL, SQLite, Redis, AspNetCore, Cli, Outbox, Dashboard | 2,504 passed, 6 failed, 8 skipped; failures are the 3 outage tests (environment), 2 PostgreSQL deployment-mode flakes and 1 Redis telemetry flake, each explained in the report | `$WF/report10.md`, `$WF/logs10/` (TRX in `logs10/trx/`) |
| R10 workflow tests | `3a923494` | tests whose name contains "Workflow" | PostgreSQL 148, SQLite 146, Redis 155 (+1 flake), Core 110, Contract 25, AspNetCore 49, Cli 15, Dashboard 51, Outbox 8 passed; 1 gated skip per store | `logs10/trx/*.trx` |
| R10 step 5 | `3a923494` | docs snippet check, package graph, workflow sample | all exit 0; the sample charged once and completed | `$WF/logs10/step5-results.txt` |
| Browsers | `17a90c6c` (tip of `e1ce8cfc`) | 3 stores × 3 rounds; Chromium all flows incl. `drill.js`, WebKit every round, Firefox round 1 (smoke and workflows flows) | 689 pass lines, 1 FAIL (Chromium skeleton-layout timeout, Redis round 3, a known 1-in-9 flake) | `$WF/wk5-logs/`, brief `$WF/run-wk5.md` |
| Race sweeps, pinned seeds | `8615da56` | 25 pinned-seed reruns | 25/25 pass | `$WF/c2b-report.md` |

**Not rerun on the final code:** the AspNetCore, Cli, Outbox and Dashboard projects (last full run R10 on `3a923494`) and the browsers (last run on `17a90c6c`). Since then the store write paths (attribute order on every store, SQLite group commit) changed, but no code in those four projects or in the dashboard client changed. A full run of every project on the base commit is still owed ([section 18](#18-known-gaps-and-residual-risks)).

### How tests map to stores

The verdicts in section 8 rely on this table. A test in a shared base runs once per store.

| Shared base (`tests/Runwick.Harness/Workflows/`) | PostgreSQL class | SQLite class | Redis class |
|---|---|---|---|
| `WorkflowTests.cs` | `WorkflowTests` | `SqliteWorkflowBasicTests` | `RedisWorkflowBasicTests` |
| `WorkflowSafetyTests.cs` | `WorkflowSafetyTests` | `SqliteWorkflowSafetyTests` | `RedisWorkflowSafetyTests` |
| `WorkflowFaultTests.cs` | `WorkflowFaultTests` | `SqliteWorkflowFaultTests` | `RedisWorkflowCrashTests` |
| `WorkflowContractTests.cs` | `WorkflowContractTests` | `SqliteWorkflowContractTests` | `RedisWorkflowContractTests` |
| `WorkflowLifecycleTests.cs` | `WorkflowLifecycleTests` | `SqliteWorkflowLifecycleTests` | `RedisWorkflowLifecycleTests` |
| `WorkflowControlTests.cs` | `WorkflowControlTests` | `SqliteWorkflowControlTests` | `RedisWorkflowControlTests` |
| `WorkflowRaceTests.cs` | `WorkflowRaceTests` | `SqliteWorkflowRaceTests` | `RedisWorkflowRaceTests` |
| `WorkflowResolutionTests.cs` | `WorkflowResolutionTests` | `SqliteWorkflowResolutionTests` | `RedisWorkflowResolutionTests` |
| `WorkflowManagementTests.cs` | `WorkflowManagementTests` | `SqliteWorkflowManagementTests` | `RedisWorkflowManagementTests` |
| `WorkflowAnalysisTests.cs` (analysis base) | `WorkflowAnalysisTests` | `SqliteWorkflowAnalysisTests` | `RedisWorkflowAnalysisTests` |
| `WorkflowAnalysisTests.cs` (query-budget base) | `WorkflowQueryBudgetTests` | **none** | `RedisWorkflowQueryBudgetTests` |
| `WorkflowTelemetryTests.cs` | `WorkflowTelemetryTests` | `SqliteWorkflowTelemetryTests` | `RedisWorkflowTelemetryTests` |
| `WorkflowTelemetrySafetyTests.cs` | `WorkflowTelemetrySafetyTests` | `SqliteWorkflowTelemetrySafetyTests` | `RedisWorkflowTelemetrySafetyTests` |
| `WorkflowStoreDataTests.cs` | `WorkflowStoreDataTests` | `SqliteWorkflowStoreDataTests` | `RedisWorkflowStoreDataTests` |

Also on all three stores: `Contract.Tests/WorkflowRaceSweepContractTests.cs` and `WorkflowVectorContractTests.cs` (`CoreContractTests.Kinds`), and the `[Theory]` tests over `StoreKinds.All` in `AspNetCore.Tests`, `Cli.Tests` and `Dashboard.Tests`. `Outbox.Tests/WorkflowOutboxTests.cs` runs both SQL outbox sources against all three destinations. `Core.Tests` (registration, telemetry safety, analysis fixtures, alert fixtures, test helper) is provider-independent.

Each test carries a `[Trait("Case", "WFnn")]` with the plan's numbering, so `--filter Case=WFnn` selects a case.

## 8. Conformance verdicts per store, WF01–WF44

### How to read the verdicts

- **pass**: every observation the test plan requires for the case has a test that runs on that store and passed in the latest run of it.
- **partial**: the case's tests pass on that store, but at least one clause named in the test plan has no test that I could find. The gap is named.
- **flaky**: the case's tests passed, but one failed under load in a whole-project run and passed 3 of 3 alone. The plan does not accept a flaky pass.
- **pending**: an evidence case not yet run (none remain).

"No test found" means I searched the tests by case trait, test name and keyword and found nothing. It does not prove a gap. The reviewer should treat each such line as a question. I built the table by reading test code and run logs only; I ran nothing.

The starting point was the clause matrix written at `d5c00c91` (`$WF/matrix-out.md`). Coverage batches 1–10, the attribute filters and the drain fix closed many of its gaps. Each row below reflects the tests at `fa6c1df7`.

### Verdict table

| Case | PG | SQLite | Redis | Main tests (all stores unless marked) | Open clauses (reason for anything not "pass") |
|---|---|---|---|---|---|
| WF01 contracts, registration | partial | partial | partial | `Core.Tests/WorkflowRegistrationTests.cs` (10 refusals); `WorkflowContractTests`: producer-only host and version filter, size limits at limit and +1, step limit, parallel limit, attribute limits, group limits; `WorkflowVectorContractTests` (vectors on every store); docs snippet check (`logs10/step5-results.txt`) | No test found for an unsupported serializer or for reading an unknown contract version. `WorkflowApiTests.Start_runs_only_registered_code_and_refuses_a_submitted_definition_or_an_unknown_name` is a `[Fact]` on PostgreSQL only |
| WF02 replay, imperative fan-out | partial | partial | partial | `WorkflowContractTests.A_middleware_that_short_circuits_activations_…`; `WorkflowTests.Suspension_cases_on_the_real_store_…`; `WorkflowTelemetryTests.A_fan_out_and_join_records_its_dependency_edges_…`; `WorkflowStoreDataTests.A_retry_due_time_a_pending_step_and_a_wait_digest_survive_a_reload`; core `WorkflowSuspensionTests` | No test found that saves a routing decision, changes its external source and resumes; no zero/one/many item sweep; step reorder and result-type change are not asserted on their own |
| WF03 start races | partial | partial | partial | `WorkflowResolutionTests.Thirty_two_starts_through_separate_clients_…`, `A_start_command_ID_reused_for_another_request_is_refused_…`; `WorkflowTests.Concurrent_identical_starts_…`; sweep `A_start_command_replay`; `WorkflowApiSafetyTests.A_command_ID_reused_for_another_intent_…` | No test found for a retry across receipt expiry or history discontinuity |
| WF04 steps, retries, failures | partial | partial | partial | `WorkflowTests.Step_results_retries_and_failures_follow_the_attempt_budget`; `WorkflowContractTests.A_step_body_that_times_out_…`, `An_activation_that_hits_its_execution_timeout_inside_a_step_…`; `WorkflowControlTests.Compensation_runs_one_checkpointed_undo_…` | No test found for the reusable-step variant |
| WF05 kill points | **pass** | **pass** | **pass** | `WorkflowFaultTests.A_worker_process_killed_at_each_point_repeats_only_unconfirmed_work_with_the_same_key` (real process kill through `Harness.Peer`: before body, after external success, after checkpoint before reply, before next step, during settlement before and after commit; idempotent service and non-idempotent probe); `Recovery_drill_at_one_slot_…`; `WorkflowSafetyTests.An_attempt_whose_lease_expired_…`; `WorkflowTests.A_stale_attempt_cannot_save_…` | Process death only; machine power loss is not simulated (see section 16) |
| WF06 events and inbox | partial | partial | partial | `WorkflowResolutionTests.A_message_at_or_after_the_cutoff_never_resolves_the_wait_…`, `Two_waits_of_one_name_…`; sweeps `A_signal_racing_a_park`, `A_signal_racing_a_timeout`; `WorkflowRaceTests.A_signal_committed_with_no_worker_running_and_every_wake_dropped_…`; `WorkflowControlTests.Pause_holds_a_signal_…`; `WorkflowManagementTests` signal tests | "Inbox full" cannot be tested: spec 24 sets no inbox capacity. Astra also flags unbounded inbox growth (section 18) |
| WF07 first proof at one slot | partial | partial | partial | `WorkflowTests.First_proof_…`; `WorkflowRaceTests`: no worker running with wakes dropped, two competing signallers, drain then reopen, paused queue, shutdown during a woken activation | No workflow test found under a rate limit, claim-ahead or buffered finish, and no sleep/wake race |
| WF08 cancel, pause, timeout | partial | partial | partial | `WorkflowLifecycleTests.Cancellation_runs_the_checkpointed_cleanup_once_…`, `A_due_deadline_times_out_…`; `WorkflowRaceTests.A_worker_killed_during_cleanup_after_its_refund_checkpoint_…`; `WorkflowSafetyTests.A_deadline_due_before_the_claim_…`, `A_renamed_cleanup_step_…`; sweeps `A_cancel_racing_a_step_save`, `A_pause_racing_a_timer` | No dedicated race found between cancel and a normal finish, a manual resume or a pending retry |
| WF09 fan-out and children | partial | partial | partial | `WorkflowRaceTests.Parallel_step_bodies_at_the_limit_minus_one_at_and_plus_one_…`; `WorkflowLifecycleTests.Child_jobs_and_workflows_run_while_the_parent_holds_no_slot_…`; `WorkflowManagementTests.Queue_scoped_grants_…` (child access) | No test found for children on other queues, lost dispatch or completion replies, or cancelling a parent then returning an old child after a rerun |
| WF10 versions, patches, continuation | partial | **pass** | partial | `WorkflowLifecycleTests.A_worker_never_claims_an_unregistered_version_…`, `Patched_is_false_…`, `Continue_as_new_links_both_runs_…`; `WorkflowRaceTests.The_step_cap_refuses_the_next_step_…_continuation_at_the_cap_…`; `WorkflowSafetyTests.A_message_consumed_before_continue_as_new_…`; SQLite `SqliteWorkflowGroupTests.Every_fenced_write_with_a_lost_reply_reports_its_own_attempt` (lost continue reply) | PostgreSQL and Redis: the continuation reply loss is tested as a resend, not as an injected lost reply |
| WF11 store atomicity and faults | partial | partial | partial | `WorkflowFaultTests.A_reply_lost_after_each_workflow_transition_committed_…` (start, step, park, finish, signal), `Every_operator_control_whose_reply_was_lost_…`; PG `WorkflowProxyFaultTests` (reply lost on the wire); Redis `RedisWorkflowFaultTests` (interruption after each write and lost final reply, script reload, kill and AOF restart); all 7 race sweeps against the reference model; SQLite `SqliteWorkflowGroupTests` | No PostgreSQL lock-order test and no client-restart case found. Redis interruption does not yet cover continuation, settlement and purge publication (Astra known gap) |
| WF12 transactions, outbox, schedules | partial | partial | partial | PG and SQLite `WorkflowStoreTests` / `SqliteWorkflowTests` (step with business write, stale owner, rolled-back and unknown commit, lease expiry); staged start on PG and SQLite; start intent on all three; `WorkflowOutboxTests.A_start_staged_twice_with_a_lost_delivery_reply_starts_one_run_on_every_destination_store` (2 sources × 3 destinations); Redis `A_caller_transaction_is_refused_on_redis_…`; PG `A_schedule_occurrence_starts_one_run_…`, `A_manual_trigger_starts_one_run_…` | PG: schedule misfire and catch-up are not asserted on their own. SQLite and Redis: no workflow schedule-occurrence or manual-trigger test found |
| WF13 retention | partial | partial | partial | `WorkflowAnalysisTests.One_retention_pass_over_every_run_state_…`, `Start_receipts_and_business_bindings_survive_detail_expiry_…`, `A_reveal_racing_the_retention_batches_…`; `WorkflowManagementTests` retention tests; Redis `Workflow_detail_expiry_counts_every_record_byte_…` | No test found that races an outbox retry or a rerun with pruning; reclaimed values and indexes are asserted on Redis only |
| WF14 access matrix | partial | partial | partial | `WorkflowAccessSweepTests.Every_workflow_route_answers_401_403_or_404_by_grant_queue_and_host_…` (driven from the mapped routes; an unlisted route fails), `Lists_counts_lookups_and_offered_actions_cover_only_the_callers_queues`; `WorkflowApiSafetyTests.Generic_job_routes_workers_events_and_audit_never_reach_an_activation_job_or_a_run`; `WorkflowManagementTests.Queue_scoped_grants_…`; `WorkflowPageTests` (all stores); `BuildAndPermissionTests.Nav_and_can_map_match_the_preset_permissions` | No test found that a missing contract disables typed input, or for timing side channels |
| WF15 command safety | **pass** | **pass** | **pass** | `WorkflowApiSafetyTests` (antiforgery, content type, oversize, chunked, malformed, revoked grant, rate exhaustion, changed intent); `WorkflowResolutionTests.Simultaneous_operators_on_one_revision_…`; sweep `Two_operators_on_one_revision`; `WorkflowApiTests` stale codes; `WorkflowPageTests` resend and refused cursor; `CliWorkflowTests` | — |
| WF16 four-surface equivalence | partial | partial | partial | the same pause, stale-tab, resume, cancel scenario through session and HTTP (`WorkflowApiTests.The_same_pause_resume_cancel_scenario_…`), CLI (`CliWorkflowTests.The_same_…`) and dashboard endpoints (`WorkflowDashboardCoverageTests.The_same_…`); `CliWorkflowTests.Workflow_commands_match_the_api_and_keep_values_out_of_argv` (paging, stats, exit codes, stdin, no secrets in argv) | Early wake, retry, typed supply, void skip and rerun are not compared across the four surfaces; the "UI" leg is the dashboard's server endpoints, not a browser |
| WF17 operator dashboard | partial | partial | partial | `WorkflowDashboardCoverageTests` (partial reload, two mounts, expired session, stale tab, hostile, RTL and long labels); browser `drill.js` and `workflows.js` on all three stores: hidden-tab polling, offline recovery, back/forward, focus and filters across a poll, CSP | No test found comparing a workerless host with a mounted host |
| WF18 graph and rendering | partial | partial | partial | `WorkflowDashboardCoverageTests.No_steps_a_thousand_steps_and_a_hundred_parallel_keys_…`, `The_run_view_shows_only_the_branch_each_run_took_…`, `Many_generations_…`; browser: waterfall, graph and keyboard table, accessible names, 390 px, 200% zoom | No test found for days of waiting or for the UI with a missing trace backend |
| WF19 telemetry | partial | partial | partial / flaky | `WorkflowTelemetrySafetyTests.Success_backoff_replay_child_work_and_cancellation_emit_the_frozen_names_…`, `A_commit_whose_reply_is_lost_is_counted_once_or_not_at_all_…`, `A_throwing_or_blocking_listener_…`; `WorkflowTelemetryTests.A_run_emits_bounded_metrics_linked_spans_and_stored_timings`; `Core.Tests/WorkflowTelemetrySafetyTests.The_sdk_exports_the_workflow_instruments_and_spans_…_logs_stay_free_of_payloads` | No test found for resource recording off, process-overlap labels or a restart capture. Redis: `Success_backoff_…` timed out once under load in R10 and passed alone |
| WF20 telemetry safety | **pass** | **pass** | **pass** | `WorkflowTelemetrySafetyTests.A_secret_in_every_business_input_reaches_no_metric_span_log_or_default_read`, `A_store_sample_that_never_returns_…`; `WorkflowSecretApiTests`, `CliWorkflowSecretTests`; `WorkflowPageTests.Pages_carry_exact_props_and_no_business_value_reaches_html_or_props`; core million measurements, two collectors, stale gauges, stalled sample; `WorkflowAlertFixtureTests` (each alert quiet, fires, clears) | — |
| WF21 upgrade rehearsal | **pass** | **pass** | **pass** | `eng/rehearse-wf21.sh`; see section 11 | – |
| WF22 benchmarks | **fail** | **fail** | **fail** | `docs/reports/evidence/wf22/<store>-<scenario>/`; see section 12 | A passes; B and C miss their budgets on every store; D fails on PostgreSQL; E fails on Redis; F p95 fails on PostgreSQL; open completion-count defect in C on PostgreSQL and Redis |
| WF23 clean install | **pass** | **pass** | **pass** | `eng/smoke-package-install.sh wf23`; see section 13 | – |
| WF24 suspension semantics | **pass** | **pass** | **pass** | core `WorkflowSuspensionTests` (about 50 cases) and `WorkflowHarnessTests.Suspension_cases_…`; `WorkflowTests.Suspension_cases_on_the_real_store_…` (all stores) | Engine-level. Astra notes the handover barrier test still relies on `Task.Delay(1)` (section 17) |
| WF25 FIFO and one-shot approvals | partial | partial | partial | `WorkflowResolutionTests.A_timed_out_read_consumes_nothing_and_after_a_restart_a_null_message_and_a_data_message_are_read_in_order`, `An_old_approval_bound_to_an_expired_wait_…`; `WorkflowSafetyTests.A_message_consumed_before_continue_as_new_…`; `WorkflowLifecycleTests.Fifo_reads_…` | No test found that delivers an approval between address reservation and the wait, then crashes and resumes |
| WF26 wake recovery | **pass** | **pass** | **pass** | `WorkflowRaceTests`: wakes dropped with no worker, two recovery scanners, two signallers from two processes, obsolete timer after a newer wait, drain and reopen; `WorkflowLifecycleTests.Recovery_*` (second pass finds nothing); `WorkflowRaceTests.A_wake_on_a_paused_queue_…` | — |
| WF27 declared-intent digests | partial | partial | partial | `WorkflowContractTests.A_changed_payload_type_or_timeout_parks_…_names_only_that_category`, `A_changed_child_input_or_target_parks_…`, `A_step_that_changed_kind_parks_…`; core digest-order tests | No test found that changes only the trace context |
| WF28 rerun | partial | partial | partial | `WorkflowControlTests.Rerun_previews_then_advances_the_generation_…`; stale tab in the HTTP and CLI scenarios; `WorkflowManagementTests` bulk preview and expired-run refusal | No test found for refusing a cut between a correlated request and its response; rerun is not driven through HTTP, CLI or UI |
| WF29 cancel and refund | **pass** | **pass** | **pass** | `WorkflowSafetyTests.A_cancel_after_the_charge_but_before_its_result_is_saved_refunds_once_skips_or_leaves_the_cleanup_unresolved`; `WorkflowRaceTests.A_worker_killed_during_cleanup_after_its_refund_checkpoint_…`; `WorkflowControlTests.Compensation_runs_one_checkpointed_undo_…` | — |
| WF30 caller transaction plus receipt | **pass** | **pass** | **pass** | PG and SQLite `A_step_with_a_business_write_replays_from_its_checkpoint_on_every_redelivery_and_the_third_changes_nothing`, `A_void_step_leaves_its_checkpoint_…`, unknown-commit tests; Redis `A_caller_transaction_is_refused_on_redis_…`, `A_signal_commit_interrupted_after_each_write_…`, `A_start_intent_job_…` | Redis checks the documented refusal plus receipt recovery, as the plan allows |
| WF31 progress, bounded history | partial | partial | partial | `WorkflowAnalysisTests.Lease_renewals_without_step_progress_…`, `A_wake_that_stalls_is_shown_as_overdue_…`, `A_saturated_queue_shows_the_running_run_…`, `A_detail_that_expires_between_two_pages_…`; `BoundedReads`; Redis `A_steps_or_history_page_reads_…_in_one_script_call` | No test found asserting that stale or repeated commands add no repair count |
| WF32 fork | partial | partial | partial | `WorkflowResolutionTests.A_fork_and_its_source_advance_cancel_and_prune_independently`; `WorkflowControlTests.Fork_inherits_the_prefix_without_the_approval_…`; `WorkflowManagementTests.A_fork_lands_on_…`, `A_fork_cut_after_a_pending_compensatable_effect_…`; lost reply in `Every_operator_control_whose_reply_was_lost_…`; HTTP denial in the access sweep | Fork is not driven through HTTP, CLI and dashboard with audit and replay; the plan asks WF32–35 on all four surfaces |
| WF33 edit and rerun | partial | partial | partial | `WorkflowControlTests.Fork_inherits_…_edit_and_rerun_starts_over_from_new_input`; `WorkflowApiSafetyTests.Edit_and_rerun_needs_start_on_the_destination_queue_and_never_reveals_the_source_…` | No test found for invalid input; not driven through CLI and dashboard |
| WF34 compensation | partial | partial | partial | `WorkflowControlTests.Compensation_runs_…`, `Compensating_two_targets_…`, `Recovery_repairs_a_compensation_whose_activation_is_gone`; `WorkflowManagementTests.A_compensation_keeps_its_waits_…`; `WorkflowApiSafetyTests.A_compensation_for_an_action_no_handler_registered_is_refused_…` | Not driven through CLI and dashboard with audit and replay |
| WF35 bulk | partial | partial | partial | `WorkflowResolutionTests.A_bulk_applies_to_its_listed_runs_only_while_the_live_filter_changes_…`; `WorkflowControlTests.Bulk_applies_each_item_with_its_own_receipt_…`; `WorkflowPageTests.Bulk_preview_keeps_the_dashboard_cap_…` | Bulk is not driven through HTTP and CLI; one audit per applied item is not asserted on its own |
| WF36 any group | **pass** | **pass** | **pass** | `WorkflowResolutionTests.Members_of_an_any_group_racing_each_other_give_one_winner_and_its_lost_reply_and_a_restart_change_nothing`, `A_message_at_or_after_the_cutoff_…`, `An_old_approval_…_retired_loser_…`; `WorkflowLifecycleTests.An_any_group_…`; sweep `An_any_or_all_group_racing_its_members_and_its_park` | — |
| WF37 all group | partial | partial | partial / flaky | `WorkflowResolutionTests.An_all_group_paused_with_partial_progress_…_races_expiry`; `WorkflowLifecycleTests.An_all_group_records_partial_progress_across_a_restart_…`; `WorkflowContractTests.A_group_takes_one_to_its_member_limit_…`; sweep | No test found for "one duration observation per resolved group". Redis: the expiry race failed once under load in R11 and passed 3/3 alone |
| WF38 sleeps, signals, management | partial | partial | partial | `WorkflowApiSafetyTests.A_management_signal_the_wait_does_not_allow_is_refused_…`; `WorkflowManagementTests` signal tests; `WorkflowManagementTests.Dashboard_reads_carry_…group_counts…` | No test found for absolute instants (`SleepUntilAsync` appears only in the benchmark), past deadlines, or group progress through CLI and HTTP. The webhook signal is checked only by the WF23/WF43 consumer (both pass) |
| WF39 comparison | **pass** | **pass** | **pass** | `WorkflowAnalysisTests.Two_periods_match_a_hand_calculated_comparison_…`, `Two_versions_show_added_removed_and_changed_steps_…`; `Core.Tests/WorkflowAnalysisFixtures.cs` (inherited step, retries, five-sample medians) | — |
| WF40 critical path | **pass** | **pass** | **pass** | `Core.Tests/WorkflowAnalysisFixtures.cs`: the literal 2 s / 8 s / 1 s case with the 6 s queue, a 60 s planned sleep, a grandchild's delay; core analyzer tie and missing-edge tests; store edges via `A_fan_out_and_join_records_its_dependency_edges_…` | Analysis is provider-independent; recorded once |
| WF41 dashboard analysis flow | partial | partial | partial | `WorkflowDashboardCoverageTests.From_the_version_comparison_to_the_slow_run_its_highlighted_path_and_its_failed_attempts_with_full_and_restricted_grants`; browser drill keyboard and filters | No test found with usage recording off, or one that checks the resources panel |
| WF42 analysis under load | partial | partial | partial | `WorkflowAnalysisTests.Analysis_taken_while_the_run_and_others_are_written_…`, `A_fan_out_beyond_the_child_limit_…`, `Replays_and_resends_emit_nothing_twice_…`; `A_forced_query_timeout_is_refused_as_a_whole_…` (PG and Redis) | The lease-margin and WF22 overhead clauses were not measured: WF22 ran without the OBS-11 lease-margin check. SQLite has no forced-query-timeout test (no query-budget class) |
| WF43 no Cloud, no egress | partial | partial | partial | `eng/wf43.sh`; see section 14 | Every check passed on every store, with no non-loopback call. Partial because the drills and WF32–41 were not run inside the isolated install |
| WF44 run attributes | **pass** | **pass** | partial | `WorkflowControlTests.Attributes_are_set_at_start_and_in_the_handler_…`, `An_attribute_set_back_to_its_stored_value_…`, `A_checkpoint_after_a_reload_…`; `WorkflowStoreDataTests.An_older_attribute_snapshot_saved_last_never_replaces_a_newer_one`; `WorkflowAnalysisTests.Attribute_lookup_by_one_and_two_attributes_…_follows_a_continuation`; `WorkflowManagementTests.List_stats_and_compare_filter_by_one_and_two_attributes_…`; HTTP, CLI and dashboard filter tests (all stores); `WorkflowContractTests.Attributes_fit_at_their_…_limits_…`; secret scan; `WorkflowAttributeFilterScaleTests` (PG, a million runs, passed in 7 min 33 s) and `SqliteWorkflowAttributeFilterScaleTests` (passed in 2 min 42 s) | Redis: the million-run test exists only as the gated `Attribute_lookup_with_one_million_runs_stored_stays_inside_the_query_budget` (`RUNWICK_WF_MILLION=1`) and has not run |

### Counts

| Verdict | PostgreSQL | SQLite | Redis |
|---|---|---|---|
| pass | 13 | 14 | 12 |
| partial | 30 | 29 | 29 |
| partial and flaky | 0 | 0 | 2 (WF19, WF37) |
| pending | 0 | 0 | 0 |
| fail | 1 (WF22) | 1 (WF22) | 1 (WF22) |

The plan requires three passing verdicts per case before handoff. This base does not meet that bar yet. Most open clauses are single variants (a race partner, a surface, a fault point) in cases whose main observations are tested on every store.

## 9. The two end-to-end drills

| Drill | Where | Covered | Not covered |
|---|---|---|---|
| 1. Recovery at one slot, every store | `WorkflowFaultTests.Recovery_drill_at_one_slot_with_two_peers_survives_a_kill_and_a_lost_approval_acknowledgment` (steps 1–4) and `A_worker_process_killed_at_each_point_…` (step 5), on all three stores with two peer processes | Two starts with one business ID make one run; kill after the charge checkpoint; peer B re-enters with one charge call; approval wait visible; ordinary job on the same slot; same approval twice with the first ack lost; two keyed shipments, one retried; receipt child at one slot; nothing left pending. Step 5: idempotent service makes one effect, non-idempotent probe shows two effects visibly | Step 4's "compare full stored history with the model" and "follow all authorized dashboard links with export disabled" are not part of this test (the model comparison exists in the race sweeps, not in the drill) |
| 2. Operator recovery, three identities | `src/Runwick.Dashboard/ClientApp/e2e/drill.js` (Chromium, all three stores, `$WF/wk5-logs/`); server legs in `WorkflowDashboardCoverageTests` | Admin, operator and a viewer without `Workflows.Read`; two tabs at one revision (retry wins, supply refused as stale); invalid then valid supplied result; pause, event, resume; generations; direct unauthorized URLs; refused reveals | The plan's identities are a queue-restricted viewer, a controller and a separate disclosure principal; the drill uses admin, operator and a no-read viewer. The drill does not rerun a safe suffix, cancel during a later body, reveal an expired detail per identity, search logs and exports for the secret fixture (the WF20 scans do that separately) or drop a reply after an accepted command |

## 10. The eleven observability features

The plan asks for all eleven features working from Runwick's own store with exporters and collectors disabled, then an independent check of OpenTelemetry export. All store tests run without exporters. The explicit "no exporter" run is part of WF23 (passed on every store, section 13).

| Feature | Evidence (tests run on all three stores unless marked) |
|---|---|
| Step execution history | `WorkflowManagementTests.Dashboard_reads_carry_due_times_…`; `WorkflowDashboardCoverageTests.Many_generations_…`; `WorkflowAnalysisTests.A_detail_that_expires_between_two_pages_…`; browser "steps" flow |
| CPU, memory and allocations | `WorkflowTelemetryTests.A_run_emits_bounded_metrics_linked_spans_and_stored_timings` (per-try usage stored and labelled process-wide). **Gap:** no test of the dashboard's resource view, of recording off, or of overlap warnings |
| Execution waterfall | browser "steps: waterfall bars, the graph and the keyboard table alternative" (Chromium, Firefox, WebKit; all stores) |
| Interactive dependency graph | `WorkflowTelemetryTests.A_fan_out_and_join_records_its_dependency_edges_and_the_critical_path_follows_them`; same browser flow; `WorkflowDashboardCoverageTests.The_run_view_shows_only_the_branch_each_run_took_…` |
| Execution versus waiting time | `Core.Tests/WorkflowAnalysisFixtures.cs` (planned sleep is waiting time, late wake is a delay, 6 s queue named) |
| Retry and failure analysis | `WorkflowAnalysisFixtures.Alignment_marks_changed_removed_and_new_steps_and_sums_retries_…`; WF41 dashboard test (failed attempts) |
| Child job and workflow visualization | WF41 dashboard test (highlighted path through children, restricted grants); `WorkflowAnalysisFixtures.A_grandchilds_queue_delay_…`; core analyzer hidden-child test |
| OpenTelemetry | `Core.Tests/WorkflowTelemetrySafetyTests.The_sdk_exports_the_workflow_instruments_and_spans_…` (in-memory exporter); independent export to a local OTLP receiver is part of WF43 (passed on every store, section 14) |
| Historical performance comparison | `WorkflowAnalysisTests.Two_periods_match_a_hand_calculated_comparison_…`; HTTP, CLI and dashboard compare with attribute filters |
| Automatic bottleneck identification | `WorkflowAnalysisFixtures.Two_overlapping_children_then_one_second_of_work_is_nine_seconds_with_the_six_second_queue_named`; WF41 highlighted path |
| Workflow version comparison | `WorkflowAnalysisTests.Two_versions_show_added_removed_and_changed_steps_…`; WF41 starts from the version comparison |

## 11. WF21: migration and recovery rehearsal

**What it proves.** A store created by the released v0.3.0 binaries upgrades to the Workflows layout, an old binary is refused afterwards, parked runs survive a forward change, and a rollback restores the backup and reconciles what was written after it.

**Required observation (test plan).** Old binary rejected on an incompatible revision. Parked state survives a supported forward change. Rollback uses a compatible backup and reconciles discontinuity. No unsupported profile appears ready.

**Steps per store** (`eng/rehearse-wf21.sh`, header):

1. v0.3.0 creates the store and seeds finished, pending, scheduled and running jobs; the worker holding the running job is killed.
2. Runbook: status, drain (a new old process is refused), backup, maintenance.
3. A failed migration (PostgreSQL lock timeout, SQLite held write lock, Redis pending intent). The store stays at the old revision; v0.3.0 runs a job after reopening.
4. The real migration with the new CLI. v0.3.0 binary and CLI refused; every seeded job finishes on the new binary; upgraded schema equals a fresh one.
5. Workflow fixture: parked runs (signal, timer) and one inside a step, SIGTERM, migrate again (no-op), restart with version 2 beside version 1. Parked runs finish on v1; a new run starts on v2.
6. Rollback: drain, maintenance, restore, the restore runbook's checks; v0.3.0 reopens and finishes every pre-backup job; post-backup writes listed for reconcile. Redis also: a server without the AOF-always profile is refused.

**Budgets.** None numeric. Pass means every check in the script passes.

| Store | Result | Runtime | Failed checks | Evidence |
|---|---|---|---|---|
| PostgreSQL (33 → 34) | **PASS** (34 checks) on `262fe2f8` | 2 m 43 s | none. The first run on `fa6c1df7` failed one check because the script's own catalog query was refused by PostgreSQL 18 (`unknown || "char"`); `262fe2f8` casts it to text and the rerun passed with an empty `schema-diff.txt` | `docs/reports/evidence/wf21/postgres/` (log.txt, summary.md, schema-diff.txt) |
| SQLite (4 → 5) | **PASS** (35 checks) on `fa6c1df7` | 2 m 30 s | none | `docs/reports/evidence/wf21/sqlite/` |
| Redis (3 → 4) | **PASS** (36 checks) on `fa6c1df7` | 2 m 40 s | none | `docs/reports/evidence/wf21/redis/` |

PostgreSQL: the upgraded schema equals a fresh migration (`schema-diff.txt` is empty). Redis: the injected pending intent makes migrate fail with `intent_pending`, and the real migration then succeeds on its first attempt; a server without the AOF-always profile is refused by both migrate and doctor (`store_profile_mismatch: appendonly=no`).

An earlier run on pre-fix code failed many checks. The script was fixed afterwards (`b95a9637`: log truncation, schema diff file, doctor `warn` check). Those earlier results are not used here.

## 12. WF22: performance

**What it measures.** Ordinary-job regression, workflow throughput, live admission, wake-up latency with many parked runs, replay cost, operators under load, and overload with recovery. Per store, as alternating matched pairs on fresh stores, with safety checks after every run (stuck eligible runs, orphan activations, lost committed effects, double resolutions).

**Budgets** (test plan, "Proposed scorecard"). No per-store frozen scorecard from B0 was found in the repository, so these proposed conditions are the budgets. They are targets, not measured results.

| Scenario | Comparison | Pass condition |
|---|---|---|
| A · ordinary jobs | v0.3.0 control vs candidate with workflows unregistered, then registered but idle; 20,000 × 1 KiB at 16 and 64 slots, plus live traffic | ≥95% of control throughput; ≤10% increase in pickup and confirmed-finish p99; no new refusals at the control's sustainable load |
| B · workflow throughput | 1 no-op inline step vs 1 no-op job; then 10 and 100 steps with 128-byte results | one-step workflows ≥75% of job drain throughput; 10 and 100 steps: newly committed steps/s ≥ jobs/s |
| C · sustained load | fixed-schedule starts around capacity, no-op and 10 ms bodies | one-step workflows ≥75% of the job sustainable rate; zero refusals, no sustained growth, ≥99% of offers completed in the window |
| D · parked runs and wake-up | 1,000 vs 100,000 parked runs, same 100 due | ≤20% increase in wake-to-ready p99; unloaded p99 wake-to-ready ≤ two poll intervals + one store-call budget |
| E · replay and fan-out | resume after 1, 10, 100, 1,000 checkpoints | no per-checkpoint round trip on resume; 10× more archived attempts add ≤10% to resume p99 |
| F · operators under load | workers alone vs 20 viewers polling every 5 s | ≥90% of worker throughput; list/detail p95 ≤250 ms, p99 ≤1 s |
| G · overload and recovery | 150% of sustainable rate, back to 100%, one worker killed | bounded buffers, explicit backpressure, no silent loss or orphaned activation; stable queue and memory; recovery time recorded |
| All | — | zero unauthorized writes, lost committed effects, double resolutions and stuck eligible runs; telemetry-on throughput ≥90% of off and minimum lease margin ≥ StopMargin (OBS-11, reference host only) |

**Method for this base.** Three pairs per screen (the plan asks five for a screen), on the shared host, so every result is diagnostic and marked busy-host where the host was loaded. The reference-host comparison and the seven-pair confirmation belong to P2–P3.

Run: `fa6c1df7` code (the harness reports the commit it ran from, `63a98ca7`, which adds only evidence and this report), 13 December 11:03 UTC to 14 December 04:15 UTC, 17 h 12 min, three pairs per screen, one screen at a time, Release build. Host: 8 cores, shared. Every screen's `summary.md` and raw per-run JSON are in `docs/reports/evidence/wf22/<store>-<scenario>/`; the driver's timing and load log is `wf22/_timing.txt`. **Busy host:** another project's benchmarks and test runs ran on the same machine from 19:09 to about 19:50 UTC (load up to 30 on 8 cores, `wf22/_external-load.txt`). That overlaps only PostgreSQL D rounds 2 and 3; those numbers are marked busy-host and do not count against the budget.

**Result: WF22 fails its budgets on all three stores.** Ordinary jobs are unaffected (A passes). Workflow throughput (B), sustained load (C) and, on PostgreSQL, 100,000 parked runs (D) miss their budgets by a wide margin. No run on any store re-executed a step body, resolved a step twice or saw a completion twice.

| Store | A | B | C | D | E | F | G |
|---|---|---|---|---|---|---|---|
| PostgreSQL | pass | **fail** | **fail**, safety check failed | **fail** (busy host in part) | pass, with a harness false alarm | pass on throughput, **fail** list p95 | completed, recovery not reported |
| SQLite | pass | **fail** (1 and 10 steps) | **fail** | wake-up pass; **fail** stats query budget | pass, with a harness false alarm | pass | completed, recovery not reported |
| Redis | pass | **fail** | **fail**, safety check failed | pass; 1 of 3 big runs timed out | **fail** (store calls grow per checkpoint), plus the harness false alarm | pass on throughput, list p95 near budget | completed, recovery not reported |

Ratios below are the median of three paired ratios, with the spread in brackets. Times are milliseconds unless marked.

**A · ordinary jobs (budget ≥0.95 of v0.3.0).**

| Store | 16 slots, unregistered / idle | 64 slots, unregistered / idle | Live 200/s, unregistered / idle |
|---|---|---|---|
| PostgreSQL | 1.097 (0.977..1.260) / 0.930 (0.923..1.190) | 0.890 (0.878..0.984) / 0.978 (0.829..1.073) | 1.003 / 1.003, p99 370 / 326 vs control 835 |
| SQLite | 1.043 (0.972..1.262) / 1.002 (0.808..1.037) | 0.874 (0.791..1.144) / 0.782 (0.673..1.136) | 1.008 / 1.008, p99 274 / 350 vs control 609 |
| Redis | 0.981 (0.929..1.124) / 1.018 (0.920..1.097) | 1.177 (1.150..1.190) / 1.208 (1.204..1.228) | 1.004 / 0.977, p99 359 / 951 vs control 461 |

Every spread crosses 0.95 or sits above it except the 64-slot drains on SQLite and PostgreSQL unregistered, whose medians are 0.87–0.89 with spreads reaching 0.98–1.14. Three pairs cannot separate that from noise on this host. Verdict: pass, with the 64-slot drains to confirm at seven pairs. Redis idle at 200/s had 404 failed dispatches against 37 for the control and a higher p99; recheck.

**B · workflow throughput (one step ≥0.75 of jobs; 10 and 100 steps: steps/s ≥ jobs/s).**

| Store | jobs/s | 1 step | 10 steps (steps/s ratio) | 100 steps (steps/s ratio) | checkpoint p99 |
|---|---|---|---|---|---|
| PostgreSQL | 610.7 | 31.9/s, **0.055** (0.041..0.056) | 114.9 steps/s, **0.188** | 147.5 steps/s, **0.242** | 253–328 |
| SQLite | 697.5 | 136.1/s, **0.195** (0.187..0.204) | 569.7 steps/s, **0.817** | 955 steps/s, 1.249 (pass) | 35–62 |
| Redis | 580.7 | 52.8/s, **0.091** (0.084..0.104) | 194.8 steps/s, **0.349** | 248.1 steps/s, **0.479** | 203–243 |

PostgreSQL uses 5.1 transactions per one-step workflow against 0.18 per job; Redis uses 113 commands per one-step workflow against 13.7 per job. That per-workflow store cost is the main cause. SQLite improved after the group commit (one step was 0.079 and ten steps about 0.3 on `e1ce8cfc`) but still misses two of three budgets.

**C · sustained load at 200 offers/s (one step ≥0.75 of jobs, ≥99% done in window).**

| Store | jobs/s, done in window | workflows/s, done in window | ratio | safety |
|---|---|---|---|---|
| PostgreSQL | 199.3–199.7, 99.8–99.96% | 0.2, 0% | **0.001** | **0 of 6 runs pass** |
| SQLite | 188–189, 94.3% | 78–81, 35% (p50 28 s) | **0.43–0.46** | 6 of 6 pass |
| Redis | 181–183, 90–91% | 0.5–0.8, 0% | **0.003–0.004** | **0 of 6 runs pass** |

On PostgreSQL and Redis the workflow arm falls behind at once: accepting a start takes 17 s at the median, about 4,000–9,000 runs complete in the whole run, and 26,000–47,000 runs are still ready with an activation job pending when the safety check runs. These count as "stuck eligible runs" in the harness because the queue never drained; they are backlog, not lost runs.

**Open defect, must be investigated before P0 closes.** In every PostgreSQL and Redis C run, the worker process saw more runs complete than the store holds as completed: 88–102 more on PostgreSQL and 117–132 more on Redis, reported as 12–23 and 59–70 "lost committed effects". It may be a timing gap in the harness (a completion seen before the store's commit while the store is overloaded and the check settles for only 30 s) or a real lost completion. I could not tell from the evidence. Evidence: `wf22/postgres-c/r*-wf.json` and `wf22/redis-c/r*-wf.json`, field `safety`.

**D · 100 due among 1,000 vs 100,000 parked (≤20% increase in wake-to-ready p99).**

| Store | 1,000 parked: wake p99 | 100,000 parked: wake p99 | seed time for 100,000 | result |
|---|---|---|---|---|
| PostgreSQL | 6,803 (busy host, load 16.7) | no result: 0 of 3 runs finished | 65 min per run | **fail** |
| SQLite | 677 | 657; paired ratio 1.298 (0.829..1.415) | 25 min | wake-up p99 did not rise; **every run then failed** its safety query |
| Redis | 2,724 | 1,936; paired ratio 0.738 (0.510..0.967, 2 runs) | 37 min | pass; 1 run of 3 ended in a `RedisTimeoutException` |

PostgreSQL with 100,000 parked runs: 29,000–51,000 runs became ready and stayed queued, and only 0–3 of the 120 tracked runs completed before the check. Nothing was lost or run twice. The D paired-ratio column comes from the harness and its spread is wide; the verdicts use the p99 medians. SQLite: the end-of-run workflow statistics query exceeds its management budget at 100,000 runs (`ManagementQueryBudgetException`), so the run is marked failed even though wake-up was measured. The unloaded budget (wake p99 ≤ two poll intervals + one store-call budget) is not met on any store here: p99 is 0.7 s on SQLite, 2.7 s on Redis and, busy host aside, several seconds on PostgreSQL.

**E · resume after 1, 10, 100, 1,000 checkpoints.** Resume time does not grow with history: the paired ratios against one checkpoint are 0.42–1.22 on every store, with wide spreads. PostgreSQL uses 9.2 transactions per resume at 1 and 10 checkpoints, 15.9 at 100 and 68.6 at 1,000; Redis 166, 175, 301 and 1,545 commands. On Redis that is about 1.4 extra commands per extra checkpoint, which looks like a per-checkpoint round trip on resume; the budget forbids it, so Redis E is a fail. On PostgreSQL it is about one extra transaction per 17 checkpoints: not per checkpoint, but it grows and should be explained. SQLite has no store-call counter. Every 1,000-checkpoint run is marked "lost committed effects: 20" on all stores. **That is a harness false alarm:** the safety check lists each run's steps with `limit: 1000` and expects 1,000 back, but the management API caps a page at 200 (`ManagementSession.MaxPageSize`). The store holds all 20 runs completed with every step succeeded. Fix the harness to page through.

**F · 20 viewers polling every 5 s (≥0.90 of throughput; list and detail p95 ≤250, p99 ≤1,000).**

| Store | ratio | list p95 / p99 | detail p95 / p99 |
|---|---|---|---|
| PostgreSQL | 0.964 (0.902..0.996) | **321** / 621 | **304** / 526 |
| SQLite | 1.085 (0.825..1.114) | 7.9 / 16.4 | 2.1 / 5.2 |
| Redis | 0.889 (0.882..1.012) | 219 / 414 | 105 / 179 |

PostgreSQL misses the p95 budget. Redis is just under the throughput budget at the median.

**G · overload to 150%, back to 100%, one worker killed.** Every accepted run completed on every store (29,325 SQLite, 31,754 PostgreSQL, 32,540 Redis), with no refusals and the safety check passing 3 of 3. Offer-to-done p99 was 42 s on SQLite, 144 s on Redis and 394 s on PostgreSQL; the oldest ready run reached 12 s, 178 s and 413 s. The harness did not record recovery times (the columns are empty), so the recovery clause is not measured.

**Not measured.** The one-hour mixed run per store was not started. Telemetry-on versus off and the minimum lease margin (OBS-11) belong to the reference host and were not run. Seven-pair confirmation and the reference host belong to P2–P3.

**Earlier numbers.** Screens taken on `e1ce8cfc`, before the SQLite group commit, were replaced by this run and are not used.

## 13. WF23: cold package install

**What it proves.** The packed packages install into a clean consumer with an empty NuGet cache, the guide and sample run, the embedded dashboard works without Node, the single-file CLI works, the packaged Grafana and Prometheus files are present, and production defaults work with no exporters and no workflow registration.

**Checks per store** (`eng/smoke-package-install.sh`, wf23 block): webhook signal, run completion, CLI list/get/stats/compare/attribute filter/analyze, a viewer refused, dashboard sign-in and the workflows, compare and run pages and run analysis, assets equal to the package's prebuilt `dist` and no Node, the sample's own `Program.cs` from packages, packaged ops files, then a run with no exporters and no workflow registration (ordinary jobs only).

**Budgets.** None numeric. Pass means every check passes.

| Store | Result | Runtime | Failed checks | Evidence |
|---|---|---|---|---|
| PostgreSQL | **PASS** (24 checks) | 19 s | none | `docs/reports/evidence/wf23/postgres/` |
| SQLite | **PASS** (24 checks) | 14 s | none | `docs/reports/evidence/wf23/sqlite/` |
| Redis | **PASS** (24 checks) | 14 s | none | `docs/reports/evidence/wf23/redis/` |

The earlier run failed "CLI attribute filter tenant=acme" on every store: the consumer's API group took the dashboard's cookie scheme, so the bearer CLI hit antiforgery. `b95a9637` fixed the consumer (bearer-only API with `ForMachineClients()`). Those earlier results are not used.

Already shown separately on `3a923494`: package graph OK (13 packages), docs snippets match their compiled regions, the workflow sample completes with one charge (`$WF/logs10/step5-results.txt`).

## 14. WF43: no Cloud, no egress

**What it proves.** The open-source packages work in a clean host per store with no Runwick Cloud credentials and no network beyond loopback.

**Method** (`eng/wf43.sh`, which runs the WF23 consumer with extra checks): install with the network, then run each host inside the network namespace of a `--network none` container, with `env -i` so no credential is inherited. `strace` records every `connect`, `sendto` and `sendmsg`; any non-loopback address or DNS port fails the run. A local OTLP/HTTP receiver counts trace and metric requests. A grep of environment, output, CLI replies and logs looks for cloud, enrollment, entitlement, licence key or billing.

**Budgets.** Zero non-loopback connection attempts, zero Cloud references, non-zero OTLP trace and metric requests at the local receiver, and every WF23 check passing inside the isolated host.

| Store | Result | Non-loopback attempts | OTLP requests (traces / metrics) | Cloud references | Evidence |
|---|---|---|---|---|---|
| PostgreSQL | **PASS** (24 checks) | 0 of 21 calls | 1 / 6 | 0 | `docs/reports/evidence/wf43/postgres/` |
| SQLite | **PASS** (24 checks) | 0 of 21 calls | 3 / 10 | 0 | `docs/reports/evidence/wf43/sqlite/` |
| Redis | **PASS** (24 checks) | 0 of 23 calls | 1 / 6 | 0 | `docs/reports/evidence/wf43/redis/` |

**Scope gap against the plan.** The plan asks to run both drills, WF32–38 and the WF39–41 comparisons inside the isolated install. The script runs the consumer's checks (signal, controls through the CLI, compare, analysis, a refused viewer), not the full drills. Record this as a partial WF43 even if every check passes.

## 15. Measurements available now

These come from test runs, not from benchmarks. They are diagnostic: the host was shared.

| Measurement | Value | Source |
|---|---|---|
| Million stored runs, list/stats/compare filtered by one and two attributes, PostgreSQL | inside the 1 s statement budget through `wf_attributes_value_ix`; test wall time 7 min 33 s (mostly loading) | `logs10/trx/Runwick.Postgres.Tests.trx` (`3a923494`) |
| The same, SQLite | inside the budget through the attribute index; test wall time 2 min 42 s | `logs10/trx/Runwick.Sqlite.Tests.trx` |
| One million telemetry measurements with random workflow and step names | series stay under the cap; 11.6 s | `logs10/trx/Runwick.Core.Tests.trx` |
| Race sweep `A_pause_racing_a_timer`, 100 seeds, SQLite | 3 min 13 s | `logs15/step2.log` |
| Contract project, every store | 40–43 min | `report10.md`, `report11.md` |
| Whole-project durations (R11) | Core 4 min 26 s, SQLite 5 min 38 s, PostgreSQL 12 min 41 s, Redis 19 min 6 s | `report11.md` |
| Redis lists, counts and samples past 20,000 runs | exact | `RedisWorkflowTests.Lists_counts_and_samples_stay_exact_past_twenty_thousand_runs` |
| Registered but unused workflows | add no store calls to ordinary jobs (repair passes bounded at ≤1.2 per second + 2) | `WorkflowTelemetryTests.Registered_but_unused_workflows_add_no_store_calls_to_ordinary_jobs` |

Section 12 has the WF22 results.

## 16. Exclusions, with reasons

| Excluded | Reason |
|---|---|
| Machine power loss | Process death is tested (`Harness.Peer`, `RedisNode` kill with AOF restart). Power loss needs a VM or disk-cache fault harness that does not exist. The plan asks to keep the two apart; only process death is claimed |
| Direct caller transactions on Redis | Unavailable by design (plan, "Three-provider release"). Tested as an explicit refusal with nothing saved |
| PostgreSQL 16 and 17, other Redis profiles | Only PostgreSQL 18 and Redis 8.2 AOF-always ran. The plan's nightly matrix is not built yet |
| Windows and macOS | No Workflows run on those hosts; the existing Windows CI step covers one SQLite job case only |
| Reference host and OBS-11 overhead gate | Not available until P2. A missing reference result blocks release, not this handoff |
| One-million-run Redis attribute filter | Gated behind `RUNWICK_WF_MILLION=1`, meant for the evidence run; not yet run |
| PostgreSQL outage tests with an external server | They restart the database and need a harness-owned container (`RUNWICK_TEST_PG` unset). Run that way they pass 3/3 (`report11.md`) |
| Histories written before Astra round 3 | Documented as unsupported (unreleased layouts, no backwards compatibility) |
| Skipped by design | `Attribute_lookup_with_one_million_runs_stored_stays_inside_the_query_budget` (one per store, gated); 5 job-level schedule contract tests skipped in the Contract project (not workflow) |

## 17. Review gate history (Astra)

GPT 6.3 Astra (high) reviewed through `codex exec`, read-only. Outputs are in `$WF/astra/*.log` and the extracted reports beside them; the briefs are `$WF/astra/brief*.md`.

| Round | Scope | Outcome |
|---|---|---|
| First review | engine, management, PostgreSQL, SQLite, Redis, edges | about 93 findings in all; fixes merged as `ed593b86`, `8434652d`, `570a00a6` |
| Re-check | engine, management, SQLite, Redis | fixes merged as `06dcf3d3`, `8a28b7ad`, `b3bf74d9` |
| Final check | engine, management, SQL, Redis | fixes merged as `3aca1fdc`, `6b248a23`, `7b85e410` |
| Round 3 | engine, management, SQL, Redis | blockers fixed in `0874ad4a`, `04325205` |
| Rounds 4 and 5 | engine, stores | blockers fixed in `02f022a5`, `75133b62`, merged as `d5c00c91` |
| Round 6 | engine (`02f022a5` → `75133b62`) | **Yes, proceed to P0–P3.** No production blocker (`astra/r6-engine.md`) |
| SQLite group commit, rounds 1–7 | `4568c089` … `fa65c7bf` | Rounds 1–6 found test and ordering defects, fixed in `1ec9d606`, `9fc4cd60`, `ab167730`, `ea69260b`, `a3eae039`, `47b94082`, `5f0acc4f`. Round 5 found no production defect. **Round 7: PASS** (`astra/sqlite-group-r7.log`) |

Astra's round 6 items that are still open are listed in section 18.

## 18. Known gaps and residual risks

### Gaps in the evidence

1. **WF22 fails its budgets on every store** (section 12). Top items for P0: the per-workflow store cost behind B and C (PostgreSQL 5.1 transactions per one-step workflow, Redis 113 commands); the completion-count gap in PostgreSQL and Redis C (88–132 runs seen complete by the worker but not completed in the store, harness timing or real loss, not determined); PostgreSQL with 100,000 parked runs not draining; Redis resume commands growing per checkpoint; the SQLite workflow statistics query exceeding its budget at 100,000 runs; PostgreSQL F list and detail p95 above 250 ms. Harness fixes owed: page through step lists past 200 in the safety check (E false alarm), and record recovery times in G.
2. **The one-hour mixed run per store** (plan, "Nightly and B8") was not run. Nor was the WF44 million-run test on Redis, OBS-11 (telemetry on versus off, lease margin), or seven-pair confirmation of WF22.
3. **No full run of every project on the final code.** AspNetCore, Cli, Outbox and Dashboard last ran on `3a923494`; browsers on `17a90c6c`. Run every project and the browsers once more on the base commit.
4. **Conformance is partial on most cases.** Section 8 names the missing clauses. The largest groups:
   - operator controls other than pause, resume and cancel are not driven through HTTP, CLI and the dashboard with audit and replay (WF16, WF28, WF32–35);
   - missing race partners and admission paths (WF07 rate limit, claim-ahead, buffered finish; WF08 cancel versus finish, resume and pending retry; WF09 children on other queues and lost child replies);
   - start retries across receipt expiry and history discontinuity (WF03);
   - absolute-instant sleeps and past deadlines (WF38);
   - schedule-occurrence and manual-trigger starts on SQLite and Redis (WF12);
   - a SQLite forced-query-timeout test (WF42);
   - the Redis million-run filter (WF44).
5. **No inbox capacity in the spec** (WF06). "Inbox full" cannot be tested, and the unconsumed inbox is read on every claim (Astra round 6, `MemoryWorkflowStore.cs:275–278`). Decide whether a limit is needed.
6. **CI is not extended** for Workflows. `.github/workflows/ci.yml` has no workflow lane, no store matrix and no browser flow (test plan, "Pull requests").
7. **Some artifacts were trimmed.** Logs cited as `$WF/...` are copies in `docs/reports/evidence/workflows-base/`; crash dumps and Astra logs over 3 MB were left out.
8. **Drill differences** (section 9): drill 1 has no model comparison or dashboard link walk; drill 2 uses different identities from the plan.

### Known flakes

| Test | Store | Symptom | Status |
|---|---|---|---|
| `WorkflowResolutionTestsBase.An_all_group_paused_with_partial_progress_…_races_expiry` | Redis | `stale_revision` once under suite load | passes 3/3 alone (`report11.md`) |
| `WorkflowTelemetrySafetyTestsBase.Success_backoff_replay_child_work_and_cancellation_…` | Redis | spans not closed within 2 min once under load | passed alone (`report10.md`) |
| `WorkflowRaceSweepContractTests.A_pause_racing_a_timer` | SQLite | about 190 s silent at 100 seeds, so a 90 s `blame-hang` collector aborts the Contract run | passes alone (`logs15/step2.log`); slowness predates the last fixes (`logs14/summary.txt`) |
| Chromium skeleton layout flow | Redis round 3 | 30 s locator timeout | 1 in 9 runs (`wk5-logs/browser-redis-3.log`) |
| PostgreSQL `DeploymentModeTests` / `PeerDeploymentModeTests` | PostgreSQL | `queue_paused not observed` (job-level) | pass 3/3 alone |
| Redis `RedisCrashTests.Kill_9_in_every_interrupted_state_…` | Redis | `store_recovering` under host load (job-level) | passed in both whole-project runs |

### Residual risks carried from the Astra reviews

From `astra/r6-engine.md` (engine) and `astra/r5-stores.md` (stores). I did not find later commits closing them, except where noted.

| Severity | Risk | Reference | Smallest next step |
|---|---|---|---|
| Medium | A custom `TimeProvider` that throws can strand an admitted step; the drain then waits forever | `src/Runwick/Workflows/WorkflowContext.cs:605,659–668,877–897` | complete `admitted` with the exception in `Admit` |
| Medium | The handover barrier test relies on `Task.Delay(1)`, so it can miss its interleaving | `tests/Runwick.Core.Tests/WorkflowSuspensionTests.cs:1420–1423` (still present) | gate on a completion source released by a later pump item |
| Medium | A synchronous history read calls telemetry under the context lock | `WorkflowContext.cs:777–793,844–871` | reserve under the lock, read outside |
| Medium | A missing scalar result can record success telemetry before faulting | `WorkflowContext.cs:789,817–821,860–866` | validate before reporting success |
| Medium | Crash recovery across parallel branches can add incidental dependency edges | `WorkflowContext.cs:184–200` | test reordered recovery |
| Medium | Wide fan-out rescans growing collections | `WorkflowContext.cs:194–199,211–237,634–638,830–837` | measure CPU and memory at the 32-body limit (WF22 E) |
| High | Redis activation, management and purge reads with large histories and superseded results are not bounded or measured | `astra/r3-redis.md:141–163` | measure in WF22 E and the soak |
| High | Released-binary upgrade, incompatible readers, backup and restore | `astra/r3-mgmt.md:209–223` | WF21 passed on every store (section 11); backup and restore and incompatible readers are not covered |
| Medium | Redis interruption coverage misses continuation, settlement and purge publication | `RedisWorkflowTests.cs` | extend `RedisWorkflowFaultTests` transitions |
| Medium | Redis timer cutoff per wait and bounded repairs per run; child-link `HSCAN` recovery has no ordered bound | `RedisWorkflowStore.cs:1482–1508`, `1383–1386` | ordered sweep with a fixed bound |
| Medium | Redis expiry counts of earlier days can land in one daily summary | `src/Runwick.Redis/Lua/ops/cleanup.lua:249–266` | group by encoded UTC day (a test, `A_workflow_expiry_left_over_midnight_counts_in_the_summary_of_its_own_day`, covers the midnight case) |
| Medium | PostgreSQL management gate changes and serialization failures inside the read budget | `astra/r3-sql.md:77–96` | targeted test |
| Medium | Superseded-record byte accounting; Redis history-sizing preflight | `astra/r3-sql.md:97–123`, `astra/r3-redis.md:126–140` | correct and test |
| Medium | Expired previews and counts; inaccessible history recreated after purge | `astra/r3-sql.md:141–164,229–247` | stabilise and test |
| Medium | SQLite consumed-message lookup scaling; repeated dependency reads | `astra/r3-sql.md:165–212` | measure |
| Medium | Invalid dashboard cursor recovery; management history-read measurements | `astra/r3-mgmt.md:145–170` | fix and test |
| Medium | SQLite upgrade test lacks a real pending job | `SqliteWorkflowTests.cs` upgrade test | seed a pending job (WF21 covered this end to end and passed) |
| Low | Type-mismatch rejections are not counted in signal telemetry | `ManagementSession.Workflows.cs:982–988` | count them |
| Low | Duplicated wait-eligibility and SQLite ownership predicates | `astra/r4-stores.md`, finding 3 | consolidate |
| Low | Spec 24 overstates when the caller attaches to a delivery | `docs/spec/24-workflows.md` §2 | reword |

### Other residual risks

- **SQLite group commit is new** (13 December). It changes how every SQLite settlement write commits. Seven review rounds and green runs back it, WF22 measured it (SQLite B one step 0.079 → 0.195, ten steps about 0.3 → 0.817; C 0.43–0.46), but it has not been soaked.
- **Attribute order on PostgreSQL and Redis** changed on 13 December (`ea69260b`). It passed R11 on both stores but has had no soak.
- **Timing results come from a shared, loaded host.** No result in this report qualifies performance.

## 19. Reproduction commands

Run from a clean checkout of the base commit. Use disposable stores and a fresh evidence directory per commit.

### Build

```bash
cd /path/to/Spindle && git checkout <base-commit>
dotnet restore Runwick.slnx --locked-mode
dotnet build Runwick.slnx -c Debug
```

### Stores

```bash
docker run -d --name rw-base-pg -p 127.0.0.1:56510:5432 -e POSTGRES_PASSWORD=postgres postgres:18 -c max_connections=500
docker run -d --name rw-base-redis -p 127.0.0.1:56410:6379 redis:8.2 redis-server --appendonly yes \
  --appendfsync always --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no
export RUNWICK_TEST_PG="Host=127.0.0.1;Port=56510;Username=postgres;Password=postgres"
export RUNWICK_TEST_REDIS=127.0.0.1:56410
export RUNWICK_TEST_TEMPLATE=rw_template_base
```

### Every project, one at a time

```bash
for p in Core Contract Postgres Sqlite Redis AspNetCore Cli Outbox Dashboard; do
  dotnet test tests/Runwick.$p.Tests --no-build -c Debug --logger "trx;LogFileName=$p.trx" --results-directory evidence/trx
done
# PostgreSQL outage tests need a harness-owned container:
env -u RUNWICK_TEST_PG dotnet test tests/Runwick.Postgres.Tests --no-build -c Debug \
  --filter "FullyQualifiedName~StoreOutageTests|FullyQualifiedName~ScalerOutageTests|FullyQualifiedName~CapacityOutageTests"
```

Do not use a `blame-hang` timeout under about 240 s on the Contract project: the pause sweep is silent for about 190 s.

### One case, one store

```bash
dotnet test tests/Runwick.Redis.Tests --no-build -c Debug --filter "Case=WF37"
RUNWICK_TEST_STORES=Sqlite dotnet test tests/Runwick.Contract.Tests --no-build -c Debug \
  --filter "FullyQualifiedName~WorkflowRaceSweepContractTests"        # 100 seeds per race
RUNWICK_WF_SWEEP_SEED=7 dotnet test tests/Runwick.Contract.Tests --no-build -c Debug \
  --filter "FullyQualifiedName~WorkflowRaceSweepContractTests.Two_operators_on_one_revision"   # one seed
RUNWICK_WF_MILLION=1 dotnet test tests/Runwick.Redis.Tests --no-build -c Debug \
  --filter "FullyQualifiedName~Attribute_lookup_with_one_million_runs_stored_stays_inside_the_query_budget"
```

`RUNWICK_TEST_STORES` narrows the Contract project to one store; job-level theories without that store then report "No data found", which is not a failure of the code.

### Browsers (all three stores)

```bash
dotnet build samples/Runwick.Dashboard.Host -c Debug
# PostgreSQL
docker exec rw-base-pg psql -U postgres -c "DROP DATABASE IF EXISTS rw_dash" -c "CREATE DATABASE rw_dash"
RUNWICK_DASH_PORT=5799 RUNWICK_DASH_PG="Host=127.0.0.1;Port=56510;Username=postgres;Password=postgres;Database=rw_dash" \
  bash src/Runwick.Dashboard/ClientApp/e2e/browser.sh chromium firefox webkit
# SQLite
rm -f /tmp/rw-dash.db*; RUNWICK_DASH_PORT=5799 RUNWICK_DASH_SQLITE="Data Source=/tmp/rw-dash.db" \
  bash src/Runwick.Dashboard/ClientApp/e2e/browser.sh chromium firefox webkit
# Redis
docker exec rw-base-redis redis-cli FLUSHALL; RUNWICK_DASH_PORT=5799 RUNWICK_DASH_REDIS=127.0.0.1:56410 \
  bash src/Runwick.Dashboard/ClientApp/e2e/browser.sh chromium firefox webkit
```

### Package, docs and sample checks

```bash
bash eng/check-package-graph.sh
node tests/vectors/tools/canonical.mjs --verify
node docs/Runwick.Docs/scripts/sync-snippets.mjs --check
dotnet run --project samples/Runwick.Samples.Workflows
```

### Evidence runs

```bash
# WF21 (packs the current code first; ~30 min). OLD_FEED points at locally packed v0.3.0 packages when offline.
OLD_FEED=$HOME/.cache/runwick-wf22/control-v0.3.0/artifacts/packages bash eng/rehearse-wf21.sh all
# WF23 (SKIP_PACK=1 reuses artifacts/packages)
SKIP_PACK=1 bash eng/smoke-package-install.sh wf23 all
# WF43 (needs root, docker, strace)
SKIP_PACK=1 bash eng/wf43.sh all
# WF22: one screen = one store and scenario, N alternating pairs, Release build, nothing else running
dotnet build tests/Runwick.Workloads -c Release
for store in sqlite postgres redis; do for s in a b c d e f g; do
  bash eng/bench-compare/wf22.sh "$store" "$s" 3 --evidence "docs/reports/evidence/wf22/$store-$s"
done; done
```

`wf22.sh` builds the v0.3.0 control for scenario A in a detached worktree (`WF22_CONTROL_DIR`), takes the shared bench lock `/tmp/runwick-bench.lock`, and writes `summary.md` and `summary.json` per screen. `WF22_RATE` (default 200) sets the offered rate for C and G.

### Clean up

```bash
docker rm -f rw-base-pg rw-base-redis
dotnet build-server shutdown
```
