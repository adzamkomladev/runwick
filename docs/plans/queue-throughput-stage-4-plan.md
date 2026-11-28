# Stage 4 implementation plan: make workers finish jobs faster

27 November 2026 · implements [Stage 4 of the throughput plan](queue-throughput-engineering-plan.md#stage-4--improve-durable-drain) · starts from main `a180f72` · uses the [Stage 2 results](../reports/queue-stage2-overview.md) and the [Stage 3 harness](../reports/queue-stage3-harness.md)

## What Stage 2 told us, and what that means here

"Drain" means how fast a worker empties a backlog of ready jobs, counted only once the store has confirmed each finish. Stage 2 compared the public worker with a minimal driver that calls the same store methods, and then changed one worker setting at a time:

| Store | What Stage 2 found (16 slots / 64 slots) | So Stage 4 works on |
|---|---|---|
| Redis | Direct driver 1.11× at 16, level at 64. Claim ahead gave +36% at 16 and +33% at 64. | first, check whether the existing opt-in fast-worker settings are safe and fast. Then cut Redis's own work per claim and finish. |
| PostgreSQL | Direct driver 1.29× at 16. Claim ahead gave +101% at 16, two claims in flight +66% at 64. | first, the same worker settings (the largest effect measured anywhere). Then a clean trace before touching any SQL. |
| SQLite | Level at 16, direct driver 1.2× at 64 with overlapping ranges. No worker setting helped. | store work only: fewer writer statements per job (about 23 today). |

**Left out on purpose:** any change that lets a job show up in listings later than now, or that confirms a finish before its history is written. That changes what readers can see, which is a product decision, not a speed change. A new storage layout is also left out; that is Stage 5.

## Who does what

Opus writes code, Sonnet runs tests, DeepSeek takes the long runs, Sol reviews.

| Role | Model | Used for |
|---|---|---|
| Write code | **Opus 5.5 medium** | new Lua/SQL/C# paths, anything that changes stored data, replies or replay rules |
| Write code, small | **Opus 5.5 low** | harness flags, counters, summary scripts, doc/report edits |
| Run tests | **Sonnet 5.5 medium** | builds, unit tests, full store suites, crash/replay suites, smoke runs and 5-round A/B screens (up to about 90 min) |
| Run tests, long | **DeepSeek V4.1 on opencode** | anything longer: repeated-failure hunts, safety sweeps, traces, 7-pair confirmations, disk-backed runs, open-loop rates, the SQLite 18-minute soak with kills |
| Review | **GPT Sol 6.2 light** | reads each diff at its gate against this plan's rules and gates; reports problems, changes no code |
| Merge | Opus 5.5 (this session) | merges after a clean review, never runs suites |

Handoffs work as before: one short `context.md` per task in the worktree, and the prompt is "read context.md, do X, report Y". Coders never run suites themselves: they hand test runs to a Sonnet runner (or DeepSeek for long runs) and stop. Runners report numbers and failures; they never change product code.

## Ground rules for every change

1. **Behind a switch first.** Each new path sits behind an internal option, off by default, so one binary can run both arms. A switch becomes the default only after its gate passes.
2. **Ineligible means the old path, before any write.** A claim page or finish batch that does not fit the fast path goes through the existing code unchanged.
3. **Same results.** The same replies, receipts, events, order and replay answer after a lost reply. Each change ships with tests that run the old and new paths on the same inputs at a fixed command time.
4. **How we measure.** Seeded backlog of 20,000 ready 1 KiB jobs with a no-op handler, memory-backed storage, 80% idle gate, arms alternated, 5 rounds for a screen. Passing a screen earns 7 matched pairs plus one disk-backed run. Every run counts confirmed finishes (all 20,000 or the run doesn't count) and **duplicate handler calls**.
5. **Report per workload.** 16 and 64 slots, reported separately, with actual jobs per claim, jobs per finish and renewal p99. A change that wins one and loses another is reported as exactly that.

## Step 0: harness for worker A/B (all stores)

- **Code (Opus low):** extend the Stage 3 `--fast-path` switch to `stage2.py worker` and [`Stage2Worker.cs`](../../tests/Runwick.Workloads/Stage2Worker.cs). Add worker settings as arm options (`--claim-ahead`, `--claims-in-flight`, `--buffered-finish`, `--finish-cap`). Record per run: jobs/claim, jobs/finish, local waiting age, oldest lease margin, renewal p99, duplicate invocations. Extend `stage3-ab-summary.py` to read worker results; don't write a new driver.
- **Finish cap:** the `exp/finish-batch-64` worktree has an uncommitted environment-variable override for the 32-item finish limit. Turn it into the test-only `--finish-cap` option and remove the worktree.
- **Test (Sonnet medium):** build, then one public-worker smoke run per store at 16 slots, switch off, within noise of Stage 2.
- **Done when:** one command gives a worker A/B table for any store, slot count and setting.

After Step 0, the three store tracks are independent: **one worktree each, run at the same time.**

## Track R: Redis

### R0. Fix the known crash-test hang first

`Kill_9 DispatchMany60` in [`RedisCrashTests.cs`](../../tests/Runwick.Redis.Tests/RedisCrashTests.cs) hangs on the control. A hang here can hide a real recovery bug, and R2–R3 need this test as evidence.

- **Test (DeepSeek V4.1, long run):** reproduce it 20 times on main, capturing Redis `MONITOR`/slowlog and the client's stack dump on timeout.
- **Code (Opus medium):** fix the cause, in the test or the product.
- **Done when:** 20 runs in a row pass.

### R1. Qualify the existing fast-worker settings (no new code)

The settings `BufferedFinish`, `ClaimAhead = 16` and `ClaimsInFlight = 2` already exist and are opt-in. The question is whether they are safe enough to recommend, not whether they are fast.

- **Test (Sonnet medium):** at 16 slots, cross buffered finish on/off with claim ahead 0/16, then one vs two claims in flight; repeat the best at 64. Disk AOF plus a tmpfs+AOF diagnostic.
- **Safety checks (DeepSeek V4.1, long run):** kill the worker mid-drain and count duplicate handler calls. Also check cancel-before-handler, two worker instances (does one starve the other?), mixed short and long handlers, and pickup delay at a steady 100 and 500 jobs/s.
- **Gate:** duplicates only for jobs whose finish was not yet stored, no starvation beyond what the docs already describe, renewal p99 inside the lease margin.
- **Outcome:** a measured, documented opt-in profile. The defaults stay as they are.

### R2. Smaller claim reply

The claim script builds the full historical reply for every job it hands out. A historical profile spent 371 µs per 8-job claim on building replies, against 229 µs on choosing jobs.

- **Profile first (Sonnet medium):** current claim and finish separately at 1, 8 and 32 jobs per call, disk and tmpfs.
- **Code (Opus medium):** a versioned compact reply for first-send claims, with typed fields plus payload, read by [`RxRunner.cs`](../../src/Runwick.Redis/Store/RxRunner.cs). Resolve, recovery and older clients keep the exact existing reply.
- **Test (Sonnet medium):** the differential runner [`diffcheck.py`](../../eng/bench-compare/redis-group/diffcheck.py) at fixed command time, a failure injected after every write, a lost final reply, replay from a fresh client, SIGKILL/AOF restart, then the A/B.
- **Gate:** ≥1.15× confirmed finishes/s at 16 slots on disk, renewal p99 no worse, every diffcheck case identical.

### R3. Read only the fields finish needs

Finish reads the whole job hash, which grows with every retry. Read fixed fields (`HMGET`) for a plain first-generation claim and an ordinary fenced finish, with explicit generation and attempt checks. Other shapes keep the generic read.

- **Code (Opus medium)**, independent of R2.
- **Test (Sonnet medium):** fresh jobs and jobs with a long attempt history, disk and tmpfs, plus the R2 safety list.
- **Gate:** ≥1.10× at 16 slots on fresh jobs, no regression on long-history jobs.

The mixed-contract selector (4.16× only when 1,500 incompatible jobs sit ahead) stays a separate workload. It is not part of the plain-drain gate.

## Track P: PostgreSQL

### P1. Qualify claim ahead and two claims in flight (no new code)

This is the largest effect Stage 2 measured: +101% at 16 slots and +66% at 64.

- **Test (Sonnet medium):** at 16 and 64 slots, claim ahead 0/16/32 crossed with claims in flight 1/2. Then the R1 safety list, with PostgreSQL killed and restarted instead of Redis.
- **Gate:** as R1. If it passes cleanly, Opus brings a separate **default-change proposal** to the user with the numbers. It isn't flipped in this plan.

### P2. Clean trace before any SQL change

The November trace mixed seeding and drain counters. Repeat it on a private server: reset counters after seeding, `pg_stat_statements.track=all`, function self-time, WAL per job, full-page images, HOT updates, lock and commit waits, real batch sizes, handler-return-to-confirmed p99. Diagnostic sampling stays off for timing runs.

- **Test (DeepSeek V4.1, long run).**
- **Done when:** a table says which of receipt admission, the decided trigger, claim and finish dominates **drain** time.

### P3. Usage-at-close (only if P2 shows attempt rewrites matter)

An existing patch writes usage when the attempt closes, instead of updating already-closed rows. Earlier: 2.78% less WAL, +1.0% drain, wide spread.

- **Code (Opus medium):** rebase the patch.
- **Test (Sonnet medium):** usage on/off, exact replay, stale token, retry/failure, rollback, mixed items.
- **Gate:** ships as a **storage saving** if WAL per job drops ≥2.5% and drain p99 is no more than 5% worse. It isn't a speed claim.

### P4. Receipt batching: proof first, no SQL yet

Batching receipt inserts could let a lower-ID command wait behind a higher one, changing what a replay sees. That would be a protocol change.

- **Test only (Sonnet medium runs it, Opus medium writes the test):** two sessions with fault barriers reproduce a higher-ID wait while (a) the lower deadline expires, (b) the lower ID commits in the other class, (c) the higher holder rolls back. Compare every item's status, effect, decision time and replay answer.
- **Stop point:** if the order can't be kept, P4 ends here with a written note. A new protocol needs the user's explicit approval. If the order can be kept, a follow-up keeps per-ID admission and speeds up only the expensive per-item work P2 identified.

## Track S: SQLite

Today about 23 writer statements per finished job; Stage 2 showed no worker setting helps.

### S1. One read for all payloads in a claim

- **Code (Opus medium):** replace the per-job payload `SELECT` with one bounded keyed read. Rebuild order by ID and position, because SQLite gives no `RETURNING` order guarantee.
- **Test (Sonnet medium):** suite, plus replayed claims.
- **Gate:** statements per job down by ~1, throughput no worse.

### S2. Claim straight to "running" for a fully plain page

When every job on a claim page is plain (supported contract, not cancelled, budget available, no rate or concurrency rules), insert each attempt once and move the job straight to running with revision +2, writing both events in the original order. Anything mixed uses the existing code.

- **Code (Opus medium).**
- **Test (Sonnet medium):** suite, crash/replay, mixed pages, cursor resume, the A/B.
- **Gate (S1+S2 together):** ≤16 writer statements per finished job **and** ≥1.25× confirmed finishes/s at 16 slots, single-caller throughput no more than 5% worse, p99 no more than 10% worse.

### S3. Bulk finish (only if finish still dominates after S2)

Prefetch receipts and ownership for a whole `FinishMany` in one read, then a set-based success-only close that keeps the usage and token checks. Same gate as S2, measured on top of it.

Already tried and rejected, so not repeated: mixed-kind group commit, overlapping claims, four competing writer processes.

## Step 4: close Stage 4

- **Finish cap (Sonnet medium):** only on a store where the screens show finishes regularly filling all 32 items, compare caps 32 and 64 with the same byte and age limits. Report fill, expiry and renewal p99. Look at 100 only if 64 fills and helps.
- **Long runs (DeepSeek V4.1 on opencode), one store at a time:** every passing change gets 7 matched pairs on memory-backed storage and one on disk. Run a 20k fresh backlog and 50k+ retained history at 16 and 64 slots, then steady arrivals at 100 and 500 jobs/s, reporting offered, refused and finished-in-window separately. For SQLite, also the 18-minute retained soak: dashboard reads, cleanup, scheduler and outbox running, 50 ms handlers, kills during active attempts. It must show no lost accepted jobs, reruns only from recovery, identical receipts and histories, bounded WAL, and no refusals at 100 jobs/s.
- **Code (Opus low):** per-store Stage 4 reports in `docs/reports/` (same layout as Stage 3), a status line in the engineering plan, and the docs site (`configuration.mdx` worker settings, the store pages' throughput tables), then `bun run generate:docs`.
- **Review (Sol light), then Opus (this session):** Sol reviews each diff; Opus flips passing switches and merges. Default changes to worker settings go to the user first.

**Exit:** each store has 16- and 64-slot drain A/B results with confirmed finishes and duplicate counts, and a separate keep/drop decision for each change.

## Order at a glance

1. Step 0 (harness and finish-cap flag) lands first.
2. Then, one worktree each:
   - **R0 → R1 → R2 / R3** (R2 and R3 independent)
   - **P1 → P2 → P3 / P4** (both depend on P2's trace)
   - **S1 → S2 → S3**
3. Step 4: overnight confirmations, finish cap, reports.

R1 and P1 need no new code, so Sonnet can run them while Opus writes Step 0's counters, as long as both arms use the existing harness.

## Cancel while claimed ahead

**Problem.** With `ClaimAhead > 0`, jobs claimed beyond the pool's concurrency wait in worker memory, already begun. Cancelling one records "cancel requested" in the store, as for any running job. The worker hears about it only from the job's next lease renewal, 13–16 s later. If a run slot frees first, the handler starts and is then stopped by its token. Measured: 1–7 such starts per run on every store; none ever settled as succeeded. The docs promise a waiting job "never runs". Decision (user): fix it in the worker.

**What the worker already has.** A renewal reply carries the cancel flag (`RenewedLease.CancellationRequested`) on all three stores. The worker's existing pre-invocation check already settles a job whose cancel it has heard about as cancelled without running the handler (`UserCancelled`, `cancellation_requested`, no usage), releasing its ticket and run slot at retirement. The only gap is hearing it in time. The existing wake channels (PostgreSQL `runwick_wake`, Redis wake, SQLite in-process) are per queue and announce new work, not cancels.

**Options.**

| Option | Cost per job | Per store | Protocol change |
|---|---|---|---|
| (a) Send cancels on a wake channel; worker drops waiting jobs it hears about | none per job; one notify per cancel | new notify in the cancel SQL (PostgreSQL), Lua (Redis), in-process hook (SQLite), plus a listener path per store | yes: cancel SQL/Lua |
| (b) Before starting a job that waited for its slot, one fresh Renew; its reply carries the cancel flag | one Renew round trip, only for jobs that had to wait (0 when a slot was free at once, 0 with `ClaimAhead = 0`) | same on every store: the existing Renew/1 | no |
| (b′) Same check, but batched through `RenewMany` for jobs starting together | one call per group | Redis and PostgreSQL only (SQLite has no batch) | no, but slots free one at a time, so groups are mostly of one; more code for little gain |
| (c) Poll job state for waiting jobs | one read per waiting job per poll | new read per store | no, but costs more than (b) and is still late |

**Pick: (b).** It is the smallest correct change: no schema, SQL or Lua work, and it reuses the cancel-before-invocation settlement the worker already has. Jobs that find a slot free at once, and every pool with `ClaimAhead = 0`, take exactly the old path.

**What it guarantees, plainly.**
- A cancel the store accepted **before** the check before start: the handler never starts and the job settles as cancelled.
- A cancel accepted **after** that check: the job is treated like any running job. Its token is cancelled at the next renewal. If the handler returns successfully first, the job succeeds; cancel is a request and success takes precedence, as for every running job today. This fix does not change that precedence.

**Details.**
- The check needs a fresh reply that also leaves the invocation margin. Until it has one, it retries only while the job still has authority, no cancel has been observed (by this reply or a scheduled renewal) and the drain cutoff has not passed, and no backoff sleeps past the drain cutoff (a backoff already sleeping when draining starts wakes at once and re-bounds itself), and once less time remains before the cutoff than a Renew may take, it sends no further Renew and the job settles as interrupted at the cutoff. The check's Renew itself, both its wait for the attempt's arbiter and the store call, is cut short at the drain cutoff, or when draining starts mid-call, so it never outlasts the window needed to settle. The margin decision is made once, in the check, so a waited attempt never falls back to the general margin renewal, which ignores cancel and the drain cutoff. Authority is still rechecked right before invocation: if the safety deadline has passed since the check, the job is lost and never starts. Otherwise the job settles through the existing cancelled or interrupted path before control stop, rather than holding its slot and ticket.
- The fresh reply reschedules the job's renewal. A scheduled renewal that was already queued is skipped instead of sent straight after it: each queued renewal carries the job's renewal count from when it was queued, and is dropped if a fresh renewal happened since. Over a job's life the check therefore adds at most one Renew.
- Tests: pure engine tests synchronise on a worker test hook raised when a job enters the run-slot wait (no cost without a hook), keep fake time still so no scheduled renewal can run, and fail without each fix; CA-04 makes a scheduled renewal impossible within the test (4-minute interval), and CA-04 to CA-06 cover the three stores.

**Known limit (SQLite).** The pre-start renewal is cut short at the drain cutoff, but a SQLite write already waiting for the write lock (`BEGIN IMMEDIATE` under `WriterBusyTimeout`, up to 30 s) does not notice cancellation until the lock or the busy timeout arrives. This is true of every SQLite store call during shutdown, not only this one. If it outlasts the shutdown window, the attempt is closed by lease-expiry recovery, so no job is lost. Making the SQLite busy wait cancellable is a separate change.
