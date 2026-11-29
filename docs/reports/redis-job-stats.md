# Redis job stats: why they were slow, and the stored ended-job rows that fix them

2026-11-28. Branch `claude/redis-stats-pages`, based on `codex/stage4-drain` (1efe91d). Step 1 (commit 84ed8b7) made the walk cheaper and shorter per script. Step 2 stores a stats row per ended job. Step 3 (2026-11-29) removed everything kept for stores written before step 2, so there is one path. The numbers for all three are below.

## The problem

The dashboard's job charts call `GetJobStatsAsync`. On Redis it counts exactly, by reading every job in the chosen range. It walks three indexes: jobs created in the range, jobs that ended since the range start, and live jobs. Each step is one Lua script. Before this change a step covered 5,000 jobs, and the whole read had to finish within 5 seconds (`StatsBudget`). Past that it answers "query budget exceeded".

With 20,000 jobs, each step held Redis for 350 to 600 ms. Redis runs one command at a time, so nothing else ran meanwhile: no claims, no finishes, no health probe. One read took about 3.5 to 4 seconds. Two readers at once both went past 5 seconds and failed. In the Stage 4 two-worker check, the health probe also timed out ("Store unavailable for role producer").

## Where the time goes

These are Redis's own timings (slowlog) for one 5,000-job step on the 20,000-job store:

| Part of the step | Time |
|---|---:|
| Walking the index itself (`ZRANGE`) | about 5 ms |
| Reading each job's whole hash (`HGETALL`, about 30 fields) into a Lua table | about 125 ms |
| Reading only the 7 fields the created count needs (`HMGET`) instead | about 42 ms |
| Finding and decoding each job's attempts (start time, error codes) | about 55 ms more |
| Encoding the rows | about 20 ms |

So the cost is reading whole job hashes, about 70 to 80 µs per job. The index walk itself costs almost nothing. The created-in-range walk never used attempt data (start time, error codes, worker) unless the caller filtered by worker, but it still read and decoded the whole hash. The ended walk does need attempt data for every job, to get its duration and error codes.

## Step 1: a cheaper created walk and shorter scripts

Step 2 later removed the 7-field read below, because the created walk no longer runs without a worker filter. The 1,000-job steps stay.

1. **Created walk reads 7 fields, not the whole hash.** When the walk has no worker filter and no error range (the created walk), it reads only queue, name, state, created, terminal and eligible times and execution count with `HMGET`. This is about 2.4 times cheaper per job in practice.
2. **1,000 jobs per script instead of 5,000.** Each script now holds Redis for about 30 ms (created) or 80 ms (ended) instead of 350 to 600 ms. Other commands run between steps. The total amount of work is the same, with about 5 times more round trips, which cost little next to the per-job work.

The results are the same: the same rows reach the same grouping code (`JobStatsCells.From`). The created rows leave out the start time, which that walk never used. The other five-thousand-entry limits (`BUDGET`) of the other management reads are unchanged.

Tests: JST-01 to JST-06 pass on Redis. JST-06 (5,300 jobs dispatched 100 per call, so many share a millisecond) now crosses five step boundaries with tied scores instead of one.

## Before and after

How it was measured: `bench --mode drain` seeded a throwaway Redis 8.2 (`appendfsync everysec`) with N finished jobs. Then `bench --mode report --stats-probe n` (new on this branch) timed 12-hour, 60-slice, grouped reads: n by one reader, then n each by two readers at once. Meanwhile it ran a `PING` every 20 ms on its own connection, to see how long Redis stayed blocked. The before and after binaries alternated on the same store. The host is shared, with 8 cores. The 20,000-job runs had a load of 3 to 5. The first 20,000-job round ran at a load of 11 to 24 and showed the same direction.

**20,000 jobs (3 alternating rounds, 3 reads per reader per round):**

| | Before | After |
|---|---:|---:|
| One reader, read time (median of the round medians) | 3.7 s | 2.9 s |
| Two readers at once, reads that succeeded | 0 of 18 | 16 of 18 |
| Two readers at once, read time | (all failed) | 4.7 to 5.2 s |
| Longest `PING` wait, one reader | 420 to 600 ms | 90 to 385 ms |
| Longest `PING` wait, two readers | 730 to 790 ms | 160 to 295 ms |
| Longest single script | 425 to 570 ms | 160 to 380 ms |

**100,000 jobs (2 alternating rounds, 2 reads per reader):**

| | Before | After |
|---|---:|---:|
| One reader | all failed (past 5 s) | all failed (past 5 s) |
| Two readers | all failed | all failed |
| Longest `PING` wait | 500 to 920 ms | 67 to 165 ms |

So the change fixes the blocking that broke the health probe and workers. At 20,000 jobs, two dashboards now get an answer, just inside the limit. At 100,000 jobs a 12-hour chart still cannot be read in 5 seconds, because the ended walk alone takes about 80 µs × 100,000 = 8 seconds.

## Step 2: a stored stats row per ended job (chosen: option A)

You chose option A, the compact ended index. It is built like this:

- **When a job ends** (succeeded, failed or cancelled), the same script writes one short JSON row into the job's hash, field `es`. The row holds the end time, id, queue, name, state, creation time, execution count, the current generation's first start, and every attempt error code with its finish time. One function in a new shared file, `src/Runwick.Redis/Lua/ended.lua`, builds it, and both the generic path (`U.set_state`) and the lean finish (`L.finish_write`) call it. So the two paths still write exactly the same after-image. A field in the job hash, not a separate index, means retention needs no change: deleting the job deletes the row.
- **The read** walks `idx:terminal` from the range start and returns each job's stored row as it is (new sub-command `escan`), with no attempt decoding. If the row is missing (the job ended before this version) or stale (it does not start with the job's current end time, which happens if an older binary ended the job again), the read rebuilds it from the hash with the same function.
- **No separate created walk.** A job created in the range that has ended must have ended at or after the range start, so it is in the ended walk. A job that has not ended is in the live walks. So "created in range" now comes from those two sets, and a job seen in both counts once. The read takes the live walks first, then the ended walk. The old created walk now runs only when the chart is filtered by worker, together with the old per-job ended walk.
- **Clock steps.** `created` and the end time both come from Redis's clock, which can step back. `idx:terminal` is now scored by the later of the end time and the creation time. So a job whose end time came out earlier than its creation is still found by every range that holds its creation. The ended counts still filter on the real end time.
- **.NET side.** At 100,000 jobs, the time on the .NET side had become the larger share. It came from rebuilding an error list on every parsed row and reading `JsonObject` fields many times over. Each row is now read once into a small record (`StatsRow`), and the error codes are taken straight from the stored list.

Tests: JST-01 to JST-06 pass on Redis, and the new JST-07 checks that stored rows, stale rows and missing rows all give the same figures. These also pass: the whole Redis contract suite (183 pass; the 4 "failures" are "No data found", the theories for other stores when only Redis is selected), and 76 Redis store tests (lean against generic after-images, write-prefix interruption, compact receipts, Functions, upgrades). RC-03, which imitates the previous version by editing the script text, needed the shared file placed at the very top of the lean script. A direct check on 5,000 jobs ended by the lean path: the stored row and a fresh rebuild were byte for byte equal for all of them.

### Final numbers

The same method as above. The store was seeded by the new binary, and the before (1efe91d) and after binaries alternated on the same store. Host load was 3 to 5.

| 20,000 jobs, 12-hour read | Before | Step 1 only | Final |
|---|---:|---:|---:|
| One reader (median) | 3.5 to 4.0 s | 2.9 s | 0.6 s |
| Two readers at once, reads that succeeded | 0 of 12 | 16 of 18 | 12 of 12 |
| Two readers at once, read time | (all failed) | 4.7 to 5.2 s | 0.83 to 0.87 s |
| Longest `PING` wait | 420 to 780 ms | 90 to 385 ms | 12 to 37 ms |
| Longest single script | 420 to 480 ms | 160 to 380 ms | 24 to 27 ms |

| 100,000 jobs, 12-hour read | Before | Final |
|---|---:|---:|
| One reader (median) | all failed (past 5 s) | 1.8 to 2.3 s (first read 3.1 to 3.4 s) |
| Two readers at once | all failed | 3.1 to 3.8 s, 12 of 12 succeeded |
| Longest `PING` wait | 420 to 1,045 ms | 44 to 83 ms |
| Longest single script | 530 to 570 ms | 40 to 52 ms |

At 100,000 jobs, Redis spends about 1 second per read (100 steps of about 10 ms). The rest is .NET parsing and grouping.

### What it costs on the write side

Building the row costs about 18 to 20 µs of Redis time per finished job on this host. I timed it directly in Redis by reading 5,000 job hashes with and without building the row, three times. That is about 3% of the 570 to 780 µs of script time a job already takes in a drain. Drain throughput (20,000 jobs, `appendfsync everysec`, 4 alternating pairs) was too noisy to show a difference this small: before 940 to 1,540 jobs a second, after 865 to 1,365, with pairs from 16% faster to 29% slower while the host load moved between 3 and 14. Two speedups of the builder (a byte check before the field patterns, and reading the attempt numbers by pattern instead of decoding) made no measurable difference, so they are not in.

## Step 3: one path only (2026-11-29)

Runwick keeps no backwards compatibility, so the code kept for older stores is gone:

- **No rebuild in the read.** `escan` returns each ended job's stored row and never reads the whole job hash. Every path that ends a job writes the row (the generic `U.set_state` and the lean finish), and a job that leaves the ended states also leaves `idx:terminal`, so the read cannot meet a missing or stale row.
- **No separate walk for the worker filter.** The stored row now also lists the workers that ran an attempt, and each error code carries its worker: `"w":[...]`, `"ef":[[finish, code, worker], ...]`. A chart filtered by worker reads the same stored rows. `jscan` now serves only the four live states.
- **No `StatsIndex` backfill.** The walk that built `idx:terminal` and the `jobtypes` counts for stores written before 2026-11-10, its `meta.bf` cursor and the per-job check that read it are removed. A Redis store written before this change must be started fresh.
- **Old attempt layout.** The row builder no longer reads layout-1 attempt fields (`a:<id>:res`); no current script writes them.

The full run of the Redis test project caught one real problem. The new row builder sorted text with Lua's `<`, which follows the server's locale (REDIS-11). It now uses the frame's bytewise compare, passed in as an argument.

Tests (own throwaway Redis 8.2, AOF always):

| Suite | Result |
|---|---|
| Redis test project (all 148: crash REDIS-01 kill -9 ×14, soak ×3, HA gaps ×4, Sentinel ×8, Cluster ×15, faults ×10, lean, Functions, receipts, upgrades and the rest) | 147 pass, 1 fail. The failure is `Admission_changes_during_renewal_load_stay_bounded`, a timing check that wanted more than 10 lease renewals while 20 admission changes ran, at host load 15. It passed in the first full run and in 3 reruns on its own. |
| Redis prototype tests (REDIS-01 write-prefix crash cases) | 19 of 19 pass |
| Contract suite, Redis only | 182 pass, 5 skipped, and 4 "No data found" (theories for other stores when only Redis is selected), no real failures |
| Job stats JST-01 to JST-07 | all pass (JST-05, the backfill test, is removed; JST-07 now checks the stored row, its workers and the worker-filtered error codes) |

Per-finished-job cost, measured again with the workers added: one script reads 5,000 job hashes left by a 5,000-job drain, with and without building the row, 4 alternating rounds. It took 99 to 117 ms without the row and 163 to 211 ms with it, which is **13 to 22 µs per finished job**. All 5,000 stored rows were byte for byte equal to a fresh build. The host load was 14 to 20, so treat these as a range, not a quiet-host figure.

### Known limits

- The live walks (pending, retrying, reserved, running) still read each job's whole hash. A backlog of 100,000 waiting jobs would make a chart read slow again. That was true before as well.
- The walks are not one snapshot. A job retried by hand between the live and the ended walk can be missed from the created count of that one read. Before, the created count had its own walk, but the ended and live counts already had the same kind of gap.
- `U.attempts` and other scripts still read the layout-1 attempt fields. That is wider than the stats code and is left alone here.

## The options that were offered
An exact count that reads each job's hash cannot fit 5 seconds much past about 30,000 jobs in range. Faster Lua does not change that. Three options, smallest first:

**A. A compact "ended" index, written once when a job ends (recommended).** When a job reaches succeeded, failed or cancelled, the same script adds one short member to a sorted set scored by end time, for example `id|queue|name|state|created|executions|durationMs|errorCodes`. The ended walk then reads only that set, never the job hashes. I measured reading 5,000 such members in one script at 4 to 8 ms, against about 400 ms for the hash walk, about 70 times cheaper. The created walk stays on `HMGET` (about 30 µs a job, about 3 s at 100,000). It could get the same treatment, but a job's state changes after creation, so it is harder.
- Still exact. The contract (16 §2.4) and the Postgres and SQLite results stay as they are.
- Cost: every finish, cancel and expiry script writes one more sorted-set member (about 100 bytes a job). Retention must delete it with the job. Stores written before the change need a backfill walk (the existing `StatsIndex` walk is the model for that). The lean finish scripts must be changed too, and measured on the drain bench. This is a write-path change, so it is not small.
- Error codes need care: today they are counted per attempt, by when the attempt finished. Storing the job's codes in the member is exact only when every attempt finished after the range start. The member would need each code with its finish time.

**B. Per-minute counters kept on write.** Created, ended and error counts per minute, queue and name, with a fixed duration histogram. Reads become nearly free at any size. But the percentiles become approximate, which breaks "exact" in 16 §2.4 and would differ from Postgres. That is a contract change.

**C. Keep the exact walk, and make the limits honest.** Ship this branch as it is. Make the dashboard's default chart range shorter on Redis, or let it ask again with a shorter range when the budget runs out, and keep the page's note about large stores. This adds no write cost, but a 12-hour chart on a big Redis store keeps failing.

My recommendation: merge this branch now (it fixes the blocking, and two readers at 20,000 jobs). Then decide between A and C. Do A only if 12-hour charts on stores holding more than about 30,000 recent jobs matter.

## Not checked

- Reference-host or quiet-host numbers: all timings are from a shared 8-core host with other work running.
- Cluster and Sentinel topologies: the same scripts, not timed. The REDIS-22 lean/generic comparison and the Functions tests pass.
- Read timings after step 3: not re-run. The read path only lost code (no rebuild, worker-filtered reads use the stored rows), so the step 2 read numbers still describe it.
- Postgres and SQLite are unchanged.
