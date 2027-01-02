# Ordinary job comparison, 26 December 2026

These five-pair development screens use [the local comparison driver](../../eng/bench-compare/ci/README.md#comparing-local-release-builds) on one shared eight-CPU host. Each case alternates the order of its two arms. The control runs v0.4.0 against itself. The comparison runs a frozen development build including named stops against v0.4.0. The evidence records both commits, assembly hashes, settings, load, outcomes and per-run timings. The development commit identifies the starting tree, with local edits included in the hashes.

Both arms use the original comparison profile, which varies producer slots with the case. This is separate from the eight-call product profile. Each job has a 1 KiB payload. Enqueue and bulk measure accepted inserts. Drain measures confirmed successes from worker start. Steady measures completions through drain, with 30 seconds of scheduled offers. The two absolute columns are medians. Ratios are the median of within-round development divided by release. The control range is the minimum and maximum paired rate ratio. A refusal in either arm excludes the whole case from the corresponding ratios. Every accepted job must be accounted for. A dash indicates missing or excluded evidence.

Targets are at least 0.95 for throughput and at most 1.10 for latency. The latency column covers insert p99 on single adds and dispatch-to-stored-finish p99 on steady traffic. Pickup needs separate tracing. A control outside 0.95–1.05 cannot resolve a 5% change. These measurements do not certify a release.

## Findings

All 600 runs reconciled the work the stores accepted. No offers were refused in the 100/s cases. At 500/s, PostgreSQL accepted all offers. Development refused 477 of 75,000 on SQLite and 203 of 74,998 on Redis. One development Redis window generated 14,996 of 15,000 scheduled offers. The off-schedule window and refusals both disqualify that case. No rates are pooled across stores.

The largest observed concerns include the SQLite 64-slot drain ratio of 0.689 and PostgreSQL steady 100/s finish p99 ratio of 2.565. The latter ranged from 0.422 to 5.446 across pairs. Every control had at least one noisy metric or a refusal. These are reasons to repeat on a stable host. They cannot establish that the development changes caused a regression.

The frozen development build predates the additional refusal counters. The [separate SQLite diagnostic](checkpoint-screen-2026-12-26.md#sqlite-admission-pressure-at-500-ordinary-jobss) used those counters. The evidence was reprocessed after adding separate refusal and missed-schedule reporting to the validator. It preserves failed cases and omits their ratios.

## How steady were identical builds?

Rechecking all 600 windows reproduced the 56 eligible case summaries. The other four were the SQLite and Redis 500/s cases in both comparisons. Of the 30 identical-build cases, two had refusals and 23 had at least one throughput ratio outside 0.95–1.05. **Only five kept every throughput pair within 5%.** All five had at least one p99 ratio outside that band.

| Store | Cases within 5% on throughput | Finish p99 range across ten control windows at 100/s |
| --- | --- | ---: |
| PostgreSQL | enqueue-c1, steady-100, steady-500 | 88.68–246.74 ms |
| Redis | steady-100 | 55.84–149.94 ms |
| SQLite | steady-100 | 80.20–91.36 ms |

The [control results and Redis file-size changes](evidence/checkpoint-screen-2026-12-26/jobs-noise.json) show a pattern in the order of the runs. At 100/s the Redis append-only file (AOF) shrank during the first arm of all ten pairs and grew during every second arm, even as the builds traded places. Across all cases it shrank in 39 of 100 control windows and 37 of 100 comparison windows, including every bulk-100 window in both sets. The original measurements lacked rewrite counters. File growth alone cannot establish bytes written per job or explain the latency spread.

Repeat the control on a quiet host with [a fresh server for each arm](../../eng/bench-compare/ci/README.md#diagnosing-variation-between-identical-builds). Set `JOB_FRESH_STORES=1` for both the identical-build control and the development comparison on Redis and PostgreSQL. SQLite already uses a new file per arm. Keep those results separate from the reused-server measurements in this report. Check the recorded rewrite and host pressure counters before judging a 5% change.

<details>
<summary>Recheck the window counts</summary>

The [pair validator](../../eng/bench-compare/ci/job_pairs.py) checks the original per-window records. In the published JSON, `stableRateCases` lists cases where every paired throughput ratio stayed within the control band. The AOF arrays give the signed difference between the ending and starting `aof_current_size` in bytes. Use `columnOrder` to match each value with the Redis observations by arm and round. The head ran first in odd rounds and the base ran first in even rounds.

Run these checks from the repository root.

```sh
evidence=docs/reports/evidence/checkpoint-screen-2026-12-26
# List the five cases and whether each p99 series stayed within 5%.
jq -r '.system as $store | .tests | to_entries[] |
  select((.value.insertsPerSec // .value.confirmedPerSec // .value.completionsPerSec).withinFivePercent) |
  [$store, .key, (.value.insertP99Ms // .value.finishP99Ms).withinFivePercent] | @tsv' \
  "$evidence/jobs-pg-control.json" "$evidence/jobs-redis-control.json" "$evidence/jobs-sqlite-control.json"
# Count the negative size changes in the control and comparison, respectively.
jq '.redisAof | .control, .release | [.sizeDeltaBytes[][] | select(. < 0)] | length' \
  "$evidence/jobs-noise.json"
```

</details>

## SQLite

[Identical-build observations](evidence/checkpoint-screen-2026-12-26/jobs-sqlite-control.json) and [development comparison](evidence/checkpoint-screen-2026-12-26/jobs-sqlite-release.json).

Both builds shipped SQLite 3.53.3. The Linux x64 native library SHA-256 was `b0f5c48026fedcf9f05cf31c6fadf9e1e001ca59cd85aa68b8b6814e52c18a07` in both frozen trees.

| Case | Control range | Release jobs/s | Development jobs/s | Rate ratio | p99 ratio | Decision |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| enqueue-c1 | 0.911–1.392 | 515.4 | 486.5 | 0.984 | 0.993 | inconclusive |
| enqueue-c16 | 0.914–1.049 | 1,615.8 | 1,617.8 | 0.996 | 0.919 | inconclusive |
| enqueue-c64 | 0.974–1.250 | 1,548.4 | 1,364.3 | 0.889 | 1.226 | inconclusive |
| bulk | 0.943–1.359 | 4,375.8 | 4,727.8 | 1.025 | — | inconclusive |
| bulk-100 | 0.886–1.038 | 4,662.2 | 4,678.0 | 1.010 | — | inconclusive |
| drain-w1 | 0.907–1.091 | 326.3 | 336.9 | 1.034 | — | inconclusive |
| drain-w16 | 0.617–1.078 | 1,284.8 | 1,134.5 | 0.883 | — | inconclusive |
| drain-w64 | 0.643–1.110 | 2,070.2 | 1,425.9 | 0.689 | — | inconclusive |
| steady-100 | 0.999–1.002 | 99.9 | 99.8 | 0.999 | 0.914 | inconclusive |
| steady-500 | — | — | — | — | — | refused |

| Run | Case | Arm | Offered | Refused | Accepted | Succeeded |
| --- | --- | --- | ---: | ---: | ---: | ---: |
| Control | steady-100 | v0.4.0 | 15,001 | 0 | 15,001 | 15,001 |
| Control | steady-100 | v0.4.0 twin | 15,001 | 0 | 15,001 | 15,001 |
| Control | steady-500 | v0.4.0 | 75,002 | 1,055 | 73,947 | 73,947 |
| Control | steady-500 | v0.4.0 twin | 75,002 | 337 | 74,665 | 74,665 |
| Comparison | steady-100 | v0.4.0 | 15,001 | 0 | 15,001 | 15,001 |
| Comparison | steady-100 | development | 15,002 | 0 | 15,002 | 15,002 |
| Comparison | steady-500 | v0.4.0 | 75,001 | 354 | 74,647 | 74,647 |
| Comparison | steady-500 | development | 75,000 | 477 | 74,523 | 74,523 |

## PostgreSQL

[Identical-build observations](evidence/checkpoint-screen-2026-12-26/jobs-pg-control.json) and [development comparison](evidence/checkpoint-screen-2026-12-26/jobs-pg-release.json).

| Case | Control range | Release jobs/s | Development jobs/s | Rate ratio | p99 ratio | Decision |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| enqueue-c1 | 0.966–1.009 | 347.6 | 355.4 | 1.022 | 0.944 | inconclusive |
| enqueue-c16 | 0.920–1.070 | 2,313.9 | 2,200.0 | 1.006 | 1.048 | inconclusive |
| enqueue-c64 | 0.991–1.081 | 2,173.2 | 2,067.6 | 0.978 | 0.960 | inconclusive |
| bulk | 0.775–0.998 | 6,062.7 | 5,930.9 | 0.978 | — | inconclusive |
| bulk-100 | 0.929–1.055 | 5,129.6 | 5,223.2 | 0.994 | — | inconclusive |
| drain-w1 | 0.902–1.095 | 184.3 | 181.6 | 1.021 | — | inconclusive |
| drain-w16 | 0.944–1.052 | 1,072.8 | 1,096.3 | 1.032 | — | inconclusive |
| drain-w64 | 0.898–1.077 | 2,189.4 | 2,162.2 | 0.985 | — | inconclusive |
| steady-100 | 0.999–1.001 | 99.8 | 99.8 | 1.000 | 2.565 | inconclusive |
| steady-500 | 0.998–1.000 | 499.4 | 499.4 | 1.000 | 0.809 | inconclusive |

| Run | Case | Arm | Offered | Refused | Accepted | Succeeded |
| --- | --- | --- | ---: | ---: | ---: | ---: |
| Control | steady-100 | v0.4.0 | 15,000 | 0 | 15,000 | 15,000 |
| Control | steady-100 | v0.4.0 twin | 15,002 | 0 | 15,002 | 15,002 |
| Control | steady-500 | v0.4.0 | 75,000 | 0 | 75,000 | 75,000 |
| Control | steady-500 | v0.4.0 twin | 75,000 | 0 | 75,000 | 75,000 |
| Comparison | steady-100 | v0.4.0 | 15,003 | 0 | 15,003 | 15,003 |
| Comparison | steady-100 | development | 15,001 | 0 | 15,001 | 15,001 |
| Comparison | steady-500 | v0.4.0 | 75,003 | 0 | 75,003 | 75,003 |
| Comparison | steady-500 | development | 75,000 | 0 | 75,000 | 75,000 |

## Redis

[Identical-build observations](evidence/checkpoint-screen-2026-12-26/jobs-redis-control.json) and [development comparison](evidence/checkpoint-screen-2026-12-26/jobs-redis-release.json).

| Case | Control range | Release jobs/s | Development jobs/s | Rate ratio | p99 ratio | Decision |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| enqueue-c1 | 0.877–1.027 | 441.9 | 418.4 | 1.057 | 0.970 | inconclusive |
| enqueue-c16 | 0.929–1.359 | 2,558.8 | 2,451.5 | 0.987 | 0.995 | inconclusive |
| enqueue-c64 | 1.001–1.061 | 2,731.2 | 2,686.2 | 0.944 | 0.988 | inconclusive |
| bulk | 0.959–1.100 | 6,126.2 | 6,100.6 | 0.957 | — | inconclusive |
| bulk-100 | 0.851–1.183 | 5,871.4 | 5,794.4 | 1.006 | — | inconclusive |
| drain-w1 | 0.996–1.158 | 214.8 | 206.2 | 1.005 | — | inconclusive |
| drain-w16 | 0.830–1.041 | 1,327.2 | 1,291.0 | 0.994 | — | inconclusive |
| drain-w64 | 0.750–1.244 | 2,392.6 | 2,388.3 | 1.037 | — | inconclusive |
| steady-100 | 1.000–1.001 | 100.0 | 99.9 | 1.000 | 0.997 | inconclusive |
| steady-500 | — | — | — | — | — | refused |

| Run | Case | Arm | Offered | Refused | Accepted | Succeeded |
| --- | --- | --- | ---: | ---: | ---: | ---: |
| Control | steady-100 | v0.4.0 | 15,002 | 0 | 15,002 | 15,002 |
| Control | steady-100 | v0.4.0 twin | 15,002 | 0 | 15,002 | 15,002 |
| Control | steady-500 | v0.4.0 | 75,002 | 0 | 75,002 | 75,002 |
| Control | steady-500 | v0.4.0 twin | 75,003 | 326 | 74,677 | 74,677 |
| Comparison | steady-100 | v0.4.0 | 15,001 | 0 | 15,001 | 15,001 |
| Comparison | steady-100 | development | 15,001 | 0 | 15,001 | 15,001 |
| Comparison | steady-500 | v0.4.0 | 75,002 | 92 | 74,910 | 74,910 |
| Comparison | steady-500 | development | 74,998 | 203 | 74,795 | 74,795 |
