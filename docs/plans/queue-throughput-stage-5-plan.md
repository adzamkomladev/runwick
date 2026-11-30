# Stage 5 implementation plan: find out whether a new storage layout is worth building

30 November 2026 · implements [Stage 5 of the throughput plan](queue-throughput-engineering-plan.md#stage-5--test-a-different-storage-layout) · starts from main `282db71` · uses the Stage 4 [Redis](../reports/queue-stage4-redis.md), [PostgreSQL](../reports/queue-stage4-postgresql.md), [SQLite](../reports/queue-stage4-sqlite.md) and [long-run](../reports/queue-stage4-long-runs.md) reports

## The question

Stage 4 sped up the workers without changing how jobs are stored. Stage 5 asks one thing per store: **is there a single cost, built into today's storage layout, large enough that a different layout would make draining at least 20% faster?** If yes, we build a throwaway prototype of that layout and measure it against the real thing. If no, we stop and carry today's layout into Stage 6. Most of this stage is measuring. Code for a new layout is written only after the measurements name a target.

"Layout" means how a job is physically stored: which tables or keys hold it, which indexes, and what each claim and finish writes.

## Where Stage 4 left us

Drain of a 20,000-job backlog, confirmed finishes per second, this host, fast worker profile (claim ahead 32, two claims in flight):

| Store | 16 slots | 64 slots | Leading competitor (Nov CI run, other hardware) |
|---|---:|---:|---|
| Redis (disk AOF) | about 1,800 | about 2,500 | BullMQ .NET 7,949, Wolverine 7,965 |
| PostgreSQL (tmpfs) | about 1,750 | about 2,200 | River 5,626 / 15,171, pg-boss 6,287 / 9,656 |
| SQLite (disk) | about 640 | about 800 | none for drain (Solid Queue led on bulk add) |

The competitor figures come from a different machine, so the gap is only a rough guide. Step 0 measures it on this host.

What we already know about where the time goes:

- **PostgreSQL** ([P2 trace](../reports/queue-stage4-postgresql.md#p2-where-the-drain-time-goes)): claim 32%, finish 24%, receipt admission 25% and the "receipt was decided" trigger 13% of server time. Receipts and the trigger run once per finished job however large the batch. About 90% of the 8 kB of WAL per job comes from updating the job row twice (claim, then finish). Neither update can stay on the same page.
- **Redis** ([R2 profile](../reports/queue-stage4-redis.md#r2-smaller-claim-reply-dropped)): an 8-job claim script takes 1.45 ms. Choosing jobs takes 0.41 ms of that, planning writes and building the reply 0.44 ms, and the writes 0.30 ms. Each call also has a fixed cost of about 0.13 ms. Finish costs 1.29 ms per 8 jobs. An earlier estimate put Runwick at 1.23 ms of Redis CPU per job against BullMQ's 0.52.
- **SQLite**: after S1–S3 about 4 writer statements per job. The single writer is the limit, and no worker setting moves it further.
- **Retained history** ([long runs](../reports/queue-stage4-long-runs.md)): 50,000 finished jobs barely matter. The only consistent penalty was Redis at 64 slots, 6–12% slower.

Tried before and not repeated: moving the three listing indexes off the PostgreSQL job row (no reliable whole-job gain), combined PostgreSQL finish-and-claim (0.97×), Redis Functions instead of scripts, trimming unused Lua helpers, and the fused Redis reserve-and-begin shortcut at batch 8 (mixed results).

## Ground rules

1. **No product change before a nominated target.** Steps 0–2 change only the harness and add read-only probes.
2. **Prototypes are disposable.** Each prototype is built on its own branch with its own fresh schema or key layout. It sits behind no switch in main and is deleted after the decision. Under the no-backwards-compatibility rule, a layout that wins **replaces** the current one through a fresh migration. There's no upgrade path from today's stores, and the old layout isn't kept beside it.
3. **Same visible behaviour.** Same replies, receipts, events and event order, the same replay answer after a lost reply, and the same fencing of stale finishes. Management reads stay as fresh as today. Anything that would let a reader see a job later than now is a product decision, and is out of this stage.
4. **How we measure.** As in Stage 4: 1 KiB jobs, no-op handler, every run confirms every job and counts duplicate handler calls, 16 and 64 slots reported separately. Timing runs happen only on a quiet host (1-minute load ≤ 4, 5-minute ≤ 5), one bench process at a time, never inside an outer `flock`. Only summaries go in the repo, never raw ledgers or database files.
5. **Gate for funding a migration.** At least a **20% confirmed drain gain, repeated** (7 matched pairs) on the fixture that nominated it. Enqueue, pickup-delay and management p99 must be no more than 10% worse. History, replay and fencing must be exactly equivalent. The 90% parity target against River and pg-boss is judged separately: a change can pass its gate and still leave the parity target open.

## Who does what

| Role | Model | Used for |
|---|---|---|
| Write code | **Opus 5.5 medium** | prototype layouts, Lua/SQL, equivalence tests |
| Write code, small | **Opus 5.5 low** | harness flags, probes, summary scripts, reports |
| Run tests | **Sonnet 5.5 medium** | builds, suites, screens up to about 90 minutes |
| Run tests, long | **DeepSeek V4.1 on opencode** | discovery fixtures, competitor runs, 7-pair confirmations |
| Review | **Sol 6.2 light** from 5 December; **Opus 5.5 medium** until then | each diff at its gate, against this plan |
| Merge | Opus 5.5 (this session) | merges after a clean review |

Handoffs as before: a short `context.md` per task. Coders don't run suites. Runners report numbers and never change product code.

## Step 0: matched competitor baseline on this host

The master plan asks for a fresh matched River and pg-boss run. Without it we can't tell how far off parity really is.

- **Test (DeepSeek, long):** using the existing `eng/bench-compare` drivers (`river`, `pgboss`, `bullmq-dotnet`, `wolverine`), drain 20,000 empty jobs at 16 and 64 workers on the same `bench-pg` and `bench-redis` containers Runwick uses, with matching durability settings. Run 3 rounds alternated with Runwick (defaults and fast profile).
- **Done when:** a table shows each store's gap to its leader on this host. That decides how much Stage 5 needs to find: a store already within 10% of its leader needs only Steps 1–2 as a check.

## Step 1: discovery fixtures (harness only)

Extend the bench harness rather than writing a new driver. Add four fixture shapes, each seeded once and copied per run, as the long runs did:

| Fixture | What it stresses | Why |
|---|---|---|
| **F1 Future-heavy** | 100,000 delayed jobs not yet due, plus 20,000 ready | whether claim scans past jobs it can't take yet |
| **F2 Mixed contracts** | 20,000 ready jobs, with 1,500 a worker can't run sitting ahead of every 8 it can | the case where the earlier Redis contract-index probe was 4.16× faster |
| **F3 Large retained** | 100,000 ready plus 200,000 finished jobs | the master plan's retained-data case, 4× the Stage 4 long run |
| **F4 Busy store** | F3 while two dashboard viewers list jobs, cleanup runs, and a second worker is killed so its leases are reclaimed | management and recovery traffic competing with the drain |

Plus the plain 20,000-job fixture from Stage 4 as the control.

- **Code (Opus low):** fixture seeding (`--fixture f1|f2|f3|f4`) in `BenchMode.cs`, reusing `--mode bulk` and the existing viewer, cleanup and crash flags.
- **Test (Sonnet medium):** one smoke run per store and fixture, with every job confirmed.

## Step 2: attribute the drain time per fixture

Run each fixture at 16 and 64 slots, defaults and fast profile, 3 rounds, and split the time by stage:

- **PostgreSQL:** reuse the P2 trace tooling ([evidence](../reports/evidence/stage4/postgres-p2-trace/report.md)): `pg_stat_statements`, function self-time, WAL per job split by statement, HOT updates and lock waits. Also add `EXPLAIN (ANALYZE, BUFFERS)` of the claim query on F1 and F3, to see whether it scans rows it can't take.
- **Redis:** per-script CPU from `INFO commandstats` and the R2 in-script profile (fixed cost, choosing jobs, planning and reply, writes), plus Redis CPU per job against BullMQ .NET's from Step 0.
- **SQLite:** writer time per statement and per job, busy waits, WAL size and checkpoint stalls.

- **Test (DeepSeek, long), one store at a time.**
- **Code (Opus low):** a per-store table like the P2 one, in `docs/reports/queue-stage5-discovery.md`.

### Decision point A (this session, then the user)

For each store, name **at most one** target, using these rules:

| If the trace shows… | Then the candidate is… |
|---|---|
| claim time grows with F1 or F3 (scanning rows it can't take, or retained index upkeep) | **L1 narrow ready table** (PostgreSQL) |
| two job-row rewrites per job still dominate WAL and time on the control | **L2 split execution row** (PostgreSQL, maybe SQLite) |
| choosing jobs dominates on F2 | **L3 contract index** (Redis) |
| fixed per-call cost and the reserve-then-begin double write dominate on the control | **L4 one-step plain claim** (Redis) |
| receipts and the decided trigger are still the largest part | no layout change. The receipt protocol stays (P4 proof). Report it as the known limit. |
| nothing above clears roughly 20% of the stage's time | **stop**: no layout change for that store |

The candidates, the nominated fixture and the expected gain (using the share of time it removes, as in the [contract-index note](../reports/queue-algorithm-experiments.md#redis-candidate-selection--a-large-win-under-a-specific-condition)) go to the user before any prototype starts.

## Step 3: prototypes (only for nominated targets)

Each runs on its own branch with a fresh schema or key layout. Any job shape the prototype doesn't cover falls back to today's path before any write.

- **L1 narrow ready table (PostgreSQL).** A small table of claimable jobs only, keyed by application and job, holding lane, priority, eligible time, job ID and contract. It's kept in the same transaction on dispatch, retry, reschedule, cancel and reclaim. Every writer locks in one fixed order, and claim rechecks the job's generation and fence. Tests: competing workers plus concurrent cancel and reclaim, looking for deadlocks and starvation. Count the extra WAL on enqueue and delete.
- **L2 split execution row (PostgreSQL, SQLite if nominated).** A narrow, frequently updated row (state, lease, token, generation, counters). It's separate from an immutable payload and policy row, with append-only attempt and event rows. Claim and finish then rewrite only the narrow row, which can stay on its page. Run claim, cancel, retry, inspect and cleanup through it, not just claim and finish.
- **L3 contract index (Redis).** A ready set per lane and contract, kept in the same writes as the main ready set on dispatch, retry, cancel, reserve, expiry and reclaim. Used only for single-contract first visits, as in the earlier probe. The key layout is chosen at store creation; there's no live activation.
- **L4 one-step plain claim (Redis).** For a fresh, unscoped, unrated, uncancelled job with execution budget left, go straight to running in one after-image. Keep both revision bumps, both events in order, and the recovery intent before any write that could leave a partial state.

For each prototype:

- **Code (Opus medium):** the layout plus equivalence tests. Old and new paths run on the same inputs at a fixed command time and compare replies, receipts, events, history and the replay after a lost reply. A failure is injected after every write.
- **Test (Sonnet medium):** the store's full suite on the prototype, then a 5-round screen on the nominating fixture and the plain control.
- **Review (Opus 5.5 medium, or Sol from 5 December).**

### If every prototype falls short: the strict lifecycle prototype

The master plan's fallback, built only if Step 3's best candidate is far from the competitor gap. It's a small disposable program with the same 1 KiB payload, receipts, lease fence and durable finish, run in four arms on the same hardware:

1. The minimal durable store operation (a ceiling, for diagnosis only).
2. Plain accept, exact retry and immediate claim.
3. Arm 2 plus fenced finish and full history and index writes.
4. Today's full Runwick path.

Every arm checks its accepted and finished rows. If arm 3 beats arm 4 several times over, that representation is worth porting. If arm 3 is still far from the target, the report names which guarantee or hardware limit uses up the budget. This step is reported, not built into the product.

## Step 4: confirm and decide

- **Test (DeepSeek, long):** each prototype that passes its screen gets 7 matched pairs on memory-backed storage and one on disk, on its fixture and on the control. Add a 30-minute steady run at 100 and 500 jobs/s with kills, reporting offered, refused and finished-in-window separately.
- **Code (Opus low):** `docs/reports/queue-stage5-<store>.md` per store, a Stage 5 status line in the engineering plan, and the docs site pages for any store whose layout changes, then `bun run generate:docs`.

### Decision point B (the user)

For each store, one of:

- **Adopt:** the prototype passed the gate. It replaces today's layout through a fresh migration and merges with one path. Then it goes through the Stage 6 checks.
- **Drop:** the branch is deleted, and the report records why.
- **No target:** today's layout goes into Stage 6 unchanged.

**Exit:** a per-store table showing the measured gap to the leader on this host, where the drain time goes on each fixture, which candidate was tried, and the adopt, drop or no-target decision with its numbers.

## Order at a glance

1. Step 0 (competitor baseline) and Step 1 (fixtures) run at the same time: one is harness code, the other uses only existing drivers.
2. Step 2, one store at a time on a quiet host. Then **decision point A**.
3. Step 3, one worktree per nominated prototype. Prototypes on different stores can be built in parallel, but timing screens run one at a time.
4. Step 4 confirmations overnight, then **decision point B**.

The likely outcome, given Stage 4's numbers: PostgreSQL is the strongest candidate (two row rewrites per job). Redis depends on whether Step 0 confirms a large gap and the plain control shows the double write. SQLite is likely "no target", since it has no drain competitor and its writer cost is already down to about 4 statements per job.
