# Why seven other queues are faster on one worker, and what we changed

Date: 2026-12-04. Branch: `claude/queue-speed` (not pushed). Baseline: `main` at 6ede041 (v0.2.0).

## Short answer

The other libraries are not faster because of their language. They are faster because each one does much less work per job, and most of them give something up to do so (no replay protection, no exactly-once finish, results confirmed late, or jobs that can be lost on a crash).

Runwick was slow for two different reasons:

1. **Avoidable waste.** Work that bought nothing: PostgreSQL re-planning every statement on every call, and in one place using the wrong index; Redis running about a thousand lines of script setup for every add; SQLite recompiling every statement every time. This is what this branch fixes.
2. **Work that buys a guarantee.** Four rows and three foreign-key checks per job on PostgreSQL, a receipt for every command, two commits per job in the worker. Removing these is possible but each one is a product decision. They are listed at the end for you to decide.

**Measured on this branch against `main`, same host, same hour (median of 3–4 paired rounds):** PostgreSQL bulk add about 2.6 times as fast, PostgreSQL backlog with 16 workers 1.4 times, single adds 1.2 to 1.4 times; Redis adds 1.2 times; SQLite adds about 1.35 times. PostgreSQL's own CPU per job fell by 70% on bulk add and by 56% on the 16-worker backlog. The rates moved less than the CPU because on this host most of the remaining time is waiting for the disk at each commit.

This closes part of the gap, not all of it. River's bulk add is still an order of magnitude ahead, and that part of the gap is in reason 2.

## What makes each of the seven fast

| Library | Store | How it adds a job | How one worker takes and finishes jobs | What it gives up |
|---|---|---|---|---|
| River (Go) | PostgreSQL | One row, seven index entries. Bulk add is one statement for all rows (or `COPY`). | Takes a batch with one `UPDATE … SKIP LOCKED … RETURNING`. Finishes are collected in memory and written together every 50–250 ms. | A finished job is not recorded as finished for up to 250 ms; a crash in that window runs it again. No replay protection for the add call. |
| Wolverine (.NET) | PostgreSQL | One statement, auto-commit. | Takes up to 20 per poll; finish updates are joined, up to 100 per statement. In "buffered" mode the row is deleted when taken. | In buffered mode a crash loses the jobs in memory. No per-command receipts. |
| Wolverine (.NET) | SQLite | Same as above, default SQLite settings. | Same as above. | Same as above. |
| Laravel for Rust | PostgreSQL | Plain insert; bulk is multi-row inserts of 500. | Three round trips to take one job; one `DELETE` to finish it. | Nothing kept after a finish (no history), no replay protection. |
| BullMQ (Node) | Redis | One script, nine Redis commands. Bulk adds are pipelined. | The finish call returns the next job, so a job costs one round trip. | No receipts. A stalled job is found only after 30–60 s. |
| Laravel Horizon (PHP) | Redis | One `RPUSH`. | Three scripts per take plus two to five bookkeeping calls. | No replay protection; a lost reply can add the job twice. |
| Goravel (Go) | Redis | One `RPUSH`. | Take is not atomic; polls once a second when idle. | A crash between take and run loses the job. |

Three ideas come up again and again:

- **One statement, one commit, for many jobs.** River's bulk add and batch take; Wolverine's joined finish updates.
- **Finish and take in one round trip.** BullMQ.
- **Compile once, run many times.** All of them send statements or scripts the server has already prepared.

Runwick already had the first idea in its bulk add and batched claim, and the second on Redis only. It was missing the third on all three stores.

## Where Runwick's time went

### PostgreSQL

- **Planning.** Every connection ran with `plan_cache_mode = force_custom_plan`, so every statement inside every server function was planned again on every call. Planning was 39% of the store's CPU in a drain and, through the foreign-key checks, 43% in a bulk add.
- **A wrong index, also in the released build.** Statements with no parameters are cached even under that setting. The payload check trigger has one. If it is first planned while the `jobs` table is empty and has never been analyzed, PostgreSQL believes any index is as good as the primary key and picks `jobs_name_list`. From then on that connection reads every job of the application for each job it checks. Without statistics the planner keeps the wrong index until the table has about 7,500 rows.
- **Name checks.** Each name value (queue, job name, application) was checked with a regular expression that cost 7.3 µs. That was 12% of a bulk add.
- **Two commits per job in the worker.** One for the finish, one for the next claim. With one worker each commit waits for the disk, so one worker cannot go faster than half the disk's commit rate.

### Redis

A single add is one script call of about 885 µs. The 22 Redis commands inside it take only about 160 µs. The rest is Lua: 185 µs just to load the generic script (about 1,900 lines run top to bottom on every call), 88 µs to read the request, 171 µs to decide, and so on. The worker's own calls already had a short "lean" script; adds did not.

### SQLite

Every statement created a new command object, so SQLite compiled the SQL text again on every call. A second add of the same shape compiled as many statements as the first.

## What changed on this branch

### PostgreSQL

1. **Plan guard (migration 0031).** Server functions now reuse cached plans. A small guard, called at the start of each store call, protects against the stale-plan problem: at most every 50 ms per connection it looks at the size of 15 tables; when one crosses 64 kB, 256 kB or 1 MB it throws cached plans away, and at the first two steps it also runs `ANALYZE` on that table if its statistics are stale. A role that may not analyze gets one warning and the store falls back to autovacuum. The common call costs 8–12 µs.
   - A test (PLAN-01) counts rows read per job from a cold start: 32 now, about 3,700 before the analyze step was added.
2. **Cheaper name checks.** Length test first, then a simpler pattern: 0.27 µs instead of 7.3 µs per value.
3. **Finish and claim in one transaction (migration 0032).** The worker's finishes and its next claim share one commit. It serves jobs that have no uniqueness key, no concurrency scope and no rate limit; for any other job the server declines before writing anything and the worker goes back to separate calls. The limit is there because doing both halves in one transaction for scoped or keyed jobs can deadlock two workers (the reasoning is in spec 04 §5.4). It is off by default, and it needs buffered finish turned off, because buffered finish hands the slot back before the finish is written.

### Redis

4. **Lean adds.** Plain `Dispatch` and `DispatchMany` now run a 118-line script. Anything unusual (uniqueness keys, scopes, rate limits, an unknown queue, an ID collision, duplicates, more than 100 jobs in one call) falls back to the generic script. A test (LS-04) runs the same adds through both paths and compares every key Redis holds afterwards; another (LS-05) injects failures at each step.
5. **Cheaper request reading** in every lean script: ten fields in one `HMGET`, and no capability parsing when none is required.

### SQLite

6. **Statement cache.** Each connection keeps its compiled statements. A test asserts that a second add, a second bulk add of 100 and a second claim-and-finish compile nothing.

## Measured results

Host: the development machine, PostgreSQL 18 and Redis 8.2 in Docker with every write waiting for the disk (`fsync` on; `appendfsync always`). Before = `main` at 6ede041, after = this branch at 0e6ed0b. One benchmark at a time, the two builds alternating inside each round. PostgreSQL 4 rounds, Redis and SQLite 3. Every run ended with the right job counts; none failed.

**Read these as direction and rough size.** Another project was running its own benchmarks on the host, so the load was 2 to 4 before every round and reached 6 to 8 inside some. Single rounds vary a lot (PostgreSQL bulk add before the change: 700 to 1,950 jobs per second). The CPU-per-job columns are steadier than the rates. The published speed tables should be re-measured on a quiet host before they are changed.

Jobs per second, median, and the median of the per-round ratios:

| Store | Test | Before | After | After ÷ before | Store CPU per job, before → after |
|---|---|---:|---:|---:|---|
| PostgreSQL | Bulk add (100 per call), 1 caller | 1,399 | 3,296 | 2.59 | 0.69 → 0.21 ms |
| PostgreSQL | Single add, 1 caller | 110 | 126 | 1.20 | 6.6 → 4.9 ms |
| PostgreSQL | Single add, 16 callers | 678 | 928 | 1.37 | 6.6 → 3.7 ms |
| PostgreSQL | Backlog, 16 workers | 481 | 687 | 1.38 | 4.3 → 1.9 ms |
| PostgreSQL | Backlog, 1 worker | 78 | 98 | 1.38 | 14.2 → 9.6 ms |
| Redis | Bulk add, 1 caller | 3,186 | 3,840 | 1.20 | 0.20 → 0.15 ms |
| Redis | Single add, 1 caller | 156 | 213 | 1.19 | 2.3 → 1.6 ms |
| Redis | Backlog, 16 workers | 670 | 615 | 0.96 | 1.06 → 1.06 ms |
| Redis | Backlog, 1 worker | 81 | 95 | 1.18 | 4.0 → 3.5 ms |
| SQLite | Bulk add, 1 caller | 2,196 | 3,233 | 1.35 | client 0.59 → 0.42 ms |
| SQLite | Single add, 1 caller | 191 | 259 | 1.36 | client 5.3 → 4.1 ms |
| SQLite | Backlog, 16 workers | 591 | 678 | 1.11 | client 3.1 → 2.7 ms |
| SQLite | Backlog, 1 worker | 130 | 144 | 1.10 | client 10.7 → 9.5 ms |

What the table says:

- **PostgreSQL gained the most, and most of it is real CPU removed.** The single-caller tests are held back by the disk: one caller, one commit at a time, about 8 ms per add on this host. That is why a single add moved only 1.2 times while its CPU fell by a quarter.
- **Redis adds are 1.2 times as fast; the backlog did not change.** The Redis backlog tests show no change in CPU either, so 0.96 is noise, not a loss. The worker calls already used lean scripts; only adds were changed.
- **SQLite gained more on adds (about 1.35 times) than on the backlog (about 1.1 times).** The backlog gain is within the noise of this host.

### Finish and claim in one transaction (PostgreSQL)

| Worker setting (after build) | Backlog, 16 workers | Backlog, 1 worker |
|---|---:|---:|
| Default (buffered finish on) | 687 | 98 |
| Buffered finish off, separate calls | 602 | 64 |
| Buffered finish off, combined call | 499 | 84 |

- With one worker the combined call was used for about 2,950 of 3,000 jobs and was 1.3 times as fast as separate calls without buffered finish (84 against 64).
- **It does not beat the default.** Buffered finish already overlaps the finish with the next job and reached 98.
- With 16 workers the combined call was used for only 60 to 190 of 20,000 jobs (the conditions for it rarely hold when many slots finish at once), and that arm was the slowest. Its four rounds ranged from 444 to 713, so the size of the loss is not established, only that there is no gain.
- So: the combined call is worth using only for someone who turns buffered finish off to get the stricter guarantee (no job runs again because a finish was still in memory at a crash) and runs few slots. It stays off by default.

## What is left, and needs your decision

These are the structural differences from the fastest competitors. Each buys speed by changing a guarantee or the schema, so none was done here.

| Step | What it would save | What it costs |
|---|---|---|
| Drop the foreign keys between the job tables | Three checks per job on add; the largest remaining part of a bulk add | The database no longer stops an orphan row; the server functions are the only writers, so the risk is a bug of ours, not a user error |
| Fewer rows per job (fold payload and first generation into the job row) | Two of four rows and about five index entries per add | A schema change and a larger job row for every later update |
| Larger bulk chunks | Fewer round trips per bulk add | Longer transactions, more memory per call |
| Commit in the same round trip as the call | One network round trip per call | Lost-reply handling has to be re-proved |
| One receipt per finish batch instead of per job | One row per finish | A resend of one finish replays the batch's answer, not its own |
| Finish-and-claim for scoped and keyed jobs | One commit per job for every job, not only plain ones | A rewrite of finish and claim to take all locks in one order |
| Turn finish-and-claim on by default (PostgreSQL) | Nothing against today's default; see the results above | Buffered finish would have to be off. Recommendation: leave it off |
| Redis `UseFunctions` by default | No script load per call | Needs Redis 7+ everywhere and a deployment step |

## How to reproduce

The raw lines, the driver scripts and the summary script are in [evidence/queue-speed-2026-12-04](evidence/queue-speed-2026-12-04/). Each line of the logs is one run: `ab.sh` starts the bench (`tests/Runwick.Workloads`, `bench --store … --mode …`) for one build and prints the rate, the store container's CPU per job, the client's CPU per job, the host load and the outcome counts. Bench arguments: bulk `--n 20000 --workers 1 --calls 1`; single add `enqueue --n 2000 --workers 1 --calls 1` (16 callers: `--n 10000 --calls 16`); backlog `drain --n 20000 --workers 16 --calls 8`; one worker `drain --n 3000 --workers 1 --calls 8`. The combined arm adds `--combined-finish-claim --no-buffered-finish`.

Tests on the branch at 0e6ed0b: PostgreSQL 459 of 459, Contract 535 of 535, Redis 158 of 158, SQLite 86 of 86. The Core suite was not run for the last commit (nothing under `src/Runwick` changed in it).
