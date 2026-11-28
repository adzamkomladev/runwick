# Redis job stats: why they are slow, a small fix, and what a real fix needs

2026-11-28. Branch `claude/redis-stats-pages`, based on `codex/stage4-drain` (1efe91d).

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

## The change on this branch (small, same results)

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

## What a real fix needs (a decision for you)

An exact count that reads each job's hash cannot fit 5 seconds much past about 30,000 jobs in range. Faster Lua does not change that. Three options, smallest first:

**A. A compact "ended" index, written once when a job ends (recommended).** When a job reaches succeeded, failed or cancelled, the same script adds one short member to a sorted set scored by end time, for example `id|queue|name|state|created|executions|durationMs|errorCodes`. The ended walk then reads only that set, never the job hashes. I measured reading 5,000 such members in one script at 4 to 8 ms, against about 400 ms for the hash walk, about 70 times cheaper. The created walk stays on `HMGET` (about 30 µs a job, about 3 s at 100,000). It could get the same treatment, but a job's state changes after creation, so it is harder.
- Still exact. The contract (16 §2.4) and the Postgres and SQLite results stay as they are.
- Cost: every finish, cancel and expiry script writes one more sorted-set member (about 100 bytes a job). Retention must delete it with the job. Stores written before the change need a backfill walk (the existing `StatsIndex` walk is the model for that). The lean finish scripts must be changed too, and measured on the drain bench. This is a write-path change, so it is not small.
- Error codes need care: today they are counted per attempt, by when the attempt finished. Storing the job's codes in the member is exact only when every attempt finished after the range start. The member would need each code with its finish time.

**B. Per-minute counters kept on write.** Created, ended and error counts per minute, queue and name, with a fixed duration histogram. Reads become nearly free at any size. But the percentiles become approximate, which breaks "exact" in 16 §2.4 and would differ from Postgres. That is a contract change.

**C. Keep the exact walk, and make the limits honest.** Ship this branch as it is. Make the dashboard's default chart range shorter on Redis, or let it ask again with a shorter range when the budget runs out, and keep the page's note about large stores. This adds no write cost, but a 12-hour chart on a big Redis store keeps failing.

My recommendation: merge this branch now (it fixes the blocking, and two readers at 20,000 jobs). Then decide between A and C. Do A only if 12-hour charts on stores holding more than about 30,000 recent jobs matter.

## Not checked

- Reference-host or quiet-host numbers: all timings are from a shared host with other work running.
- Cluster and Sentinel topologies: same scripts, not timed.
- The cost on the .NET side (parsing rows, about 1 s of the 2.9 s read at 20,000 jobs) was not profiled.
