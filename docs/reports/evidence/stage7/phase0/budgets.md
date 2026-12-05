# Per-call cost budgets (Stage 7, Phase 0, step 4)

Where the time goes in one add, one job of a bulk add, one claim and one finish, per store. Analysis only: no new runs. Numbers are
`budgets.py` applied to the traced rounds in `trace-postgres/`, `trace-sqlite/`, `trace-redis/` (r1, rounds a and b averaged) and `redis-cmds/`.

How to read: all figures are microseconds (µs) per call, except bulk, which is per job (100 jobs per call). The host was busy (load 3 to 9) and each
test has only two rounds, so treat any figure as good to about 15 percent. **M** = measured (a field in the evidence), **D** = derived (arithmetic on
measured fields), **I** = inferred (needs an assumption, stated under the table). Setup in all runs: 1 KiB payload, one caller, fsync on
(PostgreSQL `synchronous_commit on`, SQLite WAL with `synchronous=FULL`, Redis `appendfsync always`).

## PostgreSQL

| Row | Total | Client build (D) | Call to the database: function (M) | Commit (M) | Open connection (M) |
|---|---:|---:|---:|---:|---:|
| Single add (per call) | 6,600 (D) | 640 | 4,690 | 1,260 | 11 |
| One job of a bulk add (per job) | 450 (D) | 144 | 260 | 46 | 0.3 |
| Claim (1 job per call at 1 worker slot) | 8,770 (M) | not separable | 7,050 | 1,710 | 14 |
| Finish (3.3 jobs per call, shown per job) | 3,640 (M) | not separable | 2,960 | 630 | 53 |

- "Function" is the client-observed time of the one `SELECT runwick.<function>(...)` call: server work plus the network round trip plus waiting for a pooled
  connection. "Commit" is the separate COMMIT round trip, so it holds the WAL flush. The traces do not include `pg_stat_user_functions` or
  `pg_stat_statements`, so server work cannot be split from the round trip for bulk, claim or finish.
- Single add: total is `1 / insert rate`; client build is that total minus the three traced parts (D). The function time splits as follows (I): shares of
  self time from the Stage 3 single-add profile (`evidence/stage3/postgres/a3-attribution/functions.json`, 300 jobs, older build `dispatch_v4`, whose total
  of 4.7 ms per call matches today's 4.69 ms): job row inserts and core body 53 percent (about 2,480 µs), receipt insert 12 percent (560), gate 10 percent (455),
  decided trigger 9 percent (410), finalize 8 percent (360), wrapper, frame and helpers 9 percent (420). Planning time is inside these (the store forces a
  custom plan on every call).
- Claim and finish: one claim call per job at one worker slot (3,001 calls for 3,000 jobs); finish calls carry 3.3 jobs each (per call: 9,700 function plus
  2,070 commit). The claim and finish sum (12,400 per job) is larger than the 10,040 wall time per job, so the finish of one job overlaps the claim of the
  next on a second connection (I). Cleanup and presence calls add another 158 per job.
- Stage 4 (`stage4/postgres-p2-trace`, 16 slots, other build) found the same shape: about 7.5 ms server function time per claim call at 8.3 jobs per claim,
  so the cost per claim call is mostly fixed, not per job (I).

## SQLite

| Row | Total | Client build (D) | Writer queue wait (M) | BEGIN IMMEDIATE (M) | Statements (M) | Commit / fsync (M) |
|---|---:|---:|---:|---:|---:|---:|
| Single add (per call) | 5,250 (D) | 960 | 314 | 38 | 842 | 3,090 |
| One job of a bulk add (per job) | 369 (D) | 83 | 11 | 0.6 | 185 | 90 |
| Claim (1 job per call) | 3,740 (M) | not separable | 662 | 34 | 1,129 | 1,911 |
| Finish (5.8 jobs per call, shown per job) | 908 (M) | not separable | 260 | 6 | 261 | 381 |

Per statement, per job (M, from `--sqlite-profile-statements`; this is SQLite step time only, the "Statements" column above also counts parameter binding):

| Statement | Single add | Bulk job | Claim and finish together |
|---|---:|---:|---:|
| COMMIT | 2,904 | 60.4 | 2,134 |
| INSERT runwick_jobs / UPDATE runwick_jobs | 106 | 20.5 | 122 |
| INSERT runwick_queue_events | 45 | 9.5 | 81 |
| INSERT runwick_storage_commands (receipt) | 43 | 1.5 | 98 |
| INSERT runwick_job_payloads | 39 | 9.1 | (SELECT payload 36) |
| store metadata check (SELECT) | 36 | 0.6 | 36 |
| INSERT runwick_job_generations | 34 | 6.8 | (UPDATE generations, below 30) |
| BEGIN IMMEDIATE | 26 | 0.5 | 20 |
| receipt lookup, queue controls count, receipt UPDATE, receipt count | 24 / 24 / 18 / 12 | 0.6 / 0.3 / 0.6 / 0.3 | 27 / n.a. / 30 / n.a. |
| INSERT runwick_job_attempts, candidate SELECT | n.a. | n.a. | 50 / 43 |

- Single add: client build is the total minus queue, BEGIN, statements, commit and lane (D). Step time of all statements except COMMIT is about 420 µs, while the
  traced "statements" phase is 842: the other roughly 420 is parameter binding and C# row work inside the writer step (I; the profile switch may add a little).
  Same gap in bulk: 185 per job traced against about 50 SQLite step time (I).
- Claim and finish use one writer, so they add up serially: 3,740 + 908 = 4,650 of 4,930 wall per job; the last 280 is handler and loop (D).
- COMMIT here is 2.9 ms on the busy host; it is the floor write (WAL fsync).

## Redis

| Row | Total (D) | Client + network + AOF fsync wait, outside the script (D) | Script total, server side (M) | of which Redis commands (M) | of which Lua itself (D) | Commands issued |
|---|---:|---:|---:|---:|---:|---:|
| Single add (per call) | 4,260 | 3,580 | 681 | 159 | 522 | 21 |
| One job of a bulk add (per job) | 261 | 155 | 106 | 25 | 80 | 4.2 |
| Claim + finish (per job, both) | 10,230 | 8,620 | 1,608 | 347 | 1,261 | 36 |

- "Script total" is `usec` of EVALSHA in `INFO commandstats`; that time includes the commands the script ran. The commands row is the sum of their own `usec`;
  Lua itself is the difference (D). There is no per-phase timing inside the Lua script in this evidence; the Lua share is only this difference.
- Claim and finish are not separable on the server side: the commandstats for the drain are one pool. Per job the script runs 2.02 times (one reserve, one finish, 0.02 housekeeping).
  Splitting the 1,608 evenly is an assumption (I). Client side: from handler start the clock to confirmed finish is 4,760 and reserve to confirmed
  finish 5,140, so the claim call is about 5,100 of the 10,230 wall per job (D), the finish about 4,800 (the finish is measured as one round trip, with its AOF fsync).
- Outside the script: time not on the Redis server clock, which is client build, network round trip and the AOF fsync wait (`appendfsync always`). The evidence
  has no INFO persistence counters, so the fsync wait cannot be split from the client (I). The PostgreSQL and SQLite single-add client build (640 and 960)
  suggests roughly 0.6 to 1 ms of the 3,580 is client; the rest is the fsync wait and round trip.
- Drain figures subtract the seed (3,000 jobs, 30 bulk calls) using the bulk run's per-job counts (I).

### Redis commands per job (top 8 by count; µs is the command's own server time per job)

| Single add | Count | µs | Bulk job | Count | µs | Claim + finish | Count | µs |
|---|---:|---:|---|---:|---:|---|---:|---:|
| ZADD | 7.00 | 66.1 | HSET | 1.04 | 9.0 | HSET | 9.02 | 82.0 |
| HSET | 5.00 | 50.7 | HMGET | 1.01 | 4.2 | ZADD | 8.00 | 98.0 |
| HMGET | 2.00 | 19.1 | SET | 1.00 | 1.4 | ZREM | 5.00 | 29.9 |
| HEXISTS | 2.00 | 6.4 | EXISTS | 1.00 | 1.1 | ZRANGE | 2.06 | 19.5 |
| TIME | 1.00 | 4.0 | ZADD | 0.07 | 9.1 | HGETALL | 2.02 | 47.9 |
| HGET | 1.00 | 2.4 | HEXISTS | 0.02 | 0.1 | HGET | 2.02 | 6.1 |
| SET | 1.00 | 4.8 | TIME | 0.01 | 0.1 | TIME | 2.02 | 9.2 |
| EXISTS | 1.00 | 1.9 | HGET | 0.01 | 0.0 | HMGET | 2.01 | 32.4 |

Further: single add also does 1 PUBLISH (2.4 µs). Claim and finish also do 2 HEXISTS, 1 GET and 1 HDEL (11.6 µs). A bulk add makes only about 4 commands per job because the
index writes are batched per call (1,402 ZADDs for 20,000 jobs); a single add makes 21.

## The three biggest parts per store that are not the floor write

**PostgreSQL**
1. Fixed work wrapped around the row writes in every call. Single add: receipt insert, gate, decided trigger, finalize and wrapper are about 2.2 ms of the 4.7 ms function time (47 percent; I, Stage 3 shares), and Stage 4 measured about 0.4 ms per job of re-planning for the two receipt checks.
2. Per-call cost of claim and finish at small batches. One claim per job costs 8.8 ms (7.0 function, 1.7 commit), 1.3 times a single add that writes a whole job; finish adds 3.6 ms per job.
3. Client time outside the database calls: 640 per single add (10 percent of wall) and 144 per bulk job (32 percent of the 450).

**SQLite**
1. Receipt and bookkeeping statements around the job rows: storage-command insert, lookup, update and count, metadata check, controls count and event insert are about 200 of the roughly 420 µs of step time in a single add (48 percent).
2. Binding and C# row work inside the writer step: about half of the traced statements time in a single add (842 against about 420 SQLite step time) and about 135 of 185 µs per bulk job (I).
3. Client build outside the writer: 960 per single add (18 percent of wall), 83 per bulk job. (Writer queue wait is next: 662 per claim, 18 percent of a claim.)

**Redis**
1. Lua work itself, not the commands: 77 percent of script time (522 of 681 per add, 80 of 106 per bulk job, 1,261 of 1,608 per claim and finish).
2. Number of commands for one-at-a-time calls: 21 per single add and 36 per claim and finish, against 4 per bulk job; the ZADD and HSET index and field writes are 7 and 5 per add, and 8 and 9 per claim and finish.
3. Time outside the script, which is the round trip, client build and the AOF fsync wait: 3,580 per single add and 155 per bulk job. Only the fsync part is the floor; its share is not measured (I).

## Files

- `budgets.py`: reads the evidence and recomputes every figure here (`python3 -I budgets.py`).
- Caveats: single A/A pair per test; busy host; PostgreSQL server-side split and Redis in-script phases are not in the evidence, so those parts are D or I as marked.
