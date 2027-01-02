# SQLite cleanup during worker recovery

**The 24-hour check failed in round 87 of 96.** At 13:17 UTC on 28 December, the controller could not acquire the writer for its next cleanup batch. SQLite 3.53.3 was running on local ext4 with WAL and FULL synchronization. The [runtime manifest](evidence/checkpoint-screen-2026-12-26/current-restarts.sha256) identifies the earlier build used in the overload recovery exercise.

The [round and lock evidence](evidence/checkpoint-screen-2026-12-26/sqlite-cleanup-writer.json) separates the 86 completed rounds from the interrupted one. Each round tests a 1,000-step workflow, kills its worker while it is parked, accepts a signal offline and checks that the replacement reuses the saved work.

| Check | Completed rounds | Interrupted round |
| --- | ---: | ---: |
| Ordinary job and workflow pairs | 76,944 | 540 recorded |
| Stale decisions refused | 86 | 1 recorded |
| Rows cleaned up | 144,151 | 1,007 recorded |
| Saved prefix bodies re-executed | 0 | Unverified |
| Final reconciliation | Passed in all 86 | Incomplete |

The first 26 cleanup calls in round 87 succeeded. Call 27 returned `failed` with `transient_conflict_exhausted` for `job_detail_completed`. The words “attempt 1” refer to the first logical call in the [workload](../../tests/Runwick.Workloads/WorkflowSoak.cs). SQLite had already exhausted four attempts. The worker's normal cleanup loop can back off after recording a failure. The qualification run counts that failure and stops. A locked skip is a different result. Changing either the timeout or what counts as a successful cleanup would make the comparison less useful.

## Who held the writer

A separate Linux process queried the WAL writer byte with [F_GETLK](../../eng/bench-compare/wf-sqlite-writer.py) approximately every 50 ms. Worker identity requires both a process ID and a matching process start time. The final readings cover the end of the run.

| Time in UTC | Observation |
| --- | --- |
| 13:17:01 | Hourly host maintenance started. |
| 13:17:03 | The kernel logged a page-cache drop. |
| 13:17:04.220 | The writer byte was free. |
| 13:17:04.271–13:17:15.367 | 215 consecutive observations identified the replacement worker as the writer. |
| 13:17:15.418 | The writer byte was free again. |
| 13:17:15.685 | The controller's result file was last written. |

The sampler identifies the process at each observation. It cannot identify the statement, time spent in a system call or whether the same process released and reacquired the lock between samples. Recording began about 68 seconds into the first round and was interrupted for about 135 seconds later that day. Excluding the truncated file leaves 1,480,437 samples in 21 complete compressed files. The last round is covered.

## What the host evidence shows

The [maintenance timeline](evidence/checkpoint-screen-2026-12-26/sqlite-maintenance-windows.json) covers 22 sessions. The host drops the page cache and trims the root filesystem every hour at minute 17. These sessions occupied 0.77% of the observed run. Nine of ten same-owner sequences lasting at least five seconds started in one of those sessions. Five involved a worker and four involved the controller. An earlier dispatch failure on 15 December also fell in this window. These observations support investigating host interference. They cannot establish its cause.

Two hours after the cleanup failure, an [independent probe](evidence/checkpoint-screen-2026-12-26/fsync-window.py) wrote a 4 KiB block to a temporary file on the same filesystem once per second and synchronized each write. During minute 17 the median sync was 2.67 ms and the longest was 85.97 ms. Outside that minute the median was 1.79 ms and the longest was 66.36 ms. The [540 observations](evidence/checkpoint-screen-2026-12-26/fsync-window.json) include device discard counters. The file exercise did not reproduce an eleven-second delay. It omits SQLite, application page faults and lock acquisition.

Keep the failure visible and SQLite workflows experimental. Repeat on the same build as the other providers, with writer sampling, and on an independent durable volume when available. Do not infer a 24-hour pass from a shorter run.

## What cleanup reads under the writer lock

The original detail sweep reads every job for the application, including jobs whose detail already expired, then sorts the eligible jobs. The [isolated change](evidence/checkpoint-screen-2026-12-26/sqlite-expiry/README.md) uses the existing partial index to read one ordered range per terminal state. SQLite merges the succeeded and cancelled ranges before applying the page limit. Failed jobs use one range. The row, byte and time limits stay the same.

Both plan assertions failed on the original driver. The [candidate checks](evidence/checkpoint-screen-2026-12-26/sqlite-expiry/sqlite-expiry-checks.json) passed all five focused tests and 14 retention contracts. With 600 jobs sharing one terminal time, both drivers returned the same six pages of 100 jobs and reset the cursor on the empty tail.

We counted SQLite progress callbacks separately from elapsed time. Each callback represents approximately 100 instructions. Adding 1,000 expired jobs increased the original first page from 378 to 448 callbacks. The candidate used 291 in both cases. The empty failed-job sweep rose from 26 to 66 on the original and stayed at two on the candidate. These counts include the whole cleanup command. They cannot establish the cause of the earlier recovery failure.

### Cleanup time on large and small stores

The [five-pair screen](evidence/checkpoint-screen-2026-12-26/sqlite-expiry/screen.json) used the same batch limits as the recovery drill. Each call had 40 eligible jobs or no failed jobs. The large store also retained 150,000 terminal jobs with expired detail. Numbers are milliseconds on the writer thread. Ratios are medians of the five paired ratios. Lower is better.

| Expired jobs | Class | Original median | Candidate median | Paired ratio | Identical-build ratio |
| ---: | --- | ---: | ---: | ---: | ---: |
| 150,000 | Completed | 35.76 | 5.60 | 0.154 | 0.982 |
| 150,000 | Failed, empty | 22.35 | 3.11 | 0.128 | 0.909 |
| 0 | Completed | 4.95 | 4.74 | 0.953 | 1.134 |
| 0 | Failed, empty | 2.34 | 2.07 | 0.815 | 1.117 |

All five large-store pairs improved. The [identical-build control](evidence/checkpoint-screen-2026-12-26/sqlite-expiry/control.json) missed the 5% band for three measures, including both small-store checks. This leaves the overall result inconclusive. An earlier control did not record its SDK version. We discarded it and repeated the full control with the corrected recorder.

### Longer cleanup samples

The [next control](evidence/checkpoint-screen-2026-12-26/sqlite-expiry/extended-control.json) used 20 fresh processes per side of each pair. Each contributed 13 measured batches per cleanup class. The four median paired ratios fell inside the 5% band. Individual pairs still varied, particularly on the small store. The [five-pair screen](evidence/checkpoint-screen-2026-12-26/sqlite-expiry/extended-screen.json) and [seven new pairs](evidence/checkpoint-screen-2026-12-26/sqlite-expiry/extended-confirm.json) used the same settings. Times below are medians across the seven new arms on each side, in milliseconds.

| Expired jobs | Class | Identical builds | Screen ratio | Original | Candidate | Confirmation ratio |
| ---: | --- | ---: | ---: | ---: | ---: | ---: |
| 150,000 | Completed | 1.008 | 0.141 | 32.515 | 4.474 | 0.132 |
| 150,000 | Failed, empty | 1.003 | 0.095 | 21.210 | 1.869 | 0.085 |
| 0 | Completed | 1.003 | 1.033 | 5.093 | 4.697 | 0.982 |
| 0 | Failed, empty | 0.959 | 0.962 | 2.345 | 2.047 | 0.899 |

Large-store completed batches spent **86.8% less time on the writer** by the paired measure. All seven ratios were between 0.125 and 0.152. The first 100-row page in the separate instruction probe fell from 10,878 callbacks to 291. The empty failed-job check fell from 6,026 to two. The large fixture contains expired cancellations without attempts. It does not establish performance for a populated queue of failures or the overall recovery drill.

Small-store p99 raised a separate concern. Completed batches had p99 ratios of 1.066 in the screen and 1.057 in confirmation. Empty failed-job checks had ratios of 0.972 and 1.115. At 260 measurements, p99 is the third-slowest call. We kept both misses and defined a [larger check](evidence/checkpoint-screen-2026-12-26/sqlite-expiry/README.md#checking-the-small-store-tail) to test whether the regression is repeatable.

### Decision after 2,600 batches per side

The [larger control](evidence/checkpoint-screen-2026-12-26/sqlite-expiry/tail-control.json) used the original provider on both sides. Each pair covered 200 fresh processes per side and 2,600 measured calls per cleanup class on each side. All five pairs reconciled. The table shows ratios of the second arm to the first.

| Small store | Median paired ratio | Range over five pairs |
| --- | ---: | ---: |
| Completed median | 1.007 | 0.996–1.029 |
| Empty failed median | 0.994 | 0.985–1.030 |
| Completed p99 | 1.113 | 0.962–1.187 |
| Empty failed p99 | 1.026 | 0.952–1.088 |

The same build differed by **11.3%** on completed p99, enough to conceal a 5% regression. We stopped before the candidate comparison. The published summary keeps every paired result and the digest of the complete capture. Both median improvements on the large fixture remain visible. The small-store latency check is inconclusive, so the provider retains its original query.

### Compatibility of replacement SQLite libraries

The [minimum-engine check](evidence/checkpoint-screen-2026-12-26/sqlite-expiry/minimum.json) substituted a build of SQLite 3.38.0 from the [published source](https://www.sqlite.org/releaselog/3_38_0.html). The source digest matched the release. All five tests failed at migration on both drivers, before reaching the expiry query. With `trusted_schema=OFF`, SQLite rejected `json_type()` in a check constraint. A single-table reproduction failed on 3.38.0 and passed on 3.45.1 and the bundled 3.53.3. Runwick still checks for version 3.38 or newer. The [installation guidance](../Runwick.Docs/content/docs/sqlite.mdx#requirements) now explains why a successful version check alone is insufficient.
