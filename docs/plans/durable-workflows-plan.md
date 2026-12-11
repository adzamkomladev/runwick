# Runwick Workflows delivery plan

7 December 2026, updated 11 December 2026 · Proposed · First reviewed against checkout `a0fd057a` and the two local November drafts, then re-checked against `main` at `f40bec52` (v0.3.0). The seven decisions of 7 December stand. [What changed on 11 December](#update-of-11-december-2026) lists the differences. No implementation or qualification is claimed.

**The first proof** is an order that survives a worker crash. Start the order, save a charge, kill the worker, resume on another worker, park for approval, and finish from a signal. With a single execution slot, an unrelated job must finish during the wait. An operator must be able to explain the entire sequence from Runwick’s stored history with tracing disabled.

**The base implementation** covers the programming and operations experience on PostgreSQL, SQLite and Redis. Include recovery, management HTTP API, dashboard, CLI, telemetry, test helpers, migrations, samples and documentation in the base. The model handoff happens after all ten base milestones pass (B0 to B8, plus the dashboard adapter upgrade D0).

[11 December update](#update-of-11-december-2026) · [Performance](#performance-is-a-release-requirement) · [Implementation sequence](#implementation-sequence) · [Runtime](#runtime-and-storage) · [Management](#management-api-and-cli) · [Dashboard](#dashboard) · [Telemetry](#telemetry-and-operations) · [Test plan](durable-workflows-test-plan.md) · [Handoff](#base-handoff) · [After the base](#after-the-base)

## Update of 11 December 2026

This section is written after the queue speed work (Stage 7) was released as v0.3.0. It says what that release changes for Workflows, and adds two things you asked for: the dashboard moves to Inertia.Net 1.13.5, and the existing dashboard pages learn about workflows. Everything else in this plan is unchanged.

### What v0.3.0 changes for this plan

The worker, the store protocol and the management code that this plan builds on barely moved between `a0fd057a` and v0.3.0, so the findings in [What the earlier design establishes](#what-the-earlier-design-establishes) still hold. The stores did change:

| What v0.3.0 changed | What it means here |
|---|---|
| PostgreSQL is on a new layout: one baseline migration, schema revision 33. SQLite is at revision 4. Redis is at layout revision 3. | Workflows adds the next revision on each store: PostgreSQL 34, SQLite 5, Redis layout 4. This step **only adds** tables, indexes and keys and does not rewrite job data, so a v0.3.0 store upgrades in place with the usual drain, stop, migrate, start procedure (Decision 8). This differs from the last three layout changes, which all required a fresh store. |
| PostgreSQL no longer has foreign keys between the job tables. | Workflow tables get none either. The links between run, activation, step, wait and child are checked inside each store command. WF11 must test every one of those checks, because the database will not catch a broken link for us. |
| Finishes are batched: one receipt per finish batch, and on Redis a finish and the next claim can travel in one call. Claim-ahead is on by default where it qualified. | An activation that parks or checkpoints must not ride these fast paths at first. B2 settles activations one at a time on the plain path. B4 or later may move them onto the batched paths, and only after the crash and stale-owner tests pass on that path (this is the "safe single path" rule in [Store and integration work](#store-and-integration-work), now with named paths). WF07 already lists claim-ahead and buffered finish. |
| The speed numbers moved a lot. | The WF22 ordinary-job baseline is v0.3.0, measured again in B0 on the same host as the workflow runs. A build with Workflows installed but unused must stay within the WF22 budget of that baseline on all three stores. |
| The upgrade rehearsal (WF21) says "a supported prior layout". | That means the v0.3.0 layouts: PostgreSQL 33, SQLite 4, Redis 3. Nothing older. |

### What is added

1. **D0: upgrade the dashboard to Inertia.Net 1.13.5.** A separate, small milestone that finishes before any workflow page is written. Details in [Inertia.Net 1.13.5 upgrade](#inertianet-1135-upgrade-d0).
2. **Workflows on the pages that already exist.** The 7 December plan described the new workflow pages. It did not say what happens to Overview, Runs, Queues, Workers and the rest. That is now in [Workflows on the existing pages](#workflows-on-the-existing-pages) and is part of B6.

### Decisions of 11 December 2026

You made these six on 11 December. They bind the plan, next to Decisions 1 to 7.

| # | Decision |
|---|---|
| 8 | **The workflow store step is an in-place upgrade from v0.3.0** on PostgreSQL, SQLite and Redis. It only adds tables, indexes and keys. No fresh store. B2 and B4 write the migrations and WF21 rehearses them on all three stores. |
| 9 | **Workflows ships as v0.4.0, all together.** One release with all three stores and the dashboard upgrade. D0 still finishes first inside the work, but nothing is published before the whole release passes P3. |
| 10 | **The 7 December model split stands, plus runners.** Opus 5.5 medium and Sonnet 5.5 write everything in the base. Haiku 5.5 and DeepSeek V4.1 Flash may run tests, benchmarks and long soaks and report results. They never write or change product code or tests. GPT Sol 6.2 takes over once after the base. |
| 11 | **Polling stays.** Live dashboard updates through Inertia.Net live props are not in the base. They are a P4 candidate. |
| 12 | **Every attempt keeps its own record,** including a first try that succeeds. The attempt and the step result are written in one store call after the try ends. See [one store call per try](#what-the-two-laravel-engines-teach-about-speed). |
| 13 | **Runs carry searchable attributes.** Short name and value pairs, such as a tenant or an order number, that lists can be filtered by. See [Run attributes](#run-attributes). |

## Approved base controls

Decision 1, 7 December 2026. Include **retry, rerun, fork, override, edit and rerun, compensate, pause/resume and bulk operations** in the dashboard, management API and CLI. Preserve start, signal, wake, cancel and protected reveals. Every control requires authorization and audit. Preview reruns before execution. Editing input **always creates a new run** and preserves the original history.

The eight capabilities are approved. The [implementation details](#additional-control-rules) below are proposed defaults. B0 specifies their safety rules, B1 defines contracts, B3–B4 implement the store transitions, B5–B6 deliver operator access and B7 instruments the outcomes. [WF32–35](durable-workflows-test-plan.md#approved-operator-controls) are required before B8 handoff.

## Generic waits and signals

Decision 2, 7 December 2026. Use **generic durable primitives** for human decisions, webhooks, external callbacks and other events. The application owns approval policy, assignees, roles, voting rules, reminders, escalation, signed links and notifications. The base has no separate approval engine, inbox page or approval-specific permissions. An approval in an example is an application-defined payload. Runwick still enforces management authorization and audit.

| Primitive | Base behavior |
|---|---|
| `WaitForEventAsync<T>` | Resolve a named, typed one-shot event. Support an optional correlation ID for a particular request. |
| `WaitForAnyAsync` | Resolve one named group with the first eligible event. Return the winning member and typed value. |
| `WaitForAllAsync` | Resolve one named group when every distinct member has a value. Return values by member identity. |
| `ReadEventAsync<T>` | Read the next value from a durable FIFO inbox, preserving its cursor across re-entry. |
| `SleepAsync` | Record a relative delay once using store time. |
| `SleepUntilAsync` | Record an absolute instant. An already due instant completes without parking. |
| `SignalAsync` | Deliver a typed message to an existing run. Use a stable message ID for safe producer retries. |

**Proposed group semantics.** Register a bounded set of distinct typed event addresses as one durable wait. Reject overlapping consumers for an address. Persist the membership, wait ID, deadline and progress together. Match early and concurrent deliveries by store acceptance sequence, including equal timestamps. Any consumes the earliest eligible member. All records progress without reactivating the handler for each partial match. Resolve exactly once, consume each matched value at most once and enqueue at most one continuation. Return an explicit timeout when the group is incomplete at the cutoff. Preserve unmatched or partial delivery status in protected history, retire the group’s one-shot addresses and reject late deliveries to them. Independent FIFO inbox messages remain available. A group cannot be implemented by racing untracked .NET tasks.

B0 freezes limits, outcomes and replay rules. B1 defines contracts, B2 proves single-event delivery, B3–B4 implement groups, FIFO and timers, B5–B7 expose and instrument them. [WF36–38](durable-workflows-test-plan.md#generic-waits-and-signals) are required at B8. See the [C# sketches](../proposals/durable-workflows-syntax.md#generic-event-groups).

## Approved observability scope

Decision 3, 7 December 2026. All eleven features belong in the base. The dashboard must work from Runwick’s own store with exporters and collectors disabled. External telemetry services are optional.

| Base feature | What an operator can do |
|---|---|
| Step execution history | Inspect every retained attempt, resolution and generation. |
| CPU, memory and allocations | View sampled working set, CPU and allocation changes with process scope and overlap warnings. |
| Execution waterfall | Follow work, queueing, retries and waits on one time axis. |
| Interactive dependency graph | Select a node, follow recorded dependencies and open the matching attempt or waterfall interval. |
| Execution versus waiting time | Separate body time, queue delay, backoff, intentional waits and overdue wakes. |
| Retry and failure analysis | Find retry concentration, exhausted policies and terminal failures by step and safe code. |
| Child job and workflow visualization | Expand fan-out, inspect joins and follow authorized child links across resumes. |
| OpenTelemetry | Export bounded metrics and linked traces using the existing instrumentation package. |
| Historical performance comparison | Compare a run with prior runs or compare two time windows for the same version. |
| Automatic bottleneck identification | See which recorded dependencies delayed completion, why they rank highly and where evidence is missing. |
| Workflow version comparison | Compare two pinned versions, inspect added or removed steps and drill into representative runs. |

B0 defines measurement semantics and budgets. B2–B4 persist evidence and implement bounded reads. B5–B7 deliver the [analysis, API and dashboard](#historical-comparisons-and-bottlenecks). [WF39–42](durable-workflows-test-plan.md#observability-and-analysis) gate the B8 handoff.

## Three-provider release

Decision 4, 7 December 2026. **PostgreSQL, SQLite and Redis ship together in the first Workflows release.** PostgreSQL is the reference implementation for B2. SQLite and Redis reach parity in B4. All three must pass the [provider conformance gate](durable-workflows-test-plan.md#provider-conformance-gate) before B8 handoff and again on the P3 release candidate.

All three support the same workflow programming model, recovery and versioning, seven wait and signal primitives, parallel steps, child jobs and workflows, eight operator controls, dashboard, management API, CLI and eleven observability features. Preserve each store’s supported deployment topology and durability guarantees.

| Capability | PostgreSQL | SQLite | Redis |
|---|---|---|---|
| Shared workflow features and management behavior | Required | Required | Required |
| Enlist a start or step checkpoint with business writes in the same local database transaction | Required | Required | Unavailable. Reject direct enlistment before any write. |
| Receive workflow starts from either SQL outbox source | Required | Required | Required |

An outbox delivers a start intent. It cannot make an external step effect atomic with a Redis checkpoint. Report performance separately for each provider.

## Open-source and Cloud scope

Decision 5, 7 December 2026. **All core Workflows features stay open source and available to self-hosted users without a Cloud account, paid key or plan check.** This includes the engine, all three providers, generic waits and signals, recovery, versioning, all eight controls, dashboard, HTTP API, CLI, test helpers and all eleven observability features. Historical comparisons and bottleneck analysis run against the configured store. Normal authorization, safety limits, local retention settings and provider guarantees still apply.

| Self-hosted capabilities | Services Runwick Cloud may operate for customers |
|---|---|
| Local storage, recovery, migrations and restore procedures | Managed infrastructure, automated backups and disaster recovery |
| Application-hosted webhook handlers that validate requests and call `SignalAsync` | Managed webhook endpoints that deliver through the same signal contract |
| Per-application management, permissions, audit and dashboard | A hosted multi-application console with tenant and environment management |
| Worker autoscaling, health checks, OpenTelemetry, analytics and alert rules | Managed scaling of hosted infrastructure, monitoring and operational response |

Keep hosted tenancy, quotas and billing outside self-hosted execution and management. Cloud may use a separate analytics copy. Core reads must work from the selected provider without it. The [Cloud infrastructure plan](runwick-cloud-infra-plan.md#workflow-product-boundary) covers hosted services separately. This decision sets no Cloud price, launch date or dependency for the base release. Verify self-hosted independence in [WF43](durable-workflows-test-plan.md#self-hosted-independence).

## Workflow authoring

Decision 6, 7 December 2026. **Imperative C# is the only authoring model in the base release.** Developers register a versioned handler and express branches, loops, named steps, waits and parallel work in C#. The [syntax examples](../proposals/durable-workflows-syntax.md) show the intended experience. B0 still needs to prove the safest suspension and join syntax.

- **B1 and B2.** Keep the boundary at the workflow context. The handler chooses the next operation. The engine owns identity, replay checks, scheduling and settlement. Persist stable operation identities, contracts and observed dependency edges independently of CLR method names and delegate instances. A complete graph is never required at registration.
- **B5 and B6.** The API starts registered workflows with validated input. The dashboard visualizes recorded execution. Before the first run, show definition metadata and an empty graph state. During a run, show only observed steps, waits and joins. Keep the graph read-only and label historical comparisons separately.
- **After the base.** A future declarative builder could validate a declared graph and translate it into the same operations. That option is deferred and unscheduled. The base needs no graph parser, public builder API, graph-specific storage format or second scheduler.

Verify the boundary in [WF01–02 and WF18](durable-workflows-test-plan.md#imperative-authoring-checks).

## Performance is a release requirement

Decision 7, 7 December 2026. **Design for high sustained throughput, low tail latency and predictable resource use from B0.** Protect ordinary jobs, keep short workflows inexpensive and make the cost of waking work depend on what is ready. The [WF22 performance gates](durable-workflows-test-plan.md#workload-budgets) apply separately to PostgreSQL, SQLite and Redis. The numerical targets are engineering proposals to calibrate in B0.

| Stage | Performance work required |
|---|---|
| B0–B1 | Capture a reproducible ordinary-job baseline and a minimal durable checkpoint benchmark. Freeze workloads, instrumentation, budgets and the reference machine before optimizing. Compile registration, serializers and invocation paths once. |
| B2–B4 | Measure the first working slice and every provider port. Profile store round trips, lock time, bytes persisted, allocations and queueing per committed step. Verify ordinary jobs perform no workflow-specific reads, writes or polling when Workflows is unused. |
| B5–B7 | Load the API, dashboard, comparisons and telemetry while workers run. Budget analysis reads separately. Keep expensive aggregation off the worker path and preserve renewal and settlement capacity under load. |
| B8 | Opus and Sonnet deliver the benchmark harness, raw results, safety checks and matched performance screens for all stores. Resolve confirmed base regressions before handoff. |
| P0–P3 | GPT Sol 6.2 high owns deeper profiling, optimization and reference-host qualification. GPT Sol 6.2 medium owns bounded harness, reporting and regression work. Block release on failed or missing required evidence. |

**Implementation priorities.** Run ordinary inline steps within one activation. Avoid queueing a separate job per inline step. Load current checkpoint data in bounded batches and decode saved values on demand. Keep attempt history, dashboard projections and resource details off the resume path unless needed. Index due work and pending actions. Parked runs hold no per-run worker task, timer, lease or permit. Coalesce independent writes only where each result retains its own authority check, durable decision and replay answer.

**Safety floor.** Never claim a speedup by acknowledging before commit, weakening durability, omitting required history, losing signals, changing retry semantics or dropping slow requests from measurement. Re-run crash, stale-owner, cancellation and receipt tests on optimized paths. Report the limiting resource and remaining headroom for each store.

### What the two Laravel engines teach about speed

Added 11 December 2026 after reading the workflow code of [Laravel Rust at 7367c96](https://github.com/laravel/rust-framework/tree/7367c96) and [Laravel Go at b132a21](https://github.com/laravel/go-framework/tree/b132a21), and both documentation pages. The detail and file references are in the [source review](../reports/prior-art-durable-workflows.md#performance-reading-of-the-two-laravel-engines).

**The short version.** Both engines have the shape we want, and neither is tuned. Neither has a benchmark or publishes a number, so there is no figure to beat. What they give us is a clear picture of which choices are cheap and where the store calls pile up. The counts below were read from the code. Nothing was run.

**What they do well, and we keep**

| Their choice | In this plan |
|---|---|
| Steps that follow each other run inside one activation. A queue job is created only when the run really has to wait. | Already an implementation priority. It stays the first rule. |
| Nothing is written before a step runs. One write after it. | New. Each try costs one store call, made after it ends. See "one store call per try" below. |
| One row per step, updated in place when it retries. No row per event. | Not copied. Every try keeps its own record (Decision 12). They keep only the last error, which is not enough for the attempt history in Decision 3. |
| Saved results stay as raw bytes and are decoded only when the handler reaches that step. | Already an implementation priority. |
| A sleep that is already over, or an event that has already arrived, continues in the same activation. | Already there for sleeps. Now also for events. |
| When a wake-up for the same time is already queued, no second one is queued. | New. B2 does the same check when it parks. |
| A wait for an event with no timeout creates no timer and no job. | Already there: a parked run holds nothing. |
| Parking is one conditional write that also gives up the lease. | New as a stated budget (below). |
| Small run metadata (their "attributes") is written once at the end of the activation, and only if it changed. | New. Applies to our run summary fields. |

**Where they spend too much, and we must not**

| What they do | Cost in their code | What we do instead |
|---|---|---|
| Every write is preceded by a separate "do I still hold the lease?" read. | Two round trips per step where one would do. | The ownership check is part of the write itself. Runwick's job writes already work this way. |
| Every statement commits on its own. Claiming a run is 4 statements, finishing it is 5. | A run with one step costs about 11 statements plus the queue job. N steps cost about 9 + 2N. | Combine: the last step's result and the run's completion are one commit. A step's result and the park that follows it are one commit. |
| The whole journal, with every saved result, is loaded on every activation. | A run that wakes K times pays for its full history K times. Their limit of 1,000 inbox reads exists because of this. | Load the step keys and states first. Fetch a large result only when the handler asks for it. B0 sets the size above which a result is fetched separately. |
| Delivering one event takes about 8 statements, and consuming it about 10 more. Event numbering uses "highest number plus one" with a retry loop. | About 18 statements for one signal, more under contention. | One round trip to deliver, using the store's own sequence, and that same call creates the next activation when a wait matches. The value then arrives with the journal load. |
| The recovery scan has no limit, reads full rows with payloads, and filters on columns with no index. | Cheap when few runs are parked. With a million parked runs, every pass reads the whole waits table. | Already planned: bounded pages, IDs only, an index that holds only due and answered waits. WF22 tests this with a large parked population. |
| Parallel steps have no limit and each writes alone. | One round trip per sibling. | Already planned: a limit per workflow. New: siblings that finish close together are written in one call. |
| The lease is renewed by a timer that knows nothing about step writes. | An extra write every 20 seconds on long activations. | A step write also extends the lease, so the timer only fires when a single step runs long. |

**One store call per try.** Every try of a step keeps its own immutable attempt record, including a first try that succeeds (Decision 12, 11 December 2026: you chose this over a single row per step). The cost is kept down in another way: the attempt record and the step's result are written together, in one store call, after the try ends. Nothing is written when a try starts. The external idempotency key is computed from run, step and generation, so it does not need to be stored first. The one exception stays: a step that has a registered undo action writes its identity before it runs, as [the cleanup rule](#state-transitions-to-specify-and-test) requires. So a step costs one round trip and two rows, where the Laravel engines pay two round trips for one row. B0 measures what the second row costs in bytes and write time on each store.

**Proposed store-call budgets.** These are targets for B0 to measure and correct, per store. They are not promises.

| Operation | Laravel engines (statements, each its own commit) | Runwick target (round trips) |
|---|---|---|
| Activation that runs N steps and completes | about 9 + 2N | about N + 2: the job claim, one journal load, N step writes with the last one carrying the completion. B0 checks whether the journal load can ride on the claim. |
| Park after a step | 2 for the step, 1 to release | 1: the step result and the park together |
| Sleep | 4, plus a delayed queue job | 1 to park. The "sleep finished" mark rides on the next write. |
| Deliver an event to a waiting run | about 8, plus an enqueue | 1 |
| Consume that event | about 10 | 0 extra: it arrives with the journal load and is marked consumed with the next write |
| Lease renewal during a short activation | 0 | 0 |

**Two options for B0 to measure before choosing**

1. **Timers as delayed activation jobs.** Both Laravel engines turn a sleep into a delayed queue job. Runwick already stores, indexes, recovers and has qualified delayed jobs. If a sleep or a wait timeout is simply "the next activation, scheduled for later", we need no second timer scanner, and an early event only has to make that job due now. The alternative is the separate due-wait index this plan describes. B0 builds both on PostgreSQL, measures a million parked runs, and keeps one.
2. **Keeping a run's journal in worker memory between activations.** If the same worker picks up the next activation and the run's revision has not changed, it can skip the reload. This helps runs that wake often. It is only worth having if the load turns out to be a large share of an activation.

**What does not change.** The [safety floor](#performance-is-a-release-requirement) still applies to every item above. A step's result is durable before its value is handed back to the handler, so results are never buffered across steps. Combining writes from different runs into one call follows the same rule as batched finishes: each result keeps its own ownership check and its own answer.

## Ownership and boundary

| Phase | Model | Owns |
|---|---|---|
| Base B0–B8 | **Opus 5.5 medium** | Semantics, public and storage contracts, worker, providers, transaction safety, management authorization and commands. Writes the corresponding tests. |
| Base B0–B8 | **Sonnet 5.5** | Reference cases, test harness, HTTP transport, CLI, dashboard, telemetry, samples, docs and CI. Implements these features and their tests, runs the integrated suites and assembles evidence. |
| After handoff P0 onward | **GPT Sol 6.2 high** | Independent review, hard correctness and security fixes, protocol or data changes, concurrency, compatibility, performance investigations and release decision. |
| After handoff P0 onward | **GPT Sol 6.2 medium** | Bounded fixes, UI and API polish within the agreed contract, tests, automation, diagnostics, guides and release evidence. Escalate uncertainty or a changed guarantee to high. |

Only the two base models write code and tests in B0–B8 and D0. Haiku 5.5 and DeepSeek V4.1 Flash may run suites, benchmarks and soaks and report the results (Decision 10). The two base models review each other’s changes and resolve failures necessary to complete those tasks. Sonnet’s effort is left unspecified. At the recorded base commit, ownership changes **once for the whole feature**. All subsequent review, improvements, fixes, test runs, additional scope and follow-up documentation belong exclusively to GPT Sol 6.2 medium or high, even if the defect originated in the base. A post-handoff failure blocks release and stays with Sol. No model assignments from the throughput plans carry over.

## Direction after the source review

The [five-repository comparison](../reports/prior-art-durable-workflows.md) and [Wolverine persistence review](../reports/prior-art-wolverine-workflows.md) explain the evidence. Keep one programming model and one engine. A workflow has a durable run record, a **checkpoint journal** for re-entry, and an **ordered history** for explaining what happened. The latest state and saved answers let the worker resume without replaying every historical event. History and the current read model can share storage. Do not introduce a separate orchestration server.

| Design choice | How it changes the base | Proof |
|---|---|---|
| Laravel Rust and Go both control how a handler stops. | Prove C# suspension and parallel admission before finalizing the public syntax. Share the production runner with the in-memory test helper. | B0–B3, WF24 |
| Laravel separates waiting for a message from reading one. | Bind early delivery to a declared event on a live run. Persist distinct wait and consumption positions. | B2–B4, WF25 |
| Laravel recovers overdue runs. Temporal persists pending tasks with workflow state. | Commit the next activation or an indexed obligation to create it. Make loss of a notification harmless. | B2–B4, WF26 |
| Hatchet compares replay inputs and preserves branch points. | Fingerprint semantic operations and show exactly what a rerun inherits. Never automatically reuse an approval from the rerun portion. | B1–B6, WF27–28 |
| Wolverine treats superseded timers and uncertain effects explicitly. | Check the precise wait ID, reconcile unknown effects in cleanup, and test receipts through rollback and redelivery. | B2–B5, WF26, WF29–30 |
| Hatchet exposes grouped events and backpressure. Temporal separates progress from task creation. | Show a bounded timeline and distinguish a late wake, queue delay, blocked history read and lost ownership. | B5–B7, WF31 |

The [source-derived regressions](durable-workflows-test-plan.md#source-derived-regressions) are required in the rows above at the first applicable stage and on the integrated base. This review changes no model assignments.

## What the earlier design establishes

Keep the [proposal](../proposals/durable-workflows.md) and [syntax examples](../proposals/durable-workflows-syntax.md) as design inputs. Keep plain C#, named durable steps, re-entry from the top, typed outcomes, compensation in application code, early signals, bounded fan-out, pinned versions, and an operator view built from history. No visual authoring language, arbitrary code submission, remote evaluation of running code or separate orchestration service.

The following are proposed resolutions of gaps in those drafts. [Spec 00 §2](../spec/00-overview.md) governs precedence. B0 records accepted behavior in `docs/spec/` and the delivery milestone in the [roadmap](../v1-delivery-plan.md) before production changes. This plan sets no release date or v1 inclusion requirement.

| Finding in the checkout | Consequence for the design |
|---|---|
| [AttemptDriver](../../src/Runwick/Worker/AttemptDriver.cs) retires a ticket after the runner exits. [FinishRequest](../../src/Runwick/Protocol/StoreProtocol.cs) has no park result. | Give a run a stable identity across leased jobs. Each invocation between durable waits is an activation. Atomically settle each activation and record its continuation. A wait cannot be implemented by holding an incomplete task or returning an ordinary retry. |
| [JobRegistry](../../src/Runwick/Registration/JobRegistry.cs) resolves by name and upgrades payloads. | Resolve workflow code by name **and workflow version**, independently of payload upgrades. Advertise only supported activation contracts. |
| [ResourceMeter](../../src/Runwick/Worker/ResourceMeter.cs) observes the process. [Spec 18](../spec/18-telemetry.md) starts a new trace per attempt. | Show process windows with overlap. Link short traces across resumes. A months-long run needs no living span. |
| [DashboardRouter](../../src/Runwick.Dashboard/DashboardRouter.cs) already uses `/runs` for jobs. [ManagementSession](../../src/Runwick/Management/ManagementSession.cs) serves the UI directly. | Use `/workflows` and share session logic with HTTP and CLI. Keep existing job URLs and permissions intact. |
| [Runwick.Testing](../../src/Runwick.Testing/Runwick.Testing.csproj) currently has no C# implementation. [DriverFixture](../../tests/Runwick.Harness/Store/DriverFixture.cs) exercises three real stores. | Budget a public test harness and separate real-store fault tests. An in-memory simulation cannot prove durability. |

## Implementation sequence

Each row is a reviewable milestone. Split provider work and client work into separate changes. Freeze shared DTOs, case IDs and fixtures first. Each owner records the touched contracts, how to reproduce the tests, results and unresolved risks. Test IDs refer to the [companion test plan](durable-workflows-test-plan.md).

| ID and dependency | Opus 5.5 medium | Sonnet 5.5 | Required evidence |
|---|---|---|---|
| **B0 · decisions and prototypes** | Specify state transitions, replay, identity, limits and admission. Prototype async parking, atomic PostgreSQL settlement and Redis early delivery. | Write executable scenarios, sample signatures, expected histories, HTTP fixtures and the WF22 performance baselines. | WF01, WF02, WF06, WF11, WF22, WF24, WF26. Prove the three risky paths below. Record decisions and cost before freezing contracts. |
| **B1 · contracts and model** after B0 | Define the imperative workflow context, registration, codecs, command digests, capability negotiation and pure transition rules. | Extend reference model, canonical vectors and controllable clock. Start public test helper and compile the examples. | WF01–03. Reject missing or ambiguous registrations and changed intent. Both versions can coexist. |
| **B2 · PostgreSQL first proof** after B1 | Migrations, start and result client, leased activations, fenced checkpoints, park, signal, wake, recovery, typed failure and terminal settlement. | Implement peer kills, receipt faults, history assertions and a minimal order sample. Capture transition telemetry from this slice. | WF03–07. Demonstrate the first proof above, including lost replies and no leaked permits. |
| **B3 · full lifecycle** after B2 | Retries, relative and absolute sleeps, any/all event groups, FIFO reads, timeouts, cancellation and cleanup, all approved operator transitions, parallel steps, child jobs and workflows, versioning, patching, continuation, transaction, schedule and outbox paths. | Complete public fakes, time travel and crash helpers. Build scenarios for each branch, old versions and retention. | WF04–10, WF12–13. Reference histories agree on PostgreSQL. |
| **B4 · provider parity** after B2, complete against B3 | SQLite migrations and writer path, Redis commands and recovery, provider reads, expiry, maintenance and upgrade procedures. | Port fixtures, snapshots, fault injection, storage cost probes and conformance reports. | WF03–13, WF21 on every applicable profile. Resolve shared behavior differences and document provider-specific transaction boundaries. |
| **B5 · management** after B1 fixtures and B2, integrate B3–B4 | Implement session, grants, bounded read models, validation, atomic command receipts, audit and protected reveals across stores. | Map HTTP routes and CLI, machine output, command discovery, standalone host and negative tests. | WF14–16, WF32–35, WF39–42. Same authorized transition and audit through each surface. |
| **D0 · Inertia.Net 1.13.5** any time after the package is on nuget.org, before B6 | Review the adapter's behavior changes against the mount, cookies, redirects and partial reloads. | Bump the package and the client libraries, rebuild the embedded client, run the dashboard and browser suites, update spec 21 and the docs site. | Every existing dashboard test and browser run passes on all three stores with no change in behavior. See [the D0 section](#inertianet-1135-upgrade-d0). |
| **B6 · dashboard** after B5 DTOs and D0 | Review visibility, queries, state-dependent actions, control races and job links. | Build pages, accessible views, dialogs, polling, browser fixtures, packaged assets and links. | WF16–18, WF32–35, WF39–42. Execute the operator drill with restricted and privileged users. |
| **B7 · telemetry and operations** starts at B2, finishes after B3–B6 | Ensure emission follows the committed decision. Provide bounded store snapshots, persisted usage, comparison queries, dependency analysis and readiness inputs. | Implement spans, instruments, logs, collector, SDK views, Grafana panels, alerts, runbooks and overhead tests. | WF19–22, WF39–42. Compare stored history, emitted observations and UI under replay, outage and load. |
| **B8 · integrated base** after B1–B7 | Review all providers against the transition table, upgrade rehearsal, data safety and default behavior. | Run the full matrix, package-consumer sample, guides, documentation site and handoff report. | WF01–44 and the WF22 performance screens. Meet the [base handoff](#base-handoff) checklist. |

B4, B5 and B7 can progress against the frozen B1 contracts while B3 settles behavior. B6 can use B5 fixtures. D0 touches no workflow code, so it can run beside B0 to B5 as soon as the package is published. Only integrated real-store results close these rows. Opus owns shared protocol edits and Sonnet owns shared presentation and telemetry schemas. Update fixtures and clients in the same change as a revised contract.

### B0 decisions to settle before implementation

1. **Suspending ordinary C#.** Prototype a runner-owned suspension marker and an irreversible context latch for the current invocation. Exercise `catch (Exception)`, `finally`, middleware, disposal, parallel siblings and an ignored task. Once latched, forbid new effects, drain already-authorized bodies, and prevent a caught suspension from publishing success. A step failure is a result or a park. No public exception-based failure contract. Track the runtime’s own pending operations explicitly. An incomplete .NET Task alone conveys no durable intent. Test both a synchronously completed await and a delayed continuation. If the convenient form fails these cases, require an explicit handler result for suspension and a runtime-owned parallel join before B1. Limit the guarantee to effects submitted through the workflow context. Neither mechanism can prevent arbitrary I/O in user code. Document unsupported awaits and offer diagnostics where detection is reliable.
2. **Atomic progress.** Implement a minimal PostgreSQL checkpoint and activation close, then kill the peer on both sides of commit. Prototype a Redis signal racing a wait with interruption after each write. Verify one result, one consumption, one ready activation and recoverable publication. Measure statements, indexed reads, bytes, journal growth and lock time. Treat “one row per step, one query per resume” as a hypothesis.
3. **Replay and limits.** Compare keyed fan-out in opposite completion orders, loops, changed branches, duplicate keys and old definitions. Establish what can be detected before the next side effect. Freeze byte and count limits for inputs, results, signal backlog, individual attempts, journal, outstanding children, fan-out, chain depth, wake batches, command lifetime and retention in spec 06. Test below, at and above each limit against the smallest supported provider budget. Never truncate durable values.
4. **Spec changes.** Add a workflow chapter and test-case index. Cross-reference 01–06 for contracts, encoding, commands, provider, worker and defaults, 08–14 for controls, readiness, admission, schedules and outbox, and 16–23 for operations, clients, stores and upgrades. Record changes only in affected chapters with sources and dated decisions. Pin supported version combinations and publish the proposed API examples as compile tests.

## Runtime and storage

### Programming model

- Keep portable markers, attributes, step and workflow handlers, contexts and typed results in `Runwick.Contracts`. Core owns registration, `IWorkflowClient`, coordinator, serialization, policies and the store-neutral protocol. Keep SQL, Redis details and caller-transaction APIs in providers. Preserve the package graph.
- Support inline, reusable DI and queued steps, void and value results, keyed repetitions and `Try` forms. Use `StepResult.Succeeded`, `Failed` or `Retry` at the handler boundary. Apply the existing retry evaluator to retryable errors within a separate step budget. Exceptions inside a body are retryable unless classified as cancellation, lost ownership or permanent validation failure. Persist the retry instant once.
- A final step failure under `StepAsync` parks in `needs_attention`. `TryStepAsync` returns a durable failure to allow compensation. An unexpected orchestration fault uses a separate bounded invocation policy, ending in `failed` on exhaustion. Never charge normal waits, replay or manual pause to the failure budget.
- Expose start, get, wait for typed result, signal and cancel through the application client. A caller abandoning its wait only cancels its own read. Support producer-only definition registration and worker-only handlers. Validate schema, codec and pinned version before invocation. Use explicit run-ID and business-ID addressing to avoid ambiguous strings.
- Inside a step expose a stable external idempotency key derived from application, run, logical step and execution generation. Retries reuse it. A deliberate rerun gets a new effect identity and a warning. Never promise exactly-once external I/O. A lost reply after external success can repeat the body. Supply a context-aware inline overload so inline code can use the same key and the step timeout token.
- Code between steps runs again. Persist any clock, random, configuration or external value used to choose a later branch in a step. A plain C# delegate has no generally recoverable input schema. Show input only for serialized inputs, and require declared result and signal contracts for typed operator interventions. A standalone host can register these contracts without loading handlers. Disable unsupported actions with a safe reason.

### Run attributes

Decision 13, 11 December 2026. The idea comes from both Laravel engines. A run can carry a few short name and value pairs, for example `tenant = acme` or `order = 8841`, and every list of runs can be filtered by them. Without this, an operator can only find a run by its ID, its business ID, or by queue, name, version and state.

```csharp
var run = await workflows.StartAsync(new FulfilOrder(orderId), o => o.Attribute("tenant", "acme"));

// Inside the handler. Replays apply the same values again and write nothing.
wf.SetAttribute("carrier", "dhl");
```

- **Setting them.** At start, as an option. From the handler, through the workflow context. Setting a name again replaces its value. Attributes do not change which branch the handler takes: the handler can set them and cannot read them back.
- **Storing them.** One small record per run and name, with an index on name and value so a filter does not scan runs. On Redis, one bounded index per name and value. They are written once at the end of an activation, in the same store call as the park or the completion, and only when something changed. So they add no round trip.
- **Limits.** A fixed maximum number of attributes per run, and a maximum length for names and values. B0 sets the numbers in spec 06. Going over a limit is a clear error at the call, never a silent cut.
- **Not for secrets.** Anyone with `Workflows.Read` on the run's queue sees them in lists, so they are not hidden behind the payload reveal. The docs say this plainly: tenant names and order numbers, not card numbers or email addresses.
- **Not in metrics.** Attribute names and values never become metric labels, for the same reason run IDs and business IDs do not. Spans and logs may carry them only if spec 18 lists them.
- **Where they show.** Lists, stats and Compare accept attribute filters. The values travel in a request body (`POST workflows:lookup` and its stats and compare forms), never in a URL, the same rule as for business IDs. The CLI takes `--attribute name=value`. The dashboard list has an attribute filter, the run page shows them, and Compare can be narrowed by them.
- **What happens to them later.** They follow a run through `ContinueAsNewAsync`. A fork or an edit-and-rerun copies them to the new run, and the operator can change them in the preview. They are pruned with the run's details.
- **Bulk actions** still act on an explicit list of runs. An attribute filter helps to build that list. It is never the target itself.

B1 adds the contract and limits, B2 to B4 the storage and filter on each store, B5 and B6 the API, CLI and dashboard. [WF44](durable-workflows-test-plan.md#run-attributes) covers it.

### Durable records and invariants

| Record | Identity and essential data | Constraint or read path |
|---|---|---|
| Definition and run | Application, immutable run ID, name, code version, serializer and input version, queue, business ID, state, revision, execution generation, parent/chain, deadline, outcome | Atomic business-key binding per application and workflow name. Index queue/state/created/ID, name/version and deadlines. |
| Activation | Run, generation, activation sequence, backing job, lease and fence, reason, settlement and trace context | At most one eligible or owned activation per run. Claim only supported versions. Preserve old jobs as history. |
| Step and attempt | Run, logical name, optional stable key, occurrence/branch, generation, kind, schema, result/error, effect key, attempt, timestamps and usage | One accepted resolution per logical step generation. Separate immutable attempts, dependencies and superseded history. Unique step IDs for API paths. |
| Wait and inbox | Wait ID, kind, event contract, deadline, state, sequence, message ID, payload, accepted time and consumption link | Indexed due time and per-run FIFO. One message can satisfy at most one wait. Store early messages durably. |
| Child and continuation links | Parent step, child job/run ID, outcome pointer, successor and predecessor | Unique dispatch per step generation. Indexed unfinished links. Protect required rows against retention. |
| Control, history and receipt | Command ID, fingerprint, deadline, actor, prior/new revision, decision time, event sequence, audit reference | Replay the original answer with no duplicate transition, audit or wake. Cursor-page history by stable sequence. |

**Start identity.** A new start records the run, input, business binding, initial activation and receipt atomically. An identical start returns the existing run during the documented deduplication horizon. Changed input, queue, pinned version or policy under that key conflicts. Distinguish transport retries from business uniqueness. Specify binding/tombstone expiry and safe reuse in B0, retain active bindings indefinitely, and return an explicit expired/unknown outcome when proof is gone. Do not guess a new success after history loss.

**Replay.** Load bounded metadata and current results in a consistent revision, with byte-bounded pages where necessary. Check logical identity, kind, contract and recorded order/dependencies before using saved values. Persist decision markers for patches and parallel groups. Match parallel members by key independently of completion order. Never infer a dependency from wall-clock order. A missing, renamed or incompatible recorded operation parks with a stable mismatch code before it can cause a new effect. Arbitrary changes in application code cannot all be detected. Require a new version for incompatible control flow.

**Operation identity.** In B1, define a versioned, domain-separated digest using [Runwick’s canonical encoding](../../src/Runwick/Serialization/Fingerprints.cs). Include operation kind, logical path/key, stable contract and version, canonical declared input, target and semantic options such as requested wait duration. Compare original durations or requested absolute deadlines, never recomputed wake times. Exclude attempt, lease, trace, current time and diagnostics. Keep a separate effect key stable across retries and a separate command ID for transport replay. Captured variables in an inline delegate are opaque. Require an explicit serializable input or versioned marker when a changed value should invalidate reuse. Fail closed on mismatch and expose the differing field category without revealing input.

**Ownership.** Every worker write checks application, run generation, live activation lease and fence plus the relevant step or wait version. Allow different branches to settle independently without overwriting a sibling. Use the existing command envelope, canonical fingerprint, decision time, receipt resolution and unknown-outcome behavior. After uncertainty, resolve or resend the frozen command before doing more work. A stale worker cannot checkpoint, wake, spawn or finish. Store control revisions protect human actions independently of worker fences.

### Recovery rules for the first vertical slice

1. **Start with a single fence.** Bind each activation to the current run generation and sequence. Reuse the backing job’s lease and renewal. Check this binding and lease in the same decision as every checkpoint. Add a second independent lease only if B0 demonstrates a gap and specifies recovery for both.
2. **Commit a path forward.** For a signal, due wake, settled child or retry, atomically create the next activation when eligible or record a uniquely keyed pending action. If the run is paused or already owned, retain the ready fact and recheck it on resume or settlement. A child finish must never depend on the parent remaining in memory. Treat after-commit callbacks as hints.
3. **Reconcile with bounded work.** Scan indexed due times, answered indefinite waits, undelivered child results and orphaned activations in bounded pages. Each repair rechecks generation, current wait/child ID and owner. Atomically consume the pending action with the enqueue. A second scan after success should be empty. Keep timers, signal ingress and operator wake on the same resolver. In drain, retain pending facts without creating work and resume scanning after reopen.
4. **Distinguish a read from a message.** Persist a stable wait ID/ordinal and a separate consumed-through message sequence per declared event stream. For a FIFO stream, a timeout closes only the read. A later message can satisfy the next read. Bind each one-shot wait to its generation. Require explicit correlation for replacement requests and reject late or superseded delivery. A JSON null is still a received value when the declared schema allows it. Pre-wait delivery requires an existing run and registered address. An unknown target never creates a run.
5. **Preserve message identity through continuation.** Keep deduplication proof across a chain for the documented retry horizon. Move buffered stream messages and their original acceptance times once. Close or explicitly reissue one-shot addresses. Resolve the same message ID after a reply loss without delivering it again to a successor.

### State transitions to specify and test

| From / event | Atomic decision | What happens next |
|---|---|---|
| Start or eligible wake | Create one ready activation and consume its wake token | Normal queue admission, rate policy, leases and middleware govern each activation. |
| Ready → running | Begin only under current generation, version, deadline and control state | Invoke a fresh scope. Checkpoint each body before exposing its value. |
| Running → waiting | Save wait, retry due time or child link and close the activation with its permits | After runner exit and settlement release local capacity. No sleeping thread, lease, rate reservation or held permit. |
| Signal, due timer, child finish or manual wake | Recheck the wait token, paused flag and deadline. Resolve only the matching open wait. | Queue once when runnable. Ignore stale timer and child completions. A sleeping run can be woken early. An event wait requires a matching signal or timeout. |
| Running → needs attention | Record failed step, exhausted policy or incompatible history, then settle the activation | Retain all state. Offer only safe actions for this cause. A mismatch requires compatible code or cancellation. |
| Pause / resume | Preserve underlying wait and any ready reason. Revoke new admission, allow an owned body to reach a safe boundary | Show pause requested until settled. Buffer events and due facts. Resume once if ready, otherwise keep waiting. Time continues to pass. |
| Retry / supply result | Validate target failure, revision, generation and result schema. Append intervention history. | Retry only the failed step with a fresh attempt budget, or satisfy it with the supplied value. A void skip records an explicit empty success. Preserve previous attempts. |
| Rerun from step | Require a quiescent run, matching revision and an unambiguous restart point. Advance generation in place and supersede the selected step and downstream work. | Retain earlier results and old history. Preview repeated effects. Reject an ambiguous parallel cut, live child, superseded chain member or active cleanup. |
| Cancel or whole-run deadline | Latch the first accepted abandonment reason, fence future normal effects and notify a running handler cooperatively | Wait for safe settlement or lease recovery. Run optional checkpointed cleanup under a separate bounded policy. Publish cancelled/timed-out outcome and separate cleanup status. |
| Success, permanent failure or continuation | Commit terminal result and activation settlement together. Continuation also creates one successor, moves the business binding and links history. | Wake a parent once. Expose successor on old ID. Follow the chain for logical result waits. No implicit rerun. |

- Store time decides races. A whole-run deadline takes precedence once due, including while paused or awaiting intervention. A signal accepted **before** a wait’s cutoff wins even if processed later. At equality the timeout wins. Consume early messages in durable acceptance order, deduplicate by scoped message ID and reject changed semantic content. Unknown runs reject signals. Define an explicit timed-out outcome for value types and nullable payloads. Late messages never reopen a resolved wait.
- Use a bounded worker background loop for due waits, expired deadlines and unfinished child notifications. Recheck the indexed condition under the write fence. Notifications only shorten polling. Recovery also handles exhausted or cancelled backing jobs, dead workers, expired reservations, failed publication and missing capabilities. A missing handler leaves an indexed, visible backlog. Reinstalling the pinned handler restores progress.
- Support `Task.WhenAll` through bounded step admission. Join all started siblings before parking. Persist completed siblings and pending waits, and resume only eligible branches. Test disjoint DI scopes for concurrent bodies and explain thread-safety for captured services. A parent waiting for a queued job or workflow releases its slot even at concurrency one. Enqueue child and save its link in one decision. Use an indexed durable completion notification or reconciliation if parent wake cannot share the child’s finish. Define linked-child cancellation, independent jobs and late completions explicitly. No automatic reversal of a completed effect.
- `Patched` needs a recorded decision and a reproducible boundary for old runs. Never infer it from a deployment timestamp alone. `ContinueAsNewAsync` creates fresh history with a bounded chain and cycle checks. Route business-ID signals to the current member atomically, transfer pending messages once, and reject signals to a closed member by run ID. Reserve room for cleanup and continuation before the step cap.
- A cleanup hook can re-enter after a crash. Deduplicate the **logical cleanup** and checkpoint its steps. Expose exhausted cleanup for operator remediation without hiding the original reason. A successful result from a late, cancelled worker cannot replace that reason. Before dispatching a compensatable effect, persist its stable identity and enough protected context for application cleanup. A missing checkpoint leaves the external result unknown. Reconcile with the provider using that identity. If reconciliation is impossible, mark cleanup for attention without fabricating success or blindly issuing a second charge or refund.

### Store and integration work

1. Add a versioned workflow store interface beside [StoreProtocol](../../src/Runwick/Protocol/StoreProtocol.cs). Define start, load, begin/resolve step, park/close activation, receive signal, advance due, link/complete child, control, continue, read, sample and prune operations. Specify receipt contents and lock order for each. Keep worker settlement under [CompletionCoordinator](../../src/Runwick/Worker/CompletionCoordinator.cs). Ensure combined claim, claim-ahead, buffered finish, batch, rate deferral and recovery paths cannot bypass workflow guards. Use the safe single path until equivalence is demonstrated.
2. **PostgreSQL** adds a forward migration, uniqueness constraints, due and management indexes, short transactions with the existing gate/lock ranks, bounded competing scans and plan checks. **SQLite** mirrors it with local WAL, serialized short writer transactions, busy handling and restart tests. Neither store holds a library transaction across a network call or a wait.
3. **Redis** uses application-tagged keys, bounded sorted indexes, exact integer revisions and the existing script publication and recovery protocol. Include guarded reads, intent limits, interrupted projection and pending-operation recovery. Reuse [RxRunner](../../src/Runwick.Redis/Store/RxRunner.cs). Refuse unsupported limits before writes. Cover the supported persistence and authority profiles from [spec 22](../spec/22-redis.md), including their different loss guarantees.
4. **Same-database steps** require a dedicated staged checkpoint API for PostgreSQL and SQLite. Today’s staged job completion closes a job. Commit a fenced checkpoint and the user’s database effects together, preserve rollback on stale ownership, and resolve ambiguous commit before continuing. Only effects enlisted in that very transaction qualify. Redis and calls to outside systems remain at-least-once.
5. **Starts from other systems** use existing staged dispatch and outbox semantics. Persist a versioned start intent with the business write and deduplicate delivery at the destination. Schedule materialization derives one start identity per occurrence, including misfire and manual trigger policies. Distinguish a staged request, confirmed start and unknown delivery. Do not let a generic job dispatch create a forged activation.
6. **Retention** keeps active, paused, attention, cleanup and referenced child/chain data intact. Retain proof for deduplication and pending outbox replay. Expire terminal details in bounded, resumable batches, preserve audit separately, expose detail expiry and reclaim indexes and large values. Test pruning concurrently with rerun and resolve. Store counters and projections must reconcile after a crash.

## Management API and CLI

Build one authorization and command path in core. Extend `IManagementSession`, [MeteredManagementSession](../../src/Runwick/Management/MeteredManagementSession.cs), the management store protocols and each driver. Use [ManagementEndpoints](../../src/Runwick.AspNetCore/ManagementEndpoints.cs) for HTTP. Dashboard pages call the session with the authenticated caller. CLI commands use HTTP. All three must work when the management host has no worker or scheduler.

### Rerun preview and signal targeting

**Rerun.** Add a bounded, read-only preview under the same session and authorization rules. Return the current revision, source generation, restart step, inherited prefix, invalidated steps, impacted child links, one-shot waits requiring fresh input, uncertain effects and blockers. For long histories return counts plus cursor-paged details. Bind the preview to the authorized scope and revision. On submit recompute eligibility under the store fence. Reject a stale or ambiguous cut before mutation. Retain one current generation and an immutable parent-generation/restart-step link. Resolve inherited results to their original source generation across repeated reruns. Give newly executed steps fresh effect identities. Never replay consumed one-shot events from an invalidated suffix. Require a fresh correlated delivery. A retry of the same failed step keeps its original effect identity.

**Example.** A run charged an order, received approval, then failed shipping. Retrying shipping reuses its effect key. Rerunning from shipping keeps the charge and approval and creates a new shipping key. Rerunning from approval retains only the charge and waits for fresh authorization. If a shipment might already exist, block rerun until its outcome is reconciled. Show this distinction in the dashboard, CLI and HTTP responses.

**Signals.** A declared, unambiguous one-shot address accepts early delivery by run ID and event name. For repeatable requests use a fresh opaque correlation ID, established before the external request and reused on ordinary re-entry. Correlation identifies the intended wait and grants no authority. Validate the target on delivery. Reject ambiguous, stale or closed addresses. Bind message deduplication to application, workflow chain, event contract and message ID, and include the target and payload in the compared intent. Rerun the request and its wait together when a fresh response is needed. Never redirect an old response to the latest wait by name.

### Additional control rules

- **Fork** creates an independent run from an eligible historical checkpoint, with the original input and pinned version. Preview which completed results it inherits and which effects may repeat. Keep an immutable source run, generation and step reference. Protect required history from pruning. Never copy live leases, child ownership, pending messages, usable approvals or compensation rights over inherited effects. Require fresh authorization where needed. Refuse unsafe or expired checkpoints.
- **Edit and rerun** validates a complete replacement input and starts from the beginning. Preserve a link to the source. Reuse no prior results. Both new-run commands require a fresh run ID and independent business binding. Reject a conflicting binding. A duplicate submission returns the same created run. Check source access and destination start permissions separately. Prefilling the editor requires an audited payload reveal.
- **Compensate** lists only developer-registered undo operations for eligible effects. Preview targets and order, require a reason and confirmation, then let a worker execute checkpointed undo steps. Coordinate with automatic cleanup using a shared per-effect undo identity. Reconcile unknown outcomes before proceeding. Preserve the original outcome, progress, failure and safe retry path. Operators cannot submit executable code.
- **Bulk operations** start with pause, resume, cancel and retry. Preview an explicit bounded list of targets and their revisions. Require the bulk grant plus each action grant. Revalidate and record a distinct command, receipt, audit and result per applied item. Return ordered item outcomes, including conflicts and permission failures, without exposing hidden runs. Retry unresolved items using their original IDs. A filter changing during execution cannot add targets.

Extend the dashboard with a historical checkpoint selector, fork and rerun impact previews, a protected input editor, compensation progress and a bulk selection summary with per-item outcomes. Show new run links only when authorized. Use fixed operation names in management telemetry and count individual decisions separately from batch requests. Exclude input diffs, selected IDs and reasons from metrics.

### Proposed routes

Paths are relative to `{prefix}/v1`. Permissions below are suffixes of **Workflows.** and are scoped to application and queue. Add them to validation and permission catalogs. Default to explicit grants while the role mapping is reviewed. Existing job permissions must never grant workflow controls or disclosure through a backing job.

| Request | Permission | Input, response and rule |
|---|---|---|
| `GET workflowtypes` | Read | Registered and stored names, pinned versions, supported actions, queue, safe limits, active counts and missing handlers. No CLR construction from client input. |
| `GET workflows`, `GET workflows/stats` | Read | Filter by queue, name, version, state, wait kind, time and attention code. Return bounded summaries or indexed counts and age by state/version, with observation time. |
| `GET workflows/compare` | Read | Select workflow, queue, two time windows or pinned versions and matching filters. Return denominators, coverage, distributions, deltas and scoped drill-downs. |
| `GET workflows/{id}/analysis` | Read | Return generation-specific timing breakdown, ranked delays, evidence links, data gaps and an optional historical baseline. |
| `GET workflows/{id}` | Read | Run, generation, revision, status, pending command, current steps, wait/deadline, elapsed and active time, safe lineage, cleanup and allowed actions. |
| `GET workflows/{id}/steps`, `…/steps/{stepId}`, `…/history` | Read | Page steps, dependencies, superseded generations, attempts, resources and transition history. Keep opaque IDs stable. No raw inputs, results or exception messages. |
| `POST workflows:start` | Start | Registered name, version, JSON input, optional business ID, allowed policy overrides and command ID. Return run ID, revision and created/reused disposition. Authorize the resolved queue. |
| `POST workflows/{id}/signal` | Signal | Declared event, message ID, typed JSON and correlation ID when required by the address. Return accepted, buffered or duplicate status. Support the same command by scoped business ID at `POST workflows:signal`. |
| `POST workflows/{id}/wake` | Wake | Require the selected open sleep ID. Reject a stale wait or wrong kind. |
| `POST workflows/{id}/pause`, `…/resume`, `…/cancel` | Pause, Resume, Cancel respectively | Return committed status or pending cooperative request. Do not claim the body stopped. |
| `POST workflows/{id}/steps/{stepId}/retry`, `…/supply-result` | Retry, SupplyResult respectively | Require the current intervention and validate the registered type, size and nullability. Require a reason for an override. |
| `GET workflows/{id}/steps/{stepId}/rerun-preview` | Read and Rerun | Return the bounded impact and blockers for this step and generation. Omit all foreign details. |
| `POST workflows/{id}/steps/{stepId}/rerun` | Rerun | Require the revision-bound preview, explicit acknowledgment, matching generation and reason. Revalidate on submission. |
| `POST workflows/{id}/steps/{stepId}/fork` | Fork and destination Start | Require source generation, checkpoint, preview and new binding. Return the independent run ID. |
| `POST workflows/{id}/edit-and-rerun` | EditAndRerun and destination Start | Validate replacement JSON and preview. Return the new run ID. |
| `POST workflows/{id}/compensate` | Compensate | Accept only a previewed registered action and effect scope. Return progress reference. |
| `POST workflows:bulk` | Bulk and item action | Submit explicit items with individual command IDs, expected revisions and generations. |
| `POST workflows:preview` | Same scope and grants as the proposed action | Read-only impact check for fork, edit and rerun, compensation or bulk. Bind confirmation to intent, revision and caller. Never return protected values. |
| `POST workflows/{id}/payload:reveal`, `…/error:reveal` | ReadPayload, ReadError respectively | Select run, step, event or attempt in the body. Check ownership, scope and expiry. Audit each successful disclosure before returning bytes. |

**Command example.** From run detail at revision 17, generation 2, retry a failed step. Send the same body and ID after a dropped reply. After an actual conflict fetch fresh data and ask the operator to decide again.

```http
POST /runwick/api/v1/workflows/4b8d5f30-62ac-44cb-b603-8a5822724402/steps/4c331dbf-aed0-4116-b92c-c6970275d884/retry
Content-Type: application/json

{"commandId":"289d895f-9312-4077-a442-320a9662d4af","expectedRevision":17,"expectedGeneration":2,"reason":"Warehouse inventory corrected"}
```

Authentication and the browser antiforgery header are omitted from this illustration. A successful response includes the decision, run ID, new revision, generation, resulting or pending state, and replay indication. A repeated command can describe an older decision. Refresh for current state.

- Bind controls to a command ID, target, expected revision and generation, plus the specific wait/step where applicable. Start uses uniqueness and signal ingress uses a message ID without forcing a producer to read a revision first. Operator signals targeting a displayed wait must carry its identity and revision. Preserve the original `NotAfter` and intent on receipt replay. Reauthorize before replay. Commit each applied administrative effect, receipt, history and audit together. Do not duplicate the audit after reply loss.
- Validate an explicit allowlist of registered contracts, JSON shape, byte limits and policy overrides. Keep the existing body guard, including streamed requests. Specify route exceptions only for approved sizes. Use the current cookie/Basic antiforgery rules, non-browser machine group, no-store responses, per-actor limits, bounded concurrency and timeouts. Never put raw business IDs, keys, reasons or input JSON in URLs. Use `POST workflows:lookup` with Read permission and a scoped name/business-ID body. Classify lookup as a read for rate limits and preserve browser antiforgery.
- Read is required to view an existing run and act on it. A visible run without the action grant returns 403. Hidden or foreign targets return 404. Filter before counting, paging and joining across queues. Recheck grants for linked jobs, child runs, schedules, audit and workers. Prevent generic job controls, payload reveal, event feeds, bulk actions and dispatch from bypassing workflow rules. Keep internal activations distinguishable in job totals. Do not count a resume as a new workflow.
- Adopt [spec 16](../spec/16-management.md) cursor protection, query budgets and errors. Bind keyset cursors to scope, filters, sort and generation where relevant. Clamp pages to 200. A budget miss returns 503 without partial counts. Cover invalid input/CSRF 400, authentication 401, stale action or changed intent 409, expired detail 410, size 413, media 415, throttling 429 and unavailable/unknown 503 with a stable machine code and safe retry guidance.
- Extend `runwick workflows` with types, list, stats, get, history, steps, compare, analyze, start, signal, wake, retry, supply-result, rerun-preview, rerun, preview, fork, edit-and-rerun, compensate, bulk, pause, resume, cancel and explicit reveal. Support stdin or files for sensitive input, expected revision/generation flags, command ID reuse, deliberate destructive confirmation, existing exit codes, JSON, `--agent describe` and context handling. Avoid secrets in argv and default output. Include help examples and CLI-to-API parity tests.

## Dashboard

Extend the named Inertia mount, server pages, [client](../../src/Runwick.Dashboard/ClientApp) and embedded distribution. Workflows is its own navigation item. Preserve the existing Runs and Jobs pages, browser history, mount prefix and multi-mount isolation.

| View | Operator question | Required behavior |
|---|---|---|
| Workflows | What is stuck and who can fix it? | State and age summaries, needs-attention shortcut, waiting and overdue filters, queue/name/version, authorized lookup, keyset paging, last read time and start action. Distinguish expected long sleeps from overdue wakes. |
| Definition | Can version 1 be retired? | Counts of live, paused, waiting, attention and cleanup runs per version, capable workers, oldest age and drill-down. Warn when a pinned version has no worker. Never offer code editing. |
| Run overview | What happened and what comes next? | Identity, version, state, control requests, wait reason, due/deadline, elapsed/active/wait duration, attempts, generation selector, parent/child and successor links, scoped audit and trace correlation. |
| Compare | What changed since the last release? | Compare two periods or versions side by side, align stable steps, mark missing or changed contracts and link to authorized evidence. Preserve filters on drill-down. |
| Bottlenecks | What held up this run? | Rank contributing delays, explain the calculation and highlight the selected path in both graph and waterfall. Show intentional waits separately. |
| Waterfall and graph | Which step delayed the run? | Render durable timestamps, attempts, backoff, hollow waits and grouped keyed fan-out. Show observed dependencies only. Before execution, explain that steps appear as the handler runs. Keep comparisons separate from the current graph. Supply a keyboard-accessible table and load large histories in pages. |
| Step detail | Is retry safe? | Error code, attempt sequence, retry policy, next due time, process usage and overlap, result size, prior generations, protected reveal and permitted recovery actions. Show missing or expired data explicitly. |

**Waiting for events.** Show the event contract, wait mode, deadline, expected members and received/missing counts in the run view. Allow an authorized operator to send a schema-validated signal to a specific open member when the application permits management delivery. Bind it to the displayed wait ID and revision. Record the authenticated actor independently of the payload. No approval-specific UI or inference from payload fields. Keep manual wake limited to sleeps.

**Timeline.** Combine state changes, attempts, wake decisions and interventions by durable sequence. Group fan-out by parent and show source generation for inherited answers. Distinguish waiting for input, input received but paused, wake pending, queued for capacity, missing worker capability and execution started. Show a safe last-progress timestamp separately from lease renewal. Derive each displayed action from current authorized state and recheck it on the server.

**Operator flow.** Select a run, inspect the failing attempt, choose an allowed action, review the effect and affected history, supply a reason or typed result where required, submit once, then refresh the authoritative revision. On an unknown outcome keep the command ID for resolution. On 409 retain the explanation and reload the preview. Show cancel requested, paused, cleanup pending and terminal results distinctly. Confirm rerun with a warning about repeated external effects.

Poll only visible pages with bounded backoff, preserve focus, filters and scroll, and indicate staleness, denial, timeout, empty and offline states. Keep secrets out of initial HTML, Inertia props, history, poll responses, clipboard defaults and persisted browser state. Reveal in a separate ephemeral view, clear on close/navigation and warn that previously disclosed data cannot be recalled. Test keyboard, screen-reader names, narrow widths, long labels, large fan-outs and color-independent status. Rebuild and commit `dist/**` and the source hash. Verify a packaged host with no Node runtime.

### Inertia.Net 1.13.5 upgrade (D0)

The dashboard runs on Inertia.Net 1.10.4 today. 1.13.5 is not published yet, so the list below comes from the 1.11.0 to 1.13.4 changelog. **The first task of D0 is to read the 1.13.5 entry and add anything new to this list.**

D0 is a version upgrade only. It adds no feature to the dashboard, so that a problem found later is either the upgrade or a workflow page, never a mix of both.

**What to change**

- `Directory.Packages.props`: `Inertia.Net` 1.10.4 to 1.13.5 (this covers the dashboard, the sample host and the dashboard tests), and the comment above it. `docs/Runwick.Docs/Runwick.Docs.csproj` pins its own 1.10.4 and moves too. Regenerate the lock files.
- Client libraries: `@inertiajs/core` and `@inertiajs/react` are at 3.9.1 in `src/Runwick.Dashboard/ClientApp` and the docs site. Move them to the version the 1.13.5 templates use (3.11.0 as of 1.13.4). Rebuild `dist/**` and the source hash and commit them.
- Spec 21 and the dashboard docs page: name the new version.

**Behavior changes in the adapter to check against our code** (all from 1.12.1, the security release)

| Change in Inertia.Net | Where it could touch the dashboard | Expected result |
|---|---|---|
| The state cookie has a new protection purpose and expires after one day. Cookies written by the old version are dropped once. | Each mount has its own `.Inertia.State.runwick-{id}` cookie. It carries the notice shown after a control. | A notice that was pending at the moment of the upgrade is lost once. Nothing else. Confirm with a test that upgrades between two requests. |
| `Inertia.Location(url)` refuses anything that is not relative or http(s). | The mount writes its own `X-Inertia-Location` header (`DashboardMount.cs`) and already allows only local paths. | No change. Confirm the sign-in redirect and the 409 asset-version reload still work. |
| Partial-reload header lists longer than 256 names are ignored. | Polls and partial reloads name a handful of props. | No change. |
| `PaginationOptions.MaxPage` defaults to 10,000. | The dashboard pages by cursor and does not use the adapter's pagination. | No change. Confirm by search that nothing calls it. |
| Server rendering gained two embedded engines and a stricter Node start-up check. | The mount is client-rendered only and says so explicitly. | No change. |

**What we get without doing anything:** faster prop writing and cheaper partial reloads (unrequested lazy props are skipped before they load), and less start-up work.

**Options we do not turn on in D0:** `RememberWrittenCookies`, `CompactHtmlPageJson`, the local cache and live props. Each could help, and each is a separate change with its own measurement. Live props are a P4 candidate (Decision 11).

**Done when**

- `tests/Runwick.Dashboard.Tests` and the browser runs in `ClientApp/e2e` pass against the sample host on PostgreSQL, SQLite and Redis.
- Two mounts in one host still keep separate cookies, assets and versions. A host that also uses Inertia.Net for its own pages still works (the sample host does this).
- A packaged host with no Node installed serves the dashboard.
- The docs site builds and its pages are regenerated.

**If 1.13.5 is not published when B5 finishes:** stop and ask. B6 does not start on 1.10.4.

**Release:** D0 is not published on its own. It ships inside v0.4.0 (Decision 9).

### Workflows on the existing pages

Part of B6. A workflow runs as a series of ordinary jobs (one per activation) and can start other jobs, so workflows already show up on today's pages whether we plan for it or not. This table says what each page must do about it.

| Page | What changes |
|---|---|
| Navigation | A new **Workflows** item with its own sub-pages (list, definitions, compare). It appears only for a caller with `Workflows.Read`. |
| Overview | New tiles: runs in progress, waiting, needing attention, and wakes that are overdue. A chart of workflow outcomes over time. The needs-attention tile links to the filtered list. |
| Runs and Run | An activation is a job, so it appears here. It is labelled as a workflow activation and links to its workflow run. A job started by `RunJobAsync` links to the step that started it. A filter shows or hides activations, and the totals count them separately. Cancel, retry, rerun and payload reveal are **switched off** on an activation and point to the workflow controls instead, so that job permissions can never be used to get around workflow permissions. |
| Jobs (job types) | The internal activation job type is listed apart from user job types. Dispatch, retry-failed and cancel-pending are not offered for it. |
| Queues and Queue | Each queue shows how many workflow runs are parked on it. A parked run holds no slot and is not backlog. Pausing a queue says what it does to workflows: parked runs stay parked, and signals and due timers are kept until the queue resumes. |
| Workers and Worker | Each worker lists the workflow names and versions it can run. A warning shows when live runs are pinned to a version that no worker can run. |
| Pools and Scaling | No new controls. Check that parked runs are not counted as waiting work, so the autoscaler does not add workers for runs that are asleep. |
| Schedules and Schedule | A schedule that starts a workflow shows the workflow name and links to the runs it started. |
| Audit | Workflow commands and reveals appear, with a filter. A caller without `Workflows.Read` does not see them. |
| Retention | The policy for workflow history: how long finished runs keep their details, and a statement that active runs are never pruned. |
| Store | The size of the workflow tables or keys, and the new schema revision. |
| Settings | The caller's workflow permissions are listed with the others. |
| Notification bell | New entries: a run needs attention, a cleanup ran out of retries. |
| Status pages (403, 404, 503) | A denied workflow action names the missing workflow permission, as job pages do today. |

The look follows the current dashboard: the same components, charts and collapsible navigation. The waterfall builds on the step timeline the Run page already has. Polling stays as it is, with the same interval choices.

## Telemetry and operations

Three sources answer different questions. Durable transitions explain a run and supply the dashboard. Audit attributes a management action. Process telemetry helps diagnose behavior and can lose samples on a crash. Hosted accounting, if added, must use committed records.

### Stored observations

Record store decision timestamps for creation, eligibility, attempt begin/end, waits, due time, retries, settlement and terminal state. Measure active body duration with a monotonic clock. Display wall elapsed, time blocked, queue delay and execution separately. Use interval unions for overlapping branches where a wall-time total is shown. Do not add parallel durations and label the sum elapsed. Include encoded result bytes, resolution source (body, replay or operator as applicable), safe code and optional trace link.

Respect `RecordResourceUsage`. Measure CPU, managed allocation delta and sampled working set during actual step attempts. Separate sibling overlap from overlapping worker attempts. Reuse shared sampling without double-registering a nested step as a worker attempt. Label all values as process-wide, mark missing values unavailable, and never sum them as exclusive step cost. A cache hit has no new body window.

### Historical comparisons and bottlenecks

The following calculation rules are proposed defaults for B0. Serve the same analysis from the management session, dashboard, HTTP API and CLI. Persist the facts needed for analysis without depending on span sampling, a running collector or a metrics backend.

**Comparisons.** Compare the same workflow under the same authorized queue, outcome and start-kind filters. Use half-open UTC windows and show observation time, retained coverage, filters, sample counts and exclusions. Separate live runs from terminal durations. Count a generation once, distinguish retries from reruns, and exclude inherited or replayed bodies from fresh attempt costs. Show completion and failure counts, retry frequency, p50/p95 elapsed, active and waiting time, and absolute and percentage changes. Show an unavailable percentage for a zero baseline. Define minimum samples and a common percentile calculation in B0. Suppress unsupported conclusions when samples are sparse or retention differs. Never average precomputed percentiles.

Align steps by stable logical path and compatible contract. Group repeated keys without exposing their values. Mark new, removed and incompatible steps explicitly. Highlight queue, workload or fan-out differences that could explain a change. A version comparison alone cannot establish causation. Use indexed, bounded reads with the management query budget. Filter before aggregation and protect drill-downs with the same grants. Surface expired details and budget failures explicitly.

**Automatic analysis.** Reconstruct the observed dependency graph for one generation from durable edges and timestamps. Follow the chain that determined completion through each join. Rank delays on that path by their contribution to elapsed time. Separate execution, queue delay, retry backoff, child blocking and overdue wake time from intended sleeps and event waits. Count overlapping intervals once. Use a child’s observed critical path or its parent’s blocked interval, never both. Present ties, gaps and the affected step or attempt. Treat active runs as provisional. If edges or timings are incomplete, show supported observations and withhold unsupported rankings. Never infer causality from process-wide resource measurements.

**Example.** Two children start together and finish after 2 s and 8 s. A dependent step takes 1 s. With no other delay, the run takes 9 s. The 8 s child determines the join. If 6 s of that child’s time was queue delay, show 6 s queued and 2 s executing. Selecting the finding opens those intervals. An intentional overnight wait is visible separately and cannot by itself trigger a performance warning.

### Proposed instrumentation contract

Use the existing `Runwick` source and meter, [Telemetry.Instruments()](../../src/Runwick/Telemetry/Telemetry.cs), [instrumentation views](../../src/Runwick.OpenTelemetry/RunwickInstrumentation.cs), fixed log IDs and [collector](../../src/Runwick/Telemetry/ApplicationMetricsCollector.cs). Freeze exact names, units, dimensions, buckets and event IDs in spec 18 at B0. The table uses the prefix `runwick.workflow.`.

| Instrument suffix | Kind and unit | Record when | Allowed dimensions in addition to bounded workflow name |
|---|---|---|---|
| `started`, `ended` | Counters, runs | Fresh committed creation or terminal transition per run generation. Track continuations and reruns distinctly. | queue, start kind or terminal outcome |
| `resumed`, `parked` | Counters, transitions | Confirmed activation reason or committed suspension | bounded reason |
| `step.attempts`, `step.resolutions` | Counters, attempts or steps | Authorized body attempt versus saved resolution, including supplied results | registered step name, kind, bounded outcome/source |
| `step.duration`, `step.result.size` | Histograms, s and By | Actual body finishes or result first persists | registered step name, kind, bounded outcome |
| `duration`, `wait.duration`, `wake.delay` | Histograms, s | Terminal elapsed, resolved wait, and eligible-to-ready lag respectively | outcome or wait kind |
| `signals`, `interventions`, `settlement` | Counters, decisions | Accepted/buffered/duplicate/rejected signal, operator decision or confirmed/lost/unresolved settlement | bounded operation and result |
| `recovery.decisions`, `replay.mismatches` | Counters, decisions | Pending work repaired, stale wake suppressed, or replay rejected | bounded cause and result |
| `history.read.size`, `history.read.duration` | Histograms, By and s | A bounded resume or management page finishes | reader kind and result |
| `runs`, `oldest.age`, `overdue` | Observable gauges, runs or s | Indexed global snapshot of current states, oldest attention and overdue eligible waits | queue, bounded state or reason, collector |

- Count fresh durable transitions once on confirmed observation. Replaying a receipt or loading a result never creates a new completion. Attempt work and settlement outcomes are distinct. Count duplicate signal submissions only as such. Never use process counters as a reconciliation ledger.
- Map unregistered names to `_other`. Cap the set before allocation and use existing overflow accounting. Never tag metrics with run, key, business ID, actor, message, free-text error, version strings from callers or arbitrary event names. Use fixed reason families. Keep recovery lag separate from queue delay. Measure wait duration once per group with bounded kinds for single, any, all, FIFO and sleep. A partial match counts as a delivery only. Keep event names, membership lists and correlation IDs out of metric labels. Record wait for any in-flight byte budget separately from store latency. Never label a renewed lease as business progress. Expose version breakdown via bounded management reads.
- Create short start, activation, step-attempt, checkpoint, signal and wake spans under existing producer, consumer or management boundaries. Link a resumed attempt to the stored validated context, preserving the per-attempt root and link limit. Carry no baggage. Keep opaque IDs on approved spans and logs only. No span stays open during a durable wait. Use structured, rate-limited logs for mismatch, stalled wake, lost authority, cleanup exhaustion, rejected controls and recovery. Exclude payloads, result bytes, raw keys, reasons and exception text by default.
- Emit outside storage locks and lease-critical sections. Listener errors never alter a decision. Observable callbacks read in-memory snapshots only. Apply the one-second sampling budget, suppress stale measurements after three periods and aggregate duplicate collectors with `max` by logical dimensions. Surface collector age and distinguish missing data from zero.
- Add [Grafana](../../ops/grafana/runwick-overview.json) panels for starts/outcomes, parked states, attention age, retry pressure, wake delay and unsupported versions. Add [Prometheus](../../ops/prometheus/runwick-alerts.yml) rules and runbooks for sustained overdue work, growing attention, failed cleanup, absent capable workers and stale collectors. Include metrics for any rule input that is absent today. Test quiet queues and intentionally long sleeps against false alarms. Preserve role-specific liveness/readiness. An ordinary wait is healthy.

## Base handoff

At B8, write `docs/reports/workflows-base.md` and record the **single base commit** containing the integrated implementation and report in the handoff or associated review. Include contributor/model per task, specs and contract versions, migration identifiers, environment, test IDs and artifacts, exclusions with reasons, measurements, residual risks and reproduction commands. No customer data or credentials in evidence.

- [ ] B0–B8 complete. All base features above are implemented and covered, including each operator action, store, packaged client and telemetry path.
- [ ] Required WF01–44 cases pass with a separate conformance verdict for PostgreSQL, SQLite and Redis. No unexplained skip, flaky pass, unresolved data loss, privilege bypass, stuck run, double resolution, leaked permit or broken ordinary-job path.
- [ ] Attach WF22 measurements for every store, including ordinary-job regressions, live admission, step throughput, wake latency, replay cost and dashboard overhead. Record the B0 budgets and any reference-host checks pending P2.
- [ ] Pass WF43 on all three stores from the open-source packages with no Runwick Cloud credentials or connectivity.
- [ ] Demonstrate all eleven observability features, including comparisons and automatic analysis with exporters disabled, then independently verify OpenTelemetry export.
- [ ] Review migration and recovery rehearsal, cold package install, dashboards/alerts, operational guide, measured limits and comparison with the job-only baseline. Record any environmental qualification still due separately.
- [ ] Freeze the commit and transfer the report and backlog to Sol. A prototype, an individual merged milestone or a failing build cannot stand in for this boundary. Handoff authorizes post-base work. Release still requires P0–P3.

## After the base

| Order | Exclusive owner | Deliverable and exit |
|---|---|---|
| **P0 · independent review** | **GPT Sol 6.2 high** | Review the fixed B8 diff against each invariant and threat scenario. Reproduce the first proof, lost-reply, cross-queue, upgrade and cancellation races independently. Record severity, evidence and release blockers. |
| **P1 · fixes and regression tests** | **GPT Sol 6.2 high** for data, leases, permissions, replay and contracts. **GPT Sol 6.2 medium** for contained issues. | Reproduce each defect with a failing case, fix it, rerun the affected matrix and adjacent ordinary-job cases. Preserve the original failures and fixed commit IDs. High reviews any changed guarantee. |
| **P2 · improvements and qualification** | **GPT Sol 6.2 medium** for usability, automation and docs. **GPT Sol 6.2 high** for performance, resilience and qualification. | Prioritize measured bottlenecks, operator drill friction and audit findings. Run the extended soak, supported-host matrix and reference benchmarks in the test plan. Repeat affected tests after every change. |
| **P3 · release** | **GPT Sol 6.2 high** with **GPT Sol 6.2 medium** preparing evidence | Require all three provider verdicts and confirmed WF22 budgets on the same release candidate, compatibility and runbook review, packaged install, staged activation and rollback rehearsal. Publish a go/no-go report listing remaining limitations. No automatic publish from this plan. |
| **P4 · additional work** | **GPT Sol 6.2 medium or high** according to risk | Qualified extensions only. Candidates include a declarative C# builder using the same execution engine, an explicit signal-with-start command, resumable progress inside long-running steps, live dashboard updates through Inertia.Net live props in place of polling, hosted forwarding of versioned commands, authenticated webhook ingress, and metering from durable step resolutions. Scope Cloud product and billing changes separately against the [Cloud plan](runwick-cloud-infra-plan.md). |

### Deployment drill

Follow [spec 23](../spec/23-upgrades.md). Close new starts and creation paths, drain owned work, preserve parked runs, enter maintenance, stop old binaries, take a consistent backup, migrate, verify schema/profile and handlers, then reopen on compatible binaries. Prove drain allows existing settlement without admitting new work and maintenance prevents mutations. Enable new workflow starts first for a canary application/queue. Monitor age, lag, duplicate decisions, unsupported versions, lease margin and ordinary-job latency. Pause new starts on regression while preserving a path for existing runs to finish. For schema rollback, stop writers and follow the pre-migration restore and history-discontinuity procedure. Reconcile external effects, signals and outbox receipts before allowing retries. A feature switch cannot make an old binary compatible with a new schema.
