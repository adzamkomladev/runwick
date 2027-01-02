# One-step workflows and competing work

The [first checkpoint experiments](checkpoint-screen-2026-12-26.md#five-pair-postgresql-screens) showed why saving a step faster is only part of the problem. A worker also claims the run, commits its final outcome and checks that storage recorded the finish. Other workers need the same store for claims and renewals.

The following changes are independent experiments. Each has a separate patch against the development tree with named stops. The counts measure work avoided. No rate or latency improvement has been established.

## PostgreSQL claims

The [claim experiment](evidence/checkpoint-screen-2026-12-26/claim-batch-driver.patch) sends the ownership update, the existing seven snapshot reads and the activation insert together after the lock and lease checks. A retake still omits the insert. The reader drains the final statement before the transaction can commit. This keeps the original metadata path for waits, early signals and named stops.

| PostgreSQL operation | Original exchanges | Candidate exchanges | Acknowledged commits in each |
| --- | ---: | ---: | ---: |
| Fresh claim | 7 | 5 | 1 |
| Retake | 6 | 5 | 1 |

The [protocol tests](evidence/checkpoint-screen-2026-12-26/claim-batch-tests.patch) counted client Sync messages and standalone commit requests. They also counted commit acknowledgements independently. The [results](evidence/checkpoint-screen-2026-12-26/claim-batch-results.json) cover 44 passing checks on PostgreSQL 18 and five each on 16 and 17. Only the provider DLL changed across the 235 files in the two test deployments. A failure in the trailing insert rolled back the ownership change. After a lost commit reply the next attempt recovered the same activation. An expired lease could neither claim the run nor leave an activation behind.

The [standalone check](evidence/checkpoint-screen-2026-12-26/claim-batch-functional.json) used the claim candidate from the [split-CPU build](evidence/checkpoint-screen-2026-12-26/short-builds-affinity.json). It verified 1,024 histories with 16 slots and 256 with one slot. The mixed arm completed 1,200 workflows and 1,200 ordinary jobs. Of 2,200 measured offers, 2,198 finished inside the window. All 12 long jobs renewed, with a minimum remaining margin of 32.745 seconds. The longest renewal call took 14.767 ms. Short-job finish p99 was 95.226 ms and workflow finish p99 was 176.210 ms.

These are checks of one build. The [identical-build comparison](#separating-database-and-client-cpus) was too noisy to tell whether batching improved throughput or changed the time other work waited. Keep the original claim path.

## PostgreSQL finish receipts

After a staged completion, [the worker](../../src/Runwick/Worker/StagedCompletionDriver.cs) looks up the receipt on the primary. It needs to know whether the finish committed even when the handler reports an error. This read is part of the cost of freeing the worker slot.

The [provider change](evidence/checkpoint-screen-2026-12-26/staged-receipt-driver.patch) keeps the application and schema checks first. For lookups by command ID, the next request locks the receipt with durable entries first, reads the server clock in a separate statement after the lock, and rolls back. The driver drains the batch before returning. Lookups that also supply an operation and fingerprint retain their original path.

| PostgreSQL 18 lookup | Original exchanges | Candidate exchanges | Acknowledged rollbacks |
| --- | ---: | ---: | ---: |
| Finish, durable receipt | 4 | 2 | 1 |
| Reserve, ownership receipt | 5 | 2 | 1 |
| Missing receipt | 5 | 2 | 1 |

The [wire tests](evidence/checkpoint-screen-2026-12-26/staged-receipt-tests.patch) count client Sync messages and separate simple ROLLBACK requests on an isolated connection. Server replies independently confirm the rollback. A row lock held up a lookup while another job renewed and finished and a new dispatch succeeded. After a blocked row changed to an incompatible codec, the reader rejected it. Dropping the workflow finish reply after commit left one effect, one finish and a successful receipt resolution. These tests cover existing rows. A lookup can still miss a concurrent insert that is invisible to its snapshot. The worker must still handle that uncertainty.

The [PostgreSQL results](evidence/checkpoint-screen-2026-12-26/staged-receipt-results.json) cover 42 cases on PostgreSQL 18 and seven focused cases each on 16 and 17. Cutting the connection after the clock read but before the rollback acknowledgement invalidated the interrupted read. A new lookup of the same ID succeeded. The combined query can probe both class indexes even on a durable hit. Both classes now share one statement snapshot. These differences still need checking under load.

## Redis finish receipts

The [Redis experiment](evidence/checkpoint-screen-2026-12-26/redis-confirm-driver.patch) asks the primary to verify the activation's durable Finish receipt at the end of the workflow script. After publication it checks the operation, version, fingerprint, status, decision time, receipt class and expanded result. A successful confirmation write adds the Finish ID to this reply alone. The connection still uses AOF with `appendfsync always`. The [worker change](evidence/checkpoint-screen-2026-12-26/redis-confirm-worker.patch) checks the ID, application, lease and successful outcome before using that evidence.

| Standalone Redis 8.2.13 | Workflow finish requests | Separate receipt requests |
| --- | ---: | ---: |
| Original provider, normal reply | 1 | 1 |
| Candidate, matching reply | 1 | 0 |
| Lost, incomplete, mismatched or replayed reply | 1 | 1 |
| Confirmation write or result decoding failed | 1 | 1 |

The [checks](evidence/checkpoint-screen-2026-12-26/redis-confirm-tests.patch) simulate a lost reply after the server answers, alter replies before the client consumes them, and inject two faults in the script. A [separate crash check](evidence/checkpoint-screen-2026-12-26/redis-confirm-crash.patch) killed the disposable server on confirmed completion. After restart the confirmation marker and receipt were present before a replacement worker started. The job and attempt had both succeeded. The workflow returned its original result, with one observed invocation of the payment step.

The [results](evidence/checkpoint-screen-2026-12-26/redis-confirm-results.json) cover eight focused checks and 93 existing workflow tests. For reproduction, apply the worker and both test patches to both copies and the driver patch to the candidate. A full rebuild also changed the harness and test assembly hashes. Repeating the original provider with the candidate's test binaries reproduced the five expected failures. Only `Runwick.Redis.dll` differed among the 233 files in this comparison. The original provider always made a separate lookup and never returned a Finish ID in the workflow reply. Run the two script injections and the crash assertion only on the candidate.

This moves receipt observation earlier than the separate lookup in [the completion protocol](../spec/08-controls-and-completion.md). The worker still waits for the pipeline to finish. Only successful roots on standalone Redis without a deadline, abandonment, cleanup or compensation are eligible. Sentinel, Cluster, parking, children and caller-owned SQL transactions retain the original lookup. The script does more work while other clients wait. Keep the experiment isolated pending protocol review and paired throughput, renewal and competing-work measurements.

## Redis activation checks

The [lease check](evidence/checkpoint-screen-2026-12-26/redis-activation-logic.patch) reads just the job state, attempt and expiry when deciding if an activation still owns a run. In one completed activation, full job hash reads inside the three commit scripts fell from four to one. The three ownership checks now use fixed-field reads. The finish still loads the full job to validate its decision and write history. The script count, commit boundary and AOF policy stay the same.

The [tests](evidence/checkpoint-screen-2026-12-26/redis-activation-tests.patch) cover a large job history, missing fields, a replaced attempt and expiration. The [command probe](evidence/checkpoint-screen-2026-12-26/redis-activation-probe.patch) uses Redis MONITOR on a disposable instance with synthetic data. Keep monitoring out of the timing runs.

The separate [workflow read script](evidence/checkpoint-screen-2026-12-26/redis-read-frame-logic.patch) omits 44,005 bytes of unused job helpers. The [equivalence test](evidence/checkpoint-screen-2026-12-26/redis-read-frame-tests.patch) compares replies from the original and shorter scripts, including binary values, ownership and store gates. Script size describes what Redis loads. A warm EVALSHA sends the script identifier.

The [Redis checks](evidence/checkpoint-screen-2026-12-26/redis-short-workflows.md) passed 231 cases for the narrower lease reads and 72 for the separate script change. The selections overlap. Both included ownership, lost-reply, crash and AOF restart cases. An earlier attempt to test the original read script failed during fixture setup. On a private loopback instance the test exposed the unused helpers and passed after the change. The [evidence](evidence/checkpoint-screen-2026-12-26/redis-short-workflows.json) records the inputs, assemblies, patch digests and case counts.

## SQLite statement preparation

The [SQLite experiment](evidence/checkpoint-screen-2026-12-26/sqlite-settlement-cache-driver.patch) lets the serialized writer reuse prepared statements during workflow settlement. Each transaction still binds its own parameters, checks ownership and commits before returning. Caller-owned staged starts keep their own commands. The [native SQLite tests](evidence/checkpoint-screen-2026-12-26/sqlite-settlement-cache-tests.patch) counted 24 preparations of six selected statements across four one-step workflows on the original driver. With the candidate they counted six. All four step bodies ran once.

An injected dispatch failure exposed a problem in the first version. A cached update for a timer held onto the old transaction when scheduling failed. The revised patch finishes dispatch before acquiring the command. SQLite can still retain the last values bound to each native statement until the next use. The [91 focused checks](evidence/checkpoint-screen-2026-12-26/sqlite-settlement-cache.json) passed, including 22 fault and recovery cases, stale ownership, grouped rollback and failed timer dispatch. See the [reproduction notes](evidence/checkpoint-screen-2026-12-26/sqlite-settlement-cache.md). Memory use with larger payloads needs a separate check.

## SQLite first activation

The [first-claim experiment](evidence/checkpoint-screen-2026-12-26/sqlite-initial-claim-driver.patch) skips four history reads under the existing writer lock. It applies only to a ready root at revision, generation and activation one, with the original activation job. Forks can already have inherited steps at revision one. Forks, continuations, children, timer activations and retakes still read the history. Start attributes and early messages remain visible on both paths.

| Work on the writer | Statements | Workflow reads | History reads |
| --- | ---: | ---: | ---: |
| Original first claim | 17 | 8 | 4 |
| Candidate first claim | 13 | 4 | 0 |
| Candidate retake after a save | 16 | 8 | 4 |

The [tests](evidence/checkpoint-screen-2026-12-26/sqlite-initial-claim-tests.patch) counted executed statements with SQLite's profiler. They got the same first-claim counts with and without a start attribute and an early message. The retake recovered the saved step and its attempt count. With the writer held, the test queued four workflow claims, one ordinary job dispatch and a renewal. Both builds processed the renewal first, the four claims together, then the dispatch.

The [59 passing checks](evidence/checkpoint-screen-2026-12-26/sqlite-initial-claim-results.json) cover recovery and ordering. The writer order alone cannot establish how long the renewal or the other job waited. The change remains isolated pending a paired throughput and latency comparison.

### Checking the SQLite first claim on 29 December

The [five identical-build pairs per profile](evidence/checkpoint-screen-2026-12-26/sqlite-initial-claim-control.json) finished all 30 runs on SQLite 3.53.3. All 24,000 mixed offers finished and all 120 long jobs renewed. The minimum recorded lease margin was 32.03 seconds. With identical code on both sides, the median paired rate differed by 8.4% at sixteen slots and 9.0% at one slot. Short-job finish p99 ranged from 91.4 to 844.6 ms. These controls cannot resolve the 5% regression limit.

The independent candidate check used the same 115 deployment files with only `Runwick.Sqlite.dll` replaced. It verified every saved history across three runs. The sixteen-slot drain completed 1,024 workflows at 129.4/s and the one-slot drain completed 256 at 50/s. The mixed run completed 1,200 jobs and 1,200 workflows, including 2,198 of 2,200 measured offers inside the window. All twelve long jobs renewed with at least 33.17 seconds of margin. Short-job finish p99 was 113.7 ms and workflow finish p99 was 99.4 ms. This single observation supports accounting only. The paired candidate screen and confirmation remain gated on a stable control.

## Measuring a candidate

Apply the [measurement patch](evidence/checkpoint-screen-2026-12-26/competing-work.patch) to a disposable copy of the development tree. Change one driver at a time. Leave the measured application, workload and other assemblies identical across the two arms. The historical B profile ends at the final activation span. The new `--confirmed-short` switch for one-step B ends when the worker observes settlement, including the receipt check.

Rebuilding the entire workload after changing PostgreSQL also changed the harness and workload hashes. That build was excluded before timing. The [first comparison manifest](evidence/checkpoint-screen-2026-12-26/short-builds.json) and the [later build with Native AOT support](evidence/checkpoint-screen-2026-12-26/short-builds-compatible.json) each cover 92 binaries and configuration files per variant. Each of the four variants differs from its own baseline in just its provider DLL.

The main measure is confirmed one-step workflows per second with 16 slots and eight producer calls. Each drain seeds 1,024 workflows. A second drain seeds 256 with one slot. Both use two seed callers and 128-byte step results. After drain, compare the seeded IDs with both worker completions and every stored completion. Check committed steps, authority losses and claim, checkpoint and run p99 for each arm. The run duration metric includes time waiting during seeding and ends before the worker confirms its receipt. The throughput clock starts after seeding and runs through receipt confirmation.

The competition check schedules 20 offers per second for two minutes on one queue with 16 slots. Even offers are ordinary jobs, odd offers are one-step workflows. Every 200th offer starting at zero is a 20-second job. With a 60-second lease and a 15-second renewal interval before jitter, each of these twelve jobs must be observed renewing its own lease. A renewal on another job cannot fill the gap. All 2,400 offers must settle, with no refusal, skipped offer, unknown outcome, stale renewal or ownership loss.

The first ten seconds are warm-up. Measure from the scheduled offer to acceptance and to confirmed finish for the 1,089 short jobs and 1,100 workflows separately. At least 2,178 of the 2,200 measured offers must complete inside the window. Require at least eleven of the twelve long jobs to renew during that window. The last job may first renew during drain. Match every lease sent to a successful outcome and a margin sample. Reconcile individual and batched store calls against the worker’s batch count and the number of leases sent. A failed call disqualifies the run even if a fallback succeeds. This fixed rate checks interference at light load. It cannot establish saturation behavior. Record the longest renewal store call, including driver retries, and the least time remaining before the worker's safety deadline at a renewal reply. Keep at least 25 seconds of margin. These clocks do not establish the separate pickup and settlement budgets in the [scorecards](runwick-performance-scorecards.md).

Use five alternating pairs per profile with the original build on both sides. A control outside 0.95–1.05 on any measured ratio leaves small changes inconclusive. For a stable control, screen five pairs with only the candidate provider DLL replaced. Require a median paired rate gain of at least 10% at 16 slots, no serial loss, no guard regression over 5% and passing safety checks. A single guard breach with passing medians is inconclusive. The report lists each outlying pair. Review server identities, load and failures before starting seven fresh confirmation pairs. The runner rechecks prior raw files, settings, hashes and results before each new phase. Every PostgreSQL and Redis arm starts a fresh store on loopback. For SQLite, pass `--sqlite-dir` pointing to an existing directory on durable local storage for each phase. Every arm creates a fresh WAL database with FULL synchronization. Keep the timing lock free of other workloads.

```sh
dotnet run -c Release --project eng/evidence/CompetingWork/ProbeChecks.csproj
python3 -B eng/bench-compare/test_short_pairs.py
dotnet build -c Release tests/Runwick.Workloads
driver=Runwick.Redis
store=redis
root=$(mktemp -d)
cp -a tests/Runwick.Workloads/bin/Release/net10.0 "$root/base"
cp -a "$root/base" "$root/candidate"
git apply docs/reports/evidence/checkpoint-screen-2026-12-26/redis-activation-logic.patch
dotnet build -c Release "src/$driver"
cp "src/$driver/bin/Release/net10.0/$driver.dll" "$root/candidate/"
python3 -B eng/bench-compare/short-pairs.py "$store" control "$root/base" "$root/base" "$root/control"
# After reviewing the control
python3 -B eng/bench-compare/short-pairs.py "$store" screen "$root/base" "$root/candidate" "$root/screen" --control "$root/control"
# After a passing screen
python3 -B eng/bench-compare/short-pairs.py "$store" confirm "$root/base" "$root/candidate" "$root/confirm" --control "$root/control" --screen "$root/screen"
```

The diagnostic built in Release. Seven synthetic accounting cases exercised the split by kind, missing and foreign renewals, truncated records and a rejected offer. Nine validator tests exercised the settlement clock, identities, saved steps, batch accounting, local storage, latency spikes, prior evidence, missing pairs and noisy controls.

The revised driver checks the history of **every** accepted workflow after the timing window closes. The default sample of 20 could miss a completed run whose saved step was missing. The driver now checks 1,024 histories in each parallel drain, 256 in each serial drain and 1,200 in each competition run. Every run must have a saved success. The check compares step state and counts. It does not compare the result bytes.

The [six small functional checks](evidence/checkpoint-screen-2026-12-26/short-functional.json) used SQLite 3.53.3, PostgreSQL 18.7 and Redis 8.2.13. On each store, B matched all four seeded workflows. C settled four workflows and four ordinary jobs, including one real 20-second job. Its one renewal during drain produced one applied call, one worker confirmation and one margin sample. These checks cover the counters and IDs. They leave the full competing-work comparison open.

### Stronger checks for the next comparison

The [saved result and renewal checks](evidence/checkpoint-screen-2026-12-26/short-saved-results.patch) extend the measurement patch. All earlier measurements in this report used the original checks. In a disposable copy, apply both patches in order before building either arm.

```sh
e=docs/reports/evidence/checkpoint-screen-2026-12-26
git apply "$e/competing-work.patch"
git apply "$e/short-saved-results.patch"
python3 -B eng/bench-compare/test_short_pairs.py
dotnet run -c Release --project eng/evidence/CompetingWork/ProbeChecks.csproj
dotnet build -c Release tests/Runwick.Workloads
```

After timing, both short profiles now check every observed workflow for exactly one unkeyed `s0` step that succeeded on its first attempt. An audited reveal must return the expected string of 128 `r` characters. Only the count of verified results goes into the benchmark report. Each disclosure adds a store write after the drain. The paired runner requires `verifiedShortResults` to equal the expected workflow count. Start with fresh identical-build controls because older reports lack this field.

The mixed probe credits the first renewal for each long job only if it falls between the scheduled offer and confirmed finish. The fixtures include matching IDs with timestamps one tick outside each boundary. Both patches applied in sequence and all ten Python validator tests passed. The nine .NET accounting scenarios and stored-result fixtures passed, and the patched Release workload built with no warnings. A functional check ran two one-step workflows on each of SQLite, PostgreSQL and Redis. All six saved values matched. These checks cover the result reader and renewal accounting. A fresh competing-work comparison is deferred.

## Identical-build checks on 28 December

The controls use the [four-variant build](evidence/checkpoint-screen-2026-12-26/short-builds-compatible.json) with the baseline DLLs on **both** sides. Only a passing control qualifies a provider for the five-pair candidate screen. Confirmed rates here use the settlement clock, so they cannot be compared directly to rates that end at the last activation span.

### SQLite

The [SQLite control](evidence/checkpoint-screen-2026-12-26/short-sqlite-aa.json) stopped during the fifth mixed run, arm 25 of 30. The ten parallel drains ranged from 148.9 to 260.7 confirmed workflows/s. The ten serial drains ranged from 53.8 to 73.5. Even the parallel runs of the same build differed by more than the 5% guard.

The first four mixed runs settled all 2,400 offers each. In the fifth, three jobs and four workflows exceeded the one-second admission wait. The admission queue never reached its 64-waiter limit. All 2,393 accepted items finished. All 1,196 accepted workflow histories had a saved success, with zero re-executions or lost ownership. All 12 long jobs renewed. The longest renewal call took 15.814 ms, with a minimum safety margin of 32.584 seconds across all replies. Short-job finish p99 reached 1,318 ms and workflow finish p99 reached 1,279 ms. The run failed admission despite preserving accepted work.

The [timeline](evidence/checkpoint-screen-2026-12-26/short-sqlite-window.json) uses the offer clock and monotonic host timestamps. The seven calls began 0.920 to 1.354 seconds after hourly maintenance started. The [earlier cleanup failure](sqlite-recovery-2026-12-28.md) also overlapped maintenance. The mixed arm did not collect writer observations. Timing alone cannot identify the cause. The oldest scheduled age includes refused offers, so the final 75.5 seconds describes the time since the first refused offer. It does not measure a wait for an accepted job.

Keep the one-second wait and eight permits. The statement-cache experiment has no promotion result.

#### Following the writer across maintenance

The [next two diagnostics](evidence/checkpoint-screen-2026-12-26/short-sqlite-writer.json) used the same baseline DLLs, settings and a fresh database for each run. Both enabled `--sqlite-writer-probe` and sampled the WAL writer every 10 ms from a separate process. The first run covered the 17:17 UTC maintenance session. The second started 46 seconds after the session closed. Neither repeated the earlier refusals.

| Observation | During maintenance | Outside maintenance |
| --- | ---: | ---: |
| Offered and completed | 2,400 | 2,400 |
| Finished inside the measured window, of 2,200 | 2,197 | 2,198 |
| Long jobs with a confirmed renewal | 12 | 12 |
| Short-job finish p99 | 879 ms | 93 ms |
| Workflow finish p99 | 861 ms | 84 ms |
| Writer groups taking at least 10 ms | 259 | 72 |
| Longest writer group | 152 ms | 68 ms |
| Longest sequence with the workload observed as writer | 1,403 ms | 133 ms |

The 1,403 ms sequence overlapped **32 distinct recorded groups**. The longest group contained a single finish. The sampler observed a workload thread waiting for a filesystem buffer three times and a journal commit once. A process can release and reacquire the writer between observations. Treating consecutive samples as one long transaction would misidentify this stall. The data also cannot assign the earlier seven refusals to a particular system call. Repeat on a separate durable disk before changing writer priority, group limits or the admission budget.

### PostgreSQL

The [PostgreSQL 18.7 control](evidence/checkpoint-screen-2026-12-26/short-postgres-aa.json) completed 30 arms. It checked 24,800 saved workflow histories and 12,000 ordinary jobs. All 120 long jobs renewed. The longest renewal call took 31.778 ms. At least 31.959 seconds remained before the safety deadline at every reply.

The ten drains at 16 slots had a median rate of 154.7 confirmed workflows/s. At one slot the median was 28.3. The five 16-slot paired ratios were 1.110, 1.168, 1.118, 0.785 and 0.672. The median of 1.110 would look like an 11% gain with no code change. Every pair also missed the guard on short-job and workflow finish p99. The control is inconclusive. The reduction in PostgreSQL receipt exchanges remains a count, with no established throughput benefit.

#### Separating database and client CPUs

The [next control](evidence/checkpoint-screen-2026-12-26/short-postgres-split-control.json) assigned the disposable server to CPUs 0–3 and the workload to CPUs 4–7. The [runner change](evidence/checkpoint-screen-2026-12-26/short-affinity.patch) checks the server process and client CPU sets on each launch. Apply it after the measurement patch and start the script with `taskset --cpu-list 4-7`. The [new deployment manifest](evidence/checkpoint-screen-2026-12-26/short-builds-affinity.json) covers a fresh baseline and the isolated claim candidate. A rebuild in a different source directory had changed the control hash. We built both versions in one directory and reproduced the control DLL after reversing the patch.

The original DLL ran on both sides of all 15 pairs. All 24,800 histories and 12,000 jobs reconciled. Each of the 120 long jobs renewed, with at least 32.092 seconds of margin. The longest renewal call took 43.651 ms. Median rates were 173.3 workflows/s with 16 slots and 28.05 with one. The 16-slot ratios were 1.441, 0.966, 0.800, 0.869 and 1.033. Three fell outside the 5% range. All five missed the guard on competing workflow finish p99. CPU affinity did not make this a reliable comparison host.

### Redis

The [Redis 8.2.13 control](evidence/checkpoint-screen-2026-12-26/short-redis-aa.json) also completed all 30 arms. It checked 24,800 saved histories and 12,000 ordinary jobs. All 120 long jobs renewed. The longest renewal call took 64.383 ms, with a minimum margin of 32.061 seconds across the replies.

Median drain rates were 224.55 workflows/s with 16 slots and 50.9 with one slot. The five 16-slot paired ratios were 0.772, 0.975, 1.000, 0.845 and 0.941. Four of five pairs missed the 5% guard on competing job finish p99. All five missed it on maximum renewal time. Neither Redis experiment can be promoted from these controls.
