# Stage 7: queue speed, report

Plan: [queue-throughput-stage-7-plan.md](../plans/queue-throughput-stage-7-plan.md). This file grows phase by phase. Phase 0 (gate G0) is below.

## Phase 0: where we start

### What "busy host" means here

The local numbers in this report were measured while another project was building on the same 8-core machine. The 1-minute load
was between 2.3 and 30 at the start of the runs, and most runs started above 8. The user chose to go ahead anyway rather than
wait for a quiet machine. **Every local number in this report was measured on a busy host.** Every run's load is recorded next
to its result in `evidence/stage7/phase0/<store>/*.load.json`. A `*` in the per-round lists marks a run that started with the
load above the core count.

The competitor comparison and the targets do not come from this machine. They come from the GitHub same-host run (below), where
each store gets its own fresh runner.

### 1. Fair-comparison audit

We read every competitor harness in `eng/bench-compare/` and listed where the libraries were not measured the same way.

| # | Mismatch | Effect | What we did |
|---|---|---|---|
| 1 | Runwick PostgreSQL bulk sent 100 jobs per call. River, pg-boss and BullMQ send 1,000. | Runwick bulk looked slower than it is. | `ci/run.py` now sends 1,000 per call on PostgreSQL. Redis and SQLite stay at 100, which is their real limit. The bench split 1,000-job calls by a 1 MiB payload budget, but the real limit is the 2 MiB batch envelope (about 922 bytes of overhead per job, and payloads are sent as base64). With 1 KiB payloads, a 1,000-job call went over the limit and failed. The bench now measures the real envelope size and picks the chunk size from that (905 jobs per call for 1 KiB payloads). |
| 2 | Drain rates used different clocks. Runwick started at the first claim, the others at worker start. | Runwick drain looked slightly faster. | Every library's drain rate now uses the worker-start clock. A library with no worker-start figure shows a blank. |
| 3 | Wolverine counted a job as done when its handler returned, before the finish was written. | Wolverine drain looked faster. | Wolverine's drain now waits until its store holds no unfinished messages. |
| 4 | Steady-load latency measures different end points per library. | Latency columns were not comparable. | The report labels what each library's latency measures. |
| 5 | Wolverine SQLite runs with `synchronous=NORMAL`. Runwick uses `FULL`, so it waits for the disk on every commit. | Wolverine SQLite does less disk work per job. | Recorded in the run settings. Phase 3 reports it next to every SQLite comparison. We did not change Wolverine's settings. |
| 6 | Laravel's steady producer uses one caller. | Rough numbers only. | Not fixed. Laravel is not in the same-host layout. |
| 7 | Laravel does extra work and uses a different clock. | Rough numbers only. | Not fixed, for the same reason. |
| 8 | Worker tuning differed. River and pg-boss ran tuned settings, and Runwick ran its defaults. | Runwick drain looked worse. | Added `runwick-pg-fast` (the fast worker preset) to the same-host PostgreSQL run. |
| 9 | BullMQ keeps only the last 1,000 finished jobs. | BullMQ does less cleanup work. | Noted in the README. |
| 10 | Warm-up differs. For example, Wolverine sends one message first. | Small effect at start. | Noted. |
| 11 | Per-library runs land on different runner CPUs. | Numbers from different runs are not comparable. | Competitor numbers come only from the same-host layout. |
| 12 | Each harness polls for completion at a different interval. | Under 1% of a run's time. | Ignored. |

The details are in `eng/bench-compare/ci/README.md` under "Fairness notes".

### 2. Measured-window CPU

The store CPU per job used to cover the whole process, including migrations and start-up. Small tests looked far more expensive
than they are. The bench JSON now records the start and end of the measured window. `ab.sh` reads the store container's CPU
(cgroup `cpu.stat`) for that window only and shows it as "Store CPU ms/job (window)". The end of a drain window is marked when the
wait loop ends, which can be up to about 5 ms late.

### 3. Baseline and targets (GitHub same-host run)

Source: `bench.yml` same-host run 47447423045 on branch `stage7/baseline` (c86a514, product code = main 9d69640), 5 rounds per
library. Results: `evidence/stage7/ci-baseline/bench-report/`. The table shows Runwick's median jobs/s now, the fastest
competitor, and the **target, which is 90% of the fastest competitor**. When Runwick already leads, the target is to not lose
more than 5%.

| Test | PostgreSQL now → target | Redis now → target | SQLite now → target |
|---|---|---|---|
| Single add, 1 caller | 517 → **2,012** (River 2,235) | 1,161 → **2,939** (BullMQ 3,265) | 773 → **2,149** (Wolverine 2,387) |
| Single add, 16 callers | 1,472 → **7,529** (River 8,366) | 4,285 → **17,661** (Wolverine 19,624) | 2,111 → **≥ 2,006**, keep the lead (Wolverine 2,144, so 1,929 at 90%) |
| Single add, 64 callers | 1,273 → **7,888** (River 8,764) | 4,347 → **25,840** (Wolverine 28,712) | 2,128 → **≥ 2,022**, keep the lead (Wolverine 2,282, so 2,054 at 90%) |
| Bulk, 1,000 per call (PG) / 100 (Redis, SQLite) | 6,946 → **46,201** (River 51,334, rerun) | 7,412 → **15,895** | 4,283 → keep (no competitor bulk) |
| Drain, 16 slots | 1,988 → **7,627** | 2,724 → **8,083** | 1,677 → keep the lead (Wolverine 1,265) |
| Drain, 64 slots | 3,125 → **8,504** (pg-boss) | 3,966 → **10,000** | 2,561 → keep the lead (Wolverine 1,252) |

Notes:

- The PostgreSQL fast worker drained 3,224 jobs/s at 16 slots and 3,770 at 64.
- PostgreSQL bulk at 1,000 per call failed in the first run because of the chunk-size problem (audit row 1). The PostgreSQL row
  was rerun with the fixed bench (run 47505606443, `evidence/stage7/ci-baseline-pg-rerun/`). Runwick reached 6,946, River
  51,334 and pg-boss 41,723. The other PostgreSQL numbers in that rerun are within 7% of the first run.
- Wolverine PostgreSQL's steady-500 run did not complete. River's drain at 64 slots varied widely between rounds (33 to 19,764).
- The fastest single durable write each store accepts from one caller (no queue code) is the floor: PostgreSQL 4,227 jobs/s
  (237 µs per write), SQLite 4,053 (247 µs), Redis 4,457 (224 µs).

### 4. Local A/A baseline and noise (busy host)

`eng/bench-compare/ab.sh` ran main against itself, alternating the two copies, for 5 rounds per test, one store at a time. The
A/A ratio is the second copy's median divided by the first's. Any gap from 1.00 is noise, because the code is identical.

| Test | PostgreSQL median (min to max) | PG A/A | Redis median (min to max) | Redis A/A | SQLite median (min to max) | SQLite A/A |
|---|---|---|---|---|---|---|
| Single add, 1 caller | 118 (98 to 139) | 1.10 | 177 (62 to 230) | 1.00 | 221 (186 to 260) | 1.08 |
| Single add, 16 callers | 762 (490 to 897) | 1.11 | 1,198 (950 to 1,535) | 1.06 | 776 (534 to 996) | 0.92 |
| Bulk, 100 per call | 2,615 (2,072 to 3,341) | 1.08 | 3,360 (3,171 to 3,826) | 1.02 | 3,250 (1,704 to 3,370) | 0.95 |
| Drain, 16 slots | 663 (417 to 692) | 0.91 | 603 (458 to 695) | 1.07 | 903 (466 to 1,007) | 0.79 |
| Drain, 1 slot | 86 (68 to 129) | 1.21 | 97 (87 to 102) | 0.92 | 145 (124 to 172) | 1.00 |

PostgreSQL bulk at 1,000 jobs per call, with the chunk-size fix and 905 jobs per database call: median **3,681** jobs/s (2,871 to
3,823), A/A 0.96, load 3.2 to 3.7. The raw files of this run were deleted by mistake. The GitHub rerun above is the evidence. Bulk at 100 per call reached 2,615 on the same host. Larger calls alone make bulk about 1.4
times faster.

Load at the start of each store's block: PostgreSQL 30.2, Redis 14.8, SQLite 9.7. Store CPU per job in the measured window, from
the first copy: PostgreSQL 4.2 ms for a single add, 0.19 ms for one job of a bulk add, and 7.9 ms for one job drained on one
slot. Redis: 1.65, 0.15 and 3.1 ms. Store settings: PostgreSQL `fsync=on`, `synchronous_commit=on`. Redis `appendfsync always`.
SQLite runs WAL with `synchronous=FULL`.

The local numbers are 4 to 5 times lower than GitHub's (PostgreSQL single add: 118 here, 517 there). Most of the gap is the
busy machine and this host's slower disk flushes. These numbers serve only for paired before/after comparisons, never for
comparing against competitors.

**Keep threshold.** On this busy host, main against main moved by up to 21% (PostgreSQL drain at 1 slot, SQLite drain at 16
slots). A 10% gain cannot be told apart from noise here. So, as the user allowed:

- **Local paired runs:** a change is kept on local evidence alone only if its gain on its target test is **at least 25%**. A
  loss elsewhere counts only if it is larger than that test's A/A gap above.
- **Gains between 10% and 25%** must also show at least 10% on the GitHub same-host run against this baseline, with no overlap
  between the round ranges. GitHub rounds varied by 3 to 10% for most tests.
- The plan's rule is unchanged otherwise: at least 10% on the target, and no more than a 5% loss elsewhere, judged on the GitHub
  run.

**Update, Phase 1B.** GitHub hands out different hardware from run to run. The row 1 run (47521409885) landed on an AMD EPYC
runner whose bare PostgreSQL write floor was 1,582 jobs/s, against 4,230 on the Intel Xeon baseline runner. So two separate GitHub
runs cannot be compared. `bench.yml` now takes a `base_ref` input: it builds the base commit as well and runs head and base in
alternating rounds on the same runner. In those paired runs, the per-round head/base ratios stay within about ±3%. **Keep decisions
now use the paired same-runner run.** The local busy-host bench is only a quick smoke check.

### 5. Per-call cost budgets (busy host)

The full tables and the method are in [evidence/stage7/phase0/budgets.md](evidence/stage7/phase0/budgets.md). Each figure there is
marked measured (M), derived (D) or inferred (I). The traces were taken on the busy host with one pair per test, so they are good
to about 15%. They are slower than GitHub in absolute terms: a single PostgreSQL add costs 6.6 ms here and 1.9 ms there. Read them
for **where the time goes**, not for how much there is.

Microseconds per call (per job for bulk):

| Store | Single add | One job of a bulk add | Claim (one job) | Finish (per job) |
|---|---:|---:|---:|---:|
| PostgreSQL | 6,600 (function 4,690, commit 1,260, client 640) | 450 | 8,770 (function 7,050, commit 1,710) | 3,640 |
| SQLite | 5,250 (commit 3,090, statements 842, client 960) | 369 | 3,740 (commit 1,911) | 908 |
| Redis | 4,260 (outside the script 3,580, script 681) | 261 | claim + finish 10,230 together | |

Redis commands per job: 21 for a single add (ZADD 7, HSET 5, HMGET 2, HEXISTS 2, ...), 4.2 for one job of a bulk add, and 36 for
claim plus finish. BullMQ uses 9 per add.

The PostgreSQL batch envelope carries about 922 bytes of overhead per job, and the payload travels as base64. The envelope header
is 393 bytes.

**Where the time goes, apart from the durable write itself:**

- **PostgreSQL:**
  1. Fixed work around the row write is about half of the single-add function time (I). That is the receipt, the gate, the
     trigger, the finalize step and the wrapper, which Phase 1B rows 1 to 6 remove or fold in.
  2. Claiming one job per call costs more than a whole add.
  3. Client time is 10% of a single add and 32% of a bulk job.
- **SQLite:**
  1. Receipt and bookkeeping statements are about half of a single add's statement time.
  2. Parameter binding and C# row work inside the writer.
  3. Client work outside the writer.
- **Redis:**
  1. Lua work itself is about 77% of script time.
  2. The command count: 21 per add and 36 per claim plus finish.
  3. 3,580 µs per add outside the script. Only the fsync part of that is floor, and the split is not measured.

**Budget per job at the target rate**, from GitHub: PostgreSQL 497 µs, Redis 340 µs, SQLite 465 µs. After the floor write
(237, 224 and 247 µs), that leaves 260, 116 and 219 µs for everything else. Phase 1 to 3 changes are judged against these.

### 6. Event feed lag (note for users)

The event feed (`ReadEventsAsync`) only returns events below the oldest write transaction still open anywhere on the PostgreSQL
server (spec 08 §7.2), and it reports `Partial` while it waits. So the feed lags by as long as the longest open write
transaction on the server, including ones in other applications. That is by design: a committed event is never skipped. The
Phase 1A test fix (EventCursorTests run alone) does not change this behaviour.

## Phase 1: PostgreSQL layout 2

### 1A. One baseline migration (revision 33)

Migrations 0001 to 0032 are replaced by one file, `0001_layout2.sql`. A store at layout 1 is refused with
`schema_validation_failed`: drain it, then create a new database or rename the old `runwick` schema (wording corrected 2026-12-06 to match the Upgrades page). Suites: PostgreSQL 366/366 on
postgres:18 and postgres:16. EventCursor tests passed 3 of 3 on their own. The test count fell from 459 because the 96 kill-after-phase cases (one per old migration) became 3, and
RCPT-01 (an old-layout receipt) was removed.

### 1B. Layout changes

Head/base is the ratio of jobs/s medians from the paired same-runner GitHub run, 5 rounds each.

| Row | Change | Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 | Decision |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| 1 | No foreign keys between job tables (12 removed) | 1.068 | 1.082 | 1.019 | 1.062 | 1.053 | 1.046 | 1.052 | **Kept: row 4 needs it.** The gain is below 10%, but once the attempt row is written at close, the job row's deferred key to its current attempt cannot hold. |
| 2 | Gates as shared advisory locks | 0.973 | 0.999 | 0.994 | 0.995 | 0.994 | 0.999 | 0.996 | **Reverted.** No gain. The row locks on the gate rows were not a bottleneck at these rates. |
| 3 | Generation folded into the job row (`job_generations` replaced by a history table written only on manual retry or rerun) | 0.980 | 1.011 | 1.005 | 1.013 | 0.983 | 0.992 | 1.021 | **Reverted.** No gain. Write-ahead log per bulk job fell by about 6%, but the rate did not move. |

**What rows 2 and 3 tell us.** Removing server-side rows and checks has not moved the rate. A single add from one caller takes
about 1.85 ms, against a 237 µs bare write. The GitHub run measures about 1.6 ms of client CPU and 1.0 ms of PostgreSQL CPU per add
(River: 0.18 and 0.24 ms). With one caller these run one after another, so the client side is at least as large a cost as the
server side. A profiling step on the single-add path runs before row 4, to check that the remaining rows aim at real cost.

**Profile of one add** (`evidence/stage7/p1-profile/profile.md`, local host, so read the shares rather than the times). One add
made 2 round trips: the call batch, then COMMIT. It ran about 10 nested database functions. The largest costs that can be removed:

- the separate COMMIT round trip, about 15% of the add;
- executor start and plan checks across those nested functions, about 12%;
- 46 CHECK constraints on the 5 tables an add writes, about 9%;
- on the client, a connection string and a capabilities JSON rebuilt on every add.

The user then moved row 9 ahead of rows 4 to 8, and approved a new row that drops the CHECKs which only repeat validation the
client already does. NOT NULL, keys, and any check the client does not make stay.

| Row | Change | Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 | Decision |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| 9 | Lean single add: one function for a plain job, a receipt written once, and COMMIT in the same round trip. The connection string and capabilities JSON are built once. | 1.053 | 1.072 | **1.525** | **1.637** | **1.658** | 1.021 | 1.063 | **Kept.** |

Row 9 changes what a caller sees when a reply is lost. Every transport failure on the single-add path is now "outcome unknown", and
the caller settles it by sending the same add again, which the idempotency key makes safe. Spec 03 §9.2 and 04 §10 were rewritten
to match. This includes a pooled connection that was already broken, which used to report "not applied". Row 9 suites: PostgreSQL
366/366, which includes the rewritten fault-point and lost-reply tests. Contract 535/535: one Redis finish-and-claim test, FC-11,
failed once and passed 2 of 2 when rerun on its own. Outbox 79 passed with 2 skipped, Dashboard 57/57, Cli 21/21. Run 47534800924,
Intel Xeon runner. Single add on GitHub: 443 → 676 jobs/s at 1 caller, 1,320 → 2,161 at 16.

| Row | Change | Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 | Decision |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| new | Drop the CHECKs that only repeat client validation. 7 of the 47 on the add tables qualified; the client does not fully enforce the other 40. | 0.988 | 0.986 | 1.026 | 1.005 | 1.005 | 1.010 | 1.016 | **Reverted.** No gain. Every CHECK stays, so rows written outside Runwick are still guarded. The audit of all 47 is in `evidence/stage7/p1b-checks/checks.md`. |

The same round of changes makes the one-trip add run at READ COMMITTED explicitly, through a `SET transaction_isolation` at the
start of the trip (e2c75e4). That stays as part of row 9. Before, it ran at the server's default isolation level, which an
operator can change. Suites with it in: PostgreSQL 366/366, Contract 535/535, Outbox 79 (2 skipped), Dashboard 57/57, Cli 21/21.

| Row | Change | Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 | Decision |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|
| 4 | Attempt row written once, when the attempt closes. While a job runs, its attempt lives on the job row. | 1.030 | 1.018 | 1.004 | 1.000 | 0.990 | 1.048 | 1.020 | **Reverted.** Below 10%. |

The first row 4 run (47541478419) landed on an AMD EPYC 9V74 runner. Even paired, its per-round ratios ranged from 0.64 to 1.70,
so it decided nothing. It is kept as `evidence/stage7/p1b-r4-ci-amd/`. The rerun (47545547314) ran on Intel and decided. Row 4
suites: PostgreSQL 366/366 on 18 and on 16. Contract and Outbox each had one test fail and then pass when rerun on its own.

**Row 1 reverted (dc02a08).** Row 1 was kept only because row 4 needed it. Row 4 is reverted and row 5 kept nothing (below), so
no row needs it. On its own it gained 2 to 8%, under the keep rule. The 12 foreign keys are back.

**Row 5, payload placement: nothing kept.** The bench gained a `--payload` size option, and `bench.yml` a matching `payload_bytes`
input (Runwick systems only; competitors stay at 1 KiB). Each variant was measured against that tooling commit on the paired
same-runner bench (`evidence/stage7/p1b-r5-ci/`):

| Variant | 64 B | 1 KiB | 16 KiB |
|---|---|---|---|
| (c) own insert-only table, no key or trigger | 0.97 to 1.08 (AMD 9V45) | unusable: rounds 0.69 to 2.05 (AMD 9V74) | 1.00 to 1.04 (Intel) |
| (a) payload on the job row | bulk 1.12, other tests 0.96 to 1.05 (AMD 9V45) | **drain 0.37 at 16 slots, 0.72 at 64** (AMD 7763) | 0.97 to 1.03 (Intel) |
| (b) as (a), stored out of line | same bytes as (a) below about 2 KB | same as (a) | 0.91 to 1.07 (AMD 7763) |

No variant gains 10% on its target (bulk add and backlog), and (a) slows drain badly at 1 KiB. The payload stays in `job_payloads`
with its key and trigger. One caveat: the bench payload is a repeated character, which compresses to almost nothing, so 16 KiB
here understates what out-of-line storage would do with real payloads.

**Row 6, receipts: reverted.** An add wrote its receipt once, already decided, behind a per-command advisory lock instead of a
placeholder row. A finish batch wrote one receipt holding every item's result, and each attempt named the batch receipt, so a
single finish resent alone still replayed its own result. Suites were green (PostgreSQL 369/369 on 18 and 16, Contract 535/535).
Paired run 47565552271 against c6d8b63 (`evidence/stage7/p1b-r6-ci/`):

| Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 |
|---:|---:|---:|---:|---:|---:|---:|
| 1.023 | 0.983 | 1.008 | 1.002 | 0.997 | 1.057 | 1.056 |

Drain gained about 6% in every round (1.03 to 1.09), under the 10% bar. Row 6 also narrowed resend behaviour (a batch item could not
be found by ResolveCommand, and one whose job history was purged before its receipt expired was decided again instead of
replayed), which would have needed the user's approval. Reverted in a3dfdb8.

**Addition (a), one-trip COMMIT for claim and finish: reverted.** The default worker's claim (`reserve_and_begin_v3`), batched finish
(`finish_many_v3`) and single finish (`finish_v3`) sent COMMIT in the same round trip, as row 9 does for adds. A call that did not
apply deleted its receipt placeholder so nothing stray was committed. Suites were green (PostgreSQL 371/371 on 18 and 16, Contract
535/535). Paired run 47570625811 against 3d14516 on an Intel runner (`evidence/stage7/p1b-a-ci/`):

| Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 |
|---:|---:|---:|---:|---:|---:|---:|
| 1.012 | 0.988 | 0.995 | 1.002 | 0.998 | 1.062 | 1.022 |

Drain gained 6% at 16 slots and 2% at 64, under the 10% bar. Reverted in 9a08501e.

**What rows 6 and (a) tell us about drain.** Two changes that each cut work from every claim and finish moved drain by only 2 to 6%.
With the default worker, each pool claims one batch at a time, so the drain rate is jobs per claim divided by the claim cycle, and
neither server work nor round trips are the main part of that cycle. The drain profile already measured +180% from overlapping
claims (the fast worker's settings). That is Phase 4's worker-defaults work, not a layout change.

**Addition (b), plan guard on a shared age: reverted.** The plan guard checked table sizes once per 50 ms across the whole store
(one shared row) instead of on each connection's own 50 ms timer, which on idle pooled connections meant almost every call. Suites
were green apart from one PLAN-03 failure in the full run, which passed on its own 3 times (PLAN-01 to PLAN-07 and the migration tests passed unchanged).
Paired run 47575260322 against ad6bd9c on an Intel runner (`evidence/stage7/p1b-b-ci/`):

| Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 |
|---:|---:|---:|---:|---:|---:|---:|
| 1.002 | 1.002 | 0.986 | 1.001 | 1.056 | 1.015 | 1.009 |

No test gained 10%. Reverted in e046fe65.

**Row 7, events read from the job rows: skipped (user's decision, 2026-12-06).** A read-only check found the event feed's content
would change: command IDs on reserved, started and dispatched events; the actor on management dispatches; events expiring with their
job instead of on their own clock; lost details on admission-deferred events. Keeping the feed's cursor and never-skip rule would
need about four new column pairs, each with an index, which puts back most of the saving. Every server-side cut measured so far
(rows 2, 3, 4, 6, the CHECK row, (a) and (b)) moved the rate by 6% or less, so row 7 was unlikely to reach 10%. The feed stays as it
is. The user also chose to keep the plan order: the default worker's claim overlap stays in Phase 4.

**Row 8, listing-index diet: reverted.** `jobs_created_list` was dropped and `jobs_state_list` made partial (retrying and ended
jobs only), so a job wrote 4 index entries on add and claim instead of 6, and 5 instead of 6 on finish. Lists without a queue filter
read one page per queue and merged them. The first paired run landed on an AMD EPYC 9V74 runner with rounds from 0.76 to 1.27
(`evidence/stage7/p1b-r8-ci-amd/`) and was rerun. Paired run 47581698262 against 2d6b16d on an Intel runner (`evidence/stage7/p1b-r8-ci/`):

| Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 |
|---:|---:|---:|---:|---:|---:|---:|
| 1.021 | 1.041 | 1.002 | 1.001 | 1.014 | 1.002 | 0.997 |

No test gained 10%. Reverted in 3afaa9f1; the listing indexes stay as they are.

**Row 10, bulk add by binary COPY: reverted.** A bulk add streamed its items by binary `COPY` into a per-connection temporary
table, and a new function read them from there instead of from 22 array arguments. That takes 4 round trips per call instead of
2, because Npgsql cannot batch a COPY with other statements. Paired run 47582533746 against 7213aed (AMD EPYC 9V45, but every round
agreed; `evidence/stage7/p1b-r10-ci/`):

| Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 |
|---:|---:|---:|---:|---:|---:|---:|
| **0.944** | **0.888** | 1.003 | 1.019 | 1.025 | 1.037 | 1.016 |

Bulk got slower in every round (1,000 per call: 0.92 to 0.97; 100 per call: 0.84 to 0.97). The extra round trips and the temporary
table cost more than array parsing saved. Reverted in a266d7d.

**Row 12, opt-in asynchronous commit for adds: reverted.** An option, off by default (`PostgresOptions.AsynchronousCommitForAdds`),
let add transactions commit without waiting for the disk. Measured with the option on against 58ab996 without it (paired run
47585842360, AMD EPYC 7763, rounds consistent; `evidence/stage7/p1b-r12-ci/`):

| Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 |
|---:|---:|---:|---:|---:|---:|---:|
| 0.983 | 1.031 | 1.074 | 0.998 | 0.995 | 0.995 | 0.988 |

Even skipping the disk wait gained only 7% on a single add from one caller (rounds 1.06 to 1.09) and nothing with 16 or 64 callers,
where commits already share flushes. The disk wait is not what holds adds back, so an option that can lose acknowledged adds is not
worth carrying. Reverted in 183174f0.

**Row 11, queue table settings: reverted.** Layout 2 gave the busy tables their own vacuum settings: vacuum after about 2% dead rows
instead of 20%, and 20% free room in `job_generations` pages so the claim's counter update could stay on its page. The aim was that a
store which has run for hours stays as fast as a fresh one, so this was measured with a new long test (`long_minutes` input): 30
minutes of steady adds and work on one store per round, four rounds per build, alternating on one Intel runner (run 47586211318,
about 4.3 hours; `evidence/stage7/p1b-r11-ci/long-summary.md`).

| Whole run | First 10% | Last 10% | p99, last 10% | Most dead rows, jobs | Most dead rows, job_attempts | Vacuums, jobs |
|---:|---:|---:|---:|---:|---:|---:|
| 1.017 | 1.001 | **1.085** | 1.012 | 0.42× | 0.66× | 1.55× |

The settings did what they were meant to: half as many dead rows, vacuum running about 1.6 times as often, and the end of the run
was 8.5% faster (rounds 1.04 to 1.09). But that is under the 10% bar, the whole run gained under 2%, and the base build itself lost
only about 12% from the first tenth to the last over 2.25 million jobs. Reverted in 8f8de39; operators who run long, large stores
can still set these with `ALTER TABLE`. The long test stays in the benchmark. (The CI report first marked every round incomplete,
because counting 2.25 million rows went over the management query budget; the benchmark now falls back to the live counts and the
harness's own finished count in that case.)

### 1C. Finish-and-claim on PostgreSQL: removed

Re-measured on layout 2 with a paired same-runner A/B of one build against itself (new bench input `head_args`, extra flags for the
head side only), for the default and the fast worker, Intel runners:

| Head setting, against the default | Drain 16 (default / fast worker) | Drain 64 (default / fast worker) | Other tests |
|---|---|---|---|
| Combined finish-and-claim on (buffered finish on, as PostgreSQL defaults; run 47588776821) | 0.977 / 1.002 | 1.014 / 1.000 | 0.97 to 1.03 |
| Buffered finish off plus combined finish-and-claim (run 47593124033) | **0.735 / 0.738** | **0.827 / 0.831** | 0.96 to 1.09 |

With buffered finish on, the combined call claims only into slots still held, so it ran about once per test. With buffered finish
off it ran, and drain lost 17 to 26% in every round. No setting a user would run gains 10%, so finish-and-claim is removed from
PostgreSQL (function, store code, tests, spec and docs). A PostgreSQL worker with `UseCombinedFinishClaim()` now finishes and claims
with separate calls, as with the option off; Redis keeps the call. Evidence: `evidence/stage7/p1c-ci/`, `evidence/stage7/p1c-ci-nobuffer/`.

### 1D. Client CPU on the PostgreSQL add path (added by the user, 2026-12-06)

**Profile** (`evidence/stage7/p1d-profile/`, local busy host, read the shares). Client CPU per single add was 1,374 µs at 1 caller
(2,725 before row 9) and 585 at 16; bulk 112 µs per job. About 74 KB was allocated per add. The parts:

- Thread-pool wake-ups and spinning around the single socket wait per add: about 770 µs at 1 caller.
- Npgsql socket reads: 420 µs.
- Canonical encoding and SHA-256: 148 µs.
- Npgsql parameter binding: 83 µs.
- Runwick store and runner code: 79 µs.
- Dispatcher: 55 µs.
- JSON builds: 37 µs.

Measured GC pause was only 17 to 30 µs per add. The earlier "654 µs GC" was a sampler artefact.

**Cut A, thread hops: nothing to cut.** A single add switches threads once, at the socket read. The rest runs inline on the
caller's flow, including the grouper. Removing that one switch needs a process-wide .NET socket setting or blocking Npgsql calls
that ignore cancellation. Both would change behaviour users can see, so it was not done.

**Cut B, per-call work and garbage: kept.**

- The PostgreSQL call text is cached per call shape and sent with positional parameters, so Npgsql skips its SQL parser.
- Retry-policy digests and JSON are cached per policy object.
- The empty header JSON is a constant.
- The canonical encoder, payload scanner, JSON buffer writer and bulk envelope writer use pooled buffers.
- Output is byte-identical: new tests compare against a copy of the old encoder, and every golden wire vector passes.
- Most of this is shared code, so Redis and SQLite benefit too. Phases 2 and 3 measure from the new base.

Paired run 47604376035 against ba59b4d on an Intel runner (`evidence/stage7/p1d-b-ci/`; a first run on AMD EPYC 9V74 agreed but was
noisy, `p1d-b-ci-amd/`):

| Bulk 1,000 | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 |
|---:|---:|---:|---:|---:|---:|---:|
| 1.063 | **1.199** | **1.115** | **1.106** | 1.065 | 0.992 | 1.011 |

Suites: Core 488/488 after one fix, PostgreSQL 353/353, Contract 533/533, SQLite 86/86, Redis 158/158, Outbox, Dashboard, Cli and
AspNetCore green. The suites caught a regression, now fixed: the pooled JSON buffer made allocation non-linear at 1 MiB (SER-12),
and the first fix for that changed the rejection code of an over-limit payload. The writer now offers exactly the capacity it
offered before, out of one pooled array, and both tests pass.

Left as proposals, because each changes a database function signature: send the capabilities JSON once per connection, make the
constant per-add parameters server-side defaults (about 400 B per add), and send each distinct retry policy once per bulk call.

### PostgreSQL targets still unmet at G1, and what reaching them would cost

The target is 90% of the fastest other library on the same runner. Figures from the G1 same-host run 47608340356 (AMD EPYC 9V45,
`evidence/stage7/g1-ci/`); "CPU" is app plus database CPU time per job, "WAL" is database log bytes written per job.

| Test | Runwick now | Target | Gap | Runwick CPU / WAL per job | Leader CPU / WAL per job |
|---|---:|---:|---:|---|---|
| Single add, 1 caller | 979/s | 1,998/s (River) | 2.0× | 1.3 ms / 4.1 KB | River 0.17 ms / 1.8 KB |
| Single add, 16 callers | 2,603/s | 7,645/s (River) | 2.9× | 1.3 ms / 4.2 KB | River 0.29 ms / 1.8 KB |
| Single add, 64 callers | 2,128/s | 8,005/s (River) | 3.8× | | |
| Bulk add | 8,628/s | 42,990/s (River) | 5.0× | 0.15 ms / 3.4 KB | River 0.02 ms / 1.8 KB |
| Drain, 16 slots | 1,986/s | 7,175/s (River) | 3.6× | 1.0 ms / 7.6 KB | River 0.10 ms / 4.0 KB |
| Drain, 64 slots | 3,418/s | 9,392/s (pg-boss) | 2.7× | 0.76 ms / 8.0 KB | pg-boss 0.11 ms / 3.1 KB |

Every change Stage 7 could make without weakening a guarantee or changing what users see has been made or measured and dropped:
single adds are 1.85× faster than at the start of the stage and bulk adds 1.13×, while drain is unchanged. What is left is not
overhead we can trim; it is the work Runwick does per job that River and pg-boss do not do. Reaching the targets would take one of
these trade-offs. None has been built or measured; the effects below are estimates from the cost figures above and from the rows
already measured.

- **Single add.** Each add writes the job, its generation, its payload, a receipt for its command ID, and an "added" event, and
  the client builds a canonical envelope and a SHA-256 digest of it. That is why each add writes about twice the log bytes and
  uses four to eight times the CPU. Reaching the target would need Runwick to write about one row per add, as River does:
  - **Drop the per-add receipt** (or make it opt-in). Cost to users: if a reply is lost and the caller retries, the store can no
    longer tell it is the same add, so the retry creates a second job, unless the caller uses a uniqueness key. Today a retried
    add is guaranteed to return the same job.
  - **Drop the stored "added" event.** Cost: the event feed, the dashboard timeline and job history lose that entry, or must
    rebuild it, which is the row 7 content change the user already declined.
  - **Drop the client digest and envelope.** Cost: the wire format changes, and a replay is no longer checked against what was
    first sent.
  - Smaller pieces measured as not enough on their own: asynchronous commit (+7%, and it can lose acknowledged adds), payload in the
    job row (no gain), no foreign keys or CHECKs (no gain), reading events from job rows (≤6%).
- **Bulk add.** The gap is the widest (5×) for the same reason: every job of a bulk add still gets its own generation, payload,
  receipt and event rows and its own envelope. COPY was tried and was slower (row 10), because the extra tables, not the parsing,
  cost the time. Reaching the target would need a new layout (a "layout 3") that stores a bulk-added job as one row, with **one
  receipt per bulk call instead of one per job** and **no per-job "added" event**. Cost: after a lost reply a bulk call can only be
  replayed whole, the feed and dashboard show one entry per bulk call instead of one per job, and every store made before it must
  be drained and recreated again, as for layout 2.
- **Drain.** Finishing a job writes an attempt row (the job's run history), a "finished" event and a receipt, after checking the
  worker still holds the lease. River and pg-boss mark a job done in place, in batches, with no per-attempt history. The planned
  Phase 4 change (a worker claims its next job while the current one is still running) is the next lever and keeps every
  guarantee; it is expected to narrow the gap, not close it. Beyond that it would take either **no per-attempt history and no
  finished events** (cost: the dashboard and the management API can no longer show each run of a retried job, nor why each failed),
  or **acknowledging a finish before it is on disk** (cost: after a crash, jobs that had already finished run again).

**Decided (user, 2026-12-06): accept the gap.** v0.3.0 keeps every PostgreSQL guarantee and ships with these targets unmet.
No trade-off stage is planned. The PostgreSQL track closes once G-2 and the worker-kill runs are clean; Phase 4's claim overlap
still applies to PostgreSQL as planned.

### Gate G1: closed 2026-12-07

Everything kept in Phase 1 (layout 2, row 9 lean add, explicit READ COMMITTED, the FC-11 and OUTBOX-09 fixes, 1C removal, 1D cut
B, the bench tooling) passed the gate. Each item, with its evidence under `docs/reports/evidence/stage7/`:

- **Suites:** green. PostgreSQL 353/353 on Docker-managed PostgreSQL 18 and 16 (`g1-suites/`).
- **Conformance (PostgreSQL):** 287 passed, 0 failed, 1 partial. The partial is DASH-07, which needs WebKit on a Mac, as before.
  RAB-04 failed once under conformance load with a lock timeout; under the same load it passed 15/15 on this branch and 15/15 on
  main, and the single rerun passed, so it is recorded as a flake that did not reproduce (`g1-suites/rab04-under-load.md`).
- **Benchmark against River and pg-boss:** same-host GitHub run 47608340356 (`g1-ci/`). Against the Phase 0 baseline, single adds
  are about 1.85× faster, bulk adds 1.13×, drain unchanged. The targets are not met; the user accepted the gap (above).
- **Review:** a fresh read-only review of the diff found no defects. Two minor notes stay open: `dispatch_one_v1` sends no wake
  inside its transaction (a newly added job can wait for the next poll, latency only), and `PreparedEnvelopeCodec`'s pooled buffer
  is not returned to the pool when encoding throws (a lost buffer, not a leak of data).
- **G-2:** passed, 137 cases passed and 7 not applicable (`g1-long/g2/case-table.md`). The first G-2 run was lost to a host
  reboot about 2 h 40 min in (host reboot, rerun, not a failure); the rerun ran at 0eac903 with no code change. Load after the
  boot was 7 to 11, from other processes, so the run did not wait for it. The Outbox suite inside G-2 had 2 failures outside the
  case table: the Redis-store cases of `SourceCleanupTests`, because no Redis was running. With a Redis of the supported profile,
  all 8 cases pass (`g1-desync/step4-sourcecleanup.log`).
- **Steady load with worker kills, PostgreSQL:** at 100 jobs/s, passed. At 500 jobs/s, every correctness check passed in two
  busy-host runs (`g1-rerun/steady-a`, `steady-b`): every accepted job succeeded, every rerun is explained by a kill (101 and 116),
  nothing was left unfinished, the store drained. One check fails in both: more than 0.1% of offered jobs were refused with
  `local_capacity_exceeded` (3,328 and 1,866 of 900,040). The same check failed at Stage 6 (5,469 refusals) and on main (5,277),
  so it is a known limit of the test's client at 500/s, not a change on this branch. One more run was lost to a third host reboot
  (host reboot, rerun). Pickup p99 was 29 to 38 s in these busy-host runs, against 2.5 s on a quieter host earlier.
- **Spec and docs:** spec 04 §4 and §8.2 describe layout 2; the Upgrades page explains how to move from layout 1. The refusal
  message for a layout-1 store now says to create a new database or rename the old `runwick` schema, matching that page.

**Seen once, not reproduced: an Npgsql protocol error at 500 jobs/s.** In the first 500/s run (2026-12-06, 18:51 to 19:53 local,
load 2.8 at start, much higher later from other processes; the log times below are UTC), one stretch of the run took 2,485 s instead of about 600 s and logged:

```
18:28:38.978 store count unavailable: StoreUnavailableException: The management read failed (store_unavailable).
18:31:33.306 store count unavailable: Exception: Received unexpected backend message DataRow. Please file a bug.
```

That message means a connection's record of its prepared statements no longer matched the server. A code read found no shared
connection, command or reader and no reader left with unread results, on this branch or on main. A stress test built to provoke
it (adds, management reads, more distinct statements than the 64 prepared-statement slots, cancellations after 0 to 3 ms) passed 3
rounds of 5 minutes on the branch and on main, plus one more on the branch. One full 500/s run on each side and the two runs
above did not show it. The most likely suspect is the `SET` statement that the one-trip add sends before its insert; if it comes
back, the fix to try first is to put the isolation level in a `BEGIN` instead. The stress test stays in the repository as
`ProtocolDesyncStressTests` (runs only when `RUNWICK_DESYNC_SECONDS` is set). Evidence: `g1-long/steady/`, `g1-desync/`,
`g1-rerun/`.

**v0.3.0 known issues (from G1)**

- PostgreSQL: Npgsql "Received unexpected backend message DataRow" seen once in a 500 jobs/s run with worker kills on a heavily
  loaded host; not reproduced in 3 later runs or in the stress test. A management read failed; no job was lost in the runs that
  completed.
- The steady 500 jobs/s workload refuses about 0.2 to 0.6% of offered jobs with `local_capacity_exceeded` (the client's local
  capacity, explicit to the caller), above the test's 0.1% bound. Same on v0.2.0.
- PostgreSQL throughput targets are not met (accepted, see above).

**Known flaky tests, and two that were product bugs**

| Test | Seen | Cause | Status |
|---|---|---|---|
| FC-11 `A_refused_call_stops_the_option_and_separate_calls_finish_everything` | Redis (row 9 run), PostgreSQL (row 4 run) | **Product race.** A completion loop checked the combined-call switch, then took the claim gate. Meanwhile another loop's call was refused and released the gate, so a second combined call went out after the refusal. That breaks spec 05 §69. | Fixed in aaabd5e: the switch is checked again once the gate is held. |
| OUTBOX-09 `A_stalled_relay_whose_group_answers_after_a_takeover_cannot_confirm_with_its_stale_tokens` | main (PostgreSQL 2 of 7, SQLite 2 of 7), Phase 1 branch (PostgreSQL 7 of 10), quiet host | **Product bug in the outbox relay, also on main.** A relay kept claiming while it had messages in flight. When one of its own in-flight leases expired, its next claim took the message back with a new token, found it already in flight and dropped the new lease. The message stayed leased to a relay that never used it, so a takeover relay could not get it. A refused retry or block was also not counted as a lost lease. Not caused by row 9: the relay does not use the one-trip add. | Fixed: a claim skips the relay's own in-flight messages (PostgreSQL and SQLite), and a refused retry or block counts as a lost lease (spec 14, 2026-12-05). After the fix: 10 of 10 runs pass on both stores, Outbox suite 79 passed, 2 skipped. |
| ScheduleCaseTests hosted-scheduler timeout | Phase 1A, postgres:18 | Timing | Flaky |
| PlanGuard `Only_driver_owned_function_calls_run_the_guard` | rows 1 and 2, postgres:16 | Not known | Flaky |

Row 1 also adds a "no orphan rows" check to the contract history checker. The history purge now deletes child rows itself, in the
same transaction. Suites with rows 1 and 2 in: PostgreSQL 366/366 on 18, and 365/366 on 16. The one failure was PlanGuard
`Only_driver_owned_function_calls_run_the_guard`, which passed when rerun on its own, so it is flaky. Contract 535/535, Cli 21/21,
Outbox 79 passed with 2 skipped. Runs: 47524290865 (row 1), 47524293372 (row 2), 47527816478 (row 3). Row 3 suites: PostgreSQL 365/366 (one test inserted jobs rows by hand without the moved columns), Contract 535/535, Outbox 78 + 1 known flaky, Dashboard 57/57, Cli 21/21.

## Phase 2: Redis

Each step is kept only if paired same-runner GitHub runs show at least a 10% gain on its target test and no loss over 5%
elsewhere, and only after the byte-for-byte checker (`eng/bench-compare/redis-group/diffcheck.py`) shows it stores exactly what
the code before it stored.

**Step 1, an add script with only the helpers it uses: reverted.** The add script defined all 39 helper functions of the shared
lean frame on every call. A version that defines only the 21 it uses (406 lines run per add instead of 723) stored exactly the
same data (diffcheck: 0 differences, also through Redis Functions and against the generic path), and the Redis suite passed
(158/158). Paired run 47718560662 against main: single add 1.00× with 1 caller and 1.03× with 16 and 64, bulk and drain 1.00×.
Defining helpers is not where an add's time goes, so the change was reverted (`evidence/stage7/r2-step1/`, `r2-step1-ci/`). The
one part kept is a fix to the checker's script builder, which had been leaving out `ended.lua` since 2026-11-28, so its scripts
did not match the binary's.

**Step 2, fewer Redis commands per add: nothing to cut in the current layout.** A plain single add sends about 20 commands
(17 without a receipt). Nearly every one writes its own key: the job, its payload, three list indexes, the claim sets, the
receipt and its expiry, the event and its data, the counters. The reads cannot be merged, and the job-type count must stay a
read plus a write so that a write redone after a failure stays exact. Reaching about 15 would take layout changes: the payload in
the job record, one event write instead of two, fewer list indexes. Under the plan those wait for the gate R1, and only if Redis
is still more than 1.3× behind.

**How a rerun is decided (written 2026-12-07, before the step 3 and Functions reruns finished).** When a paired run is rerun,
the decision uses both runs pooled: the median of all 10 per-round head/base ratios, 5 from each run. A rerun alone never
decides, because rerunning until one run clears the bar would be picking the result. A run is left out of the pool only for a
reason that does not depend on its result: its per-round ratios on the workloads the change cannot affect (steady 100 and 500,
and for a worker-only flag, the single adds) spread by more than ±10%, which is the same-runner noise bound measured in Phase 1B
(paired rounds normally stay within ±3%). Left-out runs are named with that measure.

- Step 3 first run 47723457693 (Intel Xeon 8370C): steady rounds 0.999 to 1.001, so it stays in the pool.
- Functions first run 47723467608 (AMD EPYC 9V74): steady rounds 0.942 to 1.028, inside ±10%, so it stays in the pool.
  (Corrected the same day, before the rerun landed: the first version of this note left the run out because its single adds
  spread 0.547 to 2.081, on the belief that the flag does not touch adds. The code says otherwise: `dispatch` is in
  `RxScript.Lean`, so the add is in the Functions library and goes by `FCALL` when the option is on. The adds are therefore not a
  control for this flag. Spec 22 §4.1 still says Dispatch stays script-only; that is the spec drift of Phase 2 step 6.)

**Step 3, a lean finish-and-claim: reverted.** The combined "finish this job and claim the next one" call (opt-in, spec 05
§12.7) ran the whole generic script, 1,948 lines per call. A lean version (768 lines, 29 of its own) stored exactly the same
data (diffcheck 87 keys, 0 differences, also through Functions and against the generic path) and the Redis suite passed
(158/158). Measured as the lean combined call switched on against the default without it, both runs pooled (47723457693 on Intel
Xeon 8370C, 47726957339 on AMD EPYC 7763; median of 10 per-round ratios): drain with 16 slots 1.065, with 64 slots 1.003, bulk
1.01, single adds 0.97 to 0.99. Below the 10% bar, so it was reverted. Finishing and claiming in one call saves one round trip
per job, but at 64 slots the claims are already overlapped by the many slots, so there is little left to save; the Phase 4
claim overlap targets the same cost.

**Step 4, Redis Functions re-measured: stays off.** With Functions on, the lean scripts, the add included, are called by `FCALL`
from a library loaded once per server. Both runs pooled (47723467608 and 47726965270, both AMD EPYC): drain 1.01, single adds
0.99 to 1.05, bulk 0.95 to 0.97. No gain, so the option stays opt-in and off by default. The cost that Functions saves, defining
the helpers on each call, is the same one step 1 showed is not where the time goes. The bench flag `--redis-functions` stays.
Evidence: `evidence/stage7/r2-step3/`, `r2-step3-ci/`.

**CAP-10 timeout in CI run 47727109778: not reproduced in 50 runs.** On 14fdd66 the PostgreSQL test
`CapacityFaultTests.Renewal_waves_and_concurrent_finishes_stay_in_their_lanes_and_gate_admission` timed out waiting for all
20 finishes to be confirmed (3 min 30 s limit, CapacityFaultTests.cs:155); the other 352 tests passed. To see whether the
Stage 7 PostgreSQL changes (row 9's one-trip add, the pooled buffers on the finish path, the layout-2 locks) caused it, the
test was run alone 15 times on this branch (535083a) and 15 times on pre-Stage-7 main (9d69640), then 10 more times each with
the Contract (PostgreSQL) suite running beside it. All 50 passed. Each run took 97 to 120 s including container start, far
inside the limit, on a busy host (load average 1 to 24). Neither side was slower: median 103 s on both without load, 102 s
(branch) and 107 s (main) with load. No difference between branch and main was found, so this is recorded as a one-off on the
CI runner, not a regression. If it recurs, the run's log and the database state at the timeout are to be kept.
Evidence: `evidence/stage7/cap10/`.

**Step 5, where a bulk add's time goes (profile, busy host).** One caller adding 100 jobs per call, 1 KB payloads, 10,000 and
50,000 jobs three times each; per-job figures are the difference between the two sizes, so setup and warm-up cancel out. With
the default AOF `always` a job costs about 269 µs of wall time (3,713 jobs/s on this busy host), split roughly as:

| Per job | µs | Share |
|---|---:|---:|
| Redis running the add script | 113 | 42% |
| of which the Redis commands the script calls | about 15 | |
| of which the script's own Lua work | about 97 | |
| .NET client CPU (building and sending about 1.7 KB per job) | 86 to 102 | 32 to 38% |
| Waiting for the AOF fsync (`always` minus `everysec`) | about 58 | 22% |

The fsync wait is the durability guarantee and stays. The two costs worth working on are the script's own Lua work, which is
mostly not Redis commands, and the client's CPU; with one caller neither overlaps the other. A coder is timing the script by
section to find which part of the 97 µs can go without changing what is stored. Evidence: `evidence/stage7/r2-step5/`.

**Step 5, a leaner bulk add: kept.** The profile showed that most of the add script's own work was in reading each job's
details out of a JSON object, sorting the call's jobs by id one byte at a time, and building number texts. Three changes, all
storing exactly the same data (diffcheck 131 keys, 0 differences in all four modes; the order of writes checked separately over
200 batches, 0 differences):
- each job's details go to Redis as separate values instead of one JSON object per job, so the script no longer decodes JSON
  (the rare parts, such as rate scopes, still go as one small JSON value, and those calls take the general path as before);
- the jobs are sorted by id as four numbers each instead of byte by byte (ids not in the client's usual form keep the old sort);
- index keys are reused when consecutive jobs have the same type.

Script time per job (local, same host): about 62 µs before, 45 µs after. Of the 17 µs saved, the faster sort is about 5.5 µs and
the separate values plus key reuse about 11.5 µs. The client also builds a 100-job call in about 230 µs instead of 500 and sends
136 KB instead of 177 KB.

Paired runs against 982a203, both pooled (47744661941 on AMD EPYC 7763, 47747149398 on AMD EPYC 9V45; steady rounds within
±0.1% in both, so neither is left out); median of 10 per-round ratios:

| Test | Head/base |
|---|---:|
| Bulk add, native chunk (target) | 1.125 |
| Bulk add, 100 per call | 1.082 |
| Single add, 1 / 16 / 64 callers | 1.019 / 1.035 / 1.082 |
| Drain, 16 / 64 slots | 0.983 / 0.994 |
| Steady 100 and 500 | 1.000 |

The target clears 10% and nothing loses more than 5%, so the change stays. The sort is kept as well. Its share, estimated from the
profile: of the about 20 µs saved per job (17 µs in the script, 3 µs on the client), the sort is about 5.5 µs, roughly 27%, so
about 3 to 4% of the 12.5% bulk gain; the separate values and reused keys carry the other 8 to 9%. That is above the 2% a part
needs to earn its code, and without it the bundle would sit near the 10% line. Redis suite: 157 of 158, the one failure being the guard
test that checks every sort comparator, which did not yet know the new numeric one; after that fix (7238a76) the suite passed
158 of 158. Contract on
Redis: 182 passed; the 4 "No data found" are tests whose cases are SQLite or PostgreSQL only, and they read the same on the
base. Evidence: `evidence/stage7/r2-step5/flat/`, `r2-step5/suites/`, `r2-step5-ci/`.

### Gate R1: same-host bench against BullMQ (2026-12-07)

Run 47751736382 on f38a61c (one Intel Xeon 6975P-C runner, Redis 8.2 with AOF always, 5 rounds). Jobs/s, Runwick against the
fastest other library:

| Test | Runwick | Fastest other | Behind |
|---|---:|---:|---:|
| Single add, 1 caller | 1,356 | 3,336 (BullMQ) | 2.5× |
| Single add, 16 callers | 4,914 | 18,781 (Wolverine; BullMQ 15,596) | 3.8× |
| Single add, 64 callers | 5,129 | 27,550 (Wolverine; BullMQ 20,522) | 5.4× |
| Bulk add, native chunk | 8,985 | 17,991 (BullMQ) | 2.0× |
| Bulk add, 100 per call | 9,018 | 17,449 (BullMQ) | 1.9× |
| Drain, 16 slots | 2,718 | 9,324 (BullMQ) | 3.4× |
| Drain, 64 slots | 4,022 | 11,093 (BullMQ) | 2.8× |

Every test is still more than 1.3× behind. Under the plan, a layout-4 proposal (fewer stored records per job) is written only
if the budget shows that the stored records are the cause. It does not. CPU per finished job, from the same run (process CPU
share divided by jobs/s):

| Test | Runwick app µs | Runwick Redis µs | BullMQ (Node) app / Redis µs | BullMQ .NET app / Redis µs |
|---|---:|---:|---:|---:|
| Single add, 1 caller | 636 | 218 | 158 / 92 | 373 / 95 |
| Single add, 16 callers | 269 | 147 | 52 / 40 | 127 / 45 |
| Single add, 64 callers | 250 | 158 | 46 / 34 | 85 / 35 |
| Bulk add | 84 | 59 | 34 / 34 | 115 / 42 |
| Drain, 16 slots | 368 | 266 | 64 / 84 | 190 / 96 |
| Drain, 64 slots | 233 | 188 | 58 / 74 | 156 / 80 |

- The .NET process uses more CPU per job than Redis does, in every test: the client side is the larger cost.
- On the Redis side, writing the records is the smaller part. The Phase 0 budget put the Lua work itself at about 77% of a
  single add's script time, and the step 5 profile put the writes at about half of a bulk job's script time. Cutting the 20 commands of a single add to the about 15 that
  layout 4 would allow (payload in the job record, one event write instead of two, fewer list indexes) would save roughly a
  quarter of the writes: about 10 µs of the 400 µs or more that a single add costs in CPU at 16 callers, under 3%.
- The drain already sends fewer Redis commands per job than BullMQ (13.5 against 27.9), yet costs three times the Redis CPU
  and five times the client CPU per job, so command count is not what holds it back either.

So no layout-4 proposal is written. The gap is in per-call work: the .NET client's work per add and per claim and finish, and
the Lua work in each script that is not a write. Phase 4's claim overlap is aimed at the drain.
Evidence: `evidence/stage7/r1/bench/`.

**User decision (2026-12-07): add a client-CPU step on Redis.** R1 stays open. A new Phase 2 step profiles the .NET client's
CPU per call on Redis and cuts it, the way PostgreSQL step 1D did. It starts with the add path (636 µs of app CPU per single add
at 1 caller, against 158 µs for BullMQ), then bulk add, then claim and finish. Each cut follows the keep rule: at least 10% on
its own target test, no loss above 5% elsewhere, and parts under about 2% are dropped. When the step is done, R1 is measured
again on bench.yml same-host against BullMQ.

**R1 steady load with worker kills (local busy host, 600 s segments, two SIGKILLs per run).**

- 100/s on f38a61c: every check passed. 2 refusals in 180,005 offers, finish p99 2.4 s, 99.9 completions/s.
- 500/s, first run: segment 0 aborted because a client-side FLUSHALL of the 3.8 GB left by the 100/s run timed out. That run is
  invalid. Segments 1 and 2 refused 2.42%, finish p99 1.8 s.
- 500/s rerun on the same code: 8.67% refused, finish p99 19.9 s. That is far worse than the first run, so a paired run against
  the code before step 5 (982a203) was made, in the order head, base, base, head. Before each run Redis was emptied and its AOF
  rewritten to 89 bytes. One base attempt is invalid: a host-wide out-of-memory kill during its final drain lost the
  reconciliation. It was rerun.

| Run | Refused | Finish p99 | Completions/s |
|---|---:|---:|---:|
| head 1 | 2.13% | 1.9 s | 488.7 |
| base 1 | 4.92% | 4.8 s | 474.5 |
| base 2 | 5.96% | 5.7 s | 469.4 |
| head 2 | 3.37% | 3.7 s | 482.5 |

Step 5 is not the cause: head did better than base in both pairs. Every correctness check passed in all four runs: no
lost job, no orphan, and every job that ran twice is explained by a kill. Every run fails only the 0.1% refusal limit. All refusals
are `local_capacity_exceeded`: at 500/s with 64 slots and 50 ms jobs, the client refuses new offers once finish times reach
seconds. Stage 6 recorded the same thing as a capacity limit (3.6%), not a defect. The spread between runs is large (the host's
1-minute load ranged from 4 to 70), so these runs show the direction, not the size. Evidence: `evidence/stage7/r1/kills/`. The
invalid attempt's 120 MB of crash ledgers were not kept.

### Client CPU on Redis (added by the user, 2026-12-07)

**Profile** (`evidence/stage7/r2-client-profile/`, local busy host, read the shares). Client CPU and allocation:

| | Client CPU | Allocated |
|---|---:|---:|
| Single add, 1 caller | 1,498 µs | 26 KB |
| Single add, 16 callers | 449 µs | 26 KB |
| Bulk add (100 per call), per job | 86 µs | 19 KB |
| Drain, 16 slots, per job | 1,280 µs | 53 KB |

- About half of client CPU is the .NET thread pool waking and spinning. That is 3.0 work items per single add, and 7.9 per job in the drain.
- Smaller parts: the StackExchange.Redis socket work is 18%, canonical encoding with SHA-256 is 6–9%, and JSON is 4–7%.
- One add sends 1,958 B, of which 944 B is overhead. About 400 B of that is constants repeated on every call: the capabilities
  list and two copies of the retry policy.

**Cut A, thread hops on the add path: nothing to cut.** All three hops per add are inside StackExchange.Redis 3.4: the writer
wakes its copy loop, the socket read completes on the pool, and the reply task runs its continuations asynchronously. Each can
only be changed by a process-wide setting, which is a change users can see. Runwick's own layers on the add path complete inline.

**Cut B, per-call work and garbage: reverted.** Commit 45aea1c did the following:
- cached the capabilities list and the retry-policy JSON;
- made the empty headers a constant;
- built each argument array once at its final size;
- parsed a reply only when it is read.

The bytes sent to Redis were the same, and suites passed (Redis 164/164 with six new identity tests, Contract on Redis 182 with
the 4 listed no-rows theories, Core 488/488). Paired run 47804512509 against a68cef4 on an Intel Xeon 8573C runner gave:

| Bulk native | Bulk 100 | Add, 1 caller | Add, 16 | Add, 64 | Drain 16 | Drain 64 |
|---:|---:|---:|---:|---:|---:|---:|
| 1.042 | 1.064 | 1.053 | 1.017 | 1.006 | 0.998 | 1.001 |

No test reached 10%, and no single round did either, so it was reverted (d3c5b7d). On Redis the client's own per-call work is a
smaller share than it was on PostgreSQL, where the same kind of cut gained 11–20%: the thread pool dominates instead.
Evidence: `evidence/stage7/r2-cut-b/`, `evidence/stage7/r2-cut-b-ci/`.

Left as proposals, because each changes the script interface:
- send the capabilities once per connection;
- make the per-add constants (store id, class, deadline cap, floor, retry policies) script-side defaults;
- send each retry policy once per bulk call;
- return the dispatch receipt as flat reply cells.

**Cut C, thread hops in the worker's claim and finish path: reverted.** The drain uses 7.9 thread-pool work items per job, and
some of them come from Runwick's own worker code. Commit 8f288dd removed an estimated 2.5 to 3.5 of them:
- the lease loop was woken for every job although no renewal falls due for seconds; it is now woken only when one does;
- three internal waits each added one hop when they cancelled their timer; they now cancel without it.

The rest were kept because each does a job:
- a job's start must not run under the claim lock;
- the handler runs on the pool so that its timeout and shutdown limits still apply;
- the supervisor must learn that the handler has ended;
- each finish is handed to its settlement lane;
- a pool wake starts the next claim.

Paired run 47810629058 against 3555ca9 on an Intel Xeon 8573C runner, Redis and PostgreSQL, since the worker code is shared:

| Store | Drain 16 | Drain 64 | Add, 1 caller | Add, 16 | Bulk 100 |
|---|---:|---:|---:|---:|---:|
| Redis | 0.997 | 0.988 | 0.989 | 0.991 | 0.997 |
| PostgreSQL | 0.975 | 1.015 | 1.018 | 1.011 | 1.033 |

No gain, so it was reverted. The drain is bound by the round trips of one claim at a time, as Phase 1 found, not by these hops.
Phase 4's claim overlap is the step aimed at that. Evidence: `evidence/stage7/r2-cut-c-ci/`.

**The client-CPU step ends with nothing kept.** On the add path, the hops are inside StackExchange.Redis. Runwick's own per-call
work is too small a share to reach 10%. On the drain, the hops are not what limits the rate. The proposals above that would
change the script interface remain open.

### Gate R1: closed 2026-12-07, Redis targets not met

The product code is the same as at the first R1 bench (f38a61c), because all three client-CPU cuts were reverted. Bench run
47814545908 on 426d5f1 measured it again on an AMD EPYC 9V45 runner, which is noisier than the Intel runners. Jobs/s, Runwick
against the fastest other library:

| Test | Runwick | Fastest other | Behind |
|---|---:|---:|---:|
| Single add, 1 caller | 1,379 | 2,189 (Wolverine) | 1.6× |
| Single add, 16 callers | 5,238 | 18,395 (Wolverine) | 3.5× |
| Single add, 64 callers | 5,413 | 23,030 (Wolverine) | 4.3× |
| Bulk add, native chunk | 10,968 | 17,442 (BullMQ) | 1.6× |
| Bulk add, 100 per call | 11,429 | 15,818 (BullMQ) | 1.4× |
| Drain, 16 slots | 2,861 | 7,636 (BullMQ .NET) | 2.7× |
| Drain, 64 slots | 4,674 | 12,300 (BullMQ) | 2.6× |

Every R1 item:

| Item | Result | Evidence |
|---|---|---|
| Redis suite | 158/158 | `r2-step5/suites/` |
| Contract on Redis | 182 passed; the 4 "No data found" theories are listed in `docs/conformance/norows.csv` | `r2-step5/suites/` |
| Conformance (Redis) | G-4 PASS, 162/0/0 | `r1/conformance-redis.log` |
| Steady load with kills | 100/s passed; at 500/s every correctness check passed and only the 0.1% refusal bound fails, as on the base and at Stage 6 | `r1/kills/` |
| Bench against BullMQ | Two runs, above and in the first R1 section | `r1/bench/`, `r1/bench-final/` |
| Review | A fresh read-only review found no defects | — |
| Layout 4 | Not proposed: stored records are under 3% of the cost | First R1 section |
| Client-CPU step | Nothing kept (cuts A, B, C) | Section above |

**Every approved Redis step is done and the targets are not met, so this stops for the user's decision.** The next trade-offs
and what each would cost:

1. **Fewer bytes per call, a change to the script interface.**
   - Send the capabilities once per connection.
   - Make the per-add constants script-side defaults.
   - Send each retry policy once per bulk call.
   - Return the dispatch receipt as flat reply cells.

   This saves about 400 of the 944 overhead bytes per add. Expected gain: under 10%. Cut B removed the client-side cost of
   building those same values and gained 0–6%. This is a Redis store revision; the scripts are reloaded, so no data changes.
2. **Fewer thread hops on the add path.** All three hops per add are inside StackExchange.Redis. They can only be removed with
   process-wide settings (its dedicated-threads feature flag, or running socket continuations inline), which would change the
   whole application's threading. The alternative is a different Redis client. The thread pool is about half the client CPU per
   add, so this is the largest remaining lever on single adds: perhaps 1.3–1.6× at 1 caller. That figure is an estimate; it has
   not been measured.
3. **The drain.** It is bound by one claim at a time, not by CPU. Phase 4's claim overlap (claim ahead, combined finish-and-claim)
   is the approved step aimed at it and still applies.

Without a decision, Redis goes into v0.3.0 at these numbers, and Phase 4 still applies to it.

**User decision on the Redis trade-offs (2026-12-07): try the thread-hop change (option 2).** The change that sends fewer bytes
per call (option 1) is not chosen. A new step, Phase 2b, comes before Phase 3. It first measures the hops and CPU per add and per
job for each candidate:
- StackExchange.Redis's dedicated-thread and inline-continuation settings, scoped as narrowly as the library allows;
- a different Redis client, MIT or Apache-2.0 only, with its licence checked.

Changes follow the keep rule, with paired runs on Redis and PostgreSQL and SQLite as a guard. Anything that changes threading for
the whole host application, or swaps the Redis client, goes back to the user with the numbers, what changes for users and the
licence before it is adopted. Phases 2b to 5 are handed to Codex (`docs/plans/queue-throughput-stage-7-handoff.md`).


## Phase 3. SQLite

### Durability audit

| Benchmark arm | Journal mode | Synchronous | Acknowledgement boundary |
|---|---|---|---|
| Runwick default | WAL | FULL | SQLite commits and syncs the WAL before Runwick returns success. |
| Wolverine 6.65.1 with Weasel.Sqlite 9.50.0 | WAL | NORMAL | The SQLite queue sender awaits the committing write. SQLite skips the per-commit WAL sync, so power loss or an OS crash can roll back recently acknowledged writes. |
| Runwick opt-in | WAL | NORMAL | Runwick returns success after the same class of SQLite commit as the Wolverine arm. The receipt names `sqlite.wal-synchronous-normal`. |

The Phase 0 artifact recorded `NORMAL` in all 35 measured Wolverine SQLite rows. Ten additional rows skipped bulk. Weasel's pinned defaults establish WAL mode, and the pinned Wolverine queue sender awaits its transaction commit. WAL keeps the file consistent under both settings. The benchmark now records both pragmas to make the sync boundary visible in future comparisons. [Phase 0 results](evidence/stage7/ci-baseline/bench-report/results.json) · [Weasel defaults](https://github.com/JasperFx/weasel/blob/a8e3aafca2a0a565e93a810cb61064acde8e0d18/src/Weasel.Sqlite/SqlitePragmaSettings.cs) · [Wolverine queue sender](https://github.com/JasperFx/wolverine/blob/1a8fde0675c9e334aea64fd8d83de3968b700ee7/src/Persistence/Wolverine.Sqlite/Transport/SqliteQueueSender.cs) · [SQLite sync behavior](https://www.sqlite.org/pragma.html#pragma_synchronous)

### Paired durability benchmark

Five paired rounds on one 4-core Intel Xeon 6975P-C runner used 1 KiB no-op jobs. The FULL and NORMAL Runwick arms used the same commit, `33e87793`. Both Wolverine and the opt-in Runwick arm recorded WAL/NORMAL in the timed settings.

| Workload | Runwick FULL jobs/s | Runwick NORMAL jobs/s | NORMAL/FULL paired median | Wolverine NORMAL jobs/s |
|---|---:|---:|---:|---:|
| Single add, 1 caller | 1,516 | 1,917 | 1.264× | 4,259 |
| Single add, 16 callers | 3,326 | 3,588 | 1.079× | 3,188 |
| Bulk, 100 items | 6,595 | 6,707 | 1.017× | — |
| Drain, 16 slots | 3,206 | 3,409 | 1.063× | 2,055 |
| Drain, 64 slots | 3,743 | 3,175 | 0.848× | 2,072 |

Both Runwick arms completed all 45 measured cases. The single-caller gain held across all five pairs. Drain ratios varied widely, including a lower median for NORMAL at 64 slots. FULL remains the default. The opt-in profile gives users control over the sync boundary and enables a same-durability comparison. [CI report](evidence/stage7/p3-normal-ci/report.md) · [Raw results](evidence/stage7/p3-normal-ci/results.json)

At the same sync setting, Wolverine's single caller accepted 2.22× as many jobs per second. Runwick used 0.64 ms of measured-window CPU per add, compared with Wolverine's 0.39 ms. Whole-process disk writes per add were 86.6 kB and 4.7 kB, respectively, including work outside the timed interval. The write-volume gap motivates checking how much each stored record costs before considering a different layout. Runwick led at 16 callers and in the two measured drains.

### Per-call profile

On the shared host, COMMIT took 67% of one-caller FULL dispatch time and 42% at 16 callers. The native receipt update and final check took up to 2.3% across the profiled add workloads, including NORMAL. The store and application gate reads took up to 2.0%. The writer saw no adjacent finish batches at 16 slots and three at 64 slots, out of 489 and 375 batches respectively. The receipt and gate paths already spend little of the measured budget, and grouping would reach few finish calls. [Method and numbers](evidence/stage7/p3-profile/profile.md)

The writer and readers shared one monitor and each enqueue woke all waiting threads. The experiment gave each queue its own monitor and woke one consumer per enqueue. In five paired FULL rounds it reached 0.976× throughput at one producer and 0.993× at 16 producers. The 16-slot and 64-slot drain ratios were 0.984× and 0.967×. Every measured case reconciled, but the change fell short of the 1.10× keep threshold and was reverted. [Paired CI report](evidence/stage7/p3-signals-ci/report.md)

The base arm in that same run provides the default-profile comparison. Runwick FULL accepted 1,503 and 3,372 jobs/s at one and 16 callers. Wolverine NORMAL accepted 4,517 and 3,006 jobs/s. Runwick FULL sustained 3,147 and 3,849 confirmed finishes/s at 16 and 64 slots, compared with Wolverine's 2,080 and 2,062. The opt-in profile benchmark above shows the remaining single-caller gap at matched durability. [Same-host results](evidence/stage7/p3-signals-ci/results.json)

### S1 Linux conformance

Terra 6.1 ran the Debug suites with PostgreSQL 18 and Redis 8.2 throwaways for the shared tests. On the selected build, 181 applicable contract tests and 665 common tests passed. Four no-data failures and five no-data skips belong to PostgreSQL- or Redis-only theories and are recorded as out of scope.

The selected SQLite suite passed 86 tests and hit one timing-test failure in SQL-07. The test read the order of asynchronous client continuations and allowed the first producer group to be collected before the renewal was queued. The test now pauses the first dispatch in the writer, queues the competing calls, and records the order they enter write transactions. The revised SQL-07 passed ten isolated runs. The conformance report incorporates the targeted rerun. The selected Linux report has 162 passing cases, zero failures, and zero registry problems. SQL-08 remains partial because its win-x64 run is separate. [SQLite conformance](../conformance/sqlite.md)

### S1 retained-history soak

DeepSeek V4.1 Flash ran the 18-minute FULL soak through OpenCode on the shared Linux host. The fixture started with 50,000 terminal jobs and ran cleanup, two store viewers, a schedule and a 10/s outbox alongside a 100/s load. After two worker kills, all 105,791 accepted load jobs succeeded. The six load jobs that ran twice crossed a kill. The schedule finished 1,089 jobs and the outbox finished and marked 10,800 deliveries, with three outbox job executions repeated. Of 108,006 timed offers, 2,248 received `local_capacity_exceeded`. Reconciliation includes jobs whose commit survived a kill before the producer recorded the reply. [Soak reconciliation](evidence/stage7/s1/retained-soak.json)

### S1 steady worker-kill checks

DeepSeek V4.1 Flash ran both 30-minute FULL workloads through OpenCode from `d3bfb3f3`. Each workload killed and restarted the worker twice. Every accepted job succeeded, the store drained, and each rerun crossed a kill. The throughput test returned a failure at both rates because explicit capacity refusals exceeded the 0.1% ceiling.

| Offered rate | Offered | Accepted and succeeded | Capacity refusals | Reruns after kills | Offer-to-finish p99 |
|---:|---:|---:|---:|---:|---:|
| 100 jobs/s | 180,010 | 179,753 | 262 (0.146%) | 19 | 655 ms |
| 500 jobs/s | 900,038 | 779,307 | 120,695 (13.410%) | 64 | 3,567 ms |

The previous Stage 6 SQLite runs also exceeded the refusal ceiling, at 0.126% for 100/s and 27.4% for 500/s. These are historical comparisons across different load windows. [S1 at 100/s](evidence/stage7/s1/steady-100.json) · [S1 at 500/s](evidence/stage7/s1/steady-500.json) · [Earlier 100/s](evidence/stage6/steady-kills/results/sqlite-100.summary.json) · [Earlier 500/s](evidence/stage6/steady-kills/results/sqlite-500.summary.json)

### Phase 3 disposition

The opt-in WAL/NORMAL profile is implemented and preserves the original acknowledgement boundary on replay and resolution. S1 remains open on the refusal ceiling and SQL-08 Windows coverage. The remaining throughput gap is single-caller admission. At matched WAL/NORMAL durability, reaching Wolverine's 4,259 adds/s from Runwick's 1,917 adds/s would require about 55% lower per-add wall time. A fresh-store experiment that folds job records would change the storage layout. Its savings have yet to be measured, so the layout is a separate decision.


The user accepted the measured SQLite capacity and throughput limits on 2026-12-07 and directed work to Phase 4. The Windows SQL-08 check remains open.

## Phase 4. Worker defaults

The screen compares the released defaults with claim ahead at 32, two claims in flight, and the two settings together on PostgreSQL, Redis and SQLite. Redis also gets separate arms for its existing combined finish-and-claim call and for the published fast profile, which adds buffered finish to claim ahead and pipelining. The same-host workflow alternates five paired rounds at 1, 16 and 64 worker slots. Timing uses durable completions from worker start. Pickup p99 comes from the separate trace round. The default-change gate requires at least a 10% gain at both 1 and 16 slots before extended crash qualification.


### Paired throughput screen

Each cell is the median of candidate/control ratios within rounds. All 195 pairs reconciled 5,720,000 completed jobs across the two arms. Pickup p99 for each arm is in the separate trace results. [Throughput and pickup data](evidence/stage7/p4/throughput.json)

| Store | Candidate | 1 slot | 16 slots | 64 slots |
|---|---|---:|---:|---:|
| PostgreSQL | Claim ahead 32 | 1.431× | 1.377× | 0.991× |
| PostgreSQL | Two claims in flight | 0.999× | 1.238× | 1.186× |
| PostgreSQL | Claim ahead 32 and two claims in flight | **1.238×** | **1.597×** | **1.209×** |
| Redis | Claim ahead 32 | 1.417× | 1.433× | 1.074× |
| Redis | Two claims in flight | 0.982× | 1.012× | 1.025× |
| Redis | Claim ahead 32 and two claims in flight | 1.335× | 1.420× | 1.094× |
| Redis | Combined finish-and-claim | 1.237× | 0.990× | 0.964× |
| Redis | Claim ahead 32, two claims in flight and buffered finish | **1.566×** | **1.718×** | **1.269×** |
| SQLite | Claim ahead 32 | 0.706× | 1.110× | 0.881× |
| SQLite | Two claims in flight | 1.007× | 0.914× | 1.035× |
| SQLite | Claim ahead 32 and two claims in flight, 10 pairs | 1.092× | 1.122× | 0.973× |
| SQLite | Claim ahead 16 and two claims in flight | 1.117× | 0.849× | 1.075× |

The PostgreSQL finalist combines ahead 32 with two claims in flight. Compared with ahead 32 alone, it gains more at 16 slots and has a positive median at 64 slots. The Redis finalist is the published fast profile with buffered finish. Combined finish-and-claim sent a median of 3,996 combined calls in the one-slot test, 670 at 16 slots and 78 at 64 slots. Its gain cleared the threshold only at one slot. SQLite's combined settings were borderline after the first run. Pooling both runs left its one-slot result below the 10% gate.

### Worker-kill matrix

DeepSeek V4.1 Flash ran one planned worker kill per cell through OpenCode on disposable stores, with the regular lease settings. The 20-second offered load used 50 ms jobs at 30, 400 and 850 jobs/s for 1, 16 and 64 slots. These runs measure crash behavior under backlog pressure. The paired backlog tests above provide the throughput comparison.

All 45 valid cells drained. Every one of the 300,206 accepted jobs succeeded and all 750 reruns crossed a kill. The driver also recorded 83,444 capacity refusals. An initial Redis 64-slot pipelining run had a connection failure before the planned kill, at a sampled one-minute host load of 51.58. The fresh-store retry reconciled all 16,801 accepted jobs and reached the planned kill. [Matrix, pickup p99 and individual rerun timings](evidence/stage7/p4/worker-kill-matrix.json) · [Initial Redis attempt](evidence/stage7/p4/redis-pipeline-setup-retry.json)

| Store and profile | Jobs that ran again at 1 / 16 / 64 slots | Latest rerun start after kill |
|---|---:|---:|
| PostgreSQL baseline | 2 / 16 / 29 | 72.9 s |
| PostgreSQL overlap finalist | 1 / 20 / 28 | 82.0 s |
| Redis baseline | 1 / 15 / 33 | 71.7 s |
| Redis fast finalist | 2 / 12 / 16 | 75.3 s |
| SQLite baseline | 2 / 10 / 0 | 69.7 s |
| SQLite overlap candidate | 2 / 13 / 94 | 83.5 s |

The PostgreSQL overlap profile's one-slot pickup p99 in the crash cell was 69.4 seconds, up from 20.7 seconds in the baseline cell. Its 64-slot pickup p99 was 26.1 seconds, up from 11.2 seconds. These are individual shared-host observations. Claim ahead can hold jobs until their leases expire if the worker dies while the jobs wait for a handler slot.

### Extended Redis qualification

The fast profile passed both parts of the recoverable test. In the fault run, every one of the 24,004 accepted jobs succeeded and all 1,186 dropped dispatch replies replayed to the same job. The last job held by each kill finished within 70.3 and 65.1 seconds. [Recoverable result](evidence/stage7/p4/redis-fast-recoverable.json)

Both steady worker-kill checks failed the admission ceiling. At 100 jobs/s, every one of the 164,910 accepted jobs succeeded and all 51 reruns crossed a kill. The driver recorded 15,103 failed offers, including 12,796 capacity refusals, 2,179 store-unavailable errors and 128 unknown outcomes. The second segment coincided with a severe shared-host load spike. [100 jobs/s result](evidence/stage7/p4/redis-fast-steady-100.json)

At 500 jobs/s, 22,766 of 900,041 offers received explicit capacity refusals. Every one of the 877,294 accepted jobs remained present and all 51 reruns crossed a kill. The drain budget expired with 73,429 jobs still pending. The Redis fast profile did not qualify as a default. [500 jobs/s result](evidence/stage7/p4/redis-fast-steady-500.json)

### Extended PostgreSQL qualification

The overlap profile passed the zero-fault check twice. In the first fault run, every one of the 24,000 accepted jobs succeeded and all 1,202 dropped dispatch replies replayed to the same job. Three explicit capacity refusals failed the qualification check, which requires zero dispatch failures. The last job held by each kill finished within 68.4 and 65.1 seconds. [First recoverable result](evidence/stage7/p4/pg-overlap-recoverable-first.json)

The repeat recorded 64 explicit capacity refusals in the last segment and failed the same check. Every one of the 23,941 accepted jobs succeeded, all 1,184 dropped replies replayed to the same job, and all 23 reruns crossed a kill. The last job held by each kill finished within 65.9 and 73.1 seconds. PostgreSQL did not reach the extended steady checks because the recoverable test failed. [Repeat recoverable result](evidence/stage7/p4/pg-overlap-recoverable-repeat.json)

### Phase 4 disposition

The existing worker defaults stay in place for all three stores. SQLite fell short of the paired throughput floor at one slot. PostgreSQL cleared the throughput screen and failed the recoverable admission check twice. Redis cleared the throughput and recoverable checks and failed the steady worker-kill qualification. The Phase 3 SQLite admission limits carry forward.

## Phase 5. Final qualification

The user confirmed the existing worker defaults. The v0.3.0 candidate contains PostgreSQL layout 2 and its plain single-dispatch path, the Redis lean dispatch paths, and opt-in SQLite WAL/NORMAL. The PostgreSQL asynchronous commit experiment was reverted after a 7.4% single-caller gain and no meaningful improvement at higher concurrency. PostgreSQL follows the server's commit policy.

Terra 6.1 runs the Linux suites and conformance. The Windows runner executes SQL-08 against the native x64 engine, followed by package installation and single-file CLI smokes. DeepSeek V4.1 Flash through OpenCode runs G-2 workloads, the six steady worker-kill runs and SP-029 with the full 24-hour soak. The GitHub benchmark pairs the candidate and v0.2.0 on one runner per store and runs a separate per-library matrix. [Same-host benchmark](https://github.com/adzamkomladev/runwick/actions/runs/47897269477) · [Per-library benchmark](https://github.com/adzamkomladev/runwick/actions/runs/47898412145)

### Same-host benchmarks

The SQLite runner was a four-core Xeon 6973P-C. All 45 matched SQLite pairs completed. Versus v0.2.0, median paired throughput increased 21% for one caller, 46% for 16, 31% for 100-job batches and 30% for 16-slot drains. The two versions were level in the 30-second steady tests with no-op jobs.

| SQLite case | Runwick v0.2.0 | Runwick candidate | Wolverine 6.65.1 |
|---|---:|---:|---:|
| Single add, 1 caller | 695 | 855 | 2,395 |
| Single add, 16 callers | 1,612 | 2,405 | 2,651 |
| Single add, 64 callers | 1,643 | 2,419 | 2,259 |
| Bulk, 100 jobs per call | 3,578 | 4,730 | — |
| Drain, 16 slots | 1,773 | 2,393 | 1,472 |
| Drain, 64 slots | 2,230 | 2,887 | 1,435 |

Rates are jobs/s. Runwick used WAL/FULL and Wolverine used its WAL/NORMAL default. Phase 3 measured the same-durability single-caller gap separately. [SQLite rounds](evidence/stage7/final/samehost-sqlite.json)

The Redis runner was a four-core Xeon 6975P-C. All 45 matched pairs for the default profile completed. The paired median improved 24% for one caller, 57% for 16, 36% for 100-job batches and was within 3% of v0.2.0 for both backlog drains.

| Redis case | Runwick v0.2.0 | Runwick candidate | Fastest competitor on the same host |
|---|---:|---:|---:|
| Single add, 1 caller | 1,045 | 1,297 | 3,292 (BullMQ) |
| Single add, 16 callers | 3,052 | 4,805 | 20,023 (Wolverine) |
| Single add, 64 callers | 3,021 | 4,962 | 28,695 (Wolverine) |
| Bulk, 100 jobs per call | 6,325 | 8,601 | 17,363 (BullMQ) |
| Drain, 16 slots | 2,676 | 2,622 | 9,225 (BullMQ) |
| Drain, 64 slots | 3,911 | 3,863 | 11,319 (BullMQ) |

Rates are jobs/s on Redis 8.2 with AOF and `appendfsync always`. The candidate reached 17–50% of the fastest competitor's rate across these cases. Closing the one-caller gap to 90% would require about 56% lower time per add. The measured script changes and the remaining client-threading and storage trade-offs are in Phase 2. [Redis rounds](evidence/stage7/final/samehost-redis.json)

### Per-library benchmark

The separate-runner matrix completed 679 of 825 recorded rounds. Forty rounds were inapplicable because the adapters have no bulk API. Horizon and Celery did not supply the store reconciliation counts required by the harness in 100 rounds. Five Wolverine PostgreSQL 500 jobs/s rounds and one BullMQ .NET PostgreSQL 500 jobs/s round did not reconcile to a drained store. Those measurements are excluded from the throughput medians. Comparisons in the store tables come from the same-host runs. [Result rows](evidence/stage7/final/per-library-rows.json) · [Exclusions](evidence/stage7/final/per-library-qualification.json)

### Windows SQLite

SQL-08 passed on Windows Server 2025 x64. The test read the loaded native engine's version and source ID and checked rejection of an engine below 3.38. The same runner verified all 13 packages, ran five jobs from a fresh NuGet install and ran SQLite migrate and doctor using the self-contained CLI. [Windows evidence](evidence/stage7/final/sqlite-win-x64.md)

### Linux suites

The initial Redis suite passed 157 tests and failed the REDIS-01 materialization fault test. The fixture registered a cursor near the Redis clock and added 1, 2 and 3 ms to construct synthetic occurrences. If the next clock read was too soon, the driver correctly rejected an occurrence after the cutoff with `InvalidRequest`. The test now seeds the cursor one second in the past. The exact case passed ten isolated repetitions and its conformance rerun on Terra 6.1.

Opting into the PostgreSQL protocol stress test reproduced the Npgsql `Received unexpected backend message DataRow` error during statement churn. The 60-second run recorded 16,271 successful adds, 2,345 successful reads and 189 successful churn loops. The exception came from a synthetic batch using Runwick's work pool. [Failure evidence](evidence/stage7/final/pg-protocol-stress-first.md) · [Npgsql's open rollback issue](https://github.com/npgsql/npgsql/issues/6391)

The cause is that Npgsql issue, which is still open in Npgsql 10.0.3. When a statement Npgsql has prepared automatically is rejected and the transaction rolls back, Npgsql can keep the statement without its result description. The next valid run of it on the same connection then fails with the `DataRow` error. A rejected write followed by a rollback happens in normal operation, for example on a uniqueness conflict or a cancelled call, so the error could reach any Runwick call on that connection. Runwick never prepares statements itself. Its own connection pools now turn automatic preparation off (`Max Auto Prepare = 0`, 04 §9.2). Connections the caller owns keep the caller's settings. A new test reproduces the rollback case on a Runwick pool. With the fix, the focused tests pass (6 of 6) and the 60-second stress run passes. [Fix evidence](evidence/stage7/final/pg-protocol-fix.md)

#### What the fix costs, and the PostgreSQL standing

A paired run on one GitHub runner (four-core Xeon 6975P-C, 5 rounds, head and base alternating) compared the candidate with the fix (`4d677fdf`) against the same code before it (`4c6cf99e`). Turning off automatic preparation makes single adds 6–8% slower and the 16-slot drain 8.5% slower. Bulk adds lose 1–3% and the 64-slot drain 3%. Steady load at 100 and 500 jobs/s is unchanged. The single-caller add was slower in every round. The user accepted this cost for v0.3.0 on 2026-12-08: a call can fail without the fix, and Npgsql's own fix ([npgsql/npgsql#6772](https://github.com/npgsql/npgsql/pull/6772)) is not merged yet. Automatic preparation can return once Npgsql ships that fix.

| PostgreSQL case | Before the fix | Candidate | River | pg-boss | Wolverine |
|---|---:|---:|---:|---:|---:|
| Single add, 1 caller | 858 | 788 | 2,257 | 1,347 | 940 |
| Single add, 16 callers | 2,421 | 2,252 | 8,741 | 4,614 | 4,230 |
| Single add, 64 callers | 2,108 | 1,972 | 9,079 | 4,770 | 6,297 |
| Bulk, library's own call | 8,201 | 7,956 | 52,144 | 47,379 | — |
| Bulk, 100 jobs per call | 7,689 | 7,622 | 42,990 | — | — |
| Drain, 16 slots | 2,064 | 1,889 | 8,479 | — | 78 |
| Drain, 64 slots | 3,149 | 3,052 | 18,881 | — | 78 |

Rates are jobs/s on PostgreSQL 18. A dash means that library has no such call, or recorded no complete round in that case. Wolverine's 500 jobs/s steady rounds did not drain and are excluded. The candidate reaches 35% of River's single-caller add rate and 15–22% of its bulk and drain rates. This is the PostgreSQL target gap the user accepted on 2026-12-06. [Paired report](evidence/stage7/final/samehost-postgres-noautoprep.md) · [GitHub run](https://github.com/adzamkomladev/runwick/actions/runs/48076057813)

### Final suites and conformance

The release candidate (`4d677fdf`) passed every Linux suite on 2026-12-08: Core 488, SQLite 87, Redis 158, Dashboard 57, ASP.NET Core 20, CLI 21, Outbox 79 (2 skipped) and PostgreSQL 349 (3 skipped). Three PostgreSQL outage tests failed in the first run because the runner pointed them at a fixed database container, and these tests restart the server. Run against a database the tests start themselves, all three passed three times out of three. The Contract suite's "no data" rows are theories whose cases all belong to another store. RAB-04 and CAP-10 did not fail.

Conformance passed G-4 on SQLite (163 cases) and Redis (162 cases). PostgreSQL passed 287 cases and missed only DASH-07, which needs WebKit (see below). The opt-in desync stress test first showed up as a skip without an exemption. It now has an exemption row, because the rollback case it found is covered by a test that always runs. [Suites and conformance](evidence/stage7/final/suites-and-conformance.md)

### G-2

G-2 passed on the candidate on 2026-12-08: 137 cases passed and none failed. Seven parts of cases are deferred to later specs by design and are not applicable. [G-2 case table](evidence/stage7/final/long/g2/case-table.md)

### Steady load with worker kills

Each run offered jobs for 30 minutes, killed workers twice, then let the store drain. Every run passed every correctness check: every accepted job succeeded, every rerun was explained by a kill, repeats stayed within the kill bound, and the store drained. The only failed check is the refusal ceiling of 0.1% of offers. All refusals were explicit `local_capacity_exceeded` answers, never lost jobs.

| Run | Refused (Stage 6) | Refused (candidate) | Finish p99 ms (Stage 6) | Finish p99 ms (candidate) | Ceiling check |
|---|---:|---:|---:|---:|---|
| PostgreSQL 100/s | 0% | 0.02% | 422 | 1,693 | pass |
| PostgreSQL 500/s | 0.61% | 0.38% | 55,264 | 4,025 | fail |
| Redis 100/s | 0.01% | <0.01% | 531 | 1,784 | pass |
| Redis 500/s | 3.61% | 1.65% | 2,998 | 1,305 | fail |
| SQLite 100/s | 0.13% | 0.24% | 819 | 589 | fail |
| SQLite 500/s | 27.4% | 27.3% | 9,171 | 22,801 | fail |

The host was shared with other projects during these runs (load 2 to 21), so latency moves between runs and only large differences mean anything. At 500 jobs/s the candidate refuses fewer offers than Stage 6 on PostgreSQL and Redis. SQLite at 500 jobs/s is past its accepted admission limit, as in Stage 6. SQLite at 100 jobs/s also failed the ceiling in Stage 6. Its refusals doubled here but stay within the SQLite limits the user accepted. [Run summaries](evidence/stage7/final/long)

### SP-029 and the 24-hour soak

SP-029 runs on this shared host, so its verdicts are informational. P-01 to P-09 completed, except P-06s. During P-06s, Docker removed that case's PostgreSQL container and its Testcontainers reaper at the same moment (03:36:52 CET on 2026-12-09). Five other containers on the host were removed in the two minutes before. There was no out-of-memory kill. The scheduler's catch-up restart then found no database and stopped with "Could not reach the PostgreSQL store". This looks like a container cleanup from outside the run, not a Runwick fault. P-06s passed inside G-2 the day before.

The 24-hour soak (P-10) was cut short twice, both times from outside Runwick. The first attempt ran cleanly for 6.9 hours (5.3 million jobs succeeded) until its Testcontainers database container was deleted. That went unnoticed for 13 hours, because the watch checked only that the process was alive. The second attempt used a dedicated database container with a restart policy. It ran cleanly for 4.9 hours (3.8 million jobs) until the host rebooted for a kernel update. In both clean windows the state counts stayed steady, the backlog stayed small, the 0.2% of jobs failed on purpose failed as designed, and no lock waits were sampled. Neither attempt reached the end-of-run correctness analysis. P-06s, rerun on the dedicated database, passed with 0 correctness violations. On 2026-12-11 the user chose to release v0.3.0 on these results and run the full 24-hour soak after the release. [Soak summary](evidence/stage7/final/long/soak-summary.md)

### Dashboard on WebKit (DASH-07)

An earlier WebKit run reported two content security policy violations for inline style attributes. This host lacks WebKit's system libraries, so the smoke flow (log in, open a run, reveal the payload, cancel) ran in Microsoft's Playwright 1.57 image against the sample dashboard host. It recorded no violations and no page errors at any step. Safari on macOS was not run. [WebKit evidence](evidence/stage7/final/dash07-webkit-linux.md)
