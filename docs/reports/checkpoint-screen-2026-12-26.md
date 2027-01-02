# Workflow checkpoint experiments, 26 December 2026

PostgreSQL revision 35 reduced WAL per committed step by 13.1% in seven fresh pairs. The checkpoint batching experiment is inconclusive. The SQLite index change missed its target. The two experimental paths remain out of the product.

## Reproducing the driver experiments

Use a disposable source copy and disposable stores. The original checkpoint driver measurements predate named stops. Apply the [compatibility patch](evidence/checkpoint-screen-2026-12-26/benchmark-compat.patch) followed by the [benchmark base patch](evidence/checkpoint-screen-2026-12-26/benchmark-base.patch) in that copy. They restore the earlier claim, save and park contracts for the workload and store tests only.

```sh
e=docs/reports/evidence/checkpoint-screen-2026-12-26
git apply "$e/benchmark-compat.patch"
git apply "$e/benchmark-base.patch"
```

All twelve driver patch combinations were checked against this base. Build both arms from that base and apply only the experiment to the candidate. Never deploy a benchmark driver. A release candidate must also carry stop requests through claim and save and pass the new stop tests.

## Method

The [plan](../plans/next-performance-and-dashboard.md) calls for five alternating pairs followed by seven new pairs. This is a development screen on a shared eight-CPU Linux host using .NET SDK 10.0.403. The working tree started at `f788acb6fa4b61b30d8e5e852ded17328e089879`. The [evidence directory](evidence/checkpoint-screen-2026-12-26/) includes assembly hashes. Each PostgreSQL arm used the same workload files, swapping only Runwick.Postgres.dll. A fresh database was created for each arm on PostgreSQL 18.7. SQLite 3.53.3 used a new file each time. The order alternated AB, BA, AB and so on. Only one benchmark ran at once. PostgreSQL workflow tests overlapped the initial screen. Browser checks ran during parts of the experiments.

Each arm ran this workload with its own store arguments. Use a disposable store because the workload resets the database.

```sh
dotnet "$DLL" wf --scenario b --producer-calls 8 --seed-callers 2 \
  --slots 16 --result-bytes 128 --arm wf --steps 100 --n 30 \
  --store postgres --conn "$DISPOSABLE_PG" --db rw_perf --out "$OUT"
```

Every arm completed 30 workflows and committed 3,000 steps. All safety checks passed and authority losses were zero. Percentages are medians of within-pair differences relative to the control. Latencies are per-arm p99. Raw [screen](evidence/checkpoint-screen-2026-12-26/postgres-screen.csv), [confirmation](evidence/checkpoint-screen-2026-12-26/postgres-confirm.csv), [identical builds](evidence/checkpoint-screen-2026-12-26/postgres-control.csv) and [latencies in ms](evidence/checkpoint-screen-2026-12-26/postgres-latency.csv) are available.

| PostgreSQL experiment | Pairs | WAL bytes per step | Steps per second | Checkpoint p99 |
| --- | ---: | ---: | ---: | ---: |
| Revision 34 → 35, initial screen | 5 | −12.6% | −24.8% | +30.7% |
| Revision 34 → 35, confirmation | 7 | −13.1% | +6.5% | −15.8% |
| Revision 35 → batched save, initial screen | 5 | −2.1% | +39.5% | −26.1% |
| Revision 35 → batched save, confirmation | 7 | +0.0% | +21.9% | −35.7% |
| Revision 35 → identical revision 35 | 5 | +0.2% | +3.2% | −10.3% |

## Decisions

**PostgreSQL index.** The primary metric was WAL bytes per step. Every pair recorded less WAL. The identical-build control varied from −0.72% to +0.44% on WAL. In the confirmation, the median number of heap-only updates rose from zero to 3,010 of 3,090 run updates. This includes other run mutations. The [oldest-run query](evidence/checkpoint-screen-2026-12-26/parked.txt) took 0.092 ms before and 0.079 ms after on 100,000 waiting runs with no eligible rows. With a [large eligible backlog](#oldest-run-gauge-under-load), the read cost increased. Revision 35 is a development candidate. The timing noise leaves the 5% regression guard unresolved.

**PostgreSQL save.** The primary metric was committed steps per second. The identical-build control ranged from −20.0% to +19.5%, with p99 changes up to +76%. A quiet host and longer windows are needed before accepting this optimization. The [experimental patch](evidence/checkpoint-screen-2026-12-26/first-success.patch) combines the owner lock and the fenced first-success write into one command with separate statements. Commit remains separate. It passed 203 PostgreSQL workflow tests with one scale test skipped. It was reverted after measurement.

**SQLite index.** A temporary revision 6 rebuilt `runwick_wf_runs_active` without `updated_at` on a separate source copy. [Five pairs](evidence/checkpoint-screen-2026-12-26/sqlite-screen.csv) showed −0.09% on the primary metric of committed steps per second and +29.8% on checkpoint p99. The original SQLite index stays in place. The separate revision 6 in the development driver adds lease observations only.

**SQLite writer.** A [45-second mixed diagnostic](evidence/checkpoint-screen-2026-12-26/sqlite-mixed.json) at 30 offers/s, 16 slots, 8 producer calls, one step and a 10 ms body accepted and completed 1,350 of 1,350 offers. After five seconds of warm-up, 1,198 of 1,200 finished within the window. Sampling the WAL writer every 10 ms for 35 seconds with `wf-sqlite-writer.py` found 1,127 observations of the workload process holding the lock and 2,210 with no holder. This cannot identify the statement or prove continuous ownership. No refusal was reproduced. The subsequent [mixed hour](#mixed-hour-development-gate) also passed. SQLite workflows remain experimental.

The [three-store smoke results](evidence/wf22-b-smoke-2026-12-26.csv) check benchmark accounting. They do not establish release capacity or compare ordinary jobs across releases.

### Oldest-run gauge under load

The [PostgreSQL 18.7 probe](evidence/checkpoint-screen-2026-12-26/pg-oldest.py) held 100,000 waiting runs and added eligible rows in five queues, split between ready and needs attention. Three private databases had the same rows. Two used the released revision 34 index and one used revision 35. The [measurements](evidence/checkpoint-screen-2026-12-26/pg-oldest.json) contain five alternating control pairs and seven pairs across revisions for each population before and after vacuum. All returned the same per-queue timestamps.

| Eligible runs | Before vacuum, revision 34 / 35 | After vacuum, revision 34 / 35 |
| ---: | ---: | ---: |
| 0 | 0.220 / 0.238 ms | 0.177 / 0.233 ms |
| 100 | 0.337 / 0.297 ms | 0.310 / 0.354 ms |
| 10,000 | 5.452 / 5.012 ms | 1.722 / 5.558 ms |
| 100,000 | 47.693 / 55.619 ms | 14.177 / 37.473 ms |

These are median server execution times from `EXPLAIN ANALYZE`. At 100,000 eligible rows after vacuum, the old index covered the query and the new plan scanned the table. The highest single revision 35 execution was 71.35 ms. The collector has one second for its whole sample, including two other queries and transport. This test isolates only the oldest-run query.

The [bounded lookup experiment](evidence/checkpoint-screen-2026-12-26/pg-bounded.py) added a stored generated column containing the timestamp only for eligible rows and a partial index on application, queue, state and that column. A recursive query reads the first entry in each successive queue and state group. It needs one lookup per group and a final empty lookup, regardless of the total population. The [results](evidence/checkpoint-screen-2026-12-26/pg-bounded.json) cover five identical pairs, five screens and seven fresh pairs against revision 35. They include 100,000 waiting runs, 5,000 running, 100,000 eligible and earlier timestamps in another application. Each comparison returned the same ten oldest timestamps, including after updates.

The primary measurement was server execution time after vacuum with all ten groups populated. The screening median fell from 41.084 to 0.587 ms and the confirmation median fell from 38.488 to 0.539 ms. All 7,000 updates to running rows remained heap-only, with the same median WAL of 268,280 bytes per 1,000 updates. But changing the timestamp on 7,000 eligible rows lost every heap-only update. Median WAL per 1,000 eligible updates grew from 268,856 to 823,112 bytes. The extra index occupied 8,716,288 bytes. This fails the write regression guard. The driver keeps the existing gauge query.

## Mixed-hour development gate

The [SQLite 3.53.3 hour](evidence/checkpoint-screen-2026-12-26/sqlite-hour.json) passed the [independent validator](../../eng/bench-compare/wf-mixed-hour.jq). At four offers per second it accepted and completed all 7,200 ordinary jobs and 7,200 two-step workflows. All 14,280 measured offers completed inside the window, above the 14,138 minimum. There were 14,400 committed steps and zero refusals, unknown outcomes, ownership losses or missing IDs. After warm-up the p99 was 24.31 ms from scheduled offer to acceptance and 280.69 ms from scheduled offer to confirmed completion.

The writer sampler observed the workload holding the WAL writer lock in 4,150 of 70,814 samples at a nominal 50 ms interval over 3,580 seconds. All other samples were unlocked. No refusal recurred, so there is no evidence here to attribute the earlier failures to a writer group, checkpoint or permit limit. Keep SQLite workflows experimental. This run used the working tree before the step-activity migration and the new writer timing probe. The evidence includes the assembly hashes. Each store needs its own gate and a release candidate needs fresh verification.

The [PostgreSQL 18.7 hour](evidence/checkpoint-screen-2026-12-26/postgres-hour.json) passed the same validator. It accepted and finished all 14,400 offers. All 14,280 measured offers finished in the window. There were no refusals, unknown outcomes, authority losses or outstanding jobs. Scheduled offer to acceptance p99 was 34.49 ms and offer to confirmed completion p99 was 184.78 ms. This development build predates named stops. Use the recorded hashes when interpreting results across stores.

The [Redis 8.2.13 hour](evidence/checkpoint-screen-2026-12-26/redis-hour.json) passed with all 14,400 accepted and finished and all 14,280 measured offers finished within the window. Scheduled offer to acceptance p99 was 14.34 ms. Offer to confirmed completion p99 was 80.96 ms. There were no refusals, unknown outcomes, authority losses or outstanding jobs. This build includes named stops.

All three stores met the mixed-hour accounting threshold on their respective development builds. A single release candidate still needs its own qualification runs. The previous SQLite refusal was not reproduced and its cause remains open.

### Three stores on one frozen build

On 29 December all three stores passed their [mixed hours](evidence/checkpoint-screen-2026-12-26/review-mixed-hour.json) on the [same Release workload](evidence/checkpoint-screen-2026-12-26/review-runtime.sha256). Each hour offered 7,200 ordinary jobs and 7,200 two-step workflows at four offers per second. The first 120 offers were warm-up. The admission gate requires all 14,400 to finish and at least 14,138 measured completions inside the window.

| Store | Accepted and finished | Measured inside window | Offer to acceptance p99 | Offer to confirmed completion p99 |
| --- | ---: | ---: | ---: | ---: |
| SQLite 3.53.3 | 14,400 | 14,279 / 14,280 | 16.438 ms | 268.109 ms |
| PostgreSQL 18.7 | 14,400 | 14,280 / 14,280 | 36.676 ms | 188.566 ms |
| Redis 8.2.13 | 14,400 | 14,280 / 14,280 | 30.864 ms | 133.154 ms |

Each store recorded 14,400 saved steps. There were no missing or repeated identities, lost ownership, refused or unknown offers, or repeated step bodies. The [independent validator](../../eng/bench-compare/wf-mixed-hour.jq) passed on all three original captures. This measures the four-offer development gate. The [earlier SQLite refusals](short-workflows-2026-12-27.md#sqlite) occurred at 20 offers per second.

The SQLite sampler saw the workload as the writer 3,714 times and no writer 67,678 times. It checked the process start time at each observation. The longest sequence of workload observations with no gap above 200 ms spanned 370 ms. The longest gap between samples was 366 ms. The sampler stopped when the live files disappeared during shutdown. These observations cannot establish uninterrupted lock duration.

## Single-call PostgreSQL checkpoint experiment

The [second patch](evidence/checkpoint-screen-2026-12-26/first-success-function.patch) targets the revision 36 development driver. It adds a PostgreSQL function for a first successful step with no attributes, using the existing store and application gates. It locks the run and then checks the job lease in a new statement. The implicit transaction commits before the worker continues. Retries, caller-owned transactions and commit verification keep the existing code path.

The fault proxy swallows the whole function response through ReadyForQuery. The lost-reply test confirmed that both step bodies ran once, two step attempts were saved and the run revision advanced exactly twice. The revision 33 upgrade fixture installs and removes the experimental function while simulating a dispatch by the older binary.

The primary metric is committed steps per second at 16 slots. Check one-slot throughput, checkpoint p99, claim p99, run p99 and WAL bytes per step for regressions. Use 64 workflows at 16 slots and 12 at one slot, each with 100 steps. The [pair runner](../../eng/bench-compare/wf-checkpoint-pairs.sh) copies the published baseline and swaps only the driver. The control phase keeps both copies identical. Each invocation needs a fresh output directory.

```sh
bash eng/bench-compare/wf-checkpoint-pairs.sh "$BASE" "$DLL" "$OUT/control" control
bash eng/bench-compare/wf-checkpoint-pairs.sh "$BASE" "$DLL" "$OUT/screen" screen
# After a successful screen
bash eng/bench-compare/wf-checkpoint-pairs.sh "$BASE" "$DLL" "$OUT/confirm" confirm
```

The patch remains outside the production driver. The five-pair screen below found a claim latency regression.

Use `python3 eng/bench-compare/wf-checkpoint-report.py CONTROL SCREEN CONFIRM` on the corresponding output directories. Omit the later phases until they exist. The report checks alternating order, counts, ownership, runtime, server identity and driver hashes, and reports paired medians and ranges for each slot count. A control outside ±5% on any guard makes the timing verdict inconclusive. The single-slot guard disallows a slowdown. This is a timing check only. Fault tests remain separate.

## Additional isolated experiments

Apply each patch separately to the development tree with revision 36, except the grouped save which builds on the single-call save. The standalone function experiments use experimental revision 37. They are alternative builds. Use a fresh database for every arm.

| Change | Scope and first check | Primary measure |
| --- | --- | --- |
| [Settlement permits](evidence/checkpoint-screen-2026-12-26/settlement-lane.patch) | Only step saves and their recovery take the settlement gate and matching control pool. A checkpoint committed with every producer permit held. All three proxy tests passed. | Scheduled offer to acceptance p99 on mixed load, with no slower settlements or renewals. |
| [First claim](evidence/checkpoint-screen-2026-12-26/first-claim.patch) | Only a pristine start with a supported version, a live attempt and no queued messages or attributes can skip replay. A lost reply followed by a retake left one activation. | Claim p99 at 16 slots. |
| [Plain finish](evidence/checkpoint-screen-2026-12-26/finish-plain.patch) | Combines the two run updates for a successful root with no deadline or cleanup. Staged job completion still shares the transaction. The explicit commit remains separate. | One-step runs per second at 16 slots. |
| [Single-call finish](evidence/checkpoint-screen-2026-12-26/finish-function.patch) | An alternative revision 37 locks the owned root, calls the existing job finish and writes the completed run in the same implicit transaction. It retains staged receipt resolution, including a lost reply. | One-step workflows per second at 16 slots, with the one-slot guard. |
| [Post-commit wake](evidence/checkpoint-screen-2026-12-26/post-commit-wake.patch) | Only Runwick-owned workflow transactions send activation wakes through the existing dispatch pump after commit. Caller-owned transactions keep transactional notifications. | Workflow start p99 in a mixed window, with pickup p99 as a guard. |
| [Grouped save](evidence/checkpoint-screen-2026-12-26/group-save.patch) | Takes up to 16 queued saves and 256 KiB of estimated data in run ID order. A bad lease gets an independent refusal. Recovery verifies each checkpoint after a lost batch reply. | Committed steps per second at 16 slots versus the single-call save, with no one-slot slowdown. |

The single-call save and first claim each passed 223 PostgreSQL tests including migration checks. The first claim also passed a separate proxy test with a wrong attempt followed by a lost successful reply. Plain finish passed 205 workflow tests. Grouped save passed 208 workflow tests. The grouped tests held all producer permits until three members had queued, then verified separate outcomes for a stale attempt, a dropped batch reply and a rejected row that rolled back the group. Each suite skipped the opt-in million-run query. Functional checks do not determine the performance verdict.

The single-call finish passed 223 workflow and migration tests with the million-run scale case skipped. A separate fault test dropped the function reply after commit. The workflow returned the expected payment result with one step invocation and one succeeded job. The wake experiment passed 18 notification and transaction tests, including a failed wake after a committed activation. The single-call finish is a separate alternative to the combined-update patch.

Use a final `1` argument to the pair runner for claims and finishes. That profile uses 256 one-step workflows at 16 slots and 64 at one slot. Keep the 100-step profile for checkpoints. The [scorecards](runwick-performance-scorecards.md) describe the separate comparisons and limits.

## Identical-build control for the 100-step experiments

[Five alternating pairs](evidence/checkpoint-screen-2026-12-26/pg-control-100.csv) with [identical assemblies](evidence/checkpoint-screen-2026-12-26/pg-control-100.sha256) produced 16-slot throughput ratios of 0.856–1.154, median 1.004. At one slot the range was 0.881–1.262, median 0.952. WAL per step stayed within 5%. The rate and tail latency comparisons on this host cannot establish a 5% regression guard.

## Five-pair PostgreSQL screens

The following ratios are candidate divided by baseline within each round, then the median of those ratios. Larger throughput is better. Smaller times are better. The two middle latency columns and run p99 use 16 slots. Each experiment completed five alternating pairs at each slot count with no authority loss. The absolute rates and hashes are linked per experiment.

| Experiment | Base → candidate steps/s at 16 slots | Rate at 16 | Rate at 1 | Checkpoint p99 | Claim p99 | Run p99 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| [Single-call save](evidence/checkpoint-screen-2026-12-26/pg-save-function.csv) · [hashes](evidence/checkpoint-screen-2026-12-26/pg-save-function.sha256) | 1,065.2 → 2,157.1 | 2.172 | 1.895 | 0.445 | 1.396 | 0.462 |
| [First claim](evidence/checkpoint-screen-2026-12-26/pg-one-claim.csv) · [hashes](evidence/checkpoint-screen-2026-12-26/pg-one-claim.sha256) | 162.6 → 163.3 | 1.049 | 1.137 | 0.992 | 0.454 | 1.024 |
| [Combined finish updates](evidence/checkpoint-screen-2026-12-26/pg-one-finish.csv) · [hashes](evidence/checkpoint-screen-2026-12-26/pg-one-finish.sha256) | 163.4 → 175.0 | 1.016 | 1.073 | 0.955 | 0.841 | 0.974 |
| [Grouped vs single-call saves](evidence/checkpoint-screen-2026-12-26/pg-group.csv) · [hashes](evidence/checkpoint-screen-2026-12-26/pg-group.sha256) | 2,141.8 → 1,082.3 | 0.524 | 0.951 | 1.591 | 0.505 | 1.896 |

Single-call saves increased throughput in all five 16-slot pairs, but median claim p99 increased 39.6%. The next question is whether checkpoint traffic competes with claims. The first-claim and combined-finish changes missed the 10% throughput target at 16 slots. The grouped writer lost throughput in every 16-slot pair. Its [identical-build control](evidence/checkpoint-screen-2026-12-26/pg-group-control.csv) with [matching assemblies](evidence/checkpoint-screen-2026-12-26/pg-group-control.sha256) ranged from 0.742 to 0.977. All four decisions remain inconclusive due to control noise. None merits promotion or seven-pair confirmation on this host.

The [settlement-pool screen](evidence/checkpoint-screen-2026-12-26/pg-lane.csv) moved checkpoint saves to the settlement pool independently of the single-call function. With [only the driver changed](evidence/checkpoint-screen-2026-12-26/pg-lane.sha256), 16-slot throughput fell in every pair. Absolute medians were 961.4 and 731.1 steps/s. The median paired ratio was 0.751 at 16 slots and 1.074 at one. At 16 slots checkpoint p99 rose 61.0% and claim p99 rose 43.1%. This change also stays out of the driver.

## Single-step PostgreSQL finish

The [one-step control](evidence/checkpoint-screen-2026-12-26/pg-control-1.csv) used [identical drivers](evidence/checkpoint-screen-2026-12-26/pg-one-control.sha256). At 16 slots the throughput ratio ranged from 0.909 to 1.596. The [single-call finish](evidence/checkpoint-screen-2026-12-26/pg-finish-function.csv) with [only the driver changed](evidence/checkpoint-screen-2026-12-26/pg-one-function.sha256) gained a median 16.0% at 16 slots and 10.7% at one slot. Checkpoint p99 at 16 slots rose 29.8%. Keep this experiment out of the driver. It missed the latency guard and control noise exceeded the throughput threshold.

## Separate shared commits for finishes and claims

The [finish group](evidence/checkpoint-screen-2026-12-26/group-finish.patch) applies on top of the single-call finish experiment. The [claim group](evidence/checkpoint-screen-2026-12-26/group-claim.patch) applies independently on top of the first-claim experiment. Both patch stacks were checked against disposable copies after applying the benchmark base. The production driver includes neither group.

Each writer takes at most 16 calls and 256 KiB of estimated request data already queued, in run ID order. It reads all replies and waits for the implicit transaction to finish before publishing any result. After a confirmed rollback, members use their individual paths. After a dropped reply the engine checks each finish receipt separately. A claim can be retaken under the current lease without a second activation.

Each build passed 227 PostgreSQL workflow and migration tests, with the million-run lookup skipped. The six proxy tests per build included a forced group rollback and a dropped reply. Three finish results were recovered with no repeated handler. Of three claims submitted together, the stale attempt created no activation and each valid peer had exactly one. The legitimate owner subsequently claimed the third run.

Five alternating pairs at each slot count compared each group with its own single-call implementation. The primary metric was one-step workflows per second at 16 slots, with no slower single-slot runs. Absolute throughput columns are separate medians. Ratios are medians of paired observations. Lower p99 ratios are better.

| Experimental driver | 16-slot runs/s, base → group | 16-slot rate | 1-slot rate | Checkpoint p99 at 16 | Claim p99 at 16 | Run p99 at 16 |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| [Grouped finishes](evidence/checkpoint-screen-2026-12-26/pg-group-finish-screen.csv) · [hashes](evidence/checkpoint-screen-2026-12-26/pg-group-finish-screen.sha256) | 155.5 → 162.3 | 1.010 | 0.960 | 0.736 | 1.088 | 0.953 |
| [Grouped claims](evidence/checkpoint-screen-2026-12-26/pg-group-claim-screen.csv) · [hashes](evidence/checkpoint-screen-2026-12-26/pg-group-claim-screen.sha256) | 144.4 → 143.6 | 0.970 | 0.957 | 1.029 | 1.102 | 1.011 |

Neither met the 10% improvement target or the one-slot guard. All 80 samples reconciled with no loss of authority. The [finish control](evidence/checkpoint-screen-2026-12-26/pg-group-finish-control.csv) ranged from 0.858 to 1.060 at 16 slots. The [claim control](evidence/checkpoint-screen-2026-12-26/pg-group-claim-control.csv) ranged from 0.784 to 1.137. That variation precludes a precise regression estimate. The [finish control hashes](evidence/checkpoint-screen-2026-12-26/pg-group-finish-control.sha256) and [claim control hashes](evidence/checkpoint-screen-2026-12-26/pg-group-claim-control.sha256) match within each pair.

## Redis checkpoint costs

The [instrumented Redis 8.2.13 run](evidence/checkpoint-screen-2026-12-26/redis-probe.json) completed 30 workflows with 3,000 saved steps at 16 slots. Checkpoint p50 was 13.01 ms. Settlement slot wait p50 was 6.15 ms and holding time p50 was 3.39 ms. Producer read slot wait p50 was zero and holding time p50 was 2.96 ms. These are separate distributions. No save script retried. There were 3,110 workflow reads, 3,060 commits and 388 µs of server script time per step including surrounding work. Network input and output were 3,757 and 916 bytes per step. AOF grew by 2,492 bytes per step.

[The separate disk trace](evidence/checkpoint-screen-2026-12-26/redis-sync.json) recorded 1,211 successful sync calls during the workload process, including setup and drain. Median duration was 0.87 ms and p99 was 2.55 ms. Tracing changed throughput, so keep this run out of speed comparisons. Both runs passed their safety checks.

### Isolated Redis save implementations

The [one-script save](evidence/checkpoint-screen-2026-12-26/redis-first-save.patch) handles a first, successful plain step on an owned first-generation run. It checks the live activation, run document, attempt and existing step before staging any mutations. The general transition handles retries and existing results. A six-step smoke test used six save scripts. The driver suite passed 245 workflow tests with the million-run case skipped.

Apply the [separate progress fields](evidence/checkpoint-screen-2026-12-26/redis-progress.patch) on top of that patch. Only revision, update time and the attribute attempt and sequence change in the progress field. Workflow reads combine them with the run document under the same Redis script. The next general commit folds them back into the document. The test verifies an unchanged document after the fast save, the new revision on read, the original binary result on replay and removal of the progress field. The same 245 tests passed with one skip. This layout requires a compatible reader on every host before enabling writes. It has no mixed-version rollout yet.

Each diagnostic completed 30 runs and all 3,000 saves with no authority losses. Both candidates recorded exactly 3,000 successful plain-save replies. The total script count includes other operations in the timed interval.

| Diagnostic | EVALSHA calls | AOF bytes per step | Checkpoint p50 / p99 ms | Steps/s |
| --- | ---: | ---: | ---: | ---: |
| [General transition](evidence/checkpoint-screen-2026-12-26/redis-probe.json) | 6,237 | 2,492 | 13.01 / 26.61 | 962.1 |
| [Single script](evidence/checkpoint-screen-2026-12-26/redis-single.json) | 3,227 | 2,389 | 9.83 / 18.52 | 1,233.3 |
| [Single script with separate progress](evidence/checkpoint-screen-2026-12-26/redis-progress.json) | 3,242 | 1,877 | 11.51 / 24.22 | 1,006.8 |

These are single observations at different times. Separate progress wrote fewer bytes but had longer checkpoint times in these samples. Neither experiment has cleared the throughput, renewal latency and competing-work gates. The production driver still uses the general transition.

### Redis paired checkpoint and renewal screens

The [runner](../../eng/bench-compare/redis-checkpoint-pairs.sh) swaps only `Runwick.Redis.dll`. The primary measure is committed steps per second at 16 slots. Each experiment used five alternating pairs per profile on Redis 8.2.13 with AOF always, eight producer calls, two seed callers and 100 steps per run. The parallel profile drains 30 runs and the single-slot profile drains six. The renewal profile uses 16 concurrent runs with 130 ms bodies and 40-second leases. Each row reports the median of candidate / base ratios. Lower is better for the last three columns.

| Comparison | 16-slot steps/s | 1-slot steps/s | 16-slot checkpoint p99 | 16-slot claim p99 | Longest renewal slot hold |
| --- | ---: | ---: | ---: | ---: | ---: |
| [Same driver twice](evidence/checkpoint-screen-2026-12-26/redis-control-pairs.csv) | 1.021 | 0.945 | 0.973 | 1.075 | 0.944 |
| [One script vs general](evidence/checkpoint-screen-2026-12-26/redis-single-pairs.csv) | 1.210 | 1.353 | 0.762 | 1.152 | 1.485 |
| [Separate progress vs one script](evidence/checkpoint-screen-2026-12-26/redis-progress-pairs.csv) | 0.961 | 0.953 | 1.006 | 1.012 | 0.973 |

All 156,000 steps committed across 90 samples with 480 lease renewals, no authority losses and no delayed fsync events. AOF rewrites reduced net size in three samples. The slot hold measures time inside the client lane, including the reply. It excludes time waiting for the lane. The CSV records both maxima.

The one-script change improved median rates from 776.6 to 968.0 steps/s but missed the claim and renewal guardrails. The median of maximum renewal holds rose from 2.614 to 3.882 ms. The same-driver primary ratios ranged from 0.945 to 1.098 and renewal ratios from 0.277 to 1.620. This host cannot separate a 5% regression from noise. Separate progress missed the primary threshold. Both changes remain experimental. The [control hashes](evidence/checkpoint-screen-2026-12-26/redis-control-pairs.sha256), [single-script hashes](evidence/checkpoint-screen-2026-12-26/redis-single-pairs.sha256) and [progress hashes](evidence/checkpoint-screen-2026-12-26/redis-progress-pairs.sha256) identify the exact assemblies.

## Diagnostic clocks

For SQLite scenario C, the workload records the fresh database directory, process ID and monotonic origin. Run `python3 eng/bench-compare/wf-writer-report.py result.json writer.jsonl` with the matching Linux capture. An empty set of observations means the sampler could not identify an owner in that interval. Results recorded without the origin cannot be correlated reliably.

Add `--sqlite-writer-probe` to a separate diagnostic run to retain the 128 longest writer groups lasting at least 10 ms. The report lists groups overlapping each sampled refusal, their first operation and size. That interval includes connection setup and the complete group. Overlap alone cannot identify the statement holding the WAL lock. The report counts omitted groups.

For Redis scenario B, add `--redis-probe` to a separate diagnostic run. The counters distinguish answered calls, client script retries and workflow conflicts. Slot wait and slot holding time are measured on the client. The server counters report aggregate script execution time, network traffic, delayed fsync count and net AOF size change. A rewrite can reduce the file size. Neither slot holding time nor script time is a disk latency measurement. Keep traced fsync runs separate from throughput comparisons.

## Caller to confirmed finish

The [six single-offer traces](evidence/checkpoint-screen-2026-12-26/trace.csv) show one ordinary job and one two-step workflow per store. Each finished once with the safety checks passing. Each trace starts in a fresh process. Times include first-use costs. The events share a monotonic origin. Span durations overlap and cannot be summed.

| Store | Time between activation span ending and confirmed commit |
| --- | ---: |
| PostgreSQL | 20.89 ms |
| Redis | 18.38 ms |
| SQLite | 10.59 ms |

WF22 C now uses the worker's confirmed settlement for the workflow completion clock, matching ordinary jobs. Older C runs used the end of the activation span, including the 45-second writer diagnostic above. Keep those populations separate.

Run a cold workflow trace and a fresh mixed hour in separate new directories. The runner creates a private database, records binary hashes and verifies the validator inputs, and serializes timing work through the benchmark lock. Substitute `postgres` or `redis` to test the other stores.

```sh
bash eng/bench-compare/wf-soak.sh sqlite /tmp/sqlite-one --trace-one
bash eng/bench-compare/wf-soak.sh sqlite /tmp/sqlite-hour --mixed-hour
```

## Worker experiments

[The worker screen](../../eng/bench-compare/ci/README.md#comparing-local-release-builds) isolates two simultaneous claims from reserving more work. Both arms use zero claim ahead and the same frozen workload. The primary metric is confirmed drain throughput from worker start at 1 and 16 slots. Require at least 10% at both, no loss at 64 slots, no failed adds and the separate crash checks at 100/s and 500/s before considering any default change.

The [five-pair PostgreSQL screen](evidence/checkpoint-screen-2026-12-26/jobs-claims.json) used one frozen development build before named stops. Both arms used eight producer slots. The median throughput ratios for two claims versus one were 0.984 at one slot, 1.694 at 16 slots and 1.517 at 64 slots. At 500 offers/s the two-claim arm refused 158 of 75,000 offers. The one-claim arm accepted all 75,001. All accepted jobs finished. The single-slot and no-refusal requirements both failed, so the default stays at one. This steady run does not replace a crash test.

The [separate claim-ahead experiment](evidence/checkpoint-screen-2026-12-26/claim-pressure.patch) suppresses extra tickets during settlement pressure. It uses a full wave of queued finishes, a full wave of buffered finishes, the configured buffer count limit or the existing one-second stall bound. Normal tickets stay available and jobs already owned keep their leases. Ten focused engine tests passed, including a blocked store that drains once writes resume. The [crash diagnostic](#postgresql-worker-crashes-with-32-extra-claims) covers both reservation modes. No default changes.

### PostgreSQL bulk dispatch

The [unkeyed dispatch experiment](evidence/checkpoint-screen-2026-12-26/bulk-unkeyed.patch) bypasses four linear ordinal searches when the dispatch core has established that no active or window keys exist. The input ordinal bound still applies. Keyed batches, including duplicates and conflicts, retain the original membership check. The experiment passed 28 batch, uniqueness, constraint and wake tests. Use the [three-size screen](../../eng/bench-compare/ci/README.md#postgresql-unkeyed-bulk-screen) to measure it. It changes a fresh benchmark schema only. A deployment would need an additive migration.

The [identical-build control](evidence/checkpoint-screen-2026-12-26/jobs-bulk-dev.json) and [candidate screen](evidence/checkpoint-screen-2026-12-26/jobs-bulk-bulk.json) each completed 30 runs with no failed dispatches or incomplete jobs at admission. One caller used eight producer slots and 1 KiB payloads. The full batch contained 905 items after applying the byte limit.

| Items | Identical-build ratios, min–max | Base jobs/s | Candidate jobs/s | Median paired ratio |
| ---: | ---: | ---: | ---: | ---: |
| 1 | 0.851–1.095 | 213.7 | 222.2 | 1.004 |
| 100 | 0.947–1.141 | 5,114.4 | 5,102.5 | 1.009 |
| 905 | 0.873–1.494 | 5,960.6 | 6,034.4 | 1.035 |

All three controls exceeded the 5% noise allowance. None of the candidate medians reached the 10% improvement threshold. The result is inconclusive and the production dispatch path stays unchanged.

A [longer identical-build control](evidence/checkpoint-screen-2026-12-26/jobs-bulk-long.json) increased each job count fivefold, to 10,000 single-item dispatches and 100,000 jobs for each other batch size. All 30 admission checks passed. The full-batch spread narrowed to 0.947–1.060. Single-item pairs varied from 0.762 to 1.130 and 100-item pairs from 0.916 to 1.468. Longer runs alone did not make this host suitable for a 5% decision.

### PostgreSQL finish replies

PostgreSQL already writes plain job finishes in sets after deciding each item. SQLite groups updates and ordered inserts. Redis groups receipt and sorted-set writes by key. The remaining Redis job writes address different keys. The [PostgreSQL experiment](../../eng/bench-compare/finish-reply.py) tried reusing the ordered JSON array from `rw_finish_plain_v1` for batches containing only new plain finishes. It leaves replay and mixed branches in place. Both versions passed the [injected rollback and replay checks](../../eng/bench-compare/finish-reply-check.sql), including the exact order of per-job results.

Run `python3 eng/bench-compare/finish-reply.py NEW_DIRECTORY` on a Docker host. It installs the [fixture](../../eng/bench-compare/finish-reply.sql) in a private PostgreSQL 18 instance. Each arm uses a fresh clone, 25 warm-ups and 300 timed commits through one psql connection. The timings include lookup, reply transfer over a Unix socket and commit. They exclude the worker and remote network. The script verified the job, attempt, receipt and event counts for 318,500 finishes across 60 arms including warm-ups.

| Batch | Median jobs/s before / after | Identical-build rate ratio | Candidate rate ratio | CPU per job ratio | p99 ratio |
| --- | ---: | ---: | ---: | ---: | ---: |
| 1 | 361 / 371 | 1.049 | 1.039 | 0.958 | 0.981 |
| 16 | 1,522 / 1,529 | 1.010 | 0.991 | 1.008 | 0.973 |
| 32 | 1,610 / 1,430 | 1.101 | 1.012 | 0.987 | 0.949 |

Ratios are medians of five paired measurements per size, calculated separately from the arm medians. No size showed a ten-percent throughput improvement. The 32-item controls also varied too much to attribute a small change to the patch. Leave the released functions unchanged. See [measurements](evidence/checkpoint-screen-2026-12-26/finish-reply.csv) and [input hashes and ratios](evidence/checkpoint-screen-2026-12-26/finish-reply.json).

### Redis worker selection

With `--redis-probe`, compare `redis:leanClaimScans` to `redis:answered:reserve_and_begin` for coverage, then compare `redis:supportedCandidates` with `redis:unsupportedCandidates`. These count pending or retrying jobs the lean path actually read, including no-work scans. Generic fallbacks and replayed replies have no trailer. The trailer is outside the receipt.

An eight-run workflow smoke check made seven lean scans, read eight supported candidates and read no unsupported candidates. In the mixed-contract fixture, a single-contract worker skipped all twelve unrelated jobs through its existing contract index. A two-contract worker read all twelve before finding its one supported job. The fixture establishes that the counters distinguish these paths. It does not establish that unsupported jobs dominate a representative queue. Keep the selection algorithm unchanged pending that evidence.

### Runtime and driver compatibility

These two experiments apply independently to the development tree **with** named stops. Use a disposable checkout for each, restore its lock files and build the Release workload. Automatic preparation stays disabled in both. The selected PostgreSQL migration, data source, workflow control and renewal tests passed 37/37 in each experiment.

- [Runtime experiment](evidence/checkpoint-screen-2026-12-26/runtime11.patch) targets .NET 11 with SDK 11.0.101. Remove redundant references supplied by the framework, append runes directly, parse replay JSON without an undisposed document and cancel the drain sampler timeout. For a runtime-only comparison, run the *same* net10.0 workload with each runtime via `dotnet --fx-version`. A net11.0 rebuild also changes the compiler and dependencies.
- [Driver experiment](evidence/checkpoint-screen-2026-12-26/npgsql11.patch) stays on .NET 10. [Npgsql 11.0.0](https://www.nuget.org/packages/Npgsql/11.0.0) needs logging and dependency injection abstractions 11 and removes the multiplexing connection option. Keep the two abstraction packages matched on the control arm when measuring driver throughput.

The archived driver patch also contains a dashboard dependency change from that experiment. To keep the current dashboard pin when applying it independently, omit that hunk on a fresh copy.

```sh
e=docs/reports/evidence/checkpoint-screen-2026-12-26
awk '/^@@ -34,7 / {skip=1} /^--- / {skip=0} !skip' "$e/npgsql11.patch" | git apply -
```

These are compilation and functional results only. Neither experiment changes the distributed packages or establishes a speed gain.

### Returning unstarted work

Apply the [reservation experiment](evidence/checkpoint-screen-2026-12-26/reserve-ahead.patch) after the [pressure experiment](evidence/checkpoint-screen-2026-12-26/claim-pressure.patch). Compare the same fixed pool and `--claim-ahead` count with and without `--reserve-ahead`. The latter limits combined reserve-and-begin batches to normal capacity and acquires extra work as individual reservations. An extra reservation waits for a slot before Begin. On graceful shutdown the existing ownership-checked release path returns it without charging an execution.

All 68 worker-engine tests passed. Two cases hold the only slot, then either release it and see one invocation or drain the worker and see the unstarted reservation returned with zero invocations. An abrupt process kill still needs lease recovery. The cost of the extra store calls still needs a paired throughput test. The experiment keeps the public defaults unchanged.

### PostgreSQL worker crashes with 32 extra claims

The [eight diagnostic runs](evidence/checkpoint-screen-2026-12-26/claim-crashes.json) compared the pressure check alone with the same check plus reserved-only extra jobs. Each arm used a fresh PostgreSQL 18.7 server with fsync, synchronous commit and full-page writes. At 100 offers/s the worker had 16 slots. At 500/s it had 64. Two kills split the minute into three processes. The third drained the store. The table shows jobs with a durable success, explicit refusals in the offer snapshots, handler repeats, reservations abandoned before Begin and the longer of the two times from a kill to completion of all jobs it held.

| Handler | Offers/s | Extra claims | Succeeded | Refused | Repeated | Abandoned before Begin | Last held job |
| --- | ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 50 ms | 100 | Pressure check | 6,005 | 0 | 18 | 0 | 70.5 s |
| 50 ms | 100 | Reserve only | 6,004 | 0 | 14 | 0 | 67.1 s |
| 50 ms | 500 | Pressure check | 30,022 | 0 | 72 | 0 | 72.3 s |
| 50 ms | 500 | Reserve only | 30,025 | 0 | 73 | 0 | 70.4 s |
| 200 ms | 100 | Pressure check | 6,004 | 0 | 32 | 0 | 71.9 s |
| 200 ms | 100 | Reserve only | 6,004 | 0 | 36 | 64 | 69.4 s |
| 200 ms | 500 | Pressure check | 30,017 | 0 | 136 | 0 | 83.7 s |
| 200 ms | 500 | Reserve only | 30,019 | 1 | 135 | 2 | 81.8 s |

The dispatch loop continues briefly after each pre-kill snapshot. Its totals can differ from the final ledgers. Reconciliation matched all 144,085 producer receipts to successful jobs. Another 15 jobs committed without a receipt and succeeded. Each of the 144,100 jobs had exactly one successful attempt and the ledger tied all 516 repeated handler invocations to a crash. This does not imply exactly-once external effects. The only recorded refusal was local capacity at 500/s with 200 ms handlers, one in 30,006 scheduled offers in the snapshots (0.0033%).

The 50 ms cases did not exercise a killed, unstarted reservation. With 200 ms handlers the reservation variant abandoned 66 such attempts. Each had a null execution number and its job ultimately had one execution. The longest of these attempts lasted 74.759 s from reservation to expiry. A graceful return of an unused ticket does not solve crash recovery. These are single safety diagnostics with no timing qualification. The worker defaults stay unchanged.

To reproduce, build the workload with both experimental patches above. Run each case on a new private database. Set `RATE`, `SLOTS` and `JOB_MS` from the table. Use `--reserve-ahead` only for the reserve-only column. Keep the output directory so the job and attempt ledgers remain available.

```sh
DOTNET_gcServer=1 dotnet "$DLL" bench --store postgres --mode steady --seconds 60 \
  --crash-cycles 2 --drain-store-seconds 300 --conn "$PG" --db s7bench \
  --slots "$SLOTS" --rate "$RATE" --calls 16 --producer-calls 8 --job-ms "$JOB_MS" \
  --payload 1024 --claims-in-flight 1 --claim-ahead 32 --sqlite-keep --out "$OUT/result.json"
```

Check `reconciliation` and each segment ledger, including the two killed segments. Join the final load queue's `runwick.jobs` and `runwick.job_attempts` on application and job ID. Compare job state and execution count with `jobs.jsonl`. Check the outcome, execution number and timestamps of every reservation in order. A successful driver exit alone does not establish a pass.

### SQLite admission pressure at 500 ordinary jobs/s

The [ordinary-job screen](ordinary-job-screen-2026-12-26.md) found local capacity refusals at 500 offers/s. A separate [instrumented run](evidence/checkpoint-screen-2026-12-26/sqlite-admission.json) distinguishes a full local wait queue from the one-second wait expiring. Each diagnostic offered 15,001 jobs over 30 seconds. All admitted jobs finished. Neither observed a SQLite busy conflict.

| Producer slots | Wait queue bound | Queue full | Wait expired | Completed | Writer groups ≥10 ms | Longest writer group |
| ---: | ---: | ---: | ---: | ---: | ---: | --- |
| 16 | 64 | 0 | 0 | 15,001 | 97 | FinishMany, 40.43 ms |
| 8 | 64 | 105 | 0 | 14,896 | 93 | Dispatch, 47.84 ms |

The queue filled on the eight-slot profile. The measurements do not identify which earlier writer operations delayed those calls. Increasing the configured queue size can move delay into acceptance latency. Leave the defaults unchanged. This test cannot explain the earlier incident on a different profile at four mixed offers per second.

To repeat, use the Release workload with `bench --store sqlite --mode steady --rate 500 --seconds 30 --calls 16 --workers 16 --producer-calls 8 --payload 1024 --sqlite-writer-probe`. The output includes `admission.queueFull`, `admission.waitExpired` and the longest writer groups. Caller cancellation counts as neither kind of refusal.

### Short steady smoke after adding admission counters

The [18 scenario C samples](evidence/checkpoint-screen-2026-12-26/steady-smoke.csv) used `wf22.sh STORE c 1 --quick` with 16 slots, eight producer calls, 30 offers/s for eight seconds and two seconds of warm-up. Each run accepted and finished all 240 offers. No queue filled, no admission timed out, no authority was lost and all safety checks passed.

The summary exited nonzero on each store. Five PostgreSQL, two SQLite and one Redis samples missed the 99% in-window threshold. In each miss, 175 to 178 of 180 measured offers finished by the cutoff. The remaining offers finished during drain. The short window is sensitive to its final few offers. Keep these misses visible and use the longer capacity protocol for rate decisions.

## Telemetry and lease margin

The [listener measurements](evidence/checkpoint-screen-2026-12-26/telemetry.txt) used the Release contract suite with `RUNWICK_WF_OBS11=1` on this shared host. The six cases reconciled their samples. Timing enforcement was off, so the test exit code cannot establish the 90% throughput floor. Workflow samples used 16 slots and 300 preloaded one-step runs after a 30-run warm-up. The order was off, on, on, off.

| Store | Ordinary jobs, best on / best off | Workflow on / off pairs | Geometric mean | Lowest measured workflow margin with listeners |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL | 94.9% | 88.0%, 50.1% | 66.4% | 49.75 s |
| Redis | 90.5% | 108.8%, 109.1% | 108.9% | 49.88 s |
| SQLite | 118.4% | 122.4%, 93.4% | 107.0% | 49.90 s |

All workflow measurements exceeded the 25-second stop margin. PostgreSQL missed the throughput floor in both pairs. Its second pair recorded 89.97 workflows/s with listeners and 179.68 without. The two off samples on SQLite also varied from 189.86 to 297.17 workflows/s. These short samples do not isolate the cost of telemetry. The release gate stays open.

### Isolating measurement noise

The original ordinary-job timer stopped when handlers returned, before the worker confirmed storage. Its five-second time filter could include earlier attempts from a warm-up or another arm. The [updated contract test](../../tests/Runwick.Contract.Tests/TelemetryOverheadContractTests.cs) tracks dispatch IDs, checks each handler ran once and times the last unique settlement. It reports separate execution and settlement percentiles and checks the same minimum lease margin rule for ordinary jobs and workflows. This changes the end of the ordinary-job measurement. The workflow timer already used settlements.

The follow-up used [one Release build](evidence/checkpoint-screen-2026-12-26/obs11.sha256). The first six cases used 300 jobs or workflows per arm. Each longer series used four arms of 1,500 workflows after a 30-workflow warm-up. The control kept listeners off in all four positions. Its ratios use the same second over first and third over fourth order as the listener comparison.

| Store | [Jobs, best on / off](evidence/checkpoint-screen-2026-12-26/obs11-default.txt) | Workflows, 300 on / off | [1,500 off / off](evidence/checkpoint-screen-2026-12-26/obs11-control.txt) | [1,500 on / off](evidence/checkpoint-screen-2026-12-26/obs11-listeners.txt) | Lowest margin with listeners at 1,500 |
| --- | ---: | ---: | ---: | ---: | ---: |
| PostgreSQL | 131.1% | 87.0% | 58.7% | 97.4% | 49.66 s |
| Redis | 116.2% | 101.7% | 98.8% | 81.0% | 49.78 s |
| SQLite | 84.4% | 97.9% | 90.6% | 87.7% | 49.87 s |

All 12 test cases reconciled work and all measured margins exceeded their stop thresholds. Throughput enforcement stayed off on this host. PostgreSQL varied from 95.88 to 196.20 workflows/s with listeners disabled throughout, so the earlier 66.4% ratio cannot be attributed to telemetry alone. Redis missed the long-run floor in both pairs, despite closely matched controls. SQLite missed the floor on ordinary jobs and the longer workflow comparison. Keep these misses open.

To reproduce, set `RUNWICK_WF_OBS11=1` and run the Release Contract suite with `--filter FullyQualifiedName~TelemetryOverheadContractTests` and detailed console logging. For longer workflow samples, filter on `Workflow_activation_telemetry_overhead_and_lease_margin`, set `RUNWICK_WF_OBS11_COUNT=1500` and run with `RUNWICK_WF_OBS11_LISTENER=off` then `on`. The diagnostic modes reject `RUNWICK_OBS11_ENFORCE=1` to prevent it from qualifying a build.

### Separating Redis spans from measurements

A [Redis-only repeat](evidence/checkpoint-screen-2026-12-26/obs11-redis-parts.txt) on the [updated harness](evidence/checkpoint-screen-2026-12-26/obs11-redis-parts.sha256) alternated the listener configuration against disabled listeners in the same four positions as above. Each run checked 1,500 unique settlements per measured arm. The diagnostic modes check that only the requested listener saw workflow data.

| `RUNWICK_WF_OBS11_LISTENER` | First pair | Reverse pair | Geometric mean |
| --- | ---: | ---: | ---: |
| `off` | 0.990 | 1.039 | 1.015 |
| `spans` | 1.036 | 0.705 | 0.855 |
| `metrics` | 1.230 | 1.059 | 1.142 |
| `on` | 1.234 | 1.003 | 1.112 |

The earlier 81.0% result did not repeat with both listeners. The two span-only arms varied from 286.52 to 142.40 workflows/s. The independent pairs disagree about the size and direction of the effect. No production telemetry was removed or sampled down. Recheck on an isolated reference host before enforcing the 90% requirement.

## Ordinary jobs relative to v0.3.0

WF22 A uses the tagged v0.3.0 control and two profiles of the development build. “Off” leaves workflows unregistered and “idle” registers them without starting workflows. Each round drained 20,000 jobs, then offered 100/s for 60 seconds at each slot count. All profiles used eight producer slots. The table gives median drain throughput in jobs/s and median dispatch-to-confirmed-finish p99 in ms. Ratios compare each arm with its control in the same round before taking the median. Lower is better for latency. The separate [v0.4.0 comparison](ordinary-job-screen-2026-12-26.md) covers more job profiles.

| Store and samples | Slots | Control/s | Off/s | Idle/s | Control p99 | Off p99 | Idle p99 |
|---|---:|---:|---:|---:|---:|---:|---:|
| [PostgreSQL](evidence/checkpoint-screen-2026-12-26/wf22-a-postgres.csv) | 16 | 898.1 | 936.8 (1.009×) | 892.3 (0.948×) | 87.7 | 89.5 (0.984×) | 117.5 (1.352×) |
| PostgreSQL | 64 | 1,882.4 | 2,043.3 (1.089×) | 1,967.6 (0.9496×) | 104.9 | 106.1 (0.968×) | 90.2 (0.973×) |
| [Redis](evidence/checkpoint-screen-2026-12-26/wf22-a-redis.csv) | 16 | 1,047.4 | 1,054.5 (0.947×) | 1,073.8 (1.002×) | 62.4 | Incomplete | 66.7 (1.092×) |
| Redis | 64 | 1,938.8 | 1,995.2 (1.012×) | 1,954.1 (1.008×) | 75.9 | 68.7 (0.905×) | Refusals |
| [SQLite](evidence/checkpoint-screen-2026-12-26/wf22-a-sqlite.csv) | 16 | 1,194.5 | 1,030.5 (0.868×) | 1,127.7 (1.007×) | 90.3 | 82.2 (0.970×) | 89.3 (1.013×) |
| SQLite | 64 | 2,088.4 | 1,542.1 (0.848×) | 1,694.8 (0.805×) | 85.7 | 90.3 (0.983×) | 89.8 (1.000×) |

[PostgreSQL](evidence/checkpoint-screen-2026-12-26/wf22-a-postgres.json) finished all 780,005 jobs without refusals. The idle profile narrowly missed the 95% threshold at both slot counts and exceeded the 110% p99 ceiling at 16 slots.

[Redis](evidence/checkpoint-screen-2026-12-26/wf22-a-redis.json) finished all 779,853 admitted jobs. The unregistered 16-slot profile missed the 95% drain threshold. The fifth steady round failed two checks despite successful process exits. With workflows registered and idle at 64 slots, 152 of 6,001 offers were refused locally. The 64-place wait queue filled 89 times and 63 waits reached the one-second limit. All 5,849 accepted jobs finished. With registration off at 16 slots all 6,000 jobs finished but only 5,999 latency samples were recorded. Both failed samples remain in the CSV.

The old receipt and completion callbacks could each check an empty dictionary before publishing their own timestamp. The [updated recorder](../../tests/Runwick.Harness/Timing/DispatchTimings.cs) atomically publishes the first callback in one dictionary. The opposite callback consumes the pair, preserving the original dispatch start time even when the finish arrived first. This change only affects measurement.

[One follow-up Redis round](evidence/checkpoint-screen-2026-12-26/wf22-clock-redis.csv) using the [updated build](evidence/checkpoint-screen-2026-12-26/wf22-clock-redis.json) recorded 36,000 steady samples for 36,000 offers with no refusals. The four candidate samples and two release controls each captured all 6,000 calls. The two callback-order tests passed, including 10,000 concurrent pairs. This run cannot establish the cause of the earlier missing sample or rule out future admission misses.

[SQLite](evidence/checkpoint-screen-2026-12-26/wf22-a-sqlite.json) finished all 780,004 jobs without refusals. Both 64-slot profiles and the unregistered 16-slot profile missed the 95% drain threshold. The 16-slot idle ratio ranged from 0.809× to 1.272×. The shared host and identical-build variation prevent assigning a cause to the differences. Pickup tracing requires a separate run.

## Jobs and workflows in the same build

WF22 B compares 20,000 ordinary jobs to 20,000 one-step, 2,000 ten-step and 200 hundred-step workflows. Each arm ran five times with 16 slots, eight producer calls, two seed callers and 128-byte step results. The table shows median jobs/s and committed steps/s. Parentheses give the median of the five ratios to the job arm in the same round. Only the one-step column is also a workflow completion rate.

| Store and samples | Jobs | One step | Ten steps | Hundred steps |
|---|---:|---:|---:|---:|
| [PostgreSQL](evidence/checkpoint-screen-2026-12-26/wf22-b-postgres.csv) | 995.0 | 212.2 (0.215×) | 829.7 (0.838×) | 1,031.8 (1.067×) |
| [Redis](evidence/checkpoint-screen-2026-12-26/wf22-b-redis.csv) | 1,080.2 | 215.9 (0.205×) | 636.1 (0.626×) | 912.6 (0.841×) |
| [SQLite](evidence/checkpoint-screen-2026-12-26/wf22-b-sqlite.csv) | 1,249.5 | 208.4 (0.168×) | 1,032.0 (0.819×) | 1,484.6 (1.212×) |

PostgreSQL (0.179–0.232×), Redis (0.163–0.266×) and SQLite (0.153–0.176×) missed the 0.75× one-step target in every round. All 60 arms drained and passed the safety checks. The rates exclude seeding. The [PostgreSQL](evidence/checkpoint-screen-2026-12-26/wf22-b-postgres.json), [Redis](evidence/checkpoint-screen-2026-12-26/wf22-b-redis.json) and [SQLite](evidence/checkpoint-screen-2026-12-26/wf22-b-sqlite.json) manifests record the precise development binaries because the commit alone omits local changes. Each CSV includes result hashes and one-minute host load before and after each arm. Other processes, including functional builds and browser checks, shared this host. Timing runs used the benchmark lock. Treat the results as screens.

## Timers with parked runs

WF22 D fully parked 1,000 or 100,000 waiting runs, then exercised 100 timers with 30 seconds of lead time and 20 early signals. The table shows due-to-claim p99 in ms, with the smaller population first in each cell. The second round ran the larger population first. The limit is a 20% increase.

| Samples | First round | Increase | Reverse order | Increase |
|---|---:|---:|---:|---:|
| [PostgreSQL](evidence/checkpoint-screen-2026-12-26/wf22-full-d-postgres.csv) | 466.9 → 534.2 | 14.4% | 544.7 → 663.1 | 21.7% |
| [Redis](evidence/checkpoint-screen-2026-12-26/wf22-full-d-redis.csv) | 425.3 → 414.2 | −2.6% | 528.0 → 461.6 | −12.6% |
| [SQLite](evidence/checkpoint-screen-2026-12-26/wf22-full-d-sqlite.csv) | 539 → 502 | Invalid | 460 → 614 | Invalid |
| [SQLite after the list fix](evidence/checkpoint-screen-2026-12-26/wf22-verify-d-sqlite.csv) | 386 → 509 | 31.9% | 475 → 474 | −0.2% |

[SQLite](evidence/checkpoint-screen-2026-12-26/wf22-full-d-sqlite.json) reached 100,000 parked runs twice. Each time all 100 timers and 20 early signals resumed, but the management query for completed IDs timed out after the count check. Both samples exited with code 1. The raw aggregate flag was true before the exception. The CSV counts both as incomplete and the updated workload clears that flag on exceptions.

[PostgreSQL](evidence/checkpoint-screen-2026-12-26/wf22-full-d-postgres.json) exceeded the limit in the second round. Both rounds passed all safety checks. [Redis](evidence/checkpoint-screen-2026-12-26/wf22-full-d-redis.json) stayed inside the limit in both orders and passed all safety checks. Two rounds screen for a scaling problem and cannot confirm a speed change.

### SQLite completed pages

The creation index orders runs but has no state. To find a few completions it can open every run, including pages holding workflow inputs. [The first experiment](evidence/checkpoint-screen-2026-12-26/sqlite-completed-probes.txt) used the covering statistics index for all completed pages. This lowered the sparse median from 2,681 ms to 14 ms but raised the 99,000-match case from 33 ms to 49 ms. That version was discarded.

The candidate bounds the ordered scan to the newest 2,048 keys after the cursor. If it cannot fill the page, the same read snapshot selects IDs from the statistics index and loads the matching heads. The one-second reader deadline covers both statements. Attribute, ID, overdue and wait-kind queries keep their existing plans. No index or write was added.

The [query harness](evidence/checkpoint-screen-2026-12-26/sqlite-completed.py) measures a page of up to 201 heads from 100,000 runs with 1 KiB inputs. The primary metric is sparse page latency. Initial single-call probes varied around the 5% regression limit on dense pages, so the [longer screen](evidence/checkpoint-screen-2026-12-26/sqlite-completed.csv) used 25 and 150 pages per dense sample. Every page matched the original rows in order. With the workload's SQLite 3.53.3 shared library preloaded, five alternating pairs preceded seven fresh pairs. Ratios below compare elapsed time within each pair. The control compares the original query with itself.

| Completed runs | Control | Screen | Original median, ms | Candidate median, ms | Seven-pair ratio |
|---:|---:|---:|---:|---:|---:|
| 120 | 0.969× | 0.026× | 3,147.0 | 82.5 | 0.027× |
| 99,000 | 1.061× | 0.954× | 33.2 | 32.8 | 0.990× |
| 100,000 | 0.974× | 0.995× | 7.0 | 6.6 | 0.994× |

The sparse query fits the deadline in this test. The 99,000-match control missed the noise threshold. Small changes to dense pages remain inconclusive.

[Both full retries](evidence/checkpoint-screen-2026-12-26/wf22-verify-d-sqlite.json) now reconciled the exact 120 completions at both sizes, including the oldest signalled runs. The first pair missed the 20% wake limit. The second stayed inside it. The two large seeds still logged presence and retention warnings. Browser checks and builds shared the machine during part of the first seed, and a build overlapped part of the second. These retries verify the read under load. Timer scaling remains inconclusive.

## Replay with archived history

WF22 E starts 100 runs per archive arm with ten active checkpoints. It supersedes the tail once or ten times, then measures signal-to-resume p99 in milliseconds on a fresh worker and again on the warm worker. Each cell gives the median of five rounds. Ratios compare ten archives with one in the same round. The target is at most 1.10×. The separate active-history arms increase from 1 to 1,000 checkpoints. Their run counts differ, so use those arms to examine page counts and memory.

| Samples | Cold, one | Cold, ten | Paired ratio | Warm, one | Warm, ten | Paired ratio |
|---|---:|---:|---:|---:|---:|---:|
| [PostgreSQL](evidence/checkpoint-screen-2026-12-26/wf22-replay-postgres.csv) | 701.0 | 639.4 | 0.748× | 843.7 | 541.3 | 0.679× |
| [Redis](evidence/checkpoint-screen-2026-12-26/wf22-replay-redis.csv) | 421.7 | 441.4 | 1.083× | 473.0 | 516.0 | 1.091× |
| [SQLite](evidence/checkpoint-screen-2026-12-26/wf22-replay-sqlite.csv) | 635.2 | 474.3 | 0.780× | 198.5 | 180.7 | 0.850× |

[PostgreSQL](evidence/checkpoint-screen-2026-12-26/wf22-replay-postgres.json) passed all 40 safety checks. The archived p99 ratios ranged from 0.630× to 1.039× cold and 0.462× to 0.979× warm.

[Redis](evidence/checkpoint-screen-2026-12-26/wf22-replay-redis.json) passed all 40 safety checks, but the first 100-way keyed case reported a negative cold allocation delta. The validator rejected that sample. An interruption after two complete rounds required restarting the third round on the same disposable Redis server after verifying image, arguments and file hashes. Archive ratios ranged from 0.490× to 1.367× cold and 0.604× to 1.774× warm. Both medians were inside the 1.10× target, with individual misses. A [separate extra round](evidence/checkpoint-screen-2026-12-26/wf22-recheck-e-redis.csv) with the [same binaries](evidence/checkpoint-screen-2026-12-26/wf22-recheck-e-redis.json) passed all eight samples, including 2,076,406 allocated bytes per cold run at fan-out 100. It does not replace the original result.

[SQLite](evidence/checkpoint-screen-2026-12-26/wf22-replay-sqlite.json) passed all 40 safety checks, including the 32- and 100-way keyed cases. The archive ratios ranged from 0.644× to 0.813× cold and 0.660× to 0.980× warm. The active-history arms recorded 3, 3, 9 and 65 cold reads per run at 1, 10, 100 and 1,000 checkpoints respectively. The warm pass needed one more read at each size. The worker reads results in pages of 16. This experiment does not isolate decoding time.

### Separating decoding from store reads

The [original replay probe](evidence/checkpoint-screen-2026-12-26/replay-probe.patch) predates the per-host JSON codec. For the current tree, use the [updated probe](evidence/checkpoint-screen-2026-12-26/replay-compatible.patch) in an isolated build. The [eight checks](evidence/checkpoint-screen-2026-12-26/replay-compatible.json) covered four report cases and one bounded replay each in memory and on the three stores. Run the E matrix separately per store. Keep the instrumented binary out of throughput comparisons.

```sh
WF22_EXTRA=--replay-probe bash eng/bench-compare/wf22.sh sqlite e 1 --evidence "$OUT/sqlite"
jq -e '.safety.pass and .coldReplay.complete and .warmReplay.complete' "$OUT/sqlite"/r1-*.json
jq -r '.coldReplay.samples[] | [.signalToResumeMs,.signalToClaimStartMs,.claimMs,.stepMetadataMs,.stepJson.elapsedMs,.stepPages.dataRequests,.stepPages.elapsedMs] | @tsv' "$OUT/sqlite/r1-resume-k1000.json"
```

Each cold and warm sample follows one signal to its matching marker. The probe checks the values, reads and bytes against the workflow and activation telemetry. Claim time includes metadata mapping. Step JSON time covers decoding the result at handover. Page time starts after acquiring the read slot. Parallel calls can overlap, so adding their times can exceed wall time. Data requests count value queries and exclude transaction control, owner checks and retries. The probe records no payloads.

The [instrumented round](evidence/checkpoint-screen-2026-12-26/replay-profile.json) finished all eight cases on each store. Each store completed 760 workflows and produced 1,520 valid resume samples. The following times are medians in milliseconds for the 20 runs with 1,000 saved steps. A cold resume uses a new worker. A warm resume uses the same worker after another signal.

| Store | Worker | Signal to resume | Before claim | Claim | Map step metadata | Read step pages | Decode step results |
| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: |
| PostgreSQL | Cold | 2,606.23 | 248.09 | 80.35 | 0.91 | 2,055.84 | 3.32 |
| PostgreSQL | Warm | 2,894.76 | 119.13 | 95.55 | 0.77 | 2,437.29 | 1.80 |
| Redis | Cold | 1,643.61 | 64.54 | 267.26 | 21.36 | 913.39 | 2.25 |
| Redis | Warm | 1,277.41 | 109.68 | 135.59 | 21.19 | 699.83 | 1.66 |
| SQLite | Cold | 558.37 | 158.13 | 116.87 | 2.16 | 296.78 | 0.81 |
| SQLite | Warm | 370.53 | 193.56 | 21.60 | 2.04 | 124.66 | 0.82 |

All stores made 63 step-value requests for 1,000 results cold and 1,001 warm. Both fan-outs of 32 and 100 needed seven requests for the 100 saved results. Increasing archived tails from one to ten kept the active step bytes at 1,300 cold and 1,301 warm. Every 100-run archive arm recorded 300 history reads cold and 400 warm, including claims and messages.

The archive p99 ratios for ten tails versus one were 1.013 cold and 1.068 warm on PostgreSQL, 0.715 and 0.639 on Redis, and 0.812 and 0.671 on SQLite. These are single instrumented pairs under varying host load. They do not establish the 10% limit. On this payload, time spent reading pages was much larger than time spent decoding the results on all three stores. Leave the cross-activation cache out and investigate the cost of a fenced page read.

### PostgreSQL ownership checks for replay

The [isolated provider](evidence/checkpoint-screen-2026-12-26/page-fence-driver.patch) sends two statements together. The first takes a shared lock on the running workflow owned by this attempt. The second checks the job lease against the database clock after the lock is acquired. The client must see a row from each statement before sending the value query. The read still takes at most 16 step results, keeps at most 4 MiB of prefetched values and allows four reads per activation.

The [wire checks](evidence/checkpoint-screen-2026-12-26/page-fence-tests.patch) counted four client Sync messages on the original driver and three on the candidate. Each also sent one separate commit and received its acknowledgement. This cut exchanges from five to four for a step page, a wait and a consumed message. A wrong owner and a lease expiring during lock acquisition both sent zero value queries. A deliberately blocked value read kept the shared lock and allowed a renewal. Losing the commit reply withheld the page until a new fenced read succeeded.

The [results](evidence/checkpoint-screen-2026-12-26/page-fence-results.json) cover six focused checks on each of PostgreSQL 16, 17 and 18, plus 40 safety, fault and telemetry checks on 18. Apply the test patch first to reproduce the three failing wire counts, then add the provider patch. A full rebuild also changed the harness and test assembly hashes. Repeating the original provider with the candidate's test binaries reproduced the three wire failures and three passing safety cases. Only `Runwick.Postgres.dll` differed among the 235 files in this comparison.

The second statement looks up the locked run again by ID. The extra database work could offset the saved exchange. Leave the patch isolated until the paired replay, competing-work and renewal measurements pass.

## Management reads during workflow execution

WF22 F alternated two rounds of workers alone and workers with 20 viewers polling every five seconds, plus statistics and version comparison. Each arm ran 20,000 one-step workflows or 6,666 three-step workflows. The ratios divide workflow completions per second with viewers by the matching run without viewers. These are service calls. The [browser measurements](dashboard-run-page-2026-12-26.md) include page rendering.

| Store | One step, rounds 1 / 2 | Three steps, rounds 1 / 2 | Worst list or detail p95 / p99, ms | Compare p95 range, ms |
| --- | ---: | ---: | ---: | ---: |
| [PostgreSQL](evidence/checkpoint-screen-2026-12-26/wf22-full-f-postgres.csv) | 1.310 / 1.316 | 0.898 / 1.038 | 40.8 / 75.3 | 255–319 |
| [Redis](evidence/checkpoint-screen-2026-12-26/wf22-full-f-redis.csv) | 0.988 / 0.934 invalid | 1.094 / 1.005 | 12.4 / 72.1 | 504–1,317 |
| [SQLite](evidence/checkpoint-screen-2026-12-26/wf22-full-f-sqlite.csv) | 0.995 / 1.117 | 1.067 / 0.898 | 8.3 / 19.2 | 412–1,268 |

All 24 arms passed workflow safety checks. One Redis Compare call raised `ManagementUnavailableException` in the second one-step run. The viewer loop was incomplete even though its history-read error counter was zero. Keep that arm invalid. List and detail stayed inside both page budgets, but Compare exceeded 250 ms on all stores. Two three-step rounds fell below the 0.90 throughput floor. These shared-host results are inconclusive. Functional tests overlapped part of the screen and two rounds cannot establish a stable ratio.

### Reading comparison steps in batches

Compare can read up to 20 histories per side to match steps. The [SQLite patch](evidence/checkpoint-screen-2026-12-26/sqlite-alignment.patch) groups current step attempts in one read transaction per side. The [Redis patch](evidence/checkpoint-screen-2026-12-26/redis-alignment.patch) projects just the alignment fields with one bounded script per side. Both recheck ownership, completion and expiry. The [focused suites](evidence/checkpoint-screen-2026-12-26/stop-and-alignment-tests.txt) included the two provider experiments and the late stop tests. The performance screen froze the workload and core before the late stop fix and swapped only the driver DLL. See the [SQLite hashes](evidence/checkpoint-screen-2026-12-26/sqlite-alignment.sha256) and [Redis hashes](evidence/checkpoint-screen-2026-12-26/redis-alignment.sha256).

The [driver](../../eng/bench-compare/wf-alignment-pairs.sh) ran 1,000 one-step workflows with 20 viewers polling every second. Each side has 500 runs, below the threshold for a separate count query. This isolates a smaller population than the full screen. Compare p95 was the primary measure. There were few calls in each arm, so this percentile is sensitive to individual slow calls. Absolute columns show medians across arms. Changes are medians of the within-pair differences in percent.

| Store and phase | Compare p95 before / after, ms | Compare p95 change | Completions/s change | Claim p99 change |
| --- | ---: | ---: | ---: | ---: |
| SQLite identical builds | 129.9 / 129.2 | +0.3% | +1.5% | −21.1% |
| SQLite five pairs | 117.1 / 130.7 | +11.4% | −14.3% | +19.9% |
| Redis identical builds | 427.2 / 399.8 | −14.5% | −2.9% | −22.5% |
| Redis five pairs | 441.4 / 365.3 | −17.2% | +1.0% | −16.0% |
| Redis seven fresh pairs | 412.6 / 415.4 | +4.4% | −9.1% | +4.7% |

SQLite Compare was slower in all five pairs. Redis had a promising median, but the same binaries differed by 14.5% in the controls. Redis failed to repeat the improvement in seven fresh pairs. Both experiments reduced the number of management history reads, but neither met the performance rules. All 54 arms completed 1,000 workflows each with complete viewer loops and passing safety checks. Both changes were removed from the product and retained as patches. The [per-arm measurements](evidence/checkpoint-screen-2026-12-26/alignment.csv) include call counts, worker throughput, read latencies and safety status.

### Finding older completions for SQLite Compare

Compare first inspects the newest 1,000 matches on each side. If fewer than 20 completed, it may need an older page to align the steps. SQLite normally probes the newest 2,048 rows before falling back to the statistics index. The [experiment](evidence/checkpoint-screen-2026-12-26/sqlite-sparse.patch) skips that probe only for the second lookup. It preserves all filters, including the reader's queue grants.

The [isolated SQL check](../../eng/bench-compare/wf-sqlite-compare.py) verified the same heads and order in each arm. With 10,000 recent ready runs in a population of 20,000, the median time to find the newest 20 completions for both versions fell from 77.76 to 5.80 ms. With every run complete it rose from 1.25 to 5.38 ms. Switching the larger 1,000-run sample to the statistics index would also have hurt at 100,000 rows, from 108.33 to 124.63 ms. See [query samples](evidence/checkpoint-screen-2026-12-26/sqlite-compare.csv).

For the worker screen, run [the viewer driver](../../eng/bench-compare/wf-alignment-pairs.sh) with `sqlite` and `--sparse`. This uses 6,000 one-step workflows, 16 worker slots, eight producer calls and 20 viewers polling every second. The candidate substitutes the matching core and provider [assemblies](evidence/checkpoint-screen-2026-12-26/sqlite-sparse.sha256). The primary metric was Compare p95. Each percentage is the median of paired changes.

| Phase | Compare p95 before / after, ms | Compare p95 change and range | Completions/s change | Detail p95 change | Claim p99 change | Checkpoint p99 change |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| Five identical pairs | 387.18 / 337.04 | −2.73% (−22.09 to +33.07%) | +7.37% | −36.04% | −2.94% | +3.24% |
| Five screening pairs | 474.16 / 241.49 | −44.41% (−64.05 to −40.08%) | +26.36% | −26.67% | −11.42% | −0.10% |
| Seven fresh pairs | 282.96 / 185.95 | −35.10% (−39.26 to −23.57%) | −3.87% | +32.12% | −3.71% | +2.71% |

All [38 arms](evidence/checkpoint-screen-2026-12-26/sqlite-sparse.csv) finished all 228,000 workflows with passing safety checks. A query budget error in control pair 3 and a changed population during screen pair 5 invalidated those viewer loops. Both arms of each pair were replaced. The focused SQLite tests passed 21 cases, including older completions behind 100,000 waits and a hidden queue. One opt-in scale case was skipped.

Compare p95 fell in all 12 valid experimental pairs. The candidate met 250 ms in three of five screens and all seven confirmations. But the median detail p95 rose from 1.13 to 1.27 ms in confirmation. The paired change exceeds the 5% regression guard and the identical-build controls show substantial variation. The effect on other reads is inconclusive. The production path stays unchanged.

## Initial capacity screen

The [capacity samples](evidence/checkpoint-screen-2026-12-26/capacity.csv) used [one frozen Release workload](evidence/checkpoint-screen-2026-12-26/capacity.sha256), 16 slots and eight producer calls. Each five-minute run included 60 seconds of warm-up. Jobs, one-step workflows and alternating mixed offers ran separately at 0 and 10 ms body times. Each row below summarizes six samples at four scheduled offers per second. The p99 columns give the highest of the six measured p99 values.

| Store | Accepted and completed | Measured within window | Acceptance p99 | Confirmed completion p99 |
| --- | ---: | ---: | ---: | ---: |
| SQLite | 7,200 / 7,200 | 5,759 / 5,760 | 34.54 ms | 294.49 ms |
| PostgreSQL | 7,200 / 7,200 | 5,759 / 5,760 | 48.55 ms | 209.51 ms |
| Redis | 7,200 / 7,200 | 5,760 / 5,760 | 42.86 ms | 147.05 ms |

All six profiles on each store passed at this starting rate. There were no refusals, unknown outcomes or authority losses. Two Redis benchmark processes were interrupted. The first incomplete set was discarded. For the second, the first four complete samples were retained and the final two were run from scratch on the same disposable Redis server and verified binary hashes. The six-file ledger passed the normal summary checks. These are lower bounds only.

At eight offers per second, PostgreSQL completed 14,400 of 14,400, with 11,519 of 11,520 measured offers inside the window. An interrupted final mixed sample was rerun on the same disposable server after verifying the original settings and hashes. All six profiles passed.

SQLite completed all 14,400 at eight per second and all 11,520 measured offers in the window. The no-op mixed and 10 ms workflow profiles missed the backlog check. Their median outstanding work rose from zero to 0.5 to one across successive blocks. The latter also missed the 200 ms acceptance budget at 414.07 ms p99. One-minute host load exceeded 50 on eight cores. A separate six-per-second screen passed all six profiles, with 10,800 completed and 8,639 of 8,640 measured offers in the window. Repeat on a quiet machine before attributing these misses to SQLite.

Redis completed all 14,400 at eight offers per second, with all 11,520 measured offers inside the window. All six profiles passed. At 16/s, PostgreSQL and Redis each completed all 28,800 offers and passed all six profiles. PostgreSQL finished 23,032 of 23,040 measured offers inside the window and Redis finished 23,037. Neither had a measured upper bound at that stage.

SQLite also passed all six profiles at 7/s (12,600 completed, 10,080 of 10,080 measured within the window) and 7.5/s (13,500 completed, 10,799 of 10,800 measured within the window). The apparent bracket between 7.5 and 8/s did not hold. At 16/s, SQLite passed all six profiles and completed 28,800 of 28,800 offers. It finished 23,038 of 23,040 measured offers inside the window. Both previously failing profiles had median outstanding counts of zero in all three blocks. The search rejected this inconsistent curve. Keep the 8/s misses and the 16/s passes in the original series. A separate repeat starts at 4/s with the same binaries.

At 32/s PostgreSQL and Redis each completed all 57,600 offers. PostgreSQL finished 46,068 of 46,080 measured offers in the window and Redis finished 46,076. All six profiles passed on each store.

At 64/s both PostgreSQL and Redis completed all 115,200 offers. PostgreSQL finished 92,135 of 92,160 measured offers in the window and Redis finished 92,142. All six profiles passed the capacity criteria on each store. The PostgreSQL 10 ms workflow arm still missed the separate 200 ms acceptance target at 434.00 ms p99. Its scheduled-offer-to-confirmed-completion p99 was 2,955.17 ms.

At 128/s, PostgreSQL crossed the workflow capacity limit in both body profiles. The no-op workflow arm refused 174 of 38,400 offers. The local queue was full 161 times and 13 callers reached the one-second wait limit. The 10 ms workflow arm refused six offers, all at the full queue. Both job and both mixed arms passed. All 230,220 accepted offers completed. The maximum measured acceptance p99 reached 534.68 ms. These counters identify where the refusal occurred. They do not prove which store operation kept slots occupied.

At 96/s, PostgreSQL still refused 128 no-op workflow starts and 41 starts with 10 ms bodies. Of these 169 refusals, 146 came from a full local queue and 23 reached the wait limit. All 172,631 accepted offers completed. The maximum measured acceptance p99 reached 889.51 ms. This was a busier run than 128/s. Both rates missed the workflow gate.

At 80/s, PostgreSQL completed all 143,840 accepted offers and refused 160 workflow starts. There were 83 full-queue refusals and 77 expired waits. No-op workflow completion p99 reached 4,808.83 ms. Both ordinary-job and both mixed profiles passed.

At 72/s, PostgreSQL completed all 129,538 accepted offers. Only the 10 ms workflow arm refused work, with 20 queue-full refusals and 42 expired waits. In the no-op workflow arm, all 21,600 offers finished with acceptance p99 of 61.23 ms and end-to-end p99 of 408.34 ms.

The first 68/s invocation was interrupted during its second arm and was set aside. A fresh PostgreSQL screen at that rate completed 122,400 of 122,400 offers, including 97,894 of 97,920 measured offers within the window. The 10 ms workflow arm passed the capacity criteria at 68/s and missed at 72/s. Its acceptance p99 at 68/s still missed the separate 200 ms budget at 369.11 ms.

The no-op mixed workload at 68/s had median outstanding counts of three, four and five. This is inconsistent with its higher passing observations up to 128/s. The general search stopped. The no-op workflow curve is independent, with a pass at 72/s and a miss at 80/s. A focused search used its midpoint of 76/s and retained every other profile, including the inconsistent mixed series.

At 76/s, PostgreSQL completed all 136,800 offers. Of 109,440 measured offers, 109,417 finished in the window. All six profiles passed the capacity criteria. The no-op workflow arm had acceptance p99 of 75.06 ms and end-to-end p99 of 916.22 ms. The backlog median was four in all three blocks. Its provisional bracket is 76 to 80/s. The 10 ms workflow arm passed above its 72/s miss, which invalidates the apparent 68 to 72/s bracket. Acceptance p99 on that arm still missed the separate latency budget at 229.15 ms.

Redis completed all 230,400 offers at 128/s, with 184,262 of 184,320 measured offers inside the window. The 10 ms mixed arm missed the backlog criterion. Its median outstanding demand grew from 5.5 to 6 to 7, despite no refusals. The five other profiles passed.

At 96/s Redis completed 172,800 of 172,800 offers with 138,210 of 138,240 measured inside the window. All six profiles passed the capacity screen. No-op workflow starts missed the acceptance budget with a p99 of 428.89 ms. The same arm took 1,431.81 ms at p99 from scheduled offer to confirmed completion.

At 112/s, Redis refused 25 no-op workflow starts and 90 no-op mixed offers, all because the local queue filled. Every one of the 201,485 accepted offers finished. The 10 ms mixed workload passed, with median outstanding counts of five throughout. The search stopped because the two no-op workloads that missed at 112/s had both passed at 128/s. This inconsistent curve cannot establish Redis capacity.

The [separate SQLite repeat](evidence/checkpoint-screen-2026-12-26/capacity-repeat.csv) passed all six profiles at 4, 8 and 16/s with 50,400 of 50,400 offers completed. At 16/s, 23,034 of 23,040 measured offers finished in the window. The maximum measured acceptance p99 was 40.86 ms at 8/s and 37.57 ms at 16/s. Earlier misses remain in the original series.

At 32/s the SQLite repeat refused 922 of 9,600 offers on the 10 ms mixed arm. All were one-second local wait expirations, split between 467 jobs and 455 workflow starts. No caller found the local queue full. All 8,678 accepted offers finished. Only 6,949 of 7,680 measured offers completed inside the window. The maximum acceptance p99 reached 1,748.04 ms. The host load was already above 25 on eight cores at the start of this arm. The other five arms each completed all 9,600 offers and passed the capacity screen.

At 24/s, SQLite completed all 43,200 offers with 34,555 of 34,560 measured inside the window. All six profiles passed. The highest acceptance p99 was 13.92 ms.

A queued invocation for SQLite at 28/s was interrupted before any samples started. The fresh run completed all 50,400 offers, including 40,316 of 40,320 measured offers in the window. All six profiles passed. The highest acceptance p99 was 17.33 ms.

At 30/s SQLite completed 54,000 of 54,000 offers, with 43,193 of 43,200 measured offers finishing in the window. All six profiles passed. The highest acceptance p99 was 28.08 ms. The mixed 10 ms workload had one outstanding offer at the median in each block. This puts its passing and missing rates at 30 and 32/s, within 10%. Two separate diagnostics passed at 32/s under lower load, so the bracket needs independent confirmation.

Over the [SQLite repeat](evidence/checkpoint-screen-2026-12-26/capacity-repeat.json), 254,678 of 255,600 offers finished and 922 were refused in 42 arms. Every accepted offer finished, with no unknown outcome or authority loss.

Across the [original search](evidence/checkpoint-screen-2026-12-26/capacity.json), 2,073,814 accepted offers completed and 686 were refused out of 2,074,500 offers in 150 arms. No outcome was unknown and no authority was lost. These totals check accounting only. Each store has its own capacity criteria.

### Repeating the SQLite refusals with writer diagnostics

The 32/s mixed arm above ended with 923 outstanding scheduled offers. Of these, 922 had been refused and one had been accepted and settled after the cutoff. The count alone would overstate the writer queue. There were 730 refusals after warm-up, but the first twenty recorded calls were all in warm-up.

The [first diagnostic](evidence/checkpoint-screen-2026-12-26/sqlite-32-writer.json) used the same binary and workload with `--sqlite-writer-probe`. The one-minute load was 0.22 at the start. All 9,600 offers completed, 7,678 of 7,680 measured finished in the window and acceptance p99 was 11.76 ms. The longest of 67 writer groups lasting at least 10 ms took 123.61 ms. The external sampler started during database initialization and missed the WAL file, so this run has no lock observations.

A separate [diagnostic patch](evidence/checkpoint-screen-2026-12-26/sqlite-offer-trace.patch) records each offer's sequence number, monotonic timestamps and individual writer attempts. Use it on an isolated build with the same arguments, redirect stderr to the log passed to the [scheduler sampler](evidence/checkpoint-screen-2026-12-26/queue-sample.py) and start lock sampling after `sqliteWriterTid` appears. Use the [analyzer](evidence/checkpoint-screen-2026-12-26/queue-analyze.py) with the resulting JSON and scheduler CSV. The [build hashes](evidence/checkpoint-screen-2026-12-26/sqlite-offer-trace.sha256) and [phase summary](evidence/checkpoint-screen-2026-12-26/sqlite-offer-trace.json) are separate from the capacity measurements.

For a repeat, start `python3 eng/bench-compare/wf-sqlite-writer.py "$DB" --wait-ready 30 --seconds 300 --interval-ms 10` at workload startup. The optional wait allows the initializing connection to close and reopen its files. Sampling starts after two checks find the same database, WAL and shared memory files. The Linux sampler pins their identities without taking a database lock, then rejects file replacement during observation. The startup wait is separate from the requested sampling duration.

The second diagnostic completed all 9,600 offers with no retries and at most five admission slots in use. It finished 7,679 of 7,680 measured offers in the window. The writer received 65.18 CPU seconds in 299.82 sampled seconds and spent 0.26 seconds runnable but waiting for CPU. The [lock sampler](evidence/checkpoint-screen-2026-12-26/sqlite-32-locks.json) found the workload holding the writer in 8,771 samples and no holder in 18,723. The timings below cover the entire run. The writer interval ends immediately before publishing the reply and can include work shared by a group.

| Producer | Local wait p99 | Driver lane wait p99 | Writer queue p99 | Writer through reply p99 | Reply to lane release p99 |
| --- | ---: | ---: | ---: | ---: | ---: |
| Job | 0.003 ms | 0.002 ms | 5.002 ms | 5.985 ms | 0.575 ms |
| Workflow | 0.003 ms | 0.002 ms | 5.036 ms | 8.642 ms | 0.473 ms |

Neither diagnostic reproduced the one-second waits. They do not identify the original slow operation or justify changing the producer limit, writer priority or durability.

### Measuring the age of unfinished offers

The frozen capacity build records outstanding counts. A [separate build](evidence/checkpoint-screen-2026-12-26/backlog-smoke.sha256) now also records the oldest outstanding offer's age at each one-second cutoff, using its scheduled arrival even if the caller has yet to reach the store. A [SQLite check](evidence/checkpoint-screen-2026-12-26/backlog-smoke.json) matched ages against counts and the 30/s schedule at all 48 cutoffs. The maximum was 66.67 ms. All 1,440 offers finished and 1,074 of the 1,080 measured offers finished in the window. The 10 ms job arm missed the 99% requirement with 178 of 180. These eight-second runs check the clocks only.

For [sustained confirmation](runwick-performance-scorecards.md#confirming-a-target-rate), the verifier checks three or more independent 20-minute windows for each profile. It reports the oldest age separately from acceptance and completion p99 and keeps unassessed latency budgets visible.

## Sustained windows on the recovery build

The [recovery workload](evidence/checkpoint-screen-2026-12-26/recovery-runtime.sha256) ran WF22 C with 16 slots and eight producer calls. The search started at four offers per second and chose subsequent rates from the zero-delay workflow results. Every rate still ran all six profiles. The five-minute screen checks whether the system keeps up. The three 20-minute rounds also test limits of 200 ms for admission p99, 1,000 ms for completion p99 and 3,000 ms for the oldest unmet offer. A refused offer stays unmet, so its increasing age does not measure a wait by an accepted job.

### SQLite at 64 offers per second

**64/s failed confirmation.** The [ten-rate screen](evidence/checkpoint-screen-2026-12-26/recovery-capacity-sqlite.csv) had 37 passes and 23 misses. Of 1,022,400 offers, 16,935 were refused and all 1,005,465 accepted offers completed. The initial 4/s run overlapped functional browser checks and a docs image build on the shared host.

Both workflow profiles passed at 64/s and missed at 68/s. Even the passing zero-delay window took 669 ms at admission p99 and completed 15,358 of 15,360 measured offers inside the window. The zero-delay mix missed at 32/s and passed at 64/s, so it has no consistent bound. The 10 ms mix refused 94 offers at 64/s.

The [18 sustained windows](evidence/checkpoint-screen-2026-12-26/sustained-sqlite.json) refused 5,200 offers and completed all 1,377,200 accepted offers with no reported loss of authority. Eleven windows failed WF22, including four mixed windows that failed the all-offers safety check. A twelfth window, the third 10 ms mix, passed WF22 but missed the admission budget at 329 ms. The table shows the worst p99 across each profile’s three windows.

| Profile | WF22 misses | Refused | Admission p99 (ms) | Completion p99 (ms) |
| --- | ---: | ---: | ---: | ---: |
| Job, 0 ms | 0 | 0 | 71 | 168 |
| Job, 10 ms | 1 | 84 | 111 | 240 |
| Workflow, 0 ms | 3 | 815 | 917 | 1,635 |
| Workflow, 10 ms | 3 | 2,246 | 1,176 | 1,897 |
| Mixed, 0 ms | 2 | 634 | 458 | 847 |
| Mixed, 10 ms | 2 | 1,421 | 1,132 | 2,544 |

To reproduce the figures, run the [accounting script](evidence/checkpoint-screen-2026-12-26/sustained-accounting.py) with the raw confirmation directory and frozen limits file. It reruns WF22 in a temporary directory and includes failed windows. The sustained validator rejected the evidence for qualification. No new 150% recovery drill was run at this rate.

### PostgreSQL capacity search (incomplete)

The [first six rates](evidence/checkpoint-screen-2026-12-26/recovery-capacity-postgres-incomplete.csv) covered 4, 8, 16, 32, 64 and 48 offers per second. The [40/s round](evidence/checkpoint-screen-2026-12-26/recovery-postgres-40-incomplete.json) then failed validation. For zero-delay workflows, the producer recorded 12,000 offers, 2,097 refusals and 9,903 acceptances. The drain counted 8,682 completions with **1,221 still outstanding**. A later store check saw all 9,903 completed and zero live activations. The two observations do not establish a successful drain within the deadline. The safety verdict failed and the search stopped.

This leaves PostgreSQL without a confirmed capacity. Further qualification, including a new Redis capacity search, was deferred. No recovery rate was inferred from the partial results.

## Short worker recovery drills

WF22 G also ran two child workers, offered 30/s for six seconds then 20/s for twelve seconds, killed one child nine seconds in and started its replacement. [PostgreSQL](evidence/checkpoint-screen-2026-12-26/wf22-quick-g-postgres.csv), [SQLite](evidence/checkpoint-screen-2026-12-26/wf22-quick-g-sqlite.csv) and [Redis](evidence/checkpoint-screen-2026-12-26/wf22-quick-g-redis.csv) each confirmed drain with 420 of 420 completed and zero refused or unknown. This smoke check uses fixed rates. The overload qualification requires 150% of measured capacity.

The [one-minute checks](evidence/checkpoint-screen-2026-12-26/quick-restarts.json) used [matching runtime hashes](evidence/checkpoint-screen-2026-12-26/quick-restarts.sha256) for all three stores. The workload differs from the earlier capacity binary. A replacement SQLite worker skipped migration and read the native SQLite version before provider initialization. Reading the version through Microsoft.Data.Sqlite fixed startup. The launcher also restores the argument order required by the independent soak validator.

SQLite and PostgreSQL each completed 53 job/workflow pairs and Redis completed 52. Each store completed two additional recovery workflows. In each of six rounds the original worker committed 12 steps, the former owner's write was refused and the replacement worker replayed zero saved bodies. Twelve child logs passed independent verification with no warnings. No live activations remained. These checks do not cover the full retention horizon.

We [repeated the restart checks](evidence/checkpoint-screen-2026-12-26/current-restarts.json) on the build used for the six-minute overload drills below. All 12 Runwick assembly [hashes](evidence/checkpoint-screen-2026-12-26/current-restarts.sha256) matched across the two drills on each store. SQLite completed 55 job/workflow pairs, PostgreSQL 54 and Redis 54, plus two recovery workflows per store. All six former-owner writes were refused. No replacement executed any of the 72 saved step bodies again. All 12 worker logs passed verification with no warnings and all three stores ended with zero live activations.

### Overload and worker replacement at the screened rates

The [six-minute diagnostics](evidence/checkpoint-screen-2026-12-26/overload-recovery.json) used one-step workflows with no handler delay. Two worker processes shared 16 slots equally. For 120 seconds the producer offered 150% of a reference rate, then returned to that rate for 240 seconds. It killed one worker at 180 seconds and started a replacement after a five-second delay.

For each store we used the highest tested rate at which all six five-minute profiles passed in the corresponding series. For SQLite this uses the repeat series. The rates have no sustained confirmation. A successful drill establishes recovery for the stated workload only.

| Current build | Overload → reference per second | Completed / offered | Replacement ready at | Queue recovery after kill | Maximum ready age | Peak worker RSS combined |
| --- | ---: | ---: | ---: | ---: | ---: | ---: |
| PostgreSQL | 114 → 76 | 31,920 / 31,920 | 186.1 s | 0 s | 0.840 s | 289.6 MiB |
| Redis | 144 → 96 | 40,320 / 40,320 | 185.8 s | 0 s | 0.428 s | 284.1 MiB |
| SQLite | 45 → 30 | 12,600 / 12,600 | 185.6 s | 2 s | 0.938 s | 260.0 MiB |

Queue recovery starts at the first of five consecutive samples with at most 16 ready runs. Zero means the threshold held from the sample at the kill. The replacement still took several seconds to come online. Each store drained, reported zero refused, skipped or unknown offers and had no short histories in the 20 sampled runs. The surviving and replacement processes reported no repeated bodies. The dead worker cannot report its full execution history.

The first pass used the frozen capacity build. PostgreSQL and Redis also drained all offers there. The SQLite child failed before readiness while reading the native library version before provider initialization. The current build reads `SqliteConnection.ServerVersion` through the initialized provider. All three stores ran again with the same current binary hashes, shown above.

To repeat one store, set `STORE`, `RATE`, a frozen workload path and a new output directory. Set eight slots per process to keep the total at sixteen before the kill.

```sh
WF22_DLL="$DLL" WF22_PRODUCER_CALLS=8 WF22_RATE="$RATE" WF22_SLOTS=8 \
  bash eng/bench-compare/wf22.sh "$STORE" g 1 --evidence "$OUT"
```

## Release configuration test coverage

The [subsequent Linux runs](provider-regressions-2026-12-27.md) exposed a Redis Cluster renewal issue, timing assumptions in three tests and a closed-run control issue. After the timing, closed-run and screen-reader fixes, [both full suites](provider-regressions-2026-12-27.md#linux-checks-on-frozen-builds) passed 2,946 tests each with nine opt-in skips. The PostgreSQL 16 and 17 checks used these same assemblies.

The [earlier complete runs by project](evidence/checkpoint-screen-2026-12-26/solution-tests.txt) total 2,923 passing tests and nine skipped. The Release build completed with zero warnings and errors. The test projects ran in sequence, with reruns after test changes. These counts do not represent a single uninterrupted release run.

| Project | Passed | Skipped |
| --- | ---: | ---: |
| Core | 638 | 0 |
| Contract | 571 | 3 |
| PostgreSQL | 572 | 2 |
| Redis | 407 | 1 |
| Redis prototype | 19 | 0 |
| SQLite | 314 | 1 |
| Outbox | 93 | 2 |
| ASP.NET Core | 95 | 0 |
| Dashboard | 151 | 0 |
| CLI | 63 | 0 |

After the bulk pause fix, the first API rerun had 25 Redis connection failures while the local test server was offline. The dashboard run also skipped a diagnostic because the server address was implicit. The full API and dashboard suites passed with an explicit address for a disposable Redis 8.2 server using AOF always. The counts above include the new single-run and bulk command checks on each store.

A later focused Redis management run lost its disposable server connection during the expiry test. The session ended with exit 143. The complete focused rerun on a fresh instance passed all 26 tests. SQLite and PostgreSQL each passed 27 focused tests.

The skipped cases in the full suites were three opt-in workflow listener measurements, three million-run lookups, two outbox throughput tests and one PostgreSQL protocol stress test. The SQLite million-run lookup passed when enabled separately after the completed-page change. The separate telemetry run above includes all three workflow listener cases. The [dashboard report](dashboard-run-page-2026-12-26.md) covers browser checks separately.

Three initial failures exposed timing assumptions in tests. PostgreSQL cleanup can skip a workflow locked by a reveal. The test now continues sweeping under the original deadline, checking every shown value and its audit count. The timeout test drains the worker after cancellation so that a fast retry cannot start between reading the state and reading the first attempt. The Redis upgrade test keeps toggling admission until at least 11 renewals have run. It still checks the latency of every operation and requires successful renewals. Both provider suites were rerun in full.

### Restart check after the closed-run fix

The [six new restart rounds](evidence/checkpoint-screen-2026-12-26/closed153-restarts-report.json) passed on the [same workload](evidence/checkpoint-screen-2026-12-26/closed153-runtime.sha256) as the closed-run tests. The Inertia.Net 1.15.4 rebuild matched all 69 workload runtime files. PostgreSQL completed 49 ordinary job and workflow pairs, Redis 50 and SQLite 47. All six stale decisions were refused. No saved prefix body ran twice. These were one-minute checks on a fixed snapshot before concurrent Native AOT work.

### Restart check with generated JSON contracts

The [next six rounds](evidence/checkpoint-screen-2026-12-26/compatible-restarts-report.json) exercised the [Release workload](evidence/checkpoint-screen-2026-12-26/compatible-runtime.sha256) built with the per-host JSON codec. PostgreSQL and Redis each completed 51 job and workflow pairs. SQLite completed 52. All six stale decisions were refused. None of the 72 saved prefix bodies ran again. Each store finished with zero live activations. These short checks do not qualify the 24-hour recovery test.

### Restart check on the integrated Release build

The [six one-minute rounds](evidence/checkpoint-screen-2026-12-26/integrated-restarts-report.json) used the [same workload](evidence/checkpoint-screen-2026-12-26/integrated-runtime.sha256) as the integrated provider checks. PostgreSQL completed 52 job and workflow pairs, Redis 55 and SQLite 54. The stores refused all six stale decisions. None of the 72 saved prefix bodies ran again. All three stores finished with zero live activations.

The SQLite recorder identified the controller and four worker processes. Its 1,190 observations covered 59.93 seconds, ending when the database files disappeared during shutdown. These samples do not establish continuous lock ownership. The full recovery check still requires 96 verified rounds and at least 86,400 seconds per store.

### Restart check after the lock and dashboard corrections

The [next six rounds](evidence/checkpoint-screen-2026-12-26/review-restarts-report.json) ran on the [Release workload](evidence/checkpoint-screen-2026-12-26/review-runtime.sha256) from the 29 December Linux checks. PostgreSQL completed 54 job and workflow pairs, Redis 56 and SQLite 53. The stores refused all six stale decisions. None of the 72 saved prefix bodies ran again. All twelve worker logs verified without warnings and no activations remained live.

### Restart check with first-failure navigation and SQLite writer capture

The [new Linux solution checks](evidence/checkpoint-screen-2026-12-26/recovery-solution.json) include the first-failure link beyond page one and the optional writer recorder. Release and Debug each passed 2,966 tests with nine opt-in skips across ten projects. Both configurations passed all 18 workflow selection checks. The [Release runtime](evidence/checkpoint-screen-2026-12-26/recovery-runtime.sha256) for this run was built separately from the earlier browser host.

The [short drill](evidence/checkpoint-screen-2026-12-26/recovery-quick.json) completed 56 job and workflow pairs on SQLite, 55 on Redis and 51 on PostgreSQL. All six stale decisions were refused. No saved prefix bodies ran again and no live activations remained. The [SQLite writer recorder](evidence/checkpoint-screen-2026-12-26/recovery-quick-writers.json) collected 1,191 samples. It identified a worker in 50 and the controller in 12. The longest sequence of samples naming one owner spanned 152 ms. The largest sampling gap was 59.2 ms. A lock may have been released and reacquired between samples.

### Full recovery on the new Linux build

The [SQLite repeat](evidence/checkpoint-screen-2026-12-26/recovery-day-sqlite.json) finished all 96 rounds in 86,402 seconds on 30 December. It completed 85,782 ordinary job and workflow pairs, refused all 96 stale decisions, and replayed none of the 96,000 saved prefix bodies. Retention expired the first run's detail and left zero records for it. No live activation remained. Four worker presence publications reported `transient_conflict_exhausted` in rounds 81, 89 and 94. Each reported one consecutive failure.

The [writer observations](evidence/checkpoint-screen-2026-12-26/recovery-day-writers.json) include 1,705,939 samples and 193 process identities. Thirty gaps exceeded 200 ms. The longest gap was 501 ms. Starting at 20:35:55 UTC on 30 December, 230 consecutive samples named the controller as writer over 12.55 seconds. These samples cannot distinguish one long hold from several acquisitions by the same process. Successful recovery leaves the [earlier cleanup failure](sqlite-recovery-2026-12-28.md) and the need to bound writer delays open.

The [Redis repeat](evidence/checkpoint-screen-2026-12-26/recovery-day-redis.json) finished all 96 rounds on 31 December. Across 85,506 job and workflow pairs, all 96 stale decisions were refused and none of the 96,000 saved prefix bodies ran again. The first run's detail expired with no remaining records. All 192 worker logs verified without warnings and no activations remained live.

The [three-store report](evidence/checkpoint-screen-2026-12-26/recovery-day.json) reconciles all 288 distinct canaries against the same Release runtime and verifier hashes. PostgreSQL finished 85,203 pairs in 86,400 seconds on 1 January 2027. It refused all 96 stale decisions, replayed no saved prefix bodies, expired the first run's detail, and finished with zero live activations. All 192 PostgreSQL worker logs passed without warnings. Across all three stores, the checker verified 256,491 pairs and 288,000 saved prefix bodies. The four SQLite warnings remain in the record.

## Open release checks

The Redis recovery run started on 29 December at 08:52 UTC. The last observed ledger covered 31 rounds and 27,625 job and workflow pairs, with 31 stale decisions refused and zero replays of the saved prefix. A host restart interrupted the run and cleared its temporary directory. The ledger cannot be reverified. This attempt supplies no 24-hour pass. New runs use persistent storage outside the host's temporary directory.

The [SQLite 24-hour drill](sqlite-recovery-2026-12-28.md) failed in cleanup during round 87. The replacement worker owned the writer in 215 consecutive samples spanning 11.096 seconds. See the report for the sampling gaps, host maintenance windows and independent file check.

Identical-build noise still prevents a reliable five-percent regression check. The new capacity measurements are partial. The Redis admission miss, sustained capacity brackets, confirmation of parked-run and replay scaling, slower Compare calls, the incomplete Redis viewer round, and overload recovery at sustained capacity still require separate evidence on a stable reference host. The PostgreSQL telemetry miss and Redis page-latency miss remain visible. No checkpoint fast path or new worker default is enabled by these measurements.
