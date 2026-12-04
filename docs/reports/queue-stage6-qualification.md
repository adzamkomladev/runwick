# Stage 6 qualification: does Runwick hold up under faults, and where does it stand against other queues?

Date: 2026-12-04. Build: branch `claude/stage6-qualify` (Stage 5 main plus the Stage 6 changes). Raw results are under
`docs/reports/evidence/stage6/`. This report is written for people who have not followed the work; every number below comes from a file there.

## The short version

1. **Faults.** Across PostgreSQL, SQLite and Redis, every job Runwick accepted finished, with two worker kills in the run and 5% of producer replies lost and resent.
   No resent request made a second job. Nothing was left unfinished without a receipt. Jobs held by a killed worker finish about one lease (60 s) later; new work keeps flowing the whole time.
2. **A job and an application row committed together** through the PostgreSQL outbox, with two kills: 3,991 rows, 3,991 messages, 3,991 jobs, all delivered and succeeded.
3. **A throttled tenant with 20,000 queued jobs** finished only its allowance (35 to 40 jobs in about 70 s at 5 per 10 s) and did not obviously slow ordinary load. Only cumulative totals were recorded, so a rolling-window limit was not checked, and in the one PostgreSQL pair the ordinary-load p99 rose from 358 to 433 ms.
4. **Speed against other queues is not where the plan wanted it.** On the matched same-host run Runwick PostgreSQL does single adds at 9 to 26% of River and pg-boss, and bulk adds at 2 to 3%. The open targets "90% of River" and "90% of pg-boss" are **not met**. Redis and SQLite are closer to their peers but also behind the leaders.
5. The contract suites and the G-2 workloads passed (suites below). The steady-load kill driver did **not** pass every run: its refusal limit (0.1%) was exceeded in all three 500/s runs and in SQLite at 100/s, because producers were refused while workers were killed (see the fault-test section). Nothing here claims exactly-once effects outside the queue: a handler can run more than once after a kill.

## What was tested, in plain words

### Steady load with worker kills (all three stores)
30 minutes at 100 and at 500 jobs per second, with two SIGKILLs of the worker. Every accepted job succeeded on every store.
At 500 jobs/s the stores refuse some offers when the producer side is full (`local_capacity_exceeded`): SQLite 27%, Redis 3.6%, PostgreSQL 0.6%. PostgreSQL at 500 jobs/s also had a finish p99 near 55 s.
**Judgement on the "failed" runs.** Every correctness check passed in all six runs: every accepted job succeeded, nothing was left unfinished, and every re-run was explained by a kill. The only check that failed was the driver's limit of 0.1% refused offers, and it failed because of capacity, not data loss. A refusal is the designed back-pressure answer, it is explicit (`local_capacity_exceeded`) and the producer can retry. SQLite at 500/s (27%) and Redis at 500/s (3.6%) are being offered more than they sustain with kills going on. SQLite at 100/s refused 227 of 180,006 (0.13%), just over the limit, around the kills. I treat this as a documented capacity limit, not a defect, and the release notes say so. The PostgreSQL 500/s finish p99 near 55 s is a real latency weakness and is listed as a known gap.
Evidence: `steady-kills/`.

### Recoverable throughput (the "what happens after a crash" benchmark)
Per store, default and tuned worker settings: 100 jobs/s for about 240 s, two kills at moments when handlers had returned but their finish was not yet confirmed (4 to 13 handlers unsettled when sampled just before the kill; the recovery records show 9 to 50 jobs held, and for PostgreSQL tuned six held jobs never got a finish time, so its 65 s is a lower bound),
and 5% of producer replies dropped after commit and resent with the same operation ID (about 1,150 to 1,280 resends per run).

| Store, profile | Normal offer to finish p50 / p99 | Time for jobs held by a kill to finish | Extra handler runs | Resends that made a second job |
|---|---|---|---|---|
| PostgreSQL, default | 110 / 502 ms | 66.8 and 67.8 s | 28 | 0 |
| PostgreSQL, tuned | 159 / 2,211 ms | 65.0 and 65.1 s | 28 | 0 |
| Redis, default | 82 / 190 ms | 66.8 and 65.5 s | 8 | 0 |
| Redis, tuned | 119 / 259 ms | 65.8 and 68.3 s | 26 | 0 |
| SQLite, default | 109 / 349 ms | 65.1 and 66.6 s | 21 | 0 |
| SQLite, tuned | 121 / 364 ms | 70.0 and 68.7 s | 23 | 0 |

Reading notes: held jobs wait for their lease to run out, so the time is about one lease, not a recovery cost. On Redis some held jobs have no recorded finish time, so its clear time is a lower bound.
New jobs offered in the 10 s after the restart were picked up in 22 to 103 ms (p50). Each zero-fault run reconciled exactly: no reruns, nothing refused. Evidence: `recoverable/`.

### Transactional run
On PostgreSQL, 50 times a second an application row and its job were committed in one transaction through the outbox, beside 100 jobs/s of ordinary load and two kills.
3,991 application rows, 3,991 outbox messages (all delivered), 3,991 jobs (all succeeded). Five jobs show an execution count above one; the data does not say whether kills caused them. Evidence: `transactional/`.

### Throttled tenant and busy queue
A job type limited to 5 per 10 s with 20,000 queued, next to 100 jobs/s of ordinary load for 60 s. The tenant finished 35 to 40 jobs. Ordinary load p99 was 358 to 433 ms on PostgreSQL,
218 to 177 ms on Redis, and on SQLite 1,499 to 318 ms (the "alone" run had a stall). One run per arm, so this is a smoke result, not a measured bound. Evidence: `throttled/`.

### Redis findings from this stage
- The dashboard's job-stats read on Redis cost 4.9 s at 100,000 queued jobs and broke its 5 s budget under two readers. Moving the counting into the script brought it to 1.3 s (about 2.1 s with two readers). It still grows with the number of live jobs (about 13 microseconds per job; the budget would be exceeded near 380,000 live jobs, extrapolated from the 100,000-job measurement). Evidence: `redis-stats-read/`.
- The "halving" seen in the Redis F4 experiment came from the benchmark's own count probe. Dashboard viewers and cleanup beside a drain cost about nothing. One round suggested a killed worker slows the drain (471 against 646 jobs/s) but it was not separated from noise. Evidence: `redis-f4/`.

## Tests

All pass on this build: Core 478, SQLite 84, CLI 21, Contract 533 (13 of them upgrade cases), Outbox 79 (2 self-skipped benches), AspNetCore 20, Dashboard 57, PostgreSQL 432, Redis 156 (including cluster, Sentinel and HA).
The G-2 workloads G1-M1, G1-M3, P-04, P-05, P-06r, P-06s and P-09 ran to completion (exit 0); their results are in `g2/`. Their pass/fail table against the G-2 targets was not regenerated in this stage
(the script's case table needs the suite results and shows most cases as unimplemented when the suites are skipped). `scenario-map.md` maps each plan scenario to a test or run; no gap needed a new test. One stated gap: no kill run adds retention and management traffic on every store.

## Against other queues (GitHub runners, normal workload, 3 rounds, medians)

The matched run puts every library on the same kind of runner, one after another (PostgreSQL and Redis on Intel Xeon, SQLite on AMD EPYC), with fresh PostgreSQL 18 and Redis 8.2 (AOF always) containers, and each store's write floor (one plain durable write: about 4,000 to 4,500 per second).
Horizon, Celery and Laravel for Rust are not in that layout; they appear only in the per-library run (separate runners, four CPU models, so only rough). Jobs per second:

| Store | System | Single add, 1 caller | Single add, 16 callers | Bulk add | Drain, 16 slots | Steady 500/s p99 |
|---|---|---:|---:|---:|---:|---:|
| PostgreSQL | **Runwick** | 343 | 827 | 1,251 | 841 | 682 ms |
| PostgreSQL | River | 2,295 | 8,707 | 54,463 | 8,655 | 244 ms |
| PostgreSQL | pg-boss | 1,323 | 4,617 | 45,800 | 6,209 | 504 ms |
| PostgreSQL | BullMQ .NET | 2,127 | 5,273 | 23,419 | 991 | 8 ms |
| PostgreSQL | Wolverine | 943 | 4,204 | n/a | 78 | (falls behind) |
| Redis | **Runwick** | 1,036 | 2,997 | 6,448 | 2,654 | 47 ms |
| Redis | **Runwick tuned** | 1,036 | 3,014 | 6,219 | 4,025 | 79 ms |
| Redis | Wolverine | 2,751 | 18,974 | n/a | 7,522 | 991 ms |
| Redis | BullMQ .NET | 2,532 | 10,276 | 14,606 | 7,192 | 2 ms |
| Redis | BullMQ Node | 3,091 | 15,591 | 17,918 | 8,954 | 2 ms |
| SQLite | **Runwick** | 622 | 1,156 | 3,574 | 1,018 | 742 ms |
| SQLite | Wolverine | 1,976 | 1,947 | n/a | 1,527 | 5,410 ms |

From the per-library run only (different machines): Laravel for Rust on Redis adds at 2,291 and 10,977 per second, bulk 48,900, drains at 1,208 per second with 16 slots and keeps up with 500/s at p99 3 ms.

Against the plan's targets:
- **90% of River (PostgreSQL):** Runwick is at 15% (single, 1 caller), 9% (16 callers), 2% (bulk), 10% (drain, 16 slots). Not met.
- **90% of pg-boss (PostgreSQL):** 26%, 18%, 3%, 14%. Not met.
- For scale: the bare durable write the store accepts runs at about 4,000 to 4,500 per second, so a single Runwick PostgreSQL add (343 per second) is far below the floor too, not limited by it.
- "Runwick -fast" does not exist as a separate arm in the workflow; only the Redis tuned worker arm does.

Cautions: three rounds; River's 64-slot PostgreSQL drain (33 jobs/s) was 33 in two of three rounds (range 33 to 18,999) and should not be read as River's speed; Wolverine's PostgreSQL queue draining at 78 jobs/s looks like a configuration limit of its queue and was not investigated; BullMQ and Wolverine treat durability differently on Redis (their numbers are what each does by default with the shared AOF-always server).

## What this means for the release

- The fault and recovery behaviour is shown on all three stores; the transactional outbox run is PostgreSQL only. Those are the reasons to choose Runwick that this stage can back with data.
- The speed targets against River and pg-boss are not met on PostgreSQL. This should be stated in the release notes as a known position, not hidden.
- Known harness issues (not re-run): the Laravel for Rust drain sets an empty `BENCH_LAT`, so its handler probably does one extra Redis write per job; its `bulk-100` row actually uses 1,000-job chunks; the recoverable check does not catch a resend that throws after the first dispatch committed, and the kill snapshot is taken up to about 0.1 s before the kill; two Redis stats edge cases (a job counted twice in creation totals; scheduled-versus-eligible on the aggregate page) were reported by review and are not fixed.
- Open items: a per-window check of the throttled tenant; retention traffic together with kills on every store; a run of Horizon, Celery and Laravel for Rust in the same-host layout; the Redis stats read still grows with the number of live jobs.
