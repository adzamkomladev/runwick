# SQLite detail expiry experiment

The SQLite writer holds a write transaction while selecting and expiring job detail. At schema revision 6, giving SQLite one ordered range per terminal state lets it merge the ranges before the page limit. Both branches use the existing partial index `runwick_jobs_detail_retention`. Each branch repeats the index's literal state condition next to its bound state parameter. Only the two disjoint states in the completed class need a merge. Failed jobs take one range. There is no schema change.

## Scope of the evidence

The previous 24-hour recovery failure identified a process holding the writer byte at the sample instants. It did not identify a query. An expensive expiry selection can increase the time other work waits, particularly after page-cache eviction. This experiment cannot attribute the earlier failure to any statement.

The driver patch contains the candidate change. It remains separate from the shipping provider. The tests patch covers fail-before and pass-after query plans using the exact SQL seen by SQLite. It also checks mixed success, cancellation, failure, a fresh job, a pending job, ordering under identical terminal times, and both byte-limited and row-limited pages. The probe patch is a scratch-only harness. It expects explicit environment variables. Leave it out of ordinary builds.

The primary measurement is the median paired ratio of candidate to baseline writer time for completed-detail batches with 150,000 retained jobs whose detail already expired. Smaller ratios are better. The primary metric is `150000-completedMs`. Guards are the same batch on a small store, plus empty failed-detail sweeps on both stores. Use the existing plan's speed, regression and safety gates. Noise in a guard leaves the result inconclusive. The script does not issue a pass or change any release setting.

Each pair reads clones of the same durable SQLite fixture. It contains 600 real queued jobs that finished with success or user cancellation. The large fixture adds a synthetic history of 150,000 cancellations before starting, with generation rows and expired payloads. SQLite runs with WAL and FULL synchronization, checked on the actual writer. All calls use the recovery workload's limits of 100 rows, 1,048,576 bytes and 10 seconds. Each of 15 iterations makes 40 jobs eligible before measuring their completed-detail sweep and an empty failed-detail sweep. The first two calls per class warm up. Each arm contributes one median per class. The script compares those medians within each alternating pair.

The provider's `WriterTiming` callback brackets the writer thread's execution of a whole cleanup command. It excludes queue wait, fixture preparation and subsequent verification. It does not measure continuous WAL lock ownership. No other workload should run at the same time. This test leaves lease, competing-work and 24-hour recovery qualification to their own drills.

A separate untimed process ages all 600 jobs to the same timestamp and walks six 100-row pages plus the empty tail, checking the precise cursor after every page, the final reset, and remaining payloads. It records counts of SQLite progress callbacks at intervals of 100 VM instructions for each cleanup command. Callback counts are approximate indicators of work and include statements beyond the selection. They are collected separately from the timed processes.

## What the query plan checks cover

The [first checks](sqlite-expiry-checks.json) used [the initial assertions](sqlite-expiry-tests-initial.patch) against the bundled SQLite 3.53.3. Those assertions rejected every temporary sort, including one SQLite 3.45.1 used after joining payloads to the limited page. Both queries used the desired index.

The [revised assertions](sqlite-expiry-tests.patch) follow the plan below the selection of candidates. They check the limit before the joins, the exact ranges and the merge order. The [cross-version checks](sqlite-expiry-plan-checks.json) passed all five cases on both engines. The original scan still failed both plan checks. Reversing the job ID order inside the selection in a negative control introduced a sort there, which both checks detected. The timed deployments retain the original test assembly. The provider and measurement code are identical across the assertion change.

The [SQLite 3.38.0 run](minimum.json) stopped at migration before it could exercise cleanup. The single-table reproduction in that file isolates the JSON constraint that the engine rejected. Static plans alone cannot establish compatibility with the driver's connection settings.

## Reproduction

Use a disposable `snapshot/` of the same source, including untracked files needed for the development build. Keep the scripts and three patches one level above that directory. The scripts use .NET 10, Python 3.11 or later, Bash, jq, procps uptime with English output and flock on Linux. Restore locked dependencies in that copy. The relative commands below start in its parent directory.

```bash
(cd snapshot && dotnet restore --locked-mode tests/Runwick.Sqlite.Tests)
(cd snapshot && git apply ../sqlite-expiry-tests.patch)
bash test.sh red
```

The two query-plan checks should fail on the original driver. The other three checks should pass. Then run the candidate checks.

```bash
(cd snapshot && git apply ../sqlite-expiry-driver.patch)
bash test.sh green
bash contracts.sh
(cd snapshot && git apply ../sqlite-expiry-probe.patch)
bash pair-build.sh
bash run.sh check check
```

The build script verifies that only `Runwick.Sqlite.dll` and its PDB differ between the two 235-file outputs. The check mode runs the harness without collecting timings on tiny fixtures. When the machine is free for one timing experiment, use a fresh output directory.

```bash
bash run.sh control control
jq .summary control/results.json
bash run.sh screen screen
jq .summary screen/results.json
```

The control runs the original driver on both sides. A median outside 0.95 to 1.05 leaves the corresponding timing inconclusive. Keep both control and candidate samples. Only if this five-pair screen warrants a new seven-pair confirmation, run `bash run.sh confirm confirm`. The output for each phase includes its fixture hashes, raw arm measurements, progress counts and summaries. Reconcile again with `python3 -B summarize.py screen screen` or `python3 -B summarize.py confirm confirm`. Each invocation needs the original files, including its fixture databases. Do not publish those databases or the raw test logs.

## Repeating short measurements

The [first control](control.json) and [first screen](screen.json) use one fresh process per arm per pair. To reduce the effect of short disk stalls on a handful of writes, the extended profile runs 20 blocks per pair. Each block runs both processes serially on fresh copies. The first process alternates within a pair and the starting order alternates across pairs. Each arm contributes a median of 260 measured batches per class per pair. The two warm-up batches per class in each process are still excluded. No block or outlying pair is dropped.

Run `bash run.sh control extended-control 20`. Require all four median paired ratios to be between 0.95 and 1.05 before running `bash run.sh screen extended-screen 20`. A five-pair screen must reduce median large-store completed-batch time by at least 10% and increase no median time by more than 5% before `bash run.sh confirm extended-confirm 20`. Review outlying pairs and all safety checks separately. The scripts recheck both fixture hashes and all deployment files.

## Checking the small-store tail

The [extended results](../../../sqlite-recovery-2026-12-28.md#longer-cleanup-samples) raised a question about small-store p99. For each of the two cleanup classes, sort the 260 post-warmup observations from each side of each pair and compare rank 258. That leaves only two observations above p99.

Use `bash run.sh control tail-control 200` to check the original build against itself. This profile runs the small fixture only. It collects 2,600 observations per side per class per pair and compares rank 2,574, with 26 slower observations. Keep the two median checks alongside the two p99 checks. Require the median of the five ratios for each measure to fall within 0.95 to 1.05. If that holds, run `bash run.sh confirm tail-confirm 200` for seven new candidate pairs. Any median paired ratio above 1.05 blocks adoption. The primary benefit still has to come from large-store completed batches.
