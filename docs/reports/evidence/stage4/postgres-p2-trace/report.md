# P2: PostgreSQL drain trace — which bucket dominates

Date: 2026-11-29. Worktree `/root/work/Spindle-stage4-p2` (branch `codex/stage4-p2`). Diagnostic only; no product code was changed.

## What was measured

A fresh backlog of **20,000 ready 1 KiB jobs** on one queue (`load`), drained by the shipped public worker with **16 slots**, a **300 s lease**, a no-op handler, resource usage **on** (the product default), and buffered finish **on** (the PostgreSQL default). Two arms, three rounds each, alternating order:

| Arm | Claim ahead | Claims in flight |
|---|---:|---:|
| defaults | 0 | 1 |
| fast profile | 32 | 2 |

PostgreSQL was a private PostgreSQL **18.7** container on tmpfs (`runwick-pg-p2`), with `pg_stat_statements.track=all`, `track_functions=all` and `track_io_timing=on`. Seeding and draining ran as **two processes**: `bench --mode bulk` seeded and exited (flushing every per-backend counter), then all counters were reset and the WAL LSN noted, then `bench --mode work --db-reuse` drained the same database with the public worker. This is the only harness change from the suggested `Stage2Worker` path: `Stage2Worker` seeds and drains in one process, and its seed's table/function counters stay pending in the seed connections until process exit, so they reappear after a mid-process reset. A separate seed process makes the reset exact. The worker and store path are the same public code; `--trace` supplied the in-memory handler→confirmed p99 (it matched the ledger p99 to 1 ms).

Counters were collected from `pg_stat_statements`, `pg_stat_user_functions`, `pg_stat_user_tables`, `pg_stat_wal`, `pg_stat_io` and `pg_stat_database`, and `pg_stat_activity` was sampled every 50 ms during each drain. `pg_stat_user_tables` was verified at zero after the reset in every run.

## The table per arm

Medians of three rounds, with the range in brackets. “Drain” is first handler start to last confirmed finish (ledger); “server function” is the sum of `pg_stat_user_functions.self_time` (includes planning and PL/pgSQL); “SQL exec” is the sum of leaf `pg_stat_statements.total_exec_time` (executor only). FPI bytes are `wal_fpi × 8192`.

| Per job | Defaults | Fast profile |
|---|---:|---:|
| Drain seconds | **41.77** [36.66–46.12] | **12.47** [12.42–16.33] |
| Jobs/s | 479 [434–545] | 1,603 [1,225–1,610] |
| Server function time, ms | 2.577 [2.296–2.786] | 1.719 [1.694–2.109] |
| Server active time, ms | 2.774 [2.48–3.02] | 1.859 [1.83–2.29] |
| SQL exec time, ms | 1.173 | 0.908 |
| WAL bytes | 7,554 [7,537–7,612] | 7,973 [7,940–7,981] |
| WAL records | 61.6 [61.4–62.1] | 64.4 [64.1–64.4] |
| Full-page images, count | 0.0003 [4–6 per run] | 0.0004 [6–8 per run] |
| Full-page-image bytes | 2.5 [1.6–2.5] | 3.3 [2.5–3.3] |
| WAL writes / fsyncs (pg_stat_io) | 0.185 / 0.183 | 0.100 / 0.098 |
| WAL fsync time, ms | 0.000 | 0.000 |
| COMMIT statement, ms | 0.0004 | 0.0002 |
| HOT updates per job (share of updates) | 1.39 / 6.12 (**22.7%**) | 0.57 / 6.06 (**9.4%**) |
| Real jobs per claim | 8.30 [8.24–8.34] | 15.95 [15.9–16.0] |
| Real jobs per finish | 16.9 [16.2–18.3] | 30.26 [28.3–30.4] |
| Handler return → confirmed p99, ms | 141 [106–145] | 170 [160–195] |
| Handler return → confirmed p50, ms | 47 [44–48] | 44 [43–51] |
| Claims-in-flight high water | 0 | 2 |
| Lock-wait samples | 0 | 0–1 |

The fast profile is **3.3× faster** at the median (1,603 vs 479 jobs/s). It removes worker-loop and claim-call overhead, not server work: server function time per job falls only from 2.58 to 1.72 ms, and WAL per job actually rises 5.6% (7,554 → 7,973 B) because the faster drain gets less page reuse (HOT falls from 22.7% to 9.4%; the jobs table is 0% HOT in both arms). Its larger finish batches also raise the handler→confirmed p99 from 141 to 170 ms (p50 stays ~44 ms), still far inside the 300 s lease; the tail is batching latency, not a lease risk.

### Bucket table — defaults

Function self time is the primary server-time split. WAL is attributed by statement and normalized by 0.985 so the column sums to `pg_stat_wal`. HOT is the table-level HOT ratio weighted by the updates attributed to the bucket. (The split of that function time into planning and execution is measured separately in “The planning surprise”.)

| Bucket | Function ms/job | Share | SQL exec ms/job | WAL B/job | FPI B/job | Updates/job | HOT share | Lock waits |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Receipt admission | 0.614 | **23.8%** | 0.244 | 781 | 0.8 | 1.12 | 61.3% | 0 |
| Decided trigger | 0.320 | **12.4%** | 0.019 | 0 | 0 | 0 | — | 0 |
| Claim | 0.897 | **34.8%** | 0.545 | 3,464 | 0 | 2.00 | 15.1% | 0 |
| Finish | 0.580 | **22.5%** | 0.309 | 3,274 | 0.4 | 3.00 | 12.9% | 0 |
| Gate / utility / startup | 0.167 | 6.5% | 0.056 | 34 | 0.4 | 0.00 | 71.4% | 0 |
| **Total** | **2.577** | **100%** | **1.173** | **7,554** | **2.5** | **6.12** | **22.7%** | **0** |

### Bucket table — fast profile

| Bucket | Function ms/job | Share | SQL exec ms/job | WAL B/job | FPI B/job | Updates/job | HOT share | Lock waits |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| Receipt admission | 0.430 | **25.3%** | 0.174 | 687 | 1.6 | 1.06 | 28.5% | 0 |
| Decided trigger | 0.222 | **13.1%** | 0.015 | 0 | 0 | 0 | — | 0 |
| Claim | 0.556 | **32.4%** | 0.410 | 3,648 | 0 | 2.00 | 2.6% | 0 |
| Finish | 0.419 | **23.6%** | 0.276 | 3,623 | 1.2 | 3.00 | 7.2% | 0 |
| Gate / utility / startup | 0.092 | 5.4% | 0.033 | 23 | 0.4 | 0.00 | 82.6% | 0 |
| **Total** | **1.719** | **100%** | **0.908** | **7,973** | **3.3** | **6.06** | **9.4%** | **0** |

**Reading the bucket tables.** The receipt path means the durable command receipt for each item: the R1 insert, the cross-class lookup, the R4 finalize and its deferred check. Every finished job has its own durable Finish receipt, so this work is **once per job** and does not amortize when claims get bigger. Claims carry one receipt per claim call, so claim-ahead removes most of the claim receipts but none of the finish receipts. That is why the receipt path keeps its share when the fast profile cuts claim calls from ~2,410 to ~1,254 (8.3 to 16.0 jobs/claim) and finish calls from ~1,185 to ~661 (16.9 to 30.3 jobs/finish).

### The planning surprise

The store's connection string sets `plan_cache_mode=force_custom_plan` (`src/Runwick.Postgres/Store/PgDataSources.cs:159`, deliberate, PF-03). Every execution is therefore re-planned. In a fast 20k round with planning tracked, `plans = calls` for essentially every statement, including the two per-receipt `EXISTS` lookups:

| Statement | Calls | Plan ms/job | Plans |
|---|---:|---:|---:|
| Decided trigger: `EXISTS (… NEW.application …)` | 21,253 | **0.209** | 21,253 |
| Receipt cross-class: `EXISTS (… CASE p_class …)` | 21,252 | **0.190** | 21,252 |
| Claim candidate `SELECT … array_agg(job_id …)` | 1,252 | 0.030 | 1,252 |
| Claim body `WITH s AS MATERIALIZED …` | 1,251 | 0.060 | 1,251 |
| Finish body `WITH s AS MATERIALIZED …` | 916 | 0.063 | 916 |
| Receipt insert | 21,252 | 0.020 | 21,252 |
| Usage update | 916 | 0.010 | 916 |

The two receipt `EXISTS` checks alone are ~**0.40 ms/job of planning** — about **a quarter of the fast arm's 1.72 ms/job server time** — for 0.03 ms of actual execution (0.016 and 0.015 ms/job in the same round). This is why the decided trigger looks expensive in function time but almost free in `total_exec_time`: function time includes the forced re-planning, executor time does not. It is the clearest single lever the trace found (a generic plan, a cached plan, or folding the check into the receipt read would remove most of it). The plan diagnostic ran under host contention (drain 26 s), so its plan milliseconds are inflated; the counts (`plans = calls`) are exact and the per-call order of magnitude is ~0.2 ms.

### Top 15 statements by total time — fast profile, round 2 (clean)

Rows marked **inclusive** are the whole function call and contain the nested rows, so do not sum the column. `ms/job` is `total_exec_time` over 20,000 jobs; planning is excluded here and is shown separately above.

| # | Bucket | Kind | Calls | ms/job | WAL B/job | FPI | Statement |
|---:|---|---|---:|---:|---:|---:|---|
| 1 | Finish | inclusive | 660 | 0.793 | 4,132 | 3 | `SELECT * FROM runwick.finish_many_v3(…)` |
| 2 | Claim | inclusive | 1,253 | 0.731 | 3,775 | 2 | `SELECT * FROM runwick.reserve_and_begin_v3(…)` |
| 3 | Claim | body | 1,251 | 0.344 | 3,456 | 0 | `WITH s AS MATERIALIZED (… x.job_id, x.token …)` |
| 4 | Finish | body | 660 | 0.174 | 2,799 | 0 | `WITH s AS MATERIALIZED (… x.command_id, x.job_id …)` |
| 5 | Receipt | insert | 21,253 | 0.138 | 475 | 1 | `INSERT INTO runwick.storage_commands (…)` |
| 6 | Finish | usage | 660 | 0.075 | 817 | 3 | `UPDATE runwick.job_attempts AS a SET usage = u.usage …` |
| 7 | Receipt | finalize | 1,251 | 0.040 | 219 | 1 | `SELECT runwick.rw_finalize_v1(…)` |
| 8 | Claim | candidate | 1,253 | 0.025 | 57 | 0 | `SELECT … array_agg(c.job_id ORDER BY c.eligible_at …)` |
| 9 | Receipt | finalize | 1,252 | 0.024 | 219 | 1 | `UPDATE runwick.storage_commands SET status = …` |
| 10 | Trigger | decision check | 21,253 | 0.015 | 0 | 0 | `EXISTS (… NEW.application …)` |
| 11 | Claim | FK check | 40,000 | 0.014 | 109 | 0 | `SELECT … ONLY "runwick"."job_generations" … FOR KEY SHARE` |
| 12 | Receipt | cross-class check | 21,253 | 0.013 | 0 | 0 | `EXISTS (… CASE p_class …)` |
| 13 | Finish | lease/cancel pre-check | 660 | 0.011 | 0 | 0 | `SELECT … array_agg(i.k) … p_job_ids …` |
| 14 | Other | clock helper | 44,419 | 0.010 | 0 | 0 | `SELECT (date_part(…) * …)::bigint` |
| 15 | Claim | cancel/budget pre-check | 1,251 | 0.010 | 0 | 0 | `SELECT … array_agg(j.job_id) FILTER (WHERE j.cancel_requested_at …)` |

The default arm's top 15 is the same set with 2,398 claim calls and 1,157 finish calls; the receipt insert is 0.197 ms/job and the receipt wrapper 0.065 ms/job. The receipt insert is the largest single leaf statement in the default arm.

### Raw counters, next to the table — median round (default r2, fast r2)

| Counter | Defaults | Fast profile |
|---|---:|---:|
| `pg_stat_wal`: records / FPI / bytes / buffers_full | 1,227,630 / 4 / 150,738,414 / 0 | 1,288,078 / 6 / 159,455,011 / 0 |
| `pg_stat_io` client backends: writes / write bytes / fsyncs / fsync ms | 3,692 / 177,381,376 / 3,664 / 0 | 1,992 / 172,433,408 / 1,963 / 0 |
| `pg_stat_io` walwriter: writes / write bytes / fsyncs | 133 / 4,833,280 / 133 | 54 / 4,669,440 / 54 |
| `pg_stat_database`: commits / rollbacks | 3,688 / 2 | 1,989 / 3 |
| `pg_stat_database`: blocks read / hit | 175 / 4,631,811 | 242 / 4,776,547 |
| `pg_stat_database`: tuples inserted / updated / deleted | 104,933 / 122,434 / 16 | 103,833 / 121,276 / 4 |
| `pg_stat_database`: active / session time, ms | 55,478 / 318,824 | 37,175 / 103,417 |
| `pg_stat_database`: sessions / deadlocks | 11 / 0 | 11 / 0 |
| `job_attempts`: rows / closed / with usage | 20,000 / 20,000 / 20,000 | 20,000 / 20,000 / 20,000 |
| Receipts: durable rows / decided; ownership rows / decided | 20,204 / 20,204; 2,397 / 2,397 | 20,204 / 20,204; 1,251 / 1,251 |
| Jobs by state | succeeded 20,000 | succeeded 20,000 |
| Wait samples: rows / 50 ms instants / Lock samples | 6,348 / 879 / **0** | 2,065 / 278 / **0** |

The durable receipt count is 20,204, not 20,000, because the seed's ~200 dispatch receipts remain in the table; only statistics were reset, not rows. The drain itself inserted about 20,000 durable receipts and 2,397 (default) or 1,251 (fast) ownership receipts. Every attempt has usage.

### Table writes and HOT share — median round

| Table | Default ins / upd / HOT | Fast ins / upd / HOT |
|---|---:|---:|
| `jobs` | 0 / 40,000 / **0** | 0 / 40,000 / **0** |
| `job_attempts` | 20,000 / 40,000 / 8,848 (22.1%) | 20,000 / 40,000 / 4,225 (10.6%) |
| `job_generations` | 0 / 20,000 / 5,985 (29.9%) | 0 / 20,000 / 1,059 (5.3%) |
| `queue_events` | 60,000 / 0 / 0 | 60,000 / 0 / 0 |
| `storage_commands_durable` | 20,002 / 20,002 / 11,325 (56.6%) | 20,002 / 20,002 / 4,751 (23.8%) |
| `storage_commands_ownership` | 2,398 / 2,397 / 2,397 (100%) | 1,253 / 1,251 / 1,251 (100%) |
| `cleanup_progress` | 14 / 14 / 14 | 14 / 14 / 14 |
| `worker_instances` | 1 / 21 / 11 | 1 / 9 / 5 |

The `jobs` row is the surprise: all 40,000 updates (two per job: claim and finish) are **non-HOT**, and many move to a new page (36% default, 72% fast). It is a large part of claim/finish WAL. The durable receipt's HOT share is high when pages have room; the fast arm gets less of it.

## Full-page images

In the three timing rounds FPI is essentially zero: 4–6 FPIs in a 20k drain (2–3 bytes/job). The seed writes every page after the startup checkpoint and no checkpoint runs during a 12–46 s drain, so the drain's first modification of a page does not need a full-page image. That is the right number for “seed then drain”.

A separate fast round with an explicit `CHECKPOINT` between seed and drain is the other half of the picture: **5,782 FPIs = 47.4 MB = 2.37 kB/job**, and WAL rises from 7,973 to **10,007 B/job (+25%)**. That run also had autovacuum activity and 28 lock samples (host contention), so use it as an FPI upper bound, not a timing point. The message is that FPI is a checkpoint-phase cost, not an intrinsic per-job cost; whether it appears depends on where the drain falls relative to the checkpoint cycle.

## Lock waits and commit waits

Lock waits are effectively absent in the main arms: **0 Lock samples** in all three default rounds and 0–1 in the fast rounds, out of 879 (default) and 278 (fast) sampling instants. The lock waits that did appear in late diagnostics were `transactionid` waits inside `finish_many_v3` during host contention/autovacuum, not a normal-path pattern.

Commit waits are zero **on this tmpfs**: `pg_stat_io` reports 0.000 ms of WAL fsync time and 0.000 ms write time per job, and the `COMMIT` statement itself is 0.0002–0.0004 ms/job. On a real disk the per-commit fsync would be the missing cost; do not carry these absolute jobs/s to disk.

## P3 diagnostic: do attempt-row rewrites matter?

The Fast arm was repeated with `--no-usage` (the only change; the usage UPDATE still runs but has no non-NULL inputs, so it matches no rows). Three rounds each:

| Metric | Usage on (fast) | Usage off (fast) |
|---|---:|---:|
| WAL bytes/job | 7,940 / 7,973 / 7,981; **median 7,973** | 7,150 / 7,032 / 7,014; **median 7,032** |
| Delta | | **−940 B/job (−11.8%)** |
| Usage UPDATE WAL | 817 B/job | ~0.4 B/job (no rows) |
| Usage UPDATE exec | 0.075 ms/job | 0.012 ms/job (scan only) |
| `job_attempts` updates | 40,000 (2/job) | 20,000 (1/job) |
| Drain seconds | 12.42 / 12.47 / 16.33 | 11.58, then 26.22\* and 28.89\* |
| Handler return → confirmed p99 | 160 / 170 / 195 ms | 115 / 148 / 191 ms |

\* The second and third usage-off runs started at load 3.8/2.7 but the 1-minute load rose during the run; both show 30–36 `transactionid` lock samples and are not usable for timing. Only the first usage-off round (11.58 s) is a clean time comparison; it is ~7% faster than the best usage-on round, consistent with removing ~0.09 ms/job of server work.

**Answer for P3:** the rewrite is real for **WAL**, not for **time**. The second update of an already-closed attempt row costs ~0.8–0.9 kB/job, about 10–12% of drain WAL; folding usage into the close (P3) would remove most of that, comfortably clearing the 2.5% WAL gate. Its server time is ~0.08 ms/job (about 5% of the fast arm's 1.72 ms/job), inside the run-to-run noise of drain wall time. P3 is a storage saving, exactly as its earlier result suggested; it is not a speed fix.

## Exact commands

```bash
# 1. private PostgreSQL 18.7 on tmpfs
docker run -d --rm --name runwick-pg-p2 \
  --tmpfs /var/lib/postgresql:rw,size=2g \
  -e POSTGRES_PASSWORD=pg -p 127.0.0.1::5432 postgres:18 \
  -c shared_preload_libraries=pg_stat_statements \
  -c pg_stat_statements.track=all -c track_functions=all -c track_io_timing=on
pg_p2_port=$(docker port runwick-pg-p2 5432/tcp | cut -d: -f2)
psql -h 127.0.0.1 -p "$pg_p2_port" -U postgres -d postgres \
  -c "CREATE EXTENSION pg_stat_statements"

# 2. workload build
dotnet build -c Release tests/Runwick.Workloads

# 3. seed a fresh database (worker never started)
dotnet tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll bench \
  --mode bulk --n 20000 --calls 4 --batch-items 100 --producer-calls 8 --payload 1024 \
  --store postgres --db bench_runwick_p2 \
  --conn "Host=127.0.0.1;Port=$pg_p2_port;Username=postgres;Password=pg;Database=postgres" \
  --out full/default-r1-seed.json

# 4. reset every counter after the seed process has exited, note the LSN
psql -h 127.0.0.1 -p "$pg_p2_port" -U postgres -d postgres \
  -c "SELECT pg_stat_statements_reset()"
psql -h 127.0.0.1 -p "$pg_p2_port" -U postgres -d bench_runwick_p2 \
  -c "SELECT pg_stat_reset()"
# baseline: pg_current_wal_lsn(), pg_stat_wal, pg_stat_io, pg_stat_database

# 5. drain the same database with the public worker (repeat per arm/round)
#    fast arm appends: --claim-ahead 32 --claims-in-flight 2
#    P3 diagnostic appends: --no-usage
dotnet tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll bench \
  --mode work --db-reuse --n 20000 --slots 16 --seconds 900 --lease-seconds 300 \
  --trace --ledger full/default-r1-ledger.txt \
  --store postgres --db bench_runwick_p2 \
  --conn "Host=127.0.0.1;Port=$pg_p2_port;Username=postgres;Password=pg;Database=postgres" \
  --out full/default-r1-drain.json

# 6. wait sampling ran beside the drain for its whole window:
#    psql -X -A -t -F $'\t' -f sampler.sql > full/default-r1-waits.tsv
#    sampler.sql: SELECT (extract(epoch FROM clock_timestamp())*1000)::bigint, pid,
#      wait_event_type, wait_event, query FROM pg_stat_activity
#      WHERE datname='bench_runwick_p2';  \watch 0.05

# 7. collect after the drain process exits: pg_stat_statements,
#    pg_stat_user_functions, pg_stat_user_tables, pg_stat_wal, pg_stat_io,
#    pg_stat_database, plus receipt/attempt/job counts. Full SQL in run.py.

# 8. one diagnostic fast round with planning tracked (then turned back off)
psql ... -c "ALTER SYSTEM SET pg_stat_statements.track_planning = on"
psql ... -c "SELECT pg_reload_conf()"
python3 run.py --arm fast-plan --round 1 --n 20000 --claim-ahead 32 --claims-in-flight 2 --outdir full
psql ... -c "ALTER SYSTEM SET pg_stat_statements.track_planning = off"
psql ... -c "SELECT pg_reload_conf()"

# 9. one diagnostic fast round with a checkpoint after the seed
python3 run.py --arm fast-ckpt --round 1 --n 20000 --claim-ahead 32 --claims-in-flight 2 --checkpoint --outdir full

# 10. tables
python3 analyze.py 'full/*-raw.json' --out full/summary.json
```

The collector (`run.py`) performs steps 3–7, including the reset, baseline, 50 ms wait sampler, collection and ledger parsing. Raw per-run records are `full/<arm>-r<round>-raw.json`; the harness result is `full/<arm>-r<round>-drain.json`; wait samples are `full/<arm>-r<round>-waits.tsv`; the summary is `full/summary.json`. Host load was 0.6–3.9 before every timed round; the late diagnostics (planning, no-usage rounds 2–3, checkpoint) saw the 1-minute load rise during the run and are labelled accordingly.

## Caveats

- **tmpfs**: WAL fsync and write time are zero; commit waits and absolute throughput are not disk numbers. Only the relative bucket shares and WAL bytes are portable.
- **Short drain**: 12–46 s is one checkpoint interval. FPI is zero because the seed dirtied every page after the last checkpoint; a forced checkpoint makes FPI 2.37 kB/job (+25% WAL). HOT also depends on page reuse: the fast arm's 20k jobs in 12 s leave less reusable space, so it writes more WAL. A long steady-state drain would sit between the two.
- **Planning instrumentation**: the plan column comes from one round with `track_planning=on` under load. The counts are exact; the milliseconds are approximate. The three timing rounds ran with planning instrumentation off.
- **WAL attribution**: leaf statement WAL sums to ~101.3% of `pg_stat_wal` (nested wrappers overlap); the bucket WAL column is normalized by 0.985 so it matches the measured total. FPI bytes are `wal_fpi × 8192`; PostgreSQL 18 has no FPI-byte column.
- **Harness**: `bench --mode work --db-reuse` rather than `Stage2Worker`, so the seed process can exit before the reset. `--trace`/ledger add a small client cost, identical in both arms. The no-op handler and the public worker/store path are unchanged.
- **Host**: shared 8-core host. The three default and three fast rounds recorded 0–1 lock samples and no vacuum waits. The late no-usage rounds 2–3 and the checkpoint run were disturbed by a load rise/autovacuum and are not used for timing.

## The answer

**Claim is the largest single bucket (34.8% of measured server function time in the default arm and 32.4% in the fast arm), but the receipt path as a whole is larger and is the part batching cannot remove: receipt admission plus the deferred decided trigger is 36.2% default and 38.4% fast.** Finish is third (22.5% / 23.6%). The reason is that every finished job carries its own durable Finish receipt — one R1 insert, one cross-class lookup, one R4 finalize and one deferred decision check per job — while claim-ahead only removes claim receipts: the fast profile cuts claim calls from ~2,410 to ~1,254 and finish calls from ~1,185 to ~661, but the ~20,000 finish receipts remain. The trace also exposes where that receipt money goes: with `plan_cache_mode=force_custom_plan` every statement is re-planned, and the two per-receipt `EXISTS` checks (receipt cross-class and the decided trigger) are re-planned on every call at ~0.2 ms each — about 0.4 ms/job, roughly a quarter of the fast arm's 1.72 ms/job server time, for 0.03 ms of actual execution. Claim and finish, by contrast, own the WAL: about 90% of the 7.5–8.0 kB/job, with the `jobs` row's 40,000 non-HOT updates and the 60,000 event inserts; receipt work is only ~9–10% of WAL. Lock waits are zero in the main arms and commit waits are zero on tmpfs (a disk would add fsync). On **P3**: attempt-row rewrites matter for storage, not speed — the usage update on already-closed attempts is ~0.8–0.9 kB/job (10–12% of drain WAL, 817 B/job in the statement itself) but only ~0.08 ms/job of server time; folding usage into the close would clear the 2.5% WAL gate and leave drain time inside noise, so P3 is worth doing as a storage saving, while the receipt path — especially the forced re-planning of its two `EXISTS` checks — is the more valuable next target.
