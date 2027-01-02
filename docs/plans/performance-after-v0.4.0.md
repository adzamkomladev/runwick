# Runwick performance plan after v0.4.0

Proposed engineering sequence · 23 December 2026 · [Release handoff](../reports/workflows-after-v0.4.0.md) · [Queue evidence](../reports/queue-stage7.md) · [Workflow budgets](durable-workflows-test-plan.md#workload-budgets)

**Start with the cost of completing one workflow and the ability to keep accepting ordinary jobs while workflows run.** Measure both at the shipped producer limit. In parallel, investigate SQLite writer stalls and profile PostgreSQL bulk enqueue. Keep existing delivery guarantees, storage durability and worker defaults throughout the first round.

Success means more **confirmed work per second at a sustainable offered rate**, with bounded queue age, tail latency, memory and recovery time. Report how quickly a preloaded queue drains separately. A job that finishes quickly after other callers were refused tells us little about the service those callers received.

## What we know

The baseline for new comparisons is `v0.4.0` (`ddf9d55c`). The planning checkout `f788acb6` differs only in documentation and evidence. The following two datasets predate the release and used different machines and harnesses.

### Ordinary jobs

[Stage 7 final runs](../reports/queue-stage7.md#phase-5-final-qualification), v0.3.0 candidate, 1 KiB no-op jobs, jobs/s. Each cell gives Runwick / competitor on the same runner. The last column comes from **separate** 30-minute shared-host runs with two worker kills and 50 ms jobs.

| Store | Add, one caller | Add, 16 callers | Native bulk | Drain, 16 slots | Refusals at 500/s |
|---|---:|---:|---:|---:|---:|
| [PostgreSQL](../reports/evidence/stage7/final/samehost-postgres-noautoprep.md) | 788 / 2,257 | 2,252 / 8,741 | 7,956 / 52,144 | 1,889 / 8,479 | [0.38%](../reports/evidence/stage7/final/long/steady-postgres-500/postgres-500.summary.json) |
| [Redis](../reports/evidence/stage7/final/samehost-redis.json) | 1,297 / 3,292 | 4,805 / 20,023 | 8,601 / 17,363 | 2,622 / 9,225 | [1.65%](../reports/evidence/stage7/final/long/steady-redis-500/redis-500.summary.json) |
| [SQLite](../reports/evidence/stage7/final/samehost-sqlite.json) | 855 / 2,395 | 2,405 / 2,651 | 4,730 / — | 2,393 / 1,472 | [27.3%](../reports/evidence/stage7/final/long/steady-sqlite-500/sqlite-500.summary.json) |

PostgreSQL compares with River. Redis compares with BullMQ except at 16 callers, where Wolverine led. SQLite compares WAL/FULL with Wolverine WAL/NORMAL. BullMQ trims completed history and native bulk sizes differ. Also run matched 100-item chunks. Treat 90% of the same-run leader as a stretch target where behind, with a 5% regression limit where ahead. Never use another host's absolute rate as a merge gate. [Comparison methodology](../../eng/bench-compare/ci/README.md)

### Workflows

[WF22 B](../reports/workflows-base.md#12-wf22-performance), `63a98ca7`, shared machine, 16 slots, three rounds. Each workflow column is the median of within-round ratios to ordinary jobs/s. For longer runs the numerator is **newly committed steps/s**. Replaying a step earns no credit.

| Store | Jobs/s | One-step runs/s | One step / job | 10 steps / job | 100 steps / job |
|---|---:|---:|---:|---:|---:|
| [PostgreSQL](../reports/evidence/wf22/postgres-b/summary.md) | 610.7 | 31.9 | 5.5% | 18.8% | 24.2% |
| [Redis](../reports/evidence/wf22/redis-b/summary.md) | 580.7 | 52.8 | 9.1% | 34.9% | 47.9% |
| [SQLite](../reports/evidence/wf22/sqlite-b/summary.md) | 697.5 | 136.1 | 19.5% | 81.7% | 124.9% |
| Proposed WF22 target | — | — | ≥75% | ≥100% | ≥100% |

With the old job rate held constant, the one-step target would require about **13.6× on PostgreSQL, 8.2× on Redis and 3.8× on SQLite**. These figures size the historical gap. Recompute them at the shipped settings before estimating the work. Even doubling throughput on all three old profiles would leave each below target.

PostgreSQL recorded 5.109 transactions per one-step run versus 0.178 per job. Redis recorded 113.074 commands versus 13.729, including operations inside Lua. These counters suggest substantial fixed work at activation and completion. PostgreSQL and Redis also miss the 100-step target, so reducing the cost of each checkpoint matters independently. The [later investigation](../reports/workflows-post-base.md#wf22-measurement-integrity) found inadequate ordinary-job controls and inconsistent snapshots in older live tests. Keep those failures recorded. They establish neither a current capacity limit nor confirmed data loss.

### What changed our first experiment

The [ordinary benchmark](../../tests/Runwick.Workloads/BenchMode.cs) normally sets producer concurrency to `max(2, callers)`. At 64 callers this can bypass PostgreSQL grouping, which starts when slots fill. [WF22 B](../../tests/Runwick.Workloads/Stage2Mode.cs) defaults to **two** producer calls. The [public default](../../src/Runwick/Registration/PublicConfiguration.cs) is **eight**. This affects the drain even after seeding. [PostgreSQL workflow transactions](../../src/Runwick.Postgres/Store/PgWorkflowStore.cs) acquire a producer permit, and [Redis workflow reads](../../src/Runwick.Redis/Store/RedisWorkflowStore.cs) use the [producer lane](../../src/Runwick.Redis/Store/RxClient.cs).

A [new smoke check](../reports/evidence/wf22-b-smoke-f788acb6.csv) on `f788acb6` exercised both limits. All 24 arms reconciled 3,798 job or workflow completions and 5,400 fresh steps, with zero observed authority losses. PostgreSQL one-step throughput was 23.9 then 53.3 runs/s, Redis 42.6 then 68.0 and SQLite 96.1 then 55.5. **No speedup verdict.** Each profile ran once in fixed order per store. Load ranged from 5.70 to 18.10 on eight cores. Each arm had only 300 jobs or 300 steps, including worker startup. PostgreSQL also changes its work pool size with the permit limit. Reproduce the comparison below before attributing any difference.

## Execution order

| Order | Work to land independently | Exit condition |
|---|---|---|
| 1 · measurement | Make both harnesses record and validate effective settings. Freeze a control scorecard per store. | Equivalent runs agree within the decision margin. All counts reconcile. |
| 2 · reliability, proposed v0.4.1 | Trace admission waits on all stores and identify SQLite writer stalls. | Mixed hour passes per store. Keep SQLite Workflows experimental until its contention and recovery gates pass. |
| 3 · performance, proposed v0.4.2 | Reduce workflow calls on PostgreSQL and Redis. Test PostgreSQL bulk independently. | Each retained change passes the paired rule below and workload-specific safety checks. |
| 4 · sustained load | Address the limiting worker stage, then parked runs, replay and viewer load. | Publish default capacity, latency and failure behavior for each store. |
| 5 · confirmation | Rerun the integrated candidate under faults and retention. | Publish each gate verdict and remaining gaps against one revision. |

Development of independent experiments can overlap. Serialize timing on each host. A SQLite investigation need not delay a PostgreSQL experiment.

### 1. Freeze the controls before tuning

- [ ] **First change, benchmark code only.** Teach [wf22.sh](../../eng/bench-compare/wf22.sh) and [its validator](../../eng/bench-compare/wf22-summary.py) to pin producer calls for B and validate each raw arm against the manifest. B currently leaves `meta.producerCalls` null. Add negative fixtures for swapped profiles, missing arms and failed controls. Preserve the two-call historical profile. Use eight for the product comparison. Hold seed concurrency constant in the diagnostic pair and record it.
- [ ] **Separate three questions.** WF22 A compares v0.3.0 with workflows unregistered and registered but idle. B compares workflows with ordinary jobs **inside one build**. To measure a patch, alternate complete control and candidate runs with the same harness and compare absolute rates for matching arms. Record both DLL hashes and source SHAs. A slower ordinary-job denominator must never count as a workflow improvement.
- [ ] **Queue control.** Use [bench.yml](../../.github/workflows/bench.yml) with `layout=same-host`, `base_ref=v0.4.0`, `rounds=5`, `scale=1`, 1 KiB. Include single adds at 1/16/64 callers, native bulk and bulk-100, drains at 1/16/64 slots, steady 100/500 and bare durable writes. Request `drain-w1` explicitly. Keep the existing comparison profile. Separately pin eight producer calls on **both** builds, then vary grouping alone at 16/64 callers. The workflow's `head_args` changes only one side. Report actual group sizes, fallbacks and refusals.
- [ ] **Reference host.** Follow the [hardware and workload specification](../architecture/performance-acceptance-plan.md). Use Release, the pinned SDK, quiet disk-backed stores, PostgreSQL synchronous durability, Redis 8.2 AOF-always/noeviction and SQLite WAL/FULL. Record runtime, CPU quota, memory, disk, RTT, server versions, worker settings, payload sizes, usage recording, load and clock uncertainty. Run identical binaries against each other first. If noise masks a 5% loss, resolve it before judging small gains.
- [ ] **Save a scorecard before running a candidate.** For each store, profile and body time, record control SHA, expected demand, minimum admitted starts/s, maximum start/pickup/settlement p99 in ms, rationale, measured control range and raw evidence path. Establish these from the stable control and intended workload. No reference-host scorecard was frozen in the [previous handoff](../reports/workflows-post-base.md#remaining-gates).

### 2. Find where live work waits

Trace a scheduled offer through caller scheduling, [local admission](../../src/Runwick/Dispatch/LocalAdmission.cs), provider permit, connection or writer queue, store work, commit, job claim, workflow claim, checkpoint and confirmed finish. Record p50/p95/p99 and samples per phase, oldest unfinished age, outstanding offers, renewal margin, CPU, allocations, GC pauses and durable bytes per completion. Keep traces out of timing medians. Separate explicit refusals, unknown outcomes and harness skips.

**SQLite first.** A [mixed hour](../reports/evidence/workflows-post-base/sqlite-mixed-hour-a4ffbf87.json) refused seven of 14,400 offers. A [different soak](../reports/evidence/workflows-post-base/sqlite-soak-failure-7990cf4b.json) failed acquiring the writer in epoch 83. The lock owner and any link between these failures remain unknown.

1. Sample a disposable database with [wf-sqlite-writer.py](../../eng/bench-compare/wf-sqlite-writer.py). Correlate inode, PID and start ticks with queue wait, transaction duration, busy retries, WAL frames, checkpoint time, reader age and natural maintenance. [SQLite WAL](https://www.sqlite.org/wal.html) permits one writer and can charge a checkpoint to the committing thread.
2. If a long group holds the writer, cap compatible settlement groups by estimated bytes as well as count. If checkpoints dominate, compare bounded checkpoint thresholds separately. If the delay precedes the writer, investigate permit starvation first. Preserve FULL, renewal priority, deadlines and retry limits.
3. Repeat the [mixed-hour protocol](../reports/workflows-after-v0.4.0.md#v041-reliability-work) on all stores. Four offers/s total, half ordinary jobs, half two-step workflows, 10 ms bodies, four slots, eight producer calls. Require 14,400 accepted and completed, ≥14,138 of 14,280 measured offers completed in-window, clean identity and authority checks. Use [the independent validator](../../eng/bench-compare/wf-mixed-hour.jq) and [loss correlation](../../eng/bench-compare/wf-mixed-losses.py).

### 3. Run one change per experiment

**Decide where to spend time.** Use the control trace to estimate the best possible gain from each change. For example, eliminating a serial cost that takes 5% of the limiting stage can yield at most 1/0.95 ≈ 1.053× there if everything else stays fixed. Look for queueing and lock contention separately since a small change near saturation can affect many callers. If a partial improvement leaves a large gap, publish the remaining per-run cost and test the next largest contributor. If meeting a budget would require weakening a guarantee, document the trade-off and keep the miss visible.

**P1 · PostgreSQL one-step workflows.** Instrument [ClaimAsync, SaveStep and FinishAsync](../../src/Runwick.Postgres/Store/PgWorkflowStore.cs) separately. Count permit wait, connection wait, SQL round trips, lock time, commits and WAL. The seven snapshot queries already travel together. If checkpoint trips dominate, batch the step and attempt writes **after** the ownership check for a plain successful step in the same transaction. Keep retries, compensation, caller transactions and ambiguous-commit resolution on their proven paths initially. If claim dominates, separately test combining the locked run and live-attempt lookup with a post-lock clock. Check wrong sequence, old owner, expiry while waiting, unsupported versions and early signals. [Npgsql batching](https://www.npgsql.org/doc/basic-usage.html#batching) can remove trips within a transaction. It cannot remove the required durable checkpoint before user code continues.

**P2 · Redis one-step workflows.** Break [workflow operations](../../src/Runwick.Redis/Store/RedisWorkflowStore.cs) down into producer-lane wait, actual script calls, conflicts/retries, Lua time, AOF time, bytes and decoding. If the read/commit pair dominates, prototype a single bounded server operation for a plain checkpoint with one successful attempt and unchanged attributes. Validate all ownership, revision, step, pending-effect and attribute ordering conditions before mutation. Preserve the [commit protocol](../../src/Runwick.Redis/Lua/ops/wf_commit.lua), recovery and replay. Fall back before any write for other cases. Stop if renewal p99 or unrelated work suffers. [Lua blocks competing work during execution](https://redis.io/docs/latest/develop/programmability/eval-intro/).

**Q1 · PostgreSQL bulk jobs.** Correct an assumption in the Stage 7 discussion. [Direct DispatchMany](../../src/Runwick.Postgres/Store/PgStore.Dispatch.cs) already uses one command receipt with ordered item results. In [dispatch_v4 and rw_dispatch_core_v4](../../src/Runwick.Postgres/Sql/0001_layout2.sql), a keyless batch creates every item, yet jobs, payloads, generations and events still test membership in the created ordinals. Measure those four filters, then bypass them only when every ordinal is guaranteed present. Use [statement statistics](https://www.postgresql.org/docs/18/pgstatstatements.html) and [EXPLAIN with buffers and WAL](https://www.postgresql.org/docs/18/sql-explain.html) on disposable data. Compare 1, 100 and actual envelope-limited chunks. Include keyed conflicts, mixed results, scopes, ordering, lost replies and per-job events. Use a new migration if retained. Leave released SQL intact.

**Q2 · Redis queue selection.** Record contract count and candidates read per admitted job in A with workflows off and idle. The [lean selector](../../src/Runwick.Redis/Lua/lean/reserve_and_begin.lua) uses the contract index only on a first visit with one tuple. If incompatible jobs dominate, compare a five-field prefilter with a bounded merge of two to four indexed heads. Preserve the existing page cutoff, score/ID ties, cursor continuation and fallback. Test [index equivalence](../../tests/Runwick.Redis.Tests/RedisContractIndexTests.cs) and the [mixed-lane fixture](../reports/queue-stage5-discovery.md). For homogeneous drains, profile the separate expanded reply and packed receipt encodings before attempting a single encoding. Reject extra payload trips or replay differences.

### 4. Borrow algorithms where the profile supports them

The following are source reviews. Only local Runwick smoke checks were run for this plan. Upstream throughput and tuning constants do not transfer to Runwick.

| Source and mechanism | Runwick experiment and reason to stop |
|---|---|
| [Microsoft Durable Task SQL, _CheckpointOrchestration](https://github.com/microsoft/durabletask-mssql/blob/main/src/DurableTask.SqlServer/Scripts/logic.sql) submits sets of consumed messages, history and new work in a transaction. | **P1.** If the client batch still leaves costly sequential trips, prototype a single server call for one fenced checkpoint. Never combine successive user steps across a durability boundary. Reject on any changed outcome after losing the commit reply. |
| [River 0.50.0 batch completer](https://github.com/riverqueue/river/blob/v0.50.0/internal/jobcompleter/job_completer.go) wakes on batch size or time and resumes blocked work below a lower backlog threshold. | **First worker experiment.** [Runwick already batches finishes](../../src/Runwick/Worker/CompletionCoordinator.cs). If the finish queue repeatedly fills, suppress optional claim overlap at high outstanding age or bytes and restore it below a lower threshold. Keep renewals and settlement running. Compare fixed, adaptive and current defaults. Drop if pickup, fairness or crash recovery deteriorates. |
| [River job queries](https://github.com/riverqueue/river/blob/v0.50.0/riverdriver/riverpgxv5/internal/dbsqlc/river_job.sql) and [Oban 2.19.4](https://github.com/oban-bg/oban/blob/v2.19.4/lib/oban/engines/basic.ex) lock a bounded ordered set and update it. Oban sizes the set from free capacity. | If [claim cycles](../reports/evidence/stage7/p1-drain-profile/profile.md) still dominate, measure free slots stranded between claims. Runwick already uses `SKIP LOCKED`. Test a second request only for unused capacity under a healthy settlement queue, with zero speculative leases beyond free slots. Compare against the existing [half-target trigger](../../src/Runwick/Worker/PoolCoordinator.cs). Assert the combined cap under contention. |
| [pg-boss 12.38.0, completeJobsWithOutputs](https://github.com/timgit/pg-boss/blob/12.38.0/src/plans.ts) joins a set of IDs, retry counts and outputs to a guarded update returning matched IDs. | For homogeneous PostgreSQL finishes, profile the existing set-based write and per-item checks separately. Only combine redundant work **after** individual receipt decisions. [Stage 4 P4](../reports/queue-stage4-postgresql.md) found an observable race when receipt admission order changed. |
| [BullMQ 6.7.2 worker](https://github.com/taskforcesh/bullmq/blob/v6.7.2/src/classes/worker.ts) can [fetch another job during finish](https://github.com/taskforcesh/bullmq/blob/v6.7.2/src/commands/moveToFinished-14.lua). | **Defer.** Runwick's [paired screen](../reports/evidence/stage7/p4/throughput.json) measured 1.237× at one slot, 0.990× at 16 and 0.964× at 64. Revisit only for a demonstrated single-slot workload. |
| [RocksDB, EnterAsBatchGroupLeader](https://github.com/facebook/rocksdb/blob/main/db/write_thread.cc) limits write groups by bytes and restricts growth behind a small first writer. | **SQLite.** Test a smaller byte budget behind a small settlement during mixed-size bursts. [SqExecutor](../../src/Runwick.Sqlite/Store/SqExecutor.cs) already caps dispatch bytes and groups up to 16 compatible shared writes. Preserve FIFO within class and no intentional wait. Stop on longer writer queues or more refusals. |
| [Temporal Go SDK 1.35.0](https://github.com/temporalio/sdk-go/blob/v1.35.0/internal/internal_task_handlers.go) verifies history continuity and discards stale cached state. | **E only.** If repeated decode dominates, test a byte-bounded cache of immutable decoded metadata after a fresh authorized read. Require an authoritative version check, invalidate on rerun, repair, expiry or gaps, and cold-load on miss. Never cache live handlers, user objects or ownership. Drop if invalidation cannot be proved or cold replay suffers. |
| [Netflix Gradient2](https://github.com/Netflix/concurrency-limits/blob/main/concurrency-limits-core/src/main/java/com/netflix/concurrency/limits/limit/Gradient2Limit.java) compares short and smoothed long latency, clamps adjustments and avoids growth under low demand. | **Later, only if static limits fail under changing load.** Replay store-service timings offline to predict a cap on optional claim concurrency. Exclude handler time. Test against the simpler two-threshold controller under bursts, slow stores and recovery. Reject oscillation, starvation or deferring work past the admission deadline. |

Do not stack controllers or change the [automatic pool scaler](../../src/Runwick/Worker/Scaling/PoolScaler.cs) in the same experiment. The [previous worker finalists](../reports/queue-stage7.md#phase-4-disposition) gained 60–72% at 16 slots but failed live admission or recovery tests. Leave COPY through staging, asynchronous commit, client-only allocation cuts and SQLite wake changes closed without a new profile. Keep [automatic preparation disabled](../reports/evidence/stage7/final/pg-protocol-fix.md) on Runwick-owned pools until the pinned driver contains a verified [upstream fix](https://github.com/npgsql/npgsql/pull/6772) and the rollback and protocol stress tests pass.

### 5. Confirm the whole product

Apply the [WF22 scorecard](durable-workflows-test-plan.md#workload-budgets) separately per store. The following are engineering targets pending reference calibration.

| Case | Required measurement and proposed threshold |
|---|---|
| A · ordinary jobs | At 16 and 64 slots, both registration profiles keep ≥95% throughput, pickup and confirmed finish p99 ≤110% of control, no new refusals. Repeat trace runs separately. A refusing control invalidates the pair. |
| B · workflow drain | 20,000 jobs versus 20,000 / 2,000 / 200 runs with 1 / 10 / 100 steps and 128-byte results. Meet the ratios above. Report absolute runs/s, fresh steps/s, checkpoint p99 and store cost. |
| C · live capacity | Start at 4 offers/s, double to first miss, then bisect between last pass and first miss to within 10%. If 4 fails, step down. Use scheduled arrivals, matching jobs, one-step and mixed arms with 0 and 10 ms bodies. Require zero refusals, unknowns, skips or early offers, ≥99% measured in-window, stable backlog and complete drain. One-step no-op sustainable rate ≥75% of ordinary capacity. |
| D · parked runs | Fully park 1k then 100k in alternating order, same 100 timers and 20 early signals. Target ≤20% increase in wake-to-ready p99. [One earlier pair](../reports/evidence/workflows-post-base/d-postgres.json) saw PostgreSQL due-to-claim p99 rise 59%. Instrument readiness separately from claim and resume. Distinguish idle wake from bursts. Check [existing due indexes](../../src/Runwick.Postgres/Sql/0002_workflows.sql), rows scanned, repair work and renewal delays. |
| E · replay | 1–1,000 checkpoints, keyed fan-out through 100, cold and warm. No round trip per checkpoint. At fixed active history, 10× archived attempts add ≤10% resume p99. Count pages, decoded bytes and peak memory. |
| F · operators | 20 viewers polling every 5 s plus collector. Keep ≥90% throughput, list/detail p95 ≤250 ms and p99 ≤1 s. Recheck Compare, failed reads and query budgets. Separately run [OBS-11](../reports/workflows-post-base.md#workflow-telemetry-cost-obs-11) with enforcement on the reference host. Require ≥90% telemetry-on/off throughput and minimum lease margin ≥ StopMargin. |
| G · recovery | Overload at 150% of the measured sustainable rate, restore normal rate, kill and replace one of two workers. Record time to stable queue and memory, oldest pending age, unresolved identities and duplicate effects. Require bounded resources, explained repeats and complete drain. |

**C needs two views.** Save a per-arm capacity curve, even if a faster arm outlasts its peer. Never count a failed pair as a speedup. At the proposed target confirm three independent windows per arm with 300 s warm-up and 900 s measured each. Inspect scheduled outstanding work and oldest age throughout, including producers awaiting admission. The current [wrapper](../../eng/bench-compare/wf22.sh) runs six arms × three windows, **at least six hours per store per rate** before setup and drain. Use short screens to bracket capacity first.

**Keep or revert.** Name one primary metric before each change. Follow the [Stage 7 rule](queue-throughput-stage-7-plan.md) for speed changes. Require ≥10% higher target throughput, or propose ≥10% lower target p99 for a latency change, with ≤5% throughput loss elsewhere and all applicable safety and latency budgets met. Use five alternating pairs for screening and seven fresh pairs for release or a suspected regression. Report median paired ratios, range, failures and absolute rates. Exclude both sides of any invalid pair, preserve its evidence and replace it before deciding. Mark noisy results inconclusive. Keep a reliability fix on demonstrated correctness and record its performance cost separately.

**Worker defaults have a higher bar.** Require ≥10% gains at both 1 and 16 slots, protect 64 slots, pass [recoverable throughput](../reports/evidence/stage6/recoverable/README.md) with zero dispatch failures, then pass [steady kills](../reports/evidence/stage6/steady-kills/steady_kills.py) at 100 and 500/s with ≤0.1% explicit local-capacity refusals. This allowance belongs only to that fault test. Record pickup tails and the post-crash rerun window.

**Release evidence.** On one candidate run the affected contract and store suites, G-2, [ordinary application workloads](../architecture/performance-acceptance-plan.md) covering 100 ms handlers at 100/s, payload pressure, fairness, replicas, schedules, outbox, retention and outages, then the [remaining qualification matrix](../reports/workflows-after-v0.4.0.md#remaining-qualification). Include fresh 24-hour workflow soaks per store with 96 closed epochs, validators and recovery drills. Any lost committed effect, stale mutation, unauthorized disclosure or unaccounted identity stops the change. Publish the evidence table with pass, fail, blocked or inapplicable and the rollback revision. Separate a useful incremental patch from a production qualification decision.

## Running the first checks

Use only disposable stores. The [fixture setup](../../tests/Runwick.Workloads/Stage2Mode.cs) recreates databases and flushes Redis. Leave server overrides unset. Serialize timing with `/tmp/runwick-bench.lock`. WF22 acquires it internally. Use a fresh output directory per invocation.

**Short smoke reproduction** from the repo root, one store at a time. This uses the current B wrapper's argument passthrough. After implementing step 1, use the validated profile option instead.

```bash
set -euo pipefail
unset WF22_PG WF22_REDIS WF22_EXTRA WF22_PRODUCER_CALLS
mkdir -p artifacts
out=$(mktemp -d "$PWD/artifacts/perf-smoke.XXXXXX")
dotnet restore tests/Runwick.Workloads --locked-mode
dotnet build tests/Runwick.Workloads -c Release --no-restore
export WF22_DLL="$PWD/tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll"
store=postgres  # repeat for redis and sqlite
bash eng/bench-compare/wf22.sh "$store" b 1 --quick --evidence "$out/$store-b2"
WF22_EXTRA="--producer-calls 8" bash eng/bench-compare/wf22.sh "$store" b 1 --quick --evidence "$out/$store-b8"
```

**Any test expected to take more than 15 minutes goes through DeepSeek V4.1 Flash via OpenCode.** Include setup, repetitions and drain when estimating. Route full screens, suites, fault runs and soaks this way. Start fresh runs only. The [cancelled pre-release runs](../reports/workflows-after-v0.4.0.md#reproduce-the-build-and-recover-evidence) stay cancelled.

Example for the first full PostgreSQL eight-call B screen on a prepared quiet host, using the current wrapper. This establishes a within-build control. Repeat on the same host for Redis and SQLite in separate runs.

```bash
/root/.opencode/bin/opencode run -m opencode-go/deepseek-v4.1-flash \
  'Run only a new PostgreSQL WF22 B screen from this clean checkout. Record git rev-parse HEAD.
   Unset WF22_PG, WF22_REDIS, WF22_DLL and WF22_PRODUCER_CALLS. Use the private wrapper container.
   Set out=$(mktemp -d "$PWD/artifacts/pg-b.XXXXXX") after mkdir -p artifacts.
   WF22_EXTRA="--producer-calls 8" bash eng/bench-compare/wf22.sh postgres b 5 --evidence "$out"
   Check producerCalls=8 in every raw arm. Keep failed attempts. Return the command exit code,
   revision, evidence path, eligible pairs, load, safety failures, rates and p99. Do not edit code.' < /dev/null
```

For C, use `WF22_PRODUCER_CALLS=8 WF22_RATE=<rate>` with `wf22.sh <store> c 5` for standard comparisons and `c 3 --sustained` for confirmation. Quick C forces 30/s. Always verify the actual rate, settings and raw reconciliation before reporting a pass.
