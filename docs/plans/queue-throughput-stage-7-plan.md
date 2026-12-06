# Stage 7 plan: match the fastest queues with one caller and one worker

## Context

Runwick is far behind the fastest queue on every store when one caller adds jobs or one small worker pool takes them. The first round (merged to `main` as 9d69640, not pushed) removed the avoidable waste: PostgreSQL re-planning, the wrong index on a fresh store, Redis script setup for adds, SQLite recompiling. That gave about 2.6x on PostgreSQL bulk add and 1.2x to 1.4x elsewhere. The rest of the gap is in **what Runwick writes per job and per call**, and that needs schema and guarantee changes. You approved those changes; this plan carries them out, proves them safe, updates every document, and releases v0.3.0.

Numbers to beat (CI same-host run, `docs/reports/queue-stage6-qualification.md:62-75`, v0.2.0):

| Store | Test | Runwick v0.2.0 | Best competitor | Forecast after this stage (my estimate) |
|---|---|---:|---:|---|
| PostgreSQL | Single add, 1 caller | 343 | River 2,295 | 1,500–2,500 |
| PostgreSQL | Single add, 16 callers | 827 | River 8,707 | 4,000–9,000 |
| PostgreSQL | Bulk add | 1,251 | River 54,463 | 20,000–45,000 (parity is a stretch) |
| PostgreSQL | Backlog, 16 slots | 841 | River 8,655 | 4,000–9,000 |
| Redis | Single add, 1 caller | 1,036 | BullMQ 3,091 | 2,000–3,000 |
| Redis | Single add, 16 callers | 2,997 | BullMQ 15,591 | 6,000–12,000 |
| Redis | Bulk add | 6,448 | BullMQ 17,918 | 10,000–18,000 |
| Redis | Backlog, 16 slots | 2,654 | BullMQ 8,954 | 5,000–9,000 |
| SQLite | Single add, 1 caller | 622 | Wolverine 1,976 | 900–1,500 with full durability |
| SQLite | Backlog, 16 slots | 1,018 | Wolverine 1,527 | 1,300–2,000 |

The forecast column is an estimate, not a promise. One plain durable write on that host runs at 4,000–4,500 per second, so no single-caller add can exceed that.

## Decisions you made (these bind the plan)

- **PostgreSQL:** a new storage layout that needs a **fresh store**. No in-place migration from v0.2.0.
- **Allowed for PostgreSQL:** drop the foreign keys between job tables; fewer rows per job; one receipt per finish batch; COMMIT in the same round trip as the call.
- **Redis and SQLite:** first speed up inside today's layout. A new layout (fresh store) only if a gate proves the records are the cause; the numbers come to you before that work starts.
- **Worker defaults** (claim ahead, claims in flight, combined finish-and-claim on Redis) may change per store, only after the kill-and-recover qualification passes.
- **Opt-in weaker durability, never default:** SQLite `synchronous=NORMAL`; PostgreSQL async commit for adds.
- **Finish line:** match or beat the best competitor. Where the approved steps run out before that, the plan stops that track and tells you what further trade-off it would take.
- **End:** release v0.3.0 (push `main` and the tag) after the final gate.
- **Execution:** a new Opus 5.5 medium session runs this plan.

## Who does what

| Work | Model |
|---|---|
| Main agent: runs the plan, decides at gates, merges, writes specs/docs/reports | **Opus 5.5, medium** (new session) |
| Code and tests (writing) | **Opus 5.5, medium** subagents, one writer per set of files |
| Running tests, suites, benchmarks up to about 2 hours | **Sonnet 5.5, medium** |
| Small checks: one test re-run, status, docs regeneration, cleanup | **Haiku 5.5** |
| Runs of 2 hours or more (G-2, steady load with kills, soaks, safety sweeps) | **DeepSeek V4.1 Flash on opencode**: `/root/.opencode/bin/opencode run -m opencode-go/deepseek-v4.1-flash "read <context.md>, do X, report Y" < /dev/null`, in the background |
| Review at each gate | a fresh read-only Opus 5.5 low subagent that gets the diff, not the conclusion |

Fable is not used during execution.

## Rules for the whole stage

- One short `context.md` per handoff (goal, paths, commands, known flaky tests, what to report). Coders never run suites; runners never change product code.
- **Timing runs only on a quiet host:** nothing else heavy running, 1-minute load below 1.5 at the start, one bench at a time, 5 paired rounds, arms alternating. Correctness runs may overlap code work, never timing.
- **Keep rule:** a change stays only if it gains at least 10% on its own target test (median of paired ratios) and loses no more than 5% anywhere else, or if a later step needs it. Otherwise it is reverted and recorded.
- No backwards compatibility: replace in place, one path, no legacy switches.
- Dependencies MIT or Apache-2.0 only. No Claude co-author lines in commits.
- Docs follow behaviour: each merged step updates its spec section and docs page in the same merge (list below).
- **Pushing:** work branches `stage7/*` are pushed to `origin` so `bench.yml` can run on GitHub runners (the only place the competitor comparison exists). `main` and the tag are pushed only in Phase 5.
- Work in worktrees under `/root/work/Spindle/.claude/worktrees/`, branched from `main` (9d69640). Never in `/root/work/Spindle` itself.

## Phase 0: baseline and measuring tools (before any product change)

1. Commit this plan as `docs/plans/queue-throughput-stage-7-plan.md`.
2. **Fair-comparison audit** of the competitor harnesses in `eng/bench-compare/` (`river/`, `pgboss/`, `bullmq/`, `wolverine/`, `ci/run.py`): jobs per bulk call, whether each waits for the disk, worker fetch settings. Runwick's bench sends 100 jobs per bulk call by default (`tests/Runwick.Workloads/BenchMode.cs:147`) although PostgreSQL accepts 1,000 (`src/Runwick/Serialization/PayloadBounds.cs:19`). Fix any mismatch in either direction and write the table into the stage report.
3. **Measured-window CPU.** Today's store CPU per job includes migrations and start-up, which makes small tests look far more expensive than they are. Add window start/end timestamps to the bench JSON and have `eng/bench-compare/ab.sh` read the container's CPU for that window only.
4. **Cost budgets**, one table per store, in microseconds: single add, one job of a bulk add, claim, finish. Tools that already exist: `--trace` and `PhaseTimings` (PostgreSQL client), `docs/reports/evidence/stage4/postgres-p2-trace/` (server functions), `eng/bench-compare/redis-group/luascript.py` (Lua phases), `--sqlite-profile-statements`.
5. **Baseline numbers** for `main`: local paired run on a quiet host, and one `bench.yml` same-host run (push `stage7/baseline`).

**Gate G0:** audit table, budgets and baseline are in `docs/reports/queue-stage7.md`; each target is a number.

## Phase 1: PostgreSQL layout 2 (the main work)

### 1A. New baseline, no behaviour change
- Replace migrations `0001`–`0032` with one baseline file generated from a migrated revision-32 schema (`pg_dump --schema-only`, then cleaned), so only live functions remain. Update the migration list and revision in `src/Runwick.Postgres/Migrations/PgMigrator.cs:170-207`.
- A store at the old layout is refused at start-up and by `runwick migrate` with a clear error that says: drain, then create a new database or rename the old `runwick` schema, and run migrate (wording corrected 2026-12-06 to match the Upgrades page). Follow how Redis layout 3 is refused (spec `23-upgrades.md`, entry "2026-12-03, Redis layout 3").
- Tests that pin the old list change with it: `tests/Runwick.Postgres.Tests/MigrationTests.cs` (manifest revision, kill-after-phase rows), `ReceiptByKeyTests.cs`, `PlanGuardTests.cs` (PLAN-04 table list).
- All suites green before anything else changes.

### 1B. Layout changes, in this order (each: code, tests, spec, paired measurement, keep rule)

| # | Change | What it removes | Main places |
|---|---|---|---|
| 1 | **No foreign keys between job tables** (the 10 that involve `jobs`, `job_generations`, `job_attempts`, requirements, permits) | 3 checks per added job, 2 deferred checks at commit | baseline SQL; purge deletes children itself (`Store/PgStore.Retention.cs:276-309`); validator lists (`PgMigrator.cs:588-637`); a "no orphan rows" check added to the contract tests' invariant checker |
| 2 | **Gates as shared advisory locks** instead of `FOR SHARE` row locks on `store_metadata` / `application_controls` | a row-header write and WAL on every call, lock contention between callers | `rw_gate_v1`; admin operations take the exclusive lock; lock-order section 04 §5 |
| 3 | **Generation folded into the job row**; `job_generations` goes. A manual retry/rerun writes the previous generation to a small history table | 1 row + 1 index entry + 1 check per job | dispatch cores, `rw_claim_plain_v2`, `reserve_and_begin_v3`, finish functions, `recover_v1`, `RegenerateAsync` (`PgStore.Controls.cs:191-231`), `GetJobAsync` (`PgStore.Management.cs:89`) |
| 4 | **Attempt row written once, when the attempt closes.** While a job runs, its attempt lives on the job row | 1 row + index entries per claim, 1 update per finish | claim, finish, renew, recover, permits |
| 5 | **Payload placement, decided by measurement**: (a) on the job row, (b) on the job row but stored out of line so updates do not copy it, (c) its own insert-only table without key or trigger. Tested at 64 B, 1 KiB and 16 KiB payloads on bulk add, backlog and WAL per job | the payload trigger and key in every case | dispatch cores, claim payload read, detail expiry (`PgStore.Retention.cs:224-263`), `PayloadProfileAgreementTests.cs` |
| 6 | **Receipts.** Add: one write instead of insert-then-update, and no per-row deferred trigger. Finish: **one receipt per batch** that holds every item's result; the attempt records which batch settled it, so resending one finish still returns that item's own result | per finished job: 1 row, 2 index entries, 1 update | `rw_receipt_v1`, `rw_finalize_v1`, `finish_many_*`, receipt retention |
| 7 | **Events.** Lifecycle events that the job and attempt rows already show (added, started, finished) are not stored as rows; the event feed and the job timeline read them from the rows. If the feed's content would have to change, stop and ask you first | 1 row + 4 index entries per job per transition | `queue_events` writers, management event feed, dashboard timeline |
| 8 | **Listing-index diet** on `jobs` (six entries per new job today, rewritten on every state change). Merge or drop listing indexes while the management list queries stay inside their test budgets | index entries on add, claim and finish | baseline SQL, `PgStore.Management.cs`, dashboard list tests |
| 9 | **Lean single add**: a straight-line function for one plain job, and **COMMIT in the same round trip**. An earlier trial of the one-trip add showed no gain (`docs/reports/pf-final.md:128`) because CPU dominated then, so this is kept only if it passes the keep rule. Lost-reply rule in 03 §9.2 and 04 §10 is rewritten: every transport failure on that path is "outcome unknown" and is resolved by resending | 1 network round trip and loop/array overhead per add | `Store/PgRunner.cs:324-372`, `:504-542`; `PgStore.Dispatch.cs`; fault-point tests |
| 10 | **Bulk transport**: arrays (today) against binary `COPY` into the function's input. Only after rows 1–8, since COPY cannot help while per-row work dominates | client and parse cost per bulk call | `PgStore.Dispatch.cs` |
| 11 | **Table settings** for queue tables (fill factor, per-table autovacuum thresholds), measured on a long steady run, not a fresh database | slow-down as dead rows build up | baseline SQL |
| 12 | **Async commit for adds, opt-in** (`PostgresOptions`): adds return before the WAL is on disk; a server crash can lose about the last 200 ms of acknowledged adds. Off by default, stated in docs | the disk wait on adds | `PostgresOptions.cs`, dispatch call, `postgresql.mdx`, `delivery-guarantees.mdx` |

Kept from round one: the plan guard (its table list follows the new tables) and cheap name checks.

### 1C. Finish-and-claim on PostgreSQL
Re-measure on layout 2. It did not beat the default in round one. If it still gives no 10% gain in any setting a user would run, remove it from PostgreSQL (function, `PgStore.FinishAndClaim.cs`, tests, spec and docs lines) instead of carrying an unused path.

### Gate G1 (PostgreSQL)
- Suites green: Postgres, Contract, Core, Outbox, Cli, AspNetCore, Dashboard (Sonnet).
- `eng/conformance.sh postgres` (about 40 min, Sonnet).
- `eng/run-g2.sh` (about 5 hours) and steady load with kills at 100 and 500 per second (`docs/reports/evidence/stage6/steady-kills/steady_kills.py`, about 3 hours): DeepSeek.
- No orphan rows and no deadlocks reported in any of them.
- Paired local benchmark against the Phase 0 baseline, and a `bench.yml` same-host run against River and pg-boss.
- Review by the read-only reviewer. Then merge to `main` (local).

## Phase 2: Redis (inside layout 3 first)

1. **Dispatch-only lean frame.** The lean add still runs the shared 554-line frame (`src/Runwick.Redis/Lua/lean/frame.lua`) on every call; give `dispatch.lua` only the helpers it uses.
2. **Fewer Redis commands per add.** Today 22 per single add against BullMQ's 9. Use the Phase 0 budget to merge field writes and drop commands that a plain add does not need.
3. **Lean finish-and-claim.** It runs through the generic script today (`Store/RedisStore.Ownership.cs:363`), about 1,950 lines per call. A lean version makes "finish returns the next job" (BullMQ's main advantage) cheap.
4. **`UseFunctions` re-measured** now that adds are lean (it measured 0.83x before, `RunwickRedisBuilderExtensions.cs:82-86`); find out why, and make it the default only if it gains.
5. Bulk add per-job cost with the same budget method.
6. Fix the spec drift found while exploring: 22 §4.1 does not list `dispatch` as lean.

**Gate R1:** Redis suite, Contract (Redis), conformance for Redis, steady load with kills (DeepSeek), `bench.yml` same-host against BullMQ. **If any test is still more than 1.3x behind and the budget shows the stored records are the cause:** write the layout-4 proposal with numbers and stop for your decision. Nothing of layout 4 is built before you answer.

## Phase 3: SQLite

1. **Audit Wolverine's SQLite durability** (journal mode, `synchronous`, whether a reply means "on disk"). The comparison is reported with both sides' settings named.
2. **`synchronous=NORMAL` opt-in profile.** Today only FULL is accepted (`src/Runwick.Sqlite/Store/SqFile.cs:84-111`, `SqRunner.cs:816-820`). Add an option in `SqliteOptions.cs` shaped like the Redis `everysec` option, a second acknowledgement profile name, the caller-connection check to match, and a plain warning in the docs: a power loss can lose the last commits, never corrupt the file.
3. **Per-call cost inside today's schema:** receipt as one write instead of insert-then-update (`SqRunner.cs:725-737`), gate reads, writer-thread hand-off, and group commit for finishes across calls (adds already share a transaction, `SqRunner.cs:153-237`).
4. **Gate S1:** SQLite suite, Contract (SQLite), conformance for SQLite, the 18-minute soak with kills (`docs/reports/evidence/stage4/long-runs/part2.py`), `bench.yml` same-host against Wolverine. Same rule as Redis: a new layout (fold the four rows per job, as PostgreSQL did) only after the numbers have been shown to you.

## Phase 4: worker defaults, all stores

- Candidates: `ClaimAhead`, `ClaimsInFlight` (`src/Runwick/Registration/Builders.cs:515-549`), combined finish-and-claim on Redis once it is lean.
- Measure a matrix per store at 1, 16 and 64 slots: rate, pickup p99, jobs that ran again after a kill.
- **A default changes only if all hold:** at least 10% faster at 1 and at 16 slots; the recoverable runs (`docs/reports/evidence/stage6/recoverable/all.sh`) and steady load with kills pass with it (DeepSeek); no job lost; the re-run window after a crash is measured.
- `delivery-guarantees.mdx`, `workers.mdx` and `configuration.mdx` state the new defaults and the re-run window in plain words. The "fast profile" section in `configuration.mdx:72-78` is rewritten or removed if it becomes the default.

## Phase 5: final qualification, documents, release v0.3.0

1. **Final runs on the release candidate:** all suites (Sonnet); `eng/conformance.sh` all stores (Sonnet); G-2, steady load with kills on all three stores, and the 24-hour soak that is still owed (`eng/run-sp029.sh`, P-10): DeepSeek. `bench.yml` same-host and per-library; artifacts copied into `docs/reports/evidence/stage7/`.
2. **Stage report** `docs/reports/queue-stage7.md`: what changed, before/after per test, the comparison table, what each trade-off costs the user, and for any target not met, what it would take.
3. **Documents** (list below), docs site regenerated (`bun run generate:docs` in `docs/Runwick.Docs`, generated files committed).
4. **Release:** version `0.3.0` in `Directory.Build.props:15`; `docs/release/v0.3.0-notes.md`; `docs/release/release-checklist.md`; push `main`; push tag `v0.3.0`; watch `release.yml`; confirm the packages on nuget.org.

## Documents and READMEs to update

| File | What changes |
|---|---|
| `README.md:127`, `eng/PACKAGE-README.md:27` (packed into every NuGet package) | Replace "much slower than River and pg-boss" with the measured standing and a link to the stage report |
| `docs/guide/README.md:17` | Stale "0.2.0 not yet released"; set to 0.3.0 |
| `docs/Runwick.Docs/content/docs/postgresql.mdx` | Speed table (lines 165-180) re-measured and dated; fresh-store upgrade note; async-commit option; grouped-admission numbers (line 106) |
| `.../redis.mdx` | Speed table (244-256), `UseFunctions` text (218), any default change |
| `.../sqlite.mdx` | Speed table (143-155), `synchronous=NORMAL` option |
| `.../configuration.mdx` | Defaults table, buffered finish, combined call, claim ahead, fast profile (59-78) |
| `.../choosing-a-store.mdx:58-82` | Comparison paragraph with the new numbers |
| `.../delivery-guarantees.mdx`, `.../workers.mdx` | Re-run window under new defaults; opt-in durability modes |
| `.../dispatching.mdx:97` | Bulk call size guidance re-measured |
| `.../upgrades.mdx` | A "0.2 to 0.3" section: PostgreSQL needs a fresh store, step by step |
| `docs/spec/03`, `04`, `05`, `20`, `22`, `23` | Dated change entries; 04 gets the layout-2 tables, indexes, lock order and receipt rules; 23 gets the upgrade rule (it stops at revision 27 today); 05 line 102 (settlement lane count) corrected |
| `docs/runbooks/upgrade.md` | Fresh-store procedure |
| `docs/release/v0.3.0-notes.md`, `release-checklist.md` | New notes; stale version line fixed |
| `eng/bench-compare/ci/README.md` | Any harness change from the audit |

## Verification (how each claim is checked)

- **Correctness:** every step runs its store suite and the Contract suite; gates add conformance, G-2, kills and soaks as listed. New tests come with the changes: no orphan rows without foreign keys; replay of a single finish out of a batch receipt; lost reply on the one-trip add; old-layout store refused; decline and no-deadlock tests kept where finish-and-claim stays.
- **Speed:** every number in a report is a median of 5 paired rounds on a quiet host with the load recorded, plus measured-window CPU per job. Competitor numbers come only from `bench.yml` same-host runs.
- **Documents:** every speed number in docs carries its date and conditions; the docs build in CI passes.
- **Release:** `eng/check-release.sh`, `check-package-graph.sh`, `check-licenses.sh` pass; `release.yml` green; packages visible.

## Where this plan stops and asks you

- An event-feed content change (Phase 1B row 7).
- A new Redis or SQLite layout (gates R1 and S1).
- A target still unmet after every approved step for that store: the report names the next trade-off and its expected gain.
- Anything that would weaken a default guarantee beyond the decisions listed at the top.

## First actions after approval

1. Save the model split to memory; commit this plan to `docs/plans/queue-throughput-stage-7-plan.md` on a `stage7/plan` branch from `main`.
2. Start the new Opus 5.5 medium session with a short brief that points at the committed plan, the review report (`docs/reports/queue-speed-review-2026-12-04.md`) and the bench evidence folder.
3. That session begins with Phase 0.
