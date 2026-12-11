# Runwick Workflows test and qualification plan

7 December 2026 · Proposed cases for the [delivery plan](durable-workflows-plan.md). These are acceptance criteria. No workflow tests have been run.

**During B0–B8**, Opus 5.5 medium writes engine, provider, authorization and transaction tests with the implementation. Sonnet 5.5 builds fixtures and independent scenarios, implements client and observability tests, runs the integrated matrix and records results. Both own getting the base green.

**After the recorded B8 handoff**, GPT Sol 6.2 high owns independent validation, adversarial tests and high-risk fixes. GPT Sol 6.2 medium owns bounded regression coverage, tooling, UX, documentation and evidence. Only these two Sol effort levels handle all subsequent work. Follow the [ownership rules](durable-workflows-plan.md#ownership-and-boundary), including reruns and long tests.

## How to prove correctness

1. Extend [Runwick.ReferenceModel](../../tests/Runwick.ReferenceModel) with a small, independent state machine for runs, activations, steps, waits, inbox messages, generations and receipts. Generate bounded command histories with fixed seeds and compare committed snapshots, including rejected and replayed decisions. Do not share the production transition function with the oracle.
2. Extend [Runwick.Harness](../../tests/Runwick.Harness) snapshot readers for every store. Capture open permits, leases, ready activations, pending notifications, accepted outcomes, audit and expiry. Use deterministic barriers, a controllable clock for pure logic, and real driver time for ownership and persistence. Wait for an observable condition with a timeout. Never use a sleep as proof of ordering.
3. Add shared cases in [Runwick.Contract.Tests](../../tests/Runwick.Contract.Tests) and provider-specific fault cases in each provider project. Exercise public clients and real workers, not just direct protocol calls. Include default and supported fast-worker paths. A forced fallback must be observable and tested.
4. Implement the consumer-facing `Runwick.Testing` helper separately. Register fakes and crash points before start. Allow advance-time, deliver-event, pause, restart and assertions on ordered and parallel histories. Serialize and reload simulated state at each crash. Check parity against a real driver for each example.
5. On every run reconcile durable records independently of telemetry. Track body calls, committed effects and saved outcomes separately. One accepted resolution per step generation, at most one consumption per message, at most one eligible/owned activation per run, no stale write, no permit after completed parking and no active detail pruned. Every eligible nonterminal run has an owner or a durable way to make progress.

## Acceptance cases

Each ID represents a family of tests. Keep separate test names for each branch, provider and injection point. B0 uses minimal prototypes for the relevant rows. Re-run complete cases on the integrated base.

### Imperative authoring checks

Exercise [Decision 6](durable-workflows-plan.md#workflow-authoring) through existing cases. Use one registered C# handler that saves a routing decision, then either exits early or fans out over a variable set of keyed items before joining.

- **WF01.** Compile and register the handler without a graph definition. Verify the management API accepts the registered name and valid input and rejects attempts to submit executable workflow definitions.
- **WF02.** Run both branches and zero, one and many items. Crash after the decision, change its external source, then resume with reversed sibling completion order. The saved choice and keyed results must survive. Check stable operation identities and recorded dependencies across workers and providers.
- **WF18.** Inspect the definition before execution, while parked and after completion. Compare two runs that took different branches. The graph and API must agree on observed nodes and joins. Neither may infer an unexecuted branch from a previous run or expose graph editing.

### Contracts, worker and recovery

| ID | Set up and exercise | Required observation |
|---|---|---|
| WF01 | Compile the guide and syntax samples. Register two workflow versions, duplicate names, invalid keys, ambiguous types, unsupported serializers, no handler, producer-only and management-only hosts. Round-trip wire vectors and all size/count boundaries. | Valid versions coexist and invoke only matching handlers. Invalid registrations fail before use. Unsupported workers cannot claim. Unknown data never silently defaults to a new contract. |
| WF02 | Replay serial, repeated-key and parallel steps with reversed completion order. Rename, remove, reorder or change the result type. Exercise broad catches, finally, middleware short-circuits, ignored tasks and concurrent parking. | Saved results deserialize identically. No new effect after suspension, no false success or stray child task. A detectable mismatch parks before further effects. Stable keyed parallel histories resume successfully. |
| WF03 | Race 32 identical starts through different clients, change the payload under the same business key, reuse a command ID for a different request, and retry across receipt expiry and history discontinuity. | One run, initial activation and binding. Matching retries converge, changed intent conflicts. Expired proof has an explicit outcome. Cancellation of a result waiter leaves the run active. |
| WF04 | Execute inline, reusable, void, keyed and Try variants with success, final failure, explicit retry delay, exception, timeout and exhausted retry. Restart in backoff and compensate a rejected shipment. | Attempt counts and stored due time match policy. A handled failure returns the same code on replay. An unhandled step failure parks. Invocation exhaustion fails the run. Neither consumes the other’s budget. |
| WF05 | Kill before body, after external success but before checkpoint, after checkpoint before reply, after checkpoint before next step and during final settlement. Expire the first lease and let its peer return late. | Unconfirmed external work may repeat with the same idempotency key. Confirmed work never repeats. Stale saves fail. Unknown commands resolve without a second durable decision. Terminal status matches the result. |
| WF06 | Race event before wait, during park, while paused, after expiry and at deadline equality. Duplicate, reorder and change message bodies. Exercise two waits for the same name, wrong run, invalid schema, inbox full and silent notifications. | FIFO and cutoff rules hold. At equality timeout wins. No lost accepted message, double consumption, spurious resume or missed eligible wake after poll recovery. Typed timeout is distinct from a legitimate default value. |
| WF07 | At concurrency one, run the first proof below. Repeat with an empty worker interval, two competing wakers, sleep/wake race, queue pause, rate limit, claim-ahead, buffered finish, shutdown and restart. | Waiting frees slots and permits. Other jobs progress. Exactly one ready activation after wake, subject to normal queue admission. No drain-time admission, false failure or failure-budget consumption. |
| WF08 | Race cancellation, pause, timeout, checkpoint, pending retry, cleanup, manual resume and normal finish. Use a body that ignores cancellation. Kill during cleanup and exhaust cleanup retries. | The recorded winner is stable. No premature release of a live slot, late success or resumed normal effects. Cleanup restarts safely and its status remains visible with the original outcome. |
| WF09 | Fan out at limit −1, limit and limit +1. Mix completed, retrying and waiting siblings with job and workflow children on other queues. Lose dispatch and completion replies. Cancel a parent and return an old child after rerun. | Peak bodies obey the limit, one child per logical request, no parent/child deadlock at one slot, no lost join or stale wake. Preserve sibling successes. Child access follows independent grants. |
| WF10 | Pin v1, install v2, withdraw and restore v1. Exercise both patch branches, old history, step cap, continuation at the cap, concurrent business-ID signal and continuation reply loss. | No silent upgrade. Missing capability is visible. Patch decisions repeat. One successor, intact history, correct binding and once-only delivery. Result waits and parent links follow the documented logical chain. |

### Stores, integrations and retention

| ID | Set up and exercise | Required observation |
|---|---|---|
| WF11 | For each new command force rollback, reply loss, client restart and same-command replay. Race conditional writes. Check PostgreSQL lock order, SQLite writer contention and Redis prefix interruption at each write, pending reads, script reload and AOF restart. | Compare accepted history and error codes to the oracle. Either no effect or the full published decision. No partial read, duplicate receipt effect, leaked lock or unbounded recovery. Preserve each profile’s guarantees. |
| WF12 | Stage a start and a step with a business write. Commit, roll back, lose commit acknowledgment and try a stale fence. Repeat outbox receipt loss from both SQL sources to all three destinations. Exercise scheduled misfire, catch-up and manual trigger. | Enlisted effects and checkpoint commit or roll back together. No earlier success report. One start per delivery or occurrence. Direct Redis caller transactions are refused. Outbox retries preserve identity. |
| WF13 | Run cleanup batches across live, paused, attention, linked, continued, rerun and terminal runs. Interrupt cleanup, race a reveal, outbox retry and rerun, then expire details and binding proof. | A required record never disappears. Expired data has the documented response. Preserve audit and necessary receipts, reclaim unused values and indexes, and resume pruning without corruption. |

Use [Cx.ReplyLoss](../../tests/Runwick.Contract.Tests/ContractSupport.cs) for SQL `AfterCommitBeforeReply` and Redis write-prefix injection. Also test a genuine lost **final** Redis reply after full publication. Verify the intended fault actually fired. Use [RedisNode](../../tests/Runwick.Redis.Tests/RedisNode.cs) and disposable PostgreSQL containers for process-kill scenarios. Distinguish process death from machine power loss.

### API, CLI and dashboard

| ID | Set up and exercise | Required observation |
|---|---|---|
| WF14 | Drive every route anonymously, with only read, with each single grant, out of queue/application scope, with an unrelated child grant and as a standalone host. Try forged activation dispatch, job bulk controls, worker details, event feeds, audit and generic reveal URLs. | 401/403/404 follow visibility rules. No count, timing detail, link, raw value or write escapes scope. A missing contract disables typed input safely. Presets cannot silently expand privileges. |
| WF15 | For every mutation send duplicate IDs, changed intent, stale generation/revision or wait, simultaneous operators, dropped replies, revoked grants, missing/invalid antiforgery, wrong content type, over-limit/chunked JSON, invalid cursor and rate exhaustion. | Single applied change and audit. Conflict changes nothing. Browser and machine groups enforce their own rules. New commands never silently replace unknown ones. Verify replay and safe error bodies. |
| WF16 | Run equivalent state changes through session, HTTP, CLI and UI against fresh fixtures. Include start, signal, early wake, retry, typed supply, void skip, rerun, pause/resume, cancel and protected reveals. Exercise paging, stats, agent commands, exit codes and stdin. | Compare normalized status, generations, history, actor, command ID and audit. CLI sends no raw secrets in argv. Reveal is independently granted, audited and non-cacheable. Disallowed states fail consistently. |
| WF17 | Execute the operator drill below. Inspect HTML, Inertia JSON, hidden tab, back/forward cache, partial reload, multiple mounts, expired session, stale tab, hostile labels, CSP, navigation and offline recovery. | No hidden payload, stale submission or script execution. Polling stops when hidden and recovers. Focus and filters survive updates. Workerless host and mounted host behave consistently. |
| WF18 | Render no steps, 1,000 steps, 100 parallel keys, long labels, days of waiting, multiple generations, an expired detail and a missing trace backend. Exercise keyboard, screen reader labels, narrow viewport and browser zoom. | Loaded pages are bounded. Waterfall, graph and table agree with history and have usable non-color status. Selecting a step reveals only that generation. No inferred future branch appears as fact. |

### Telemetry, operations and release

| ID | Set up and exercise | Required observation |
|---|---|---|
| WF19 | Capture `ActivityListener`, `MeterListener`, SDK export and structured logs during success, backoff, replay, failed settlement, late loss, child work, cancellation and restart. Crash between commit and emission. Exercise resource recording off/on and concurrent bodies. | Validate names, kinds, units, links, no baggage, span closure, durable versus observed counts, absence of duplicate transitions and process overlap labels. Missing observations do not affect control flow or history. |
| WF20 | Inject secrets in keys, payloads, results, event names, reasons and errors. Generate one million measurements with random identifiers and excessive registered names. Throw or block in listeners, stall store sampling, use two collectors and then remove both. | Scan all default surfaces and exports. Zero leaked secrets, series ≤ configured cap + overflow, absent stale gauges after three periods, no store I/O in observable callbacks, no doubled global totals. Verify alerts fire and clear against fixtures. |
| WF21 | Start from a supported prior layout with ordinary jobs. Rehearse drain, backup, migration, failed migration, incompatible reader, maintenance and restore. Then upgrade a workflow-enabled fixture containing parked and active-version runs. | Old binary rejected on incompatible revision. Parked state survives a supported forward change. Rollback uses compatible backup and reconciles discontinuity. No unsupported profile appears ready. |
| WF22 | Compare control build, workflow-capable build with jobs only, and workflow loads in the [WF22 scorecard](#proposed-scorecard). Include listeners off/on, no collector and duplicate collectors. Interrupt a worker during load. | Report confirmed throughput, p50/p95/p99, resource/byte cost, lease margins and duplicate effects separately by provider. Meet correctness and agreed budgets. No unbounded work proportional to all parked runs on the hot path. |
| WF23 | Build, pack, install into a clean consumer, run the guide, open the embedded dashboard without Node, use the single-file CLI and verify packaged Grafana/Prometheus assets. Run unchanged job, retention, scheduling, outbox, health and API tests. | Sample and upgrade instructions reproduce. No package graph drift or regression. Production defaults work without telemetry exporters or workflow registration. |

### Source-derived regressions

These cases come from the [five-repository review](../reports/prior-art-durable-workflows.md) and the [Wolverine persistence cases](../reports/prior-art-wolverine-workflows.md). The base owners add the named cases at the indicated milestones. B8 runs all eight with WF01–23. The same ownership switch applies after B8.

| ID and milestone | Set up and exercise | Required observation |
|---|---|---|
| WF24 · B0–B3 | Run the same handler through the consumer harness and a production worker. Mix synchronous and asynchronous awaits, an untracked delay, a caught suspension, a sibling finishing during park, a new operation in finally and an ignored task. | A pending Task alone never causes a park. No success after suspension or new context effect after the latch. Tracked siblings settle safely. If the prototype fails, rerun with explicit suspension and the managed join before committing to the API. |
| WF25 · B2–B4 | Time out FIFO read 1, restart, then deliver message 1 with a permitted null value and message 2 with data. Repeat across continuation with a lost reply. Also deliver an approval between address reservation and the wait, crash and resume. Issue a replacement after expiry and deliver the old approval. | Read 2 consumes message 1 and read 3 consumes message 2. Timeout consumes nothing. Deduplication survives continuation. An old one-shot answer cannot satisfy the new approval. Unknown addresses create nothing. |
| WF26 · B0, B2–B4 | Commit a signal to an indefinite wait or finish a child, then drop every wake notification and restart. Let two scanners compete. Capture an old timer, enter a new wait of the same name, and deliver both timers in reverse order. Repeat while paused and through drain/reopen. | The indexed pending fact survives even without a due timestamp. Only one eligible activation appears. A second recovery sweep is empty. An obsolete timer cannot close a new wait, even if cancellation of the old timer failed. Paused and draining runs retain the fact until allowed. |
| WF27 · B1–B5 | Repeat a checkpoint with changed trace context, JSON object field order, parallel completion order and a later wall clock. Then independently change the declared child input, duration, result schema, target or step kind under the same logical key. | Equivalent declared intent reuses the result. Changed semantics park before a new effect. Error and timeline identify only the differing category. No claim that arbitrary captured closure changes are detected. |
| WF28 · B3–B6 | Start with charge → approval → shipment. Preview rerun from shipment, change state in another tab and submit. Refresh, rerun twice from different steps and revisit every generation. Include an active child, uncertain shipping outcome, expired source, restricted queue and a replayed approval. | Stale preview conflicts. Refuse cuts between sending a correlated request and consuming its response, or any other unsafe or unverifiable restart point. The inherited charge points to its original generation. Rerunning from approval demands fresh authorization. Exactly one audit per accepted command. Session, UI, HTTP and CLI agree on impact. |
| WF29 · B3–B5 | Cancel after charging but before saving the result. Run three provider fixtures where the charge exists, is absent or cannot be verified. Interrupt cleanup after external refund and before checkpoint. | The stable key is available before the charge. Refund once if present, skip if absent, and expose unresolved cleanup for manual attention if unknown. No second charge. Original reason and each cleanup attempt remain visible. |
| WF30 · B2–B5 | Enlist a business write, receipt, checkpoint and required next action, then force rollback. Redeliver successfully and send a third duplicate. Repeat with a void step, no other business writes, and a crash after commit before callback. | Rollback leaves no proof that suppresses a valid retry. Commit leaves one complete decision and a durable path forward. A duplicate changes nothing. Run the enlisted cases on PostgreSQL and SQLite and the analogous receipt/intent fault on Redis. |
| WF31 · B5–B7 | Stall a wake scanner, separately saturate a queue and then renew a lease without new step progress. Suppress traces. Read grouped history containing large rows, many generations and restricted children. Expire a detail during paging. | The UI distinguishes received, pending, queued and running. Last progress stays unchanged on renewal. Page bytes and rows remain bounded, restricted data stays hidden, and expiry is explicit. Recovery and mismatch metrics have bounded labels. No repair count from stale or repeated commands. |

### Approved operator controls

Run WF32–35 on all three providers through session, HTTP, CLI and dashboard. Include permission denial, stale preview, audit and lost-reply replay for every action. Together with WF15–18 and WF28 these cover the [eight approved controls](durable-workflows-plan.md#approved-base-controls).

| ID | Exercise | Required observation |
|---|---|---|
| WF32 | Fork an older generation, drop the reply, retry, then independently advance, cancel and prune the two runs. Try unsafe and expired checkpoints. | One new run with correct ancestry and protected results. Source remains intact. No duplicated ownership, inherited approval authority or undo of a source effect. |
| WF33 | Change a field that affects the first step. Try invalid input, denied source reveal, denied destination start, conflicting business ID and duplicate submission. | Exactly one new run for valid intent, from the beginning. Original input, results and history remain unchanged. No protected values leak. |
| WF34 | Trigger registered compensation, race automatic cleanup, kill after undo before acknowledgment, then resume. Attempt an unregistered action. | One logical undo per eligible effect, stable idempotency key, separate recovery history and visible progress. No arbitrary execution. |
| WF35 | Bulk pause, resume, cancel and retry across permitted, hidden, stale and already-settled items. Change the live filter, interrupt and replay. | Fixed target set, independent authorization, ordered results, one audit per applied item, no repeated effects and no hidden details. |

### Generic waits and signals

Run the [seven primitives](durable-workflows-plan.md#generic-waits-and-signals) on PostgreSQL, SQLite and Redis. Reuse WF06, WF07 and WF25 for single events, inboxes and timers. Include these cases in the integrated base.

| ID | Exercise | Required observation |
|---|---|---|
| WF36 | Race two members of an any group at the same store timestamp. Reverse delivery order, include early signals, drop the winner’s reply and restart. Race a signal exactly at the cutoff. | Store acceptance sequence selects one stable winner. Equality favors timeout. One durable outcome and at most one continuation. A late loser cannot satisfy a replacement wait or consume unrelated inbox data. |
| WF37 | Deliver an all group out of order, duplicate a member, pause, restart after partial progress and race the last member with expiry. Try duplicate addresses, changed membership on replay and groups above the cap. | Missing members survive restart. No partial wake or duplicate progress. Return one complete result or explicit timeout. Invalid groups fail before writes and incompatible replay parks. One duration observation per resolved group when observed. |
| WF38 | Exercise relative sleep across restart, absolute instants with equivalent offsets, past deadlines and early wake. Inspect generic group progress in dashboard, CLI and HTTP. Submit permitted, denied, invalid and stale signals. Use application-defined approval and webhook payloads. | No drift, held slot or duplicate resume. Views agree without disclosing payloads. The same Signal grant, contract validation and audit path work for both domains. A disallowed management signal cannot bypass application policy. No event or correlation IDs appear in metric labels. |

### Observability and analysis

Verify the [eleven base capabilities](durable-workflows-plan.md#approved-observability-scope) with WF17–22 and WF39–42. Use fixed, independently calculated histories on PostgreSQL, SQLite and Redis. Assert the same authorized results through the session, HTTP, CLI and dashboard.

| ID | Exercise | Required observation |
|---|---|---|
| WF39 | Compare two historical periods, a single run against its baseline and two versions. Include changed step contracts, added/removed steps, retries, inherited results, ongoing runs, zero baseline, sparse data and unequal retention. | Verify counts, percentile calculations, durations, deltas, exclusions and unavailable states against hand-calculated fixtures. No averaging percentiles, hidden-queue data or duplicated replay cost. |
| WF40 | Construct overlapping 2 s and 8 s children followed by 1 s of work. Include 6 s queueing in the longer child. Repeat with tied joins, nested children, retries, a long planned sleep, a late wake and missing edges. | Show 9 s elapsed for the original case. Identify the longer child and its 6 s queue delay. No double counting or blaming intentional waits. Ties and incomplete evidence remain explicit. |
| WF41 | Disable exporters and collectors. From the version comparison, open the slow run, inspect the highlighted path in the graph and waterfall, expand its child jobs and workflows, and inspect failed attempts and resources. Repeat with restricted grants and usage recording off. | The full workflow dashboard works from durable history. Selection, keyboard navigation, generation and filters stay aligned. No hidden child details, fabricated resource readings or exclusive attribution of shared process usage. |
| WF42 | Repeat analysis under concurrent writes, large fan-out, pruning and a forced query timeout. Enable OpenTelemetry, replay receipts and compare observations with stored history. | Reads respect byte, page and time budgets. No silent truncation, partial result presented as complete, duplicate emission on replay or unbounded metric dimensions. Verify unchanged lease margins and the WF22 overhead gate. |

### Self-hosted independence

[Decision 5](durable-workflows-plan.md#open-source-and-cloud-scope) applies to both B8 and the P3 release candidate. Reuse the existing scenarios against the same isolated installation so the check covers actual behavior.

| ID | Exercise | Required observation |
|---|---|---|
| WF43 | Install the open-source packages into a clean host for each provider. Configure only local sign-in, test services and the store. Remove Cloud credentials and block external egress after installation. Run both drills, WF32–38 and the dashboard comparisons in WF39–41. Deliver a signal through an application-owned webhook. Capture outbound requests and repeat telemetry export to a local receiver. | Recovery, versioning, controls, API, CLI, signals and analytics work without any hosted component. No Cloud enrollment, entitlement check, billing dependency or required external analytics call. Management grants, local limits and provider transaction restrictions remain enforced. |

### Run attributes

[Decision 13](durable-workflows-plan.md#run-attributes), added 11 December 2026. Required at B8 on all three stores.

| ID | Exercise | Required observation |
|---|---|---|
| WF44 | Set attributes at start and from the handler. Replace a value, replay across a crash, and park and complete with and without a change. Go one over each limit. Filter lists, stats and Compare by one and by two attributes through session, HTTP, CLI and dashboard, as a caller with and without access to the queue. Continue as new, fork, and edit and rerun. Prune. Put an attribute-shaped secret in a payload and check metrics, spans and logs. Filter with one million runs stored. | The same values after replay, with no extra store call when nothing changed. A clear error at the limit and nothing cut short. Filters return only authorized runs and use the index. Attributes follow a continuation and are copied to a fork. No attribute name or value appears as a metric label. The filtered list stays inside the management query budget. |

## Two end-to-end drills

**Recovery at one slot, every store.** Use a fake external service with an append-only invocation log and a separate idempotent effects ledger. Run two peers sequentially on the same store.

1. Start `order.fulfil` v1 twice with one business ID. Record one run and one activation. Execute `charge` and kill the first worker immediately after durable checkpoint.
2. Restart on the second peer. Confirm the handler re-enters, the charge body was called once and the approval wait is visible. Inspect permit and lease counts. Complete an ordinary job on the same one-slot pool.
3. Send the same approval twice, lose the first acknowledgment and compete with a timer poll. Resume once. Fan out two keyed shipments. Make one retry, hold the other result, then queue the receipt as a child.
4. Verify the receipt finishes despite the one-slot limit. Finish the order, compare full stored history with the model, and follow all authorized dashboard links with export disabled. No pending activation, orphan child or unused permit remains.
5. Repeat with a crash **before** checkpoint after external success. This time multiple body calls are legal. Require exactly one external effect at the idempotent service and one durable result. Repeat with a non-idempotent probe to demonstrate the documented risk.

**Operator recovery, three identities.** Use a queue-restricted viewer, a controller with explicit actions, and a separate disclosure principal.

1. Start from JSON through the dashboard. Find the same run via CLI and API. Trigger a permanent failure and confirm attention, age, safe error code and allowed actions. Attempt direct unauthorized URLs.
2. Open two tabs at the same revision. Retry in one and attempt to supply a result from the other. Require one winning decision and a stale warning. Refresh, fail again, reject an invalid result and then supply a valid one.
3. Pause during a wait, send an event, resume, wake a subsequent sleep, inspect a prior generation and rerun a safe suffix. Confirm the preview and history identify repeated effects. Cancel during a later body and watch cleanup settle.
4. Check reveals as each identity, including one expired detail. Compare audit, UI, CLI JSON and API records. Search rendered pages, logs and exports for the secret fixture. Repeat with a reply dropped after the server accepted a command.

## Provider conformance gate

For the [three-provider release](durable-workflows-plan.md#three-provider-release), produce one WF01–44 matrix for the integrated B8 commit and another for the P3 release candidate. Record provider-independent checks once. For every store-dependent case, record a separate verdict and evidence link per provider. Run the same seeded scenarios and both end-to-end drills against all three stores, including dashboard and CLI operations on each. Compare normalized outcomes, history, audit, capabilities and analysis results. Allow different generated IDs, physical layouts and elapsed times.

- Exercise WF12 and WF30 with real local business transactions on PostgreSQL and SQLite. On Redis assert explicit rejection of direct enlistment without side effects, then verify durable receipt and recovery under interrupted writes.
- Exercise all six SQL outbox source and destination combinations with lost acknowledgments and duplicate deliveries. A replay must resolve to the original run.
- Require three passing verdicts. A missing driver, skipped shared behavior, blocked environment or unexplained discrepancy blocks that gate. A documented provider-specific mechanism can have a different test, with the corresponding guarantee checked explicitly.

## Execution and evidence

**Pull requests.** Extend [CI](../../.github/workflows/ci.yml) beyond the current core and PostgreSQL steps. Require changed-area tests, vectors, package checks and the first proof on each driver. Keep WF24–43 in the base matrix, with fast deterministic variants on pull requests and the full restart and fault variants nightly. Exercise HTTP, CLI, dashboard security and a Chromium flow for client changes. Keep test names containing `Workflow` discoverable and fail the workflow lane if it discovers zero cases.

**Nightly and B8.** Execute full cross-driver conformance including PostgreSQL 16/17/18, file-backed SQLite, Redis AOF-always and separate tests for every additional supported Redis profile. Cover both SQL outbox sources, provider faults, worker optimizations off/on, migration and browser scenarios. Track counts by driver and profile. Add a seeded race sweep of at least 100 schedules for each critical race and a one-hour mixed-load run per store for B8. Capture failing seeds and repeat against the fixed build. A retry alone does not clear a failure.

**Post-base P0–P3.** Sol high repeats the main adversarial cases independently and owns a 24-hour mixed workload per supported primary store, including restarts, stale control attempts, collector outages, bounded pruning and ordinary jobs. Sol medium runs the packaged sample, CLI and browser regressions and compiles evidence. Follow the platform matrix in the release plan. Distinguish baseline conformance gaps from new regressions and label every untested combination.

### Reproduction entry points

Use the pinned SDK in [global.json](../../global.json), disposable databases and a fresh evidence directory per commit. Set `RUNWICK_TEST_PG`, `RUNWICK_TEST_REDIS` and `RUNWICK_DASH_PG` through the environment. Docker is needed for owned restart cases. The current conformance script builds Debug and generates reports, so run it in an isolated checkout. The browser script needs the Debug sample host, its pinned Playwright CLI and browser binaries. Extend its explicit flow list to run the new Workflows scenarios.

```bash
set -euo pipefail
dotnet restore Runwick.slnx --locked-mode
(cd src/Runwick.Dashboard/ClientApp && npm ci && npm run build)
dotnet build Runwick.slnx -c Release --no-restore
bash eng/check-package-graph.sh
node tests/vectors/tools/canonical.mjs --verify
for area in Core Contract Sqlite Redis Outbox AspNetCore Cli Dashboard; do
  dotnet test "tests/Runwick.${area}.Tests" -c Release --no-build
done
dotnet test tests/Runwick.Postgres.Tests -c Release --no-build --filter 'RequiresDocker!=true'
env -u RUNWICK_TEST_PG dotnet test tests/Runwick.Postgres.Tests -c Release --no-build --filter 'RequiresDocker=true'
bash eng/conformance.sh
dotnet build samples/Runwick.Dashboard.Host
bash src/Runwick.Dashboard/ClientApp/e2e/browser.sh chromium firefox webkit
dotnet pack Runwick.slnx -c Release --no-build -o artifacts/packages
bash eng/smoke-package-install.sh
bash eng/smoke-cli-publish.sh
(cd docs/Runwick.Docs && bun install --frozen-lockfile && bun run build)
```

These are existing entry points to extend. The current smoke scripts primarily exercise jobs and CLI installation. B8 must add a packed workflow consumer and verify the workflow flows actually ran. Run Chromium through the full drill and Firefox/WebKit through a workflow smoke. Add rule syntax and fixture evaluation to CI and verify included asset paths.

### Workload budgets

**WF22 is a release gate.** The [performance decision](durable-workflows-plan.md#performance-is-a-release-requirement) applies at every milestone. Extend [Runwick.Workloads](../../tests/Runwick.Workloads), the [paired worker harness](../../tests/Runwick.Workloads/Stage2Worker.cs) and [worker safety checks](../../eng/bench-compare/stage4-safety.py). Keep these as subcases of WF22.

The [3 December job benchmarks](../reports/main-performance-2026-12-03.md) illustrate why two tests are essential. SQLite drained 1,035 preloaded jobs/s in the tuned 5,000-job test, yet refused 12.7% of individual offers at 250/s in a separate live test. Redis tuning raised finish p99 from 22 to 117 ms while improving drain throughput. These are historical job measurements on another revision. Establish fresh controls for Workflows.

#### Proposed scorecard

B0 calibrates the numerical proposals below on a quiet, disk-backed reference host. Freeze a per-store scorecard with the baseline commit, machine, runtime, durability settings, workloads, exact thresholds and reasons before implementation tuning. For each live profile, publish a minimum starts/s and maximum p99 start, pickup and settlement times in milliseconds. Set those limits from the control and expected workload before running the candidate. Record any later budget revision with evidence and retain the earlier comparison. These figures are targets, not measured Workflows results.

| Scenario | Matched experiment | Proposed pass condition |
|---|---|---|
| A · ordinary jobs | Pre-feature control versus candidate with workflows unregistered, then registered but idle. Measure 20,000 ordinary 1 KiB jobs and live traffic separately at 16 and 64 slots. | Aim for no measurable overhead. Retain ≥95% of control throughput with ≤10% increase in pickup and confirmed-finish p99. No new refusals at the control’s sustainable load. |
| B · workflow throughput | Compare one no-op inline step with one ordinary no-op job at the same settings and input size. Then run 10 and 100 sequential steps with 128-byte results. Separate fresh committed results from replay hits. | Aim for ≥75% of ordinary-job drain throughput for one-step workflows. For 10 and 100 steps, target at least as many newly committed steps/s as ordinary jobs/s. Also report completed workflows/s, checkpoint p99 and cost per run. |
| C · sustained load | Offer individual starts on a fixed schedule independent of replies. Sweep rates around each store’s capacity. Test no-op and 10 ms bodies, mixed jobs and workflows, and one or more workers where supported. | For one-step no-op workflows, target ≥75% of the matched ordinary-job sustainable rate. At each frozen target rate require zero refusals, no sustained queue growth and ≥99% of offers completed in the measured window after warm-up. Drain and reconcile the remainder. Report peak sustainable rate separately from saturation behavior. |
| D · parked runs and wake-up | Compare 1,000 and 100,000 parked runs with the same 100 due. Test random early signals, notifications suppressed, synchronized bursts, competing wakers and restarted workers. | At equal due work, target ≤20% increase in wake-to-ready p99. Verify indexed bounded reads, no per-run worker resources and no starvation. Measure burst drain separately from idle wake latency. |
| E · replay and fan-out | Resume after 1, 10, 100 and 1,000 checkpoints within configured limits. Vary superseded history with the active prefix fixed. Exercise 100 keyed children and a single-slot parent/child chain. | No per-checkpoint store round trip on resume. At fixed active history, 10× more archived attempts should add ≤10% to resume p99. Report cold/warm resume, pages, decoded bytes, allocations and peak memory. |
| F · operators under load | Compare workers alone with 20 viewers polling every 5 s, timeline paging, version comparisons and a collector. Exercise telemetry off/on separately. | Target ≥90% of worker throughput with viewers, ordinary list/detail p95 ≤250 ms and p99 ≤1 s. Require complete results within query budgets and no renewal safety losses. |
| G · overload and recovery | Drive 150% of measured sustainable rate, restore normal load, interrupt a worker, then recover and drain. During the soak include retention, long histories and retries. | Bounded buffers and connection use, explicit backpressure, no silent loss or orphaned activation. Return to a stable queue and memory profile. Record recovery time and oldest pending work. |

#### Measurement and verdict

- Use Release builds, fresh equivalent stores, matched payloads and the same durability and resource-recording settings in both arms. Report default and tuned configurations separately. Warm up before measuring. Use five alternating matched pairs as a screen, then seven confirmation pairs for release or suspect regressions. Compare the median of paired ratios and report spread. If noise obscures a pass, repeat on a quiet host and mark the result inconclusive until resolved.
- For sustained qualification use a five-minute warm-up and three 15-minute measured windows per target profile. Attribute latency to the scheduled offer so blocked producers cannot hide queueing. Reconcile offered, refused, unknown, accepted, started, committed, confirmed and remaining counts by identity. Resolve unknowns and report failures separately. Include drain time in end-to-end completion rates. A replayed receipt never counts as fresh progress.
- Measure p50/p95/p99 for start confirmation, eligibility to Begin, body completion to checkpoint confirmation, resume, overdue wake to ready, ready to Begin and final settlement. Include sample counts. Report client and store CPU, allocations, GC pauses, RSS, disk/WAL/AOF growth, commands and bytes per fresh checkpoint, write contention, renewal p99 and minimum lease margin. Reconcile cross-process clock uncertainty before comparing timestamps.
- B8 supplies matched screens and a one-hour mixed run per provider. A reproducible miss requires correction by the base team before handoff. P2–P3 repeat the frozen comparison on the reference host and run the extended soak. A missing reference result blocks release. Do not pool providers, average away a failing profile or count a faster result with a safety failure.
- Require zero unauthorized writes, lost committed effects within the profile guarantee, double resolutions and stuck eligible runs. For unloaded wake tests set the proposed p99 wake-to-ready bound to two configured poll intervals plus one store-call budget. Separate queue admission delay. Apply the current five-second management stats budget and one-second collector budget. Bound result memory and background batch size by the B0 limits.
- Apply [OBS-11](../spec/18-telemetry.md) on the reference host, telemetry-on throughput at least 90% of off and minimum lease margin at least StopMargin. Record other hosts as diagnostic. A missing reference measurement cannot be reported as a pass.

**For each run, capture** the commit and base comparison, owner/model, UTC interval, SDK and provider versions, profile and host, settings, case IDs, seeds and fault hit counts, TRX and browser results, normalized store snapshots, sanitized trace/metric samples, benchmark raw data, failed attempts and triage. Save under a commit-specific artifact directory and link a short verdict from the base or release report. Use pass, fail, blocked or documented inapplicable per case. Record why an excluded capability is unreachable. Unavailable infrastructure is blocked.
