# PostgreSQL Stage 3 A3 dispatch attribution

The [Stage 2 PostgreSQL trace](queue-stage2-postgresql.md) measured 4.2–4.4 ms inside `dispatch_v4`, 2.6–2.9 ms in its dispatch core and 1.0–1.1 ms in the frame. It measured 4.1–4.4 KB of WAL per add across the store call. The frame includes the gate and receipt reads and writes. The commit includes deferred checks, and the post-commit wake runs separately.

## What executes for a new, immediate dispatch

| Phase | Statements that run |
|---|---|
| Frame and gate | Call the frame. Lock the store metadata and application control rows in shared mode. Check operation capabilities when required. |
| Command claim | Insert a placeholder in the durable receipt partition using the existing unique key. Check the ownership partition for the same ID. Read the receipt clock and enforce command lifetime bounds. |
| Dispatch core | Check rate-scope presence, derive the empty key arrays and key IDs, verify the queue is registered, and read the decision clock. Check the deadline, then construct the created item ordinal and result. |
| Domain writes | Insert the job, insert the payload and run the profile check, insert generation 1, and insert a `dispatched` event. |
| Reply | Check the deadline again, remove the ordinal from the singleton result, finalize the receipt with the result and decision time, and build the reply. |
| Commit | Run the receipt and deferred foreign-key checks and commit. Run the existing wake path after commit is confirmed. |

Key seeding, locking and updates, per-item uniqueness decisions and policy-drift events, and scope and rate provisioning issue no writes for this input. The R2 replay lookup runs when the command ID already has a receipt. The profile agreement and foreign keys still run for fresh jobs.

## Statement measurements

The private PostgreSQL 18 tmpfs trace ran 300 fresh 1 KiB adds with one caller and the shipped SQL path. The collector used `track_functions=all`, `pg_stat_statements.track=all` and sampled nested `auto_explain` plans with analyze, buffers and WAL enabled. The top-level statement averaged **4.322 ms and 4,108.9 WAL bytes per add**. Its timing matches the Stage 2 4.2–4.4 ms range. The table shows each statement's percentage of the measured total.

| Statement | Mean ms/add | Share of SQL time | WAL bytes/add | Share of WAL |
|---|---:|---:|---:|---:|
| Share-lock the store metadata row | 0.054 | 1.2% | 61.0 | 1.5% |
| Share-lock the application control row | 0.018 | 0.4% | 54.4 | 1.3% |
| Check required application capabilities | 0.010 | 0.2% | 0 | 0% |
| Insert the receipt placeholder (R1) | 0.199 | 4.6% | 441.8 | 10.8% |
| Check the other retention class (R3) | 0.011 | 0.2% | 0 | 0% |
| Check whether rate admission is required | 0.011 | 0.2% | 0 | 0% |
| Collect and sort the supplied key columns | 0.025 | 0.6% | 0 | 0% |
| Build the array of key identifiers | 0.007 | 0.2% | 0 | 0% |
| Check queue registration | 0.026 | 0.6% | 0 | 0% |
| Generate the created ordinals | 0.004 | 0.1% | 0 | 0% |
| Aggregate the Created result | 0.023 | 0.5% | 0 | 0% |
| Insert the job | 0.344 | 8.0% | 848.9 | 20.7% |
| Insert the payload | 0.339 | 7.9% | 1,339.5 | 32.6% |
| Insert generation 1 | 0.239 | 5.5% | 555.5 | 13.5% |
| Check for concurrency scope requirements | 0.005 | 0.1% | 0 | 0% |
| Check for rate scope requirements | 0.004 | 0.1% | 0 | 0% |
| Insert the dispatched event | 0.139 | 3.2% | 603.9 | 14.7% |
| Update the receipt with the decision (R4) | 0.127 | 2.9% | 204.0 | 5.0% |

The four domain inserts account for 81.5% of function WAL. The payload insert includes the profile agreement query (0.023 ms and 4.31 shared hits per accepted add), and the insert timings include immediate trigger work. In the 41 sampled nested plans, the top-level function used a median of 68 shared hits and 3,843 WAL bytes. The sample median reflects the common WAL record mix while the all-call mean includes full-page images.

Inclusive server time was 2.713 ms in the core, 1.055 ms in the frame and 0.362 ms in receipt finalization. The nested timings overlap their enclosing function. Time outside the listed statements includes PL/pgSQL control flow, timestamp and JSON expressions, planning and instrumentation. Client-observed commit averaged 1.562 ms separately. The deferred receipt guard and deferred generation foreign-key lookup ran during commit. The latter added 54 WAL bytes per job outside the dispatch statement.

The [raw function and statement counters](evidence/stage3/postgres/a3-attribution/) are archived. The full sampled-plan log remains under `/tmp/runwick-pg-a3-attribution`.

## Candidate

The internal `PlainDispatch` option defaults to off. It selects a singleton SQL function for a direct dispatch with valid policy bounds, no explicit eligibility timestamp, no uniqueness keys or scopes, and no schedule occurrence. It keeps the original gate, receipt key, domain rows and post-commit wake. When the receipt key is already present, the function delegates to `dispatch_v4` before inserting any row.

The four inserts use individual values. The receipt insert carries the known Created result. The function samples the decision clock after locking the receipt key and checking the queue. It updates the receipt timestamp only if the provisional timestamp differs from that decision time. Refusals and faults roll back the transaction.

## Reproduce the acceptance screen

In the `codex/stage3-postgres` worktree, use the Stage 3 harness with a dedicated PostgreSQL server to compare the two singleton paths. PostgreSQL bulk acceptance is covered by A1.

```bash
dotnet build -c Release tests/Runwick.Workloads
docker run -d --rm --name runwick-pg-a3-screen \
  --tmpfs /var/lib/postgresql:rw,size=1g -e POSTGRES_PASSWORD=pg \
  -p 127.0.0.1::5432 postgres:18
docker exec runwick-pg-a3-screen pg_isready -h 127.0.0.1 -U postgres
pg_a3_port=$(docker port runwick-pg-a3-screen 5432/tcp | cut -d: -f2)
pg_a3_conn="Host=127.0.0.1;Port=$pg_a3_port;Username=postgres;Password=pg;Database=postgres"
flock /tmp/runwick-bench.lock python3 eng/bench-compare/stage2.py concurrent \
  --store postgres --store-tmpfs --fast-path pg-plain-dispatch \
  --container runwick-pg-a3-screen --conn "$pg_a3_conn" \
  --out /tmp/pg-a3-single --n 600 --callers 1,16 --rounds 5
docker stop runwick-pg-a3-screen
```

Wait for `pg_isready` to report that it accepts connections. The harness requires 80% CPU idle and alternates arms. Both arms use the same producer slot count and grouping setting. Each sample records durable receipt and job reconciliation, throughput, latency, and `walBytesPerJob`.

Run the PostgreSQL suite with the candidate enabled in harness clients by setting `RUNWICK_TEST_PG_PLAIN_DISPATCH=1`. The parity tests set their own arm and the revision-29 upgrade fixture uses its historical dispatch function.

```bash
RUNWICK_TEST_PG_PLAIN_DISPATCH=1 dotnet test -c Release tests/Runwick.Postgres.Tests
```

The candidate-enabled suite passed all 449 tests. The 28 focused tests covered same-ID races, dropped commit replies, expiry and rollback, notification parity, and replay across the revision-29 upgrade.

## Acceptance screen

Each arm accepted 600 one-KiB jobs per sample in five alternating tmpfs pairs. WAL and p99 are medians across the samples. The throughput ratio is the median of the five matched ratios.

| Callers | Control → candidate jobs/s | Paired speedup range and median | WAL bytes/job | p99 ms | Jobs and receipts matched per arm |
|---|---:|---:|---:|---:|---:|
| 1 | 94.22 → 114.85 | 1.070–1.312×, median 1.216× | 4,128.53 → 4,090.11 | 36.04 → 26.00 | 3,000 jobs, 3,000 receipts |
| 16 | 626.11 → 723.87 | 0.532–1.239×, median 1.156× | 4,341.07 → 4,267.51 | 119.79 → 98.54 | 3,000 jobs, 3,000 receipts |

All samples started at 80% CPU idle or higher. There were zero failures and zero grouped dispatches. The one-caller result fell below the 1.25× gate, and two pairs at 16 callers regressed. Keep the candidate off. [Raw A/B samples](evidence/stage3/postgres/a3-single/)
