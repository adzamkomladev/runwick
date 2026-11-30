# Stage 4 long runs: retained history and the 18-minute SQLite soak

30 November 2026. Benchmarks only; no product code changed. Current product code is `7d18d9e` (main); the only harness change is `8ee6f40`, which publishes the first-claim drain clock for `--mode work` on branch `codex/stage4-long`. The old SQLite build is `35c8e21` (`/root/work/Spindle-stage4-old`), which predates S1, S2 and S3.

## How the runs were made

- One bench process at a time. Before every run the driver polled `/proc/loadavg` every 30 s and waited until the 1-minute load was at most 4 and the 5-minute load at most 5. The start load is recorded per run in `part1_summary.json` and `part2_summary.json`.
- Redis: `bench-redis`, `redis:8.2-alpine`, appendfsync always, AOF on, data on the container filesystem (disk). Recreated with the exact `reset_store` settings from `eng/bench-compare/ci/run.py`.
- PostgreSQL: `bench-pg`, `postgres:18`, data on tmpfs.
- SQLite: one file per run on the host disk (`/tmp`, ext4), WAL with synchronous FULL.
- Part 1 seeds the 20,000-job backlog with `--mode bulk`, then times only the `--mode work` process (first claim to last confirmed finish; the harness publishes the same clock as `--mode drain`). Every timed run used `--trace`, so the per-job stages are recorded. The fast profile is claim ahead 32 plus claims in flight 2; on Redis it also forces buffered finish.
- Part 2 used `--mode steady` through the crash harness: 18 minutes, 100 offers/s from 16 callers, 16 slots, 50 ms handlers, 1-hour retention in 5-row cleanup batches, two dashboard viewers, a schedule every second, an outbox at 10 messages/s, 10-second samples and two SIGKILLs. A first attempt with the default single caller only sustained about 80 offers/s, so it is kept only as a diagnostic and is not the comparison run.

Exact Part 1 command shapes:

```bash
DLL=tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll
# every arm: seed the fresh 20k backlog, then time only the work process
dotnet $DLL bench --store $STORE $STOREARGS --mode bulk --n 20000 $SEED
dotnet $DLL bench --store $STORE $STOREARGS --mode work --n 20000 --slots $SLOTS --seconds 1800 --trace $REUSE $FAST
# retained Redis: recreate the container, seed 50k, drain it, then the 20k above
docker rm -f bench-redis && docker run -d --name bench-redis -p 127.0.0.1:56392:6379   redis:8.2-alpine redis-server --appendonly yes --appendfsync always --no-appendfsync-on-rewrite no   --maxmemory-policy noeviction --aof-load-truncated no --save ""
dotnet $DLL bench --store redis --redis 127.0.0.1:56392 --mode bulk --n 50000
dotnet $DLL bench --store redis --redis 127.0.0.1:56392 --mode work --n 50000 --slots 32 --seconds 3600 --redis-reuse
# retained PostgreSQL: clone a 50k-terminal-job template (created once with bulk + work)
CREATE DATABASE bench_runwick TEMPLATE bench_retained_50k;
# retained SQLite: copy a drained 50k-terminal-job fixture
#   $SEED = --sqlite-seed $FIXTURE --sqlite-dir $TMP, $REUSE = --sqlite-reuse $TMP/runwick.db
```

The actual fixture path is recorded in `/tmp/runwick-long-work/sqlite-fixture-current.path`; the old-build one in `/tmp/runwick-long-work/sqlite-fixture-old.path`. The Part 2 seed was `/tmp/runwick-long-work/sqlite-soak-seed-50k.db` and its run directory `/tmp/runwick-long-work/p2-run`.

For Redis `$REUSE` is `--redis-reuse`; for PostgreSQL it is `--db-reuse`; for SQLite it is `--sqlite-reuse <file the bulk process created>`. `$FAST` is empty for the default profile and `--claim-ahead 32 --claims-in-flight 2 --buffered-finish` for the Redis fast runs, or the same without `--buffered-finish` on PostgreSQL and SQLite. Each of the 12 combinations ran 3 empty and 3 retained rounds in alternating order. The old-build rows use the same commands but the `35c8e21` DLL and a fixture created by that build; that build has no work-mode drain clock, so its jobs/s is `finished ÷ seconds` for the work process.

## Part 1: does 50,000 finished jobs slow a fresh 20,000-job drain?

Each value is the mean over 3 rounds, with the min–max in brackets. "Start load" lists the 1-minute load at the start of each of the three rounds and the range of the 5-minute load. "Confirmed" is jobs whose finish the worker saw; "duplicates" is jobs run minus jobs accepted. Wait p99 is enqueue (bulk dispatch) to handler start; handler-to-confirmed p99 is handler start to the confirmed finish.

Two drains started after a recorded gate pause (20.8 min and 30 s) with the backlog already seeded. Their wait p99 is reported net of that recorded pause; throughput is unaffected because the drain clock starts at the first claim. Exact per-run values are in `part1_summary.json`.

| Store | Slots | Worker | Start load empty (1-min rounds / 5-min range) | Start load retained (1-min rounds / 5-min range) | Empty jobs/s | 50k-retained jobs/s | Retained / empty | Confirmed empty / retained | Duplicates empty / retained | Wait p99 ms empty / retained | Handler→confirmed p99 ms empty / retained |
| --- | ---: | --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| redis | 16 | default | 2.0/3.9/3.5 / 4.4–4.9 | 2.0/3.7/3.4 / 4.2–5.0 | 663.5 (588.0–761.5) | 655.3 (574.1–713.7) | 0.98 (0.94–1.06) | 20000 / 20000 | 0 / 0 | 32459.1 (28184.5–35753.8) / 33540.7 (30530.7–37924.9) | 39.3 (27.1–46.6) / 47.1 (40.8–54.7) |
| redis | 16 | fast (ahead 32, in-flight 2) | 2.0/3.1/3.8 / 4.1–4.6 | 2.7/3.4/2.9 / 3.8–4.2 | 1818.1 (1601.4–1956.4) | 1851.5 (1759.8–1952.3) | 0.94 (0.93–1.22) | 20000 / 20000 | 0 / 0 | 13336.1 (12642.4–14722.0) / 13707.5 (12823.2–14514.9) | 91.6 (66.2–108.7) / 85.1 (66.7–120.1) |
| redis | 64 | default | 2.9/2.6/2.6 / 3.2–3.8 | 2.5/2.5/2.4 / 3.1–3.4 | 1636.7 (1492.2–1721.7) | 1417.0 (1345.1–1507.5) | 0.88 (0.82–0.90) | 20000 / 20000 | 0 / 0 | 14387.2 (13440.2–16101.1) / 17112.2 (16447.7–17856.4) | 43.1 (36.6–52.8) / 65.1 (61.3–68.1) |
| redis | 64 | fast (ahead 32, in-flight 2) | 2.9/3.0/3.0 / 3.1–3.2 | 2.4/2.5/3.5 / 3.0–3.2 | 2522.1 (2463.3–2601.2) | 2294.2 (2148.3–2391.6) | 0.94 (0.83–0.97) | 20000 / 20000 | 0 / 0 | 10176.1 (9655.4–10758.6) / 11540.1 (11129.6–12149.0) | 116.5 (99.0–131.0) / 96.5 (83.1–123.2) |
| postgres | 16 | default | 3.4/2.5/2.9 / 3.0–3.2 | 3.2/3.4/2.6 / 3.0–3.3 | 498.5 (393.7–560.9) | 622.1 (612.0–628.1) | 1.13 (1.12–1.59) | 20000 / 20000 | 0 / 0 | 43130.5 (36412.6–54523.7) / 33375.1 (32929.3–34099.2) | 101.3 (75.6–114.5) / 88.7 (83.9–98.1) |
| postgres | 16 | fast (ahead 32, in-flight 2) | 2.8/3.3/2.8 / 3.0–3.1 | 3.0/3.3/3.1 / 3.0–3.1 | 1745.1 (1653.2–1804.3) | 1830.3 (1804.7–1873.0) | 1.05 (1.00–1.09) | 20000 / 20000 | 0 / 0 | 12689.9 (12308.9–13407.9) / 12429.9 (12193.5–12618.3) | 135.1 (128.8–138.2) / 119.5 (109.4–125.6) |
| postgres | 64 | default | 2.8/3.0/2.6 / 3.0–3.1 | 2.5/3.2/2.4 / 2.9–3.1 | 1202.0 (804.1–1452.3) | 1339.4 (1304.7–1395.0) | 0.97 (0.96–1.64) | 20000 / 20000 | 0 / 0 | 22171.5 (14932.3–35535.6) / 16585.3 (15732.1–17093.2) | 81.4 (73.1–90.2) / 106.4 (87.8–143.6) |
| postgres | 64 | fast (ahead 32, in-flight 2) | 2.3/2.4/2.9 / 2.9–3.0 | 2.5/3.4/3.4 / 2.9–3.1 | 2181.1 (2093.6–2343.3) | 2134.0 (2001.9–2218.9) | 0.95 (0.95–1.04) | 20000 / 20000 | 0 / 0 | 11199.0 (11014.1–11323.4) / 10989.1 (10503.0–11552.3) | 184.1 (158.6–219.4) / 177.5 (156.9–207.4) |
| sqlite | 16 | default | 3.6/2.3/2.4 / 2.8–3.2 | 3.0/2.5/4.0 / 3.0–3.1 | 551.0 (517.7–584.6) | 679.6 (588.9–732.7) | 1.25 (1.07–1.39) | 20000 / 20000 | 0 / 0 | 36820.4 (34690.2–39078.2) / 30414.2 (27833.6–34926.9) | 66.8 (60.8–72.2) / 70.0 (56.0–94.9) |
| sqlite | 16 | fast (ahead 32, in-flight 2) | 3.3/2.8/3.6 / 3.0–3.2 | 2.9/2.9/3.7 / 3.0–3.3 | 639.2 (610.9–674.4) | 970.9 (909.5–1009.1) | 1.49 (1.47–1.60) | 20000 / 20000 | 0 / 0 | 31940.9 (30074.2–33562.7) / 21297.7 (20368.5–22682.7) | 85.6 (70.5–96.7) / 71.7 (65.4–79.4) |
| sqlite | 64 | default | 3.3/2.1/1.8 / 3.2–4.5 | 3.4/2.1/2.8 / 3.3–4.7 | 787.3 (732.8–833.2) | 1036.8 (885.6–1227.8) | 1.21 (1.20–1.54) | 20000 / 20000 | 0 / 0 | 26124.4 (24737.5–27941.8) / 20329.4 (16976.9–23435.5) | 74.7 (60.9–85.2) / 61.8 (42.7–77.3) |
| sqlite | 64 | fast (ahead 32, in-flight 2) | 3.0/2.7/2.3 / 3.5–4.1 | 2.4/3.2/2.4 / 3.8–4.7 | 800.5 (771.8–820.2) | 1028.2 (725.9–1282.3) | 1.33 (0.94–1.56) | 20000 / 20000 | 0 / 0 | 25556.5 (24885.6–26497.3) / 21232.8 (16216.0–28335.4) | 69.0 (63.7–72.3) / 101.2 (53.5–171.6) |
| sqlite (old 35c8e21) | 16 | default | — | 2.8/2.3/3.7 / 4.0–4.5 | — | 300.8 (242.1–355.9) | 2.26× (current ÷ old) | — / 20000 | — / 0 | — / 68334.9 (56354.1–82976.7) | — / 150.9 (97.9–228.2) |

The ratio is the median of the three paired round ratios (retained ÷ empty in the same round), with the range in brackets. Every timed run accepted and confirmed all 20,000 jobs and had 0 duplicate runs. Exact per-run start loads and values are in `part1_summary.json`; per-run result JSONs are in `runs/part1b/`.

### Verdict for Part 1

**No, not in any consistent way.** On today's code, 50,000 finished jobs leave a fresh 20,000-job drain within about ±6% in most cells, and several cells are faster. The one clear penalty is Redis at 64 slots: 0.88× with defaults and 0.94× with the fast profile, so 6–12% slower, and every round in those two cells was below 1.0. At 16 slots Redis is neutral (0.98× default, 0.94× fast; the fast rounds ranged 0.93–1.22). PostgreSQL is neutral to faster (1.13× at 16/default, 1.05× at 16/fast, 0.97× at 64/default, 0.95× at 64/fast); one 64/default round reached 1.64×, so that cell is noisy. SQLite's paired median is faster in all four cells (1.25×, 1.49×, 1.21×, 1.33×), though one 64/fast round was 0.94×. The likely reason is that the copied 50k fixture's file is already full-size and its pages are warm, so the drain does not pay file growth; that is a property of the retained file, not evidence that a larger history makes queries cheaper.

The wait p99 for a 20k backlog is 10–43 s, essentially the time the last-enqueued job waits for the drain; it tracks throughput and shows no separate retained-history tail. Handler-to-confirmed p99 stays at 39–184 ms with no consistent retained penalty. All 75 timed runs confirmed 20,000 of 20,000 jobs with 0 duplicate runs.

The old build shows what S1–S3 bought under retained history: 300.8 jobs/s at 16/default against 679.6 on today's code, 2.26× more; wait p99 68.3 s against 30.4 s, and handler-to-confirmed p99 151 ms against 70 ms. The old and current runs were not paired, and the old build has no work-mode drain clock, so its jobs/s also counts process start-up; the true gap is somewhat smaller than 2.26×, but still much larger than the round-to-round spread.

## Part 2: 18-minute SQLite soak with retained history

The fixture was a drained 50,000-job SQLite file made with the current build. Its timestamps were moved back two hours before the run, so the 1-hour retention horizon had the same work as the 2026-11-23 fixture, which was already older than an hour. The run then copied that fixture and used the normal crash harness.

Exact command:

```bash
DLL=tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll
dotnet $DLL bench --store sqlite --mode steady --seconds 1080 --rate 100 --calls 16 --slots 16 --job-ms 50 \
  --retention-hours 1 --cleanup-batch-rows 5 --schedule --outbox-rate 10 --sample-seconds 10 \
  --store-viewers 2 --crash-cycles 2 --trace --sqlite-seed $SOAK_SEED --sqlite-dir $RUNDIR --sqlite-keep
```

| Measure | 2026-11-23 mid-job rerun | This run |
| --- | --- | --- |
| Window / kills | 18 min, 2 SIGKILLs | 18 min, 2 SIGKILLs |
| Offers / accepted / refused | 108,001 / 105,526 / 2,475 (2.3%) | 108,006 / 106,925 / 1,081 (1.0%) |
| Durable completions/s | 94.8 | 98.8 |
| Segment completions/s | — | 100, 100, 96.8 |
| Accepted missing from store | 0 | 0 |
| Accepted finish not confirmed | 0 | 0 |
| Store jobs without a producer receipt | 2 (both succeeded) | 1 (all succeeded) |
| Receipt-less jobs not succeeded | 0 | 0 |
| Accepted jobs that crossed a crash | 25 | 20 |
| Jobs run more than once / explained by a crash | 11 / 11 | 19 / 19 |
| Reruns not explained by a crash | 0 | 0 |
| Store rows with execution count > 1 | 18 | 19 |
| Offer→pickup p50 / p99 / max | 0.42 s / 11.1 s / 70 s | 0.07 s / 2.22 s / 12.49 s |
| Offer→finish p50 / p99 | 0.32 s / 4.2 s | 0.17 s / 2.36 s |
| WAL peak | about 1,000 frames / 4.5 MB | 1,037 frames / 4.3 MB |
| Schedule jobs finished | 1,127 | 1,085 |
| Outbox staged / delivered / stage errors | 10,800 / 10,800 / 0 | 10,800 / 10,800 / 0 |
| Start load (1/5 min) | 4.2 / — | 1.30 / 3.15 |

The 2026-11-23 column is the mid-job rerun in `docs/reports/perf-round-2.md`. The combined counters here recorded 106,925 accepted; the ledgers recorded 106,965. The 40-job difference is dispatches that committed after a killed segment wrote its result but before it died; the reconciliation and all safety counts use the ledger total.

### Verdict for Part 2

**Passed every safety and consistency check; the zero-refusal bar was not met literally.** No accepted job was lost: accepted missing 0, accepted not succeeded empty, finish not confirmed 0. Twenty accepted jobs crossed a crash; 19 jobs ran more than once, and all 19 reruns are explained by a kill (0 unexplained). Nineteen store rows have an execution count above one. One store job had no producer receipt; it succeeded, which is the expected in-flight-dispatch case when a kill lands during a dispatch call (the 2026-11-23 rerun saw two). The four counts that would indicate inconsistent history are all 0: missing, finish not confirmed, receipt-less not succeeded, and reruns not explained. The outbox delivered all 10,800 staged messages with 0 stage errors, and the schedule finished 1,085 jobs.

WAL stayed bounded: the 109 samples peak at 1,037 frames / 4.3 MB, with 0 busy samples. That is the same ceiling as 2026-11-23 (about 1,000 frames / 4.5 MB).

At the nominal 100 offers/s, 1,081 of 108,006 offers were refused (1.0%), all `local_capacity_exceeded`; the two killed segments refused none and the final draining segment refused 3.0%. That is not zero, but it is below the 2.3% of the 2026-11-23 rerun and the 5.6% of the first combined run. The single-caller diagnostic only offered about 80/s and therefore saw 0 refusals; it is not the comparison. Throughput was 98.8 durable completions/s, above 94.8, and the tails were shorter: offer→pickup p99 2.22 s (max 12.49 s) against 11.1 s (max 70 s), and offer→finish p99 2.36 s against 4.2 s.

The host was quieter at the start (1.30 one-minute load against 4.2), so the throughput and tail improvement is not a like-for-like code comparison. The safety, refusal and WAL results are the comparable ones, and they pass.

## Data

Files are in [evidence/stage4/long-runs](evidence/stage4/long-runs/).

- `part1_summary.json` — all Part 1 rounds, runs and per-run start loads.
- `part2_summary.json` — reconciliation, refusals, WAL samples and segment totals.
- `part2_summary_singlecaller.json` — the diagnostic single-caller soak (about 80 offers/s, 0 refusals).
- Per-run JSONs and logs were not kept in the repo; the summaries above hold every per-run value.
