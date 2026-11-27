# Stage 3 implementation plan: make job acceptance cheaper

27 November 2026 · implements [Stage 3 of the throughput plan](queue-throughput-engineering-plan.md#stage-3--improve-job-acceptance) · starts from main `2a5e1ee` · uses the [Stage 2 results](../reports/queue-stage2-overview.md)

## What Stage 2 told us, and what that means here

Stage 2 found that, on every store, most of the time for an add is spent in **the store call**, not in Runwick's .NET preparation code:

| Store | Where an add spends its time (Stage 2) | So Stage 3 works on |
|---|---|---|
| Redis | the add script: 21 commands, 0.5–0.7 ms of Redis's single thread per add | a shorter script for plain fresh adds, then the same for batches |
| PostgreSQL | `dispatch_v4`: 4.2 of 11 ms per single add, ~4 KB WAL per add; bulk validation plan scans unrelated rows on a cold table | bulk validation first, then the existing grouping setting, then the function body |
| SQLite | the single-writer transaction: 1.27 of 1.64 ms single, 0.32 ms per bulk job | reuse SQL statements instead of rebuilding them on every call |

**Left out on purpose:** shared preparation work (serialization, fingerprints). It is 0.3–3.4% of a single add, so even removing it completely would gain very little. The exception is Redis and SQLite bulk, where it is 12–13%. We look at that again only if the store work shrinks enough for it to matter.

## Who does what

| Role | Model | Used for |
|---|---|---|
| Write code | **GPT Sol 6.2 medium** | new SQL/Lua/C# paths, anything that changes stored data or replay rules |
| Write code, small | **GPT Sol 6.2 light** | benchmark switches, harness flags, summary scripts, doc/report edits |
| Run tests, short | **Terra 6.1 light** | build + unit tests for one project, a single smoke benchmark (< 10 min) |
| Run tests, normal | **Terra 6.1 medium** | full store test suite, crash/replay suites, 5-round A/B screens (30–90 min) |
| Run tests, long | **Terra 6.1 high** | long runs during the day (200k fixture, caller sweeps), reading result failures it has to diagnose |
| Run tests, overnight | **DeepSeek V4.1 on opencode** | every overnight run: 7-pair runs, disk-backed checks, the Step 4 confirmation runs |
| Review and merge | Opus (this session) | reads diffs at each gate, merges, never runs suites |

Rules for every handoff (same as before): one short `context.md` per task in the worktree (goal, files, commands, what to report back), and the prompt says "read context.md, do X, report Y". Coders do not wait for test runs; they hand off to a Terra runner and stop. Runners report numbers and failures only; they do not change product code.

## Ground rules for every change

1. **Behind a switch first.** Each new fast path sits behind an internal option (default off) so one binary can run both arms of the A/B. The switch is removed or made the default only after its gate passes.
2. **Ineligible means the old path, before any write.** If a request does not fit a fast path, it goes through the existing code unchanged. No partial writes.
3. **Same results.** Same receipts, same replay answer after a lost reply, same events, same indexes. Each change ships with tests that compare the old and new paths on the same inputs.
4. **How we measure.** Memory-backed storage (`--store-tmpfs`), 80% idle gate, arms alternated, 5 rounds for a screen. A candidate that passes the screen gets 7 matched pairs plus one disk-backed run before we call it done. Accepted job IDs and receipts are counted and reconciled in every run.
5. **Report per workload.** Single add at 1 and 16 callers, and bulk add at 100 items, reported separately. A change that wins one and loses another is reported as exactly that.

## Step 0 — Harness for A/B (all stores)

- **Code (Sol light):** add a `--fast-path <name>` flag to `tests/Runwick.Workloads` (`Stage2Mode.cs` dispatch/concurrent parts) and to `eng/bench-compare/stage2.py`, so a run can switch an internal option on and off. Add a `stage3-ab-summary.py` that prints ratio, range and reconciled counts per arm. Reuse the existing summary scripts; do not write a new driver.
- **Test (Terra light):** build, then one smoke run per store with the flag off to check numbers match Stage 2 within noise.
- **Done when:** one command gives an A/B table for any store and workload.

The three store tracks below do not depend on each other. Run them in **three separate worktrees** at the same time; only Step 0 must land first.

## Track A — PostgreSQL

### A1. Bulk validation on a cold table (do first: largest known win, smallest change)

Stage 1 showed one bulk add on a freshly seeded database doing ~1.42M buffer hits per 10k jobs, against ~30k after `ANALYZE`, at 2–3× the speed. The cause is the statement trigger from migration `0028` joining new payloads to jobs.

- **Code (Sol medium):** in a throwaway schema, build three arms: unchanged, analyzed, and a composite foreign key (restore the profile unique key + FK, drop the two replacement checks, keep the other 0028 index changes). If the composite FK wins, write it as a new migration. If neither is good enough, stop and report; do not prototype the "profile row per job" redesign without a decision.
- **Test (Terra medium):** 0, 1k and 200k retained jobs; batches of 1/100/1,000; record buffer hits per accepted job, WAL per job, bulk rate and drain p99. Also run the integrity tests (missing parent, profile mismatch, rollback). **Terra high** for the 200k retained fixture (long).
- **Gate:** at batch 100, ≤10 buffer hits per accepted job cold and warm; ≥20% faster cold bulk; warm bulk and drain no more than 10% worse.

### A2. Single adds: try the grouping setting that already exists (no new code)

CI formed zero groups because the slot count equalled the number of callers.

- **Code:** none. Sol light only if a missing counter needs to be added to the report.
- **Test (Terra medium):** 16 callers × 4/8/16 producer slots, grouping on/off (`--producer-calls`, `--no-pg-group`), then 1 and 32 callers, 1 KiB and 64 KiB. Report group size, fallbacks, refusals, p95/p99 and every failed add in the totals.
- **Gate:** if a setting gives ≥1.3× at 16 callers without worse p99 for a lone caller, propose it as the new default (a one-line change, Sol light).

### A3. Trim `dispatch_v4` for a plain fresh add

- **Code (Sol medium):** first a short read-only step: list every statement in `dispatch_v4` with its share of the 4.2 ms and WAL (use the Stage 2 per-function timings plus `EXPLAIN (ANALYZE, BUFFERS)`). Then one narrow function for "fresh, no key, no scope, no schedule, ready now", which falls back to `dispatch_v4` for anything else.
- **Test (Terra medium):** full PostgreSQL store suite + replay/lost-reply tests; 5-round A/B at 1 and 16 callers.
- **Gate:** ≥1.25× single add at 1 caller, WAL per add down, no suite failures.

## Track B — SQLite

### B1. Bulk: reuse prepared statements (do first)

`InsertRows` builds new SQL, parameter names and parameter objects for every statement; a 100-job insert binds 1,300 named parameters.

- **Code (Sol medium):** prepare fixed shapes (8/16/32 rows) once per writer connection and reuse them across chunks; bind by position; handle the tail with the smaller shapes. Keep one outer commit, item order, rollback and the host parameter limit. Files: `src/Runwick.Sqlite/Store/SqliteStore.Dispatch.cs`.
- **Test (Terra medium):** SQLite store suite; A/B at 1/10/32/100 items, 1 and 16 callers, key conflict on the last item and on a chunk boundary, 1 KiB/64 KiB/mixed payloads.
- **Gate:** ≥1.2× bulk at 100 items, single adds no worse.

### B2. Single adds: statement reuse and one receipt insert

- **Code (Sol medium):** reuse prepared commands for stable single-add shapes and write one receipt row for a new plain add, keeping the existing replay check and deadline checks under `BEGIN IMMEDIATE`. Only if 16 callers still spend most time on repeated setup: group already-admitted plain adds under one writer lock (separate sub-step, separate gate).
- **Test (Terra medium):** suite + replay/conflict/expiry mixed with fresh adds, one failing member, whole-commit failure. **Terra high** for the 1/2/8/16/32-caller sweep with lease renewals running alongside.
- **Gate:** ≥1.2× at 1 caller or 16 callers, the other no worse; renewal p99 no worse.

## Track C — Redis

### C1. Shorter script for a plain fresh single add

The add script runs 21 commands per add. At 16 callers, Redis's one thread is the limit.

- **Code (Sol medium), two parts, measured apart:**
  1. replace the per-item nested `JsonObject` build in `DispatchCallAsync` with a direct writer that produces the same bytes;
  2. a narrow script for "fresh, layout 2, ready, no keys/scopes/rates/schedule/actor" that computes every write up front and falls back to the generic script before any write when the shape does not fit. A lost reply must replay the same result.
  Files: `src/Runwick.Redis/Store/RedisStore.Ownership.cs`, `src/Runwick.Redis/Lua/ops/dispatch.lua`, `jobs.lua`, `prelude.lua`.
- **Test (Terra medium):** Redis store suite, replay and crash tests; A/B at 1 and 16 callers, with Redis command count and Redis CPU per add. The disk-backed `appendfsync always` check at the end runs overnight on **DeepSeek V4.1 (opencode)**.
- **Gate:** Redis commands per add and Redis CPU per add clearly down; ≥1.3× at 16 callers.

### C2. Same idea for a batch of plain adds (`DispatchMany`)

Start only after C1 passes, reusing its script pieces.

- **Code (Sol medium):** one queue check per distinct queue, one bounded `EXISTS` for the new IDs, one type-count write per type; anything mixed, duplicated or over the limits goes to the existing path before any write. Keep the 100-item cap.
- **Test (Terra medium):** suite + A/B at 8/32/64/100 items; count extra recover round trips and renew p99 with bulk traffic running.
- **Gate:** ≥1.3× bulk at 100 items, renew p99 no worse.

## Step 4 — Close Stage 3

- **Test (DeepSeek V4.1 on opencode):** for every change that passed its screen, 7 matched pairs on memory-backed storage and one disk-backed run, overnight, one store at a time.
- **Code (Sol light):** per-store Stage 3 reports in `docs/reports/` (same layout as the Stage 2 reports), a status line in the engineering plan, and the docs site pages per [the docs rule](../../docs/Runwick.Docs).
- **Opus:** review, flip the passing switches to default, merge.

**Exit:** each store has single (1 and 16 callers) and bulk A/B results with reconciled IDs and receipts, and a keep/drop decision written down for each change separately.

## Order at a glance

1. Step 0 (harness) — lands first.
2. In parallel, one worktree each: **A1 → A2 → A3**, **B1 → B2**, **C1 → C2**.
3. Step 4 overnight runs and reports.

A2 needs no new code, so it can run on Terra while Sol writes A1.
