# Stage 7 handoff: Phases 3, 4 and 5 (for a Codex agent)

> 2026-12-07 update. The user marked PostgreSQL and Redis complete and directed Codex to start Phase 3. See the [progress log](stage7-codex-status.md) for current status.

You are a Codex agent working in the Codex app on the Runwick repository. The user talks to you directly. Earlier agents ran
Phases 0 to 2 of Stage 7. This document gives you what you need to finish the stage: Phase 2b (Redis thread hops), Phase 3 (SQLite), Phase 4 (worker
defaults) and Phase 5 (final qualification and the v0.3.0 release).

Read these first, in this order:

1. This document.
2. `docs/plans/queue-throughput-stage-7-plan.md`, the binding plan. Phases 3, 4 and 5 are yours.
3. `docs/reports/queue-stage7.md`, the stage report so far. You add to it after every step.
4. `docs/plans/stage7-codex-status.md`, the progress log you keep current.

## Where to work

- **Worktree:** `/root/work/Spindle/.claude/worktrees/stage7-main-b242e9`
- **Branch:** `claude/stage7-main-b242e9`. It is pushed to GitHub as `stage7/pg-1b`.
- Push with `git push origin HEAD:stage7/pg-1b`.
- **Leave `/root/work/Spindle` itself untouched.** Never edit, build, check out or commit in it. Other projects and sessions use
  it. If you need a second worktree, for example a base build for an A/B, create it under
  `/root/work/Spindle/.claude/worktrees/` and remove it when you are done.
- The git stash stack is shared with other worktrees. Never run a bare `git stash`; use a temporary commit instead.

## 1. Where things stand

| Phase | State |
|---|---|
| 0: baseline and measuring tools | Done (gate G0) |
| 1: PostgreSQL layout 2 | Done, gate G1 closed 2026-12-07. Targets not met; the user accepted the gap. |
| 2: Redis | Done, gate R1 closed 2026-12-07. Targets not met after every approved step. A decision from the user is open (see section 4). |
| 2b: Redis thread hops | **Not started. Yours, first.** The user chose this on 2026-12-07. |
| 3: SQLite | **Not started. Yours, after 2b.** |
| 4: worker defaults, all stores | **Not started. Yours.** |
| 5: final qualification and release v0.3.0 | **Not started. Yours.** |

**Main commits:**

| Commit | What it is |
|---|---|
| `9d69640` | Stage 6 round one on `main`; the plan's starting point |
| `999771f` | Gate G1 closed. Local `main` points here. |
| `bbecdb5` | PostgreSQL row 9: lean single add, COMMIT in the same round trip (kept) |
| `f6826f6`, `ed6ea3a` | PostgreSQL step 1D: less client CPU per add (kept) |
| `ebdc274`, `7238a76` | Redis step 5: leaner bulk add, plus the REDIS-11 guard fix (kept) |
| `454ae55` | `docs/conformance/norows.csv`: the strict list of "No data found" theories |
| `95975e7` | Gate R1 closed: the report lists every R1 item and the open Redis trade-offs |
| `HEAD` of `claude/stage7-main-b242e9` | This handoff |

**Merged locally vs pushed:**
- Local `main` is at `999771f` (G1). It is about 100 commits ahead of `origin/main`, which is still v0.2.0-era (`798d0c4`).
  `origin/main` has not been pushed during Stage 7, and must not be until Phase 5.
- Phase 2 (Redis) is on `claude/stage7-main-b242e9` and pushed to `stage7/pg-1b`. It is not merged into local `main` yet.
  Merge it (fast-forward) into local `main` when Phase 3 starts, or at the latest before Phase 5.
- Other `stage7/*` branches on GitHub (`stage7/ab-*`, `stage7/r5-*`, `stage7/baseline`) were used only for A/B runs. They can be
  ignored.

**Evidence:**
- Everything measured is under `docs/reports/evidence/stage7/`, one folder per step: `phase0/`, `p1b-*`, `p1d-*`, `g1-*`,
  `r2-*`, `r1/`.
- Put your own evidence in the same place: `p3-*` and `s1/` for Phase 3, `p4-*` for Phase 4, `final/` for Phase 5.
- Keep evidence small: summaries, top-N lists and JSON results. No raw perf or trace files, and nothing over a few MB.
  `.trx` files were dropped before committing.

## 2. Binding rules

- **Keep rule.**
  - A change stays only if it gains at least 10% on its own target test and loses no more than 5% on any other test.
    The gain is the median of the paired head/base ratios.
  - A change also stays if a later step needs it.
  - Otherwise revert it with `git revert`, and record it in the report with its numbers.
  - A cut made of several parts: estimate each part's share. Drop any part worth under about 2% on its own.
- **Pooled-rerun rule.** If a result is borderline or noisy, run the paired bench a second time. Then decide on the median of all
  10 per-round ratios from both runs. Leave a run out only for a stated noise measure: its steady rounds spread more than ±10%.
- **Paired runs are the instrument.** A keep decision comes from `bench.yml` with `base_ref` (head and base alternate on one
  runner). Local A/Bs (`ab.sh`) are for direction only, because the host is shared.
  - AMD EPYC runners are noisier than Intel Xeon. If an AMD run is borderline, run it again.
- **Running under outside load is allowed.** The host is shared, and the user said not to wait for a quiet host.
  - Run paired (A/B alternating) and record `uptime` before and after.
  - Mark such numbers "busy host" in the report.
  - Never run two of *our own* timing runs at once, and never put a suite on top of a timing run.
- **No backwards compatibility.** Replace in place. No legacy switches, no parallel versions, no compatibility migrations.
- **Licences.** Dependencies must be MIT or Apache-2.0 only. Prefer no new dependency.
- **Commits.**
  - No `Co-Authored-By` lines for any AI tool.
  - Plain messages that say what changed and why.
  - Commit with explicit paths (`git add <paths>`), never `git commit -a`.
- **Pushing.** Push only `stage7/*` branches until Phase 5. `main` and the `v0.3.0` tag are pushed only in Phase 5, as the last
  step.
- **Worktrees** live under `/root/work/Spindle/.claude/worktrees/`. Never work in `/root/work/Spindle` itself.
- **Host limits.**
  - The host has 23 GB of RAM and no swap. It rebooted 4 times on 2026-12-06/07 after out-of-memory kills.
  - Run `dotnet build-server shutdown` after every build; the compiler server holds about 5 GB.
  - Never build while a timing or steady run is going.
- **Containers.**
  - Start a database container only for the step that needs it, and stop it when the step ends. Check `docker ps` after each
    step.
  - `bench-pg` (PostgreSQL, 127.0.0.1:55499) and `bench-redis` (Redis, 127.0.0.1:56392) exist and are stopped. Never change their
    configuration.
  - Throwaway test containers are fine. Remove them after use.
- **GitHub runs.** For every run you wait on, start `gh run watch <id> -R adzamkomladev/runwick --exit-status` in the background,
  then download the result with `gh run download <id> -R adzamkomladev/runwick -n bench-report -D <evidence dir>`. Delete
  `report.html` from it; `report.md` and the JSON are enough.
- **Processes.** Never `pkill` or `pgrep` by pattern; other projects run on this host. Kill only process ids you started.
- **Long runs** (2 hours or more) may run on DeepSeek through opencode, detached. Write the brief to a `context.md` in the
  evidence folder, then run:

  ```bash
  nohup /root/.opencode/bin/opencode run -m opencode-go/deepseek-v4.1-flash "read <evidence dir>/context.md and do it" < /dev/null > <evidence dir>/opencode.log 2>&1 &
  ```

  Have it write a `DONE` file in the evidence folder last, and wait on that file. Each brief ends with "stop the containers you
  started". Runs shorter than that you run yourself.
- **Docs follow behaviour.** Every kept step updates its spec section (`docs/spec/`) and docs page
  (`docs/Runwick.Docs/content/docs/*.mdx`) in the same commit series. Regenerate the docs site at Phase 5 (section 6).

## 3. Your tasks

### Common commands

```bash
# Build once, then free the compiler server's memory
dotnet build Runwick.slnx -c Release && dotnet build-server shutdown

# Suites (one at a time)
dotnet test tests/Runwick.Sqlite.Tests -c Release --no-build
dotnet test tests/Runwick.Core.Tests -c Release --no-build      # baseline 488/488
RUNWICK_TEST_STORES=Sqlite dotnet test tests/Runwick.Contract.Tests -c Release --no-build
dotnet test tests/Runwick.Outbox.Tests -c Release --no-build
dotnet test tests/Runwick.Cli.Tests -c Release --no-build       # 21/21
dotnet test tests/Runwick.AspNetCore.Tests -c Release --no-build
dotnet test tests/Runwick.Dashboard.Tests -c Release --no-build
dotnet test tests/Runwick.Postgres.Tests -c Release --no-build  # needs PostgreSQL, see below; 353/353 at G1
RUNWICK_TEST_STORES=Redis dotnet test tests/Runwick.Contract.Tests -c Release --no-build   # needs test Redis
dotnet test tests/Runwick.Redis.Tests -c Release --no-build     # needs test Redis; 158/158 at R1
```

**Test databases.** Start them only when needed, and remove them afterwards.
- **PostgreSQL** (the tests' default is `Host=127.0.0.1;Port=55499;Username=postgres;Password=pg`, the same port as the stopped
  `bench-pg`):

  ```bash
  docker run -d --name s7-pg -p 127.0.0.1:55499:5432 -e POSTGRES_PASSWORD=pg postgres:18
  ```

  Remove it with `docker rm -f s7-pg`. Or unset `RUNWICK_TEST_PG` to let the RequiresDocker tests start their own.
- **Redis** for tests (the tests' default is 127.0.0.1:56379; it must have this durability profile):

  ```bash
  docker run -d --name s7-redis -p 127.0.0.1:56379:6379 redis:8.2 redis-server --appendonly yes --appendfsync always --no-appendfsync-on-rewrite no --maxmemory-policy noeviction --aof-load-truncated no --save ""
  ```

  Remove it with `docker rm -f s7-redis`.

**Conformance (gate G-4)**
- `eng/conformance.sh sqlite` (or `postgres`, or `redis`; no argument runs all three). Results go to `artifacts/conformance`.
  Each run takes about 40 min per store.
- The Redis rows need `RUNWICK_TEST_REDIS=127.0.0.1:56379` with the profile above. They also need PostgreSQL on 55499.
- `eng/conformance.sh --report-only` rebuilds the reports. A run for one store rewrites the other stores' `docs/conformance/*.md`
  from older results. Restore those files with `git checkout -- docs/conformance/<other>.md` if their content changed.
- Clear stale results first (`rm -rf artifacts/conformance/<store>`), or old `.trx` files will give false failures.
- `docs/conformance/norows.csv` (columns `test,store,reason`) is a strict allowlist of theories that have no cases for a store
  ("No data found"). Any theory with no rows that is not listed blocks G-4. So does any listed entry that no longer matches a test
  or now produces rows. SQLite has 1 entry today. If SQLite work adds or removes no-row theories, update the list with one reason
  per row.
- DASH-07 needs WebKit on a Mac. It is "partial" on Linux, which is expected.

**Paired CI bench (the keep instrument)**
- Commit, then push the head to a branch: `git push -f origin HEAD:stage7/ab-<name>`.
- Dispatch the run:

  ```bash
  gh workflow run bench.yml -R adzamkomladev/runwick --ref stage7/ab-<name> -f layout=same-host -f stores=sqlite -f systems=runwick-sqlite -f rounds=5 -f base_ref=<base sha>
  ```

  - `stores` can list several stores, for example `redis,postgres`.
  - The Runwick systems are `runwick-pg`, `runwick-redis` and `runwick-sqlite`. The write-floor systems are added automatically.
    Never list `writefloor-*` or `runwick-redis-tuned`.
  - `head_args` passes extra bench options to the head only, for example to A/B a setting on one commit.
- Find the run id with `gh run list -R adzamkomladev/runwick -w bench.yml -L 1`, watch it in the background, and download it.
  The "Head vs base" table in `report.md` has the ratios.
- **Comparison against competitors:** the same command without `base_ref`, with the competitors in `systems`:
  - SQLite: `runwick-sqlite,wolverine-sqlite`.
  - Redis: `runwick-redis,wolverine-redis,bullmq-dotnet-redis,bullmq`.
  - PostgreSQL: `runwick-pg,river,pgboss`.
  - The workflow rejects an unknown name and lists the valid ones; check them in `.github/workflows/bench.yml` and
    `eng/bench-compare/ci/run.py`.

**Local A/B (direction only)**

```bash
eng/bench-compare/ab.sh <a/Runwick.Workloads.dll> <b/Runwick.Workloads.dll> <out-dir>
```

Environment: `BENCH_STORE=sqlite|postgres|redis`, `BENCH_ROUNDS`, `BENCH_TESTS` and others; see the script's header. It reads
container CPU from `bench-pg` or `bench-redis`, so start that container first and stop it after. The Workloads DLL is at
`tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll`.

**Steady load with worker kills**

```bash
python3 docs/reports/evidence/stage6/steady-kills/steady_kills.py --store sqlite --rate 100 --out <evidence dir>/steady-100 --no-load-gate
```

- Run it at `--rate 100` and `--rate 500`, about 35 min each.
- For Redis add `--redis 127.0.0.1:56392` (bench-redis). For PostgreSQL add `--conn <connection string>`.
- `--workloads-dll` picks a build, for A/Bs.
- Before a Redis run, empty Redis from the server side: `docker exec bench-redis redis-cli FLUSHALL`. A FLUSHALL from a client
  times out on a large dataset.
- Known: at 500/s the check `refusalsFewAndExplicit` fails on every store, on `main` and at Stage 6 too (0.2–8% refused with
  `local_capacity_exceeded` against a 0.1% bound). The client refuses new offers once finish times reach seconds. It is a known
  limit, not a regression. Judge a change by the other checks (no lost job, every rerun explained by a kill, store drained) and
  by a paired head/base comparison of refusals and finish p99.

**SQLite soak with kills (gate S1)**
- `docs/reports/evidence/stage4/long-runs/part2.py`: 18 minutes, with retained history, cleanup, viewers, a schedule, the outbox
  and two kills.
- It needs the fixture that `part1.py` in the same folder creates. Run `part1.py` first.
- Paths are hard-coded in `lib.py` (`SCRATCH` at line 9 points at an old session's folder; `WORK` is `/tmp/runwick-long-work`).
  Point `SCRATCH` at your evidence folder before running, and commit that change.

**G-2 (about 5 hours)**
- `eng/run-g2.sh <out-dir>`: Core, Outbox and Postgres suites on Docker, then the workloads and the G-2 case table.
- `RUNWICK_TEST_PG` must be unset.
- The Outbox suite's Redis cases need the test Redis above. Without it, `SourceCleanupTests` has 2 failures that are not real.

**SP-029 and the 24-hour soak (P-10)**
- `SP029_SOAK_MIN=1440 eng/run-sp029.sh <out-dir>` runs the P-cases, then the 24-hour soak.
- `SP029_PROFILE=short` is the default and fits a shared host.
- Verdicts are INFORMATIONAL unless `SP029_REFERENCE=1`; do not set it on this host.
- Run it detached through DeepSeek.

**Recoverable runs (Phase 4)**
- `docs/reports/evidence/stage6/recoverable/all.sh`: default and tuned settings on each store, one timing run at a time.

### Phase 2b: Redis thread hops (do this first, before Phase 3)

The user chose this on 2026-12-07 (report, "User decision on the Redis trade-offs"). Redis single adds are 1.6–4.3× behind.
About half of the .NET client's CPU per add is the thread pool waking and spinning: 3.0 work items per add at 1 caller, and 1.6 at
16 callers.

All three hops per add are inside StackExchange.Redis 3.4.20 (`Directory.Packages.props:35`), found by decompiling it:
1. **Writing.** Its writer (RESPite `SwitchableBufferedStreamWriter`) wakes a copy-out loop with asynchronous continuations,
   costing one work item per write when the writer is idle. The synchronous writer can only be chosen through an internal
   setting or the process-wide `DedicatedThreads` feature flag.
2. **Reading.** The read loop (`PhysicalConnection.ReadAllAsync`) completes through the Linux socket engine, which posts to the
   pool. Running it inline needs a process-wide environment variable.
3. **Completing the reply.** The reply task (`TaskResultBox`) runs its continuations asynchronously. The only switch is the
   process-wide `PreventThreadTheft` flag, and that flag also queues a work item.

`ConfigurationOptions.SocketManager` is obsolete and unused in 3.x. Runwick's own layers on the add path add no hops. See the
report sections "Client CPU on Redis" and "Gate R1: closed", and `docs/reports/evidence/stage7/r2-client-profile/profile.md`.

The drain's 7.9 work items per job come mostly from Runwick's own worker code. Cut C trimmed that and gained nothing, because the
drain is bound by one claim at a time (Phase 4).

**(a) Measure first, before changing any product code.**
- For each candidate, measure:
  - thread-pool work items per add and per drained job (dotnet-counters `threadpool-completed-items-count`);
  - client CPU per add (user + system);
  - jobs/s at 1 and 16 callers and in the 16-slot drain.

  Use the method in `r2-client-profile/profile.md`: same bench runs, Redis on `bench-redis`, `FLUSHALL` from the server side
  before each run.
- **Candidates:**
  1. StackExchange.Redis's dedicated-threads and inline-continuation settings, scoped as narrowly as the library allows. Prefer a
     setting per `ConnectionMultiplexer` or per connection; check the 3.4.x source and any newer 3.x release for one. Measure a
     process-wide setting too, but only as a candidate to ask about.
  2. The socket engine's inline completions (a process-wide environment variable), measured only, for the same reason.
  3. A different Redis client for .NET. Its licence must be MIT or Apache-2.0: check the package's licence and its whole
     dependency tree (`eng/check-licenses.sh`, `eng/license-allowlist.txt`), and write the licences into the report. It must
     support everything the store uses: EVALSHA/EVAL, FCALL if `UseFunctions` stays, pipelining, one primary with AOF, and the
     reconnect and fault behaviour that the Redis suite tests. Measure it with a prototype outside the product first, for example
     a small bench calling the same Lua scripts.
- Write the measurements into the report before building anything.

**(b) The keep rule applies as usual.**
- Each candidate that changes product code goes through paired CI with `stores=redis,postgres,sqlite` and
  `systems=runwick-redis,runwick-pg,runwick-sqlite`. PostgreSQL and SQLite are the guard: a change in shared code must not lose
  more than 5% there.
- At least 10% on its own target test (single add at 1 and 16 callers, or the drain), and no loss above 5% anywhere else.
- Otherwise revert it and record it.

**(c) Stop and ask the user before adopting:**
- anything that changes threading for the whole host application (a process-wide flag, an environment variable, a global
  runtime setting);
- any switch to a different Redis client.

Give the user the paired numbers, what changes for users (for example "every StackExchange.Redis connection in your app,
including your own, starts using dedicated threads", or "the package now depends on X instead of StackExchange.Redis"), and the
licence. A setting scoped to Runwick's own multiplexer, with nothing visible outside Runwick, needs no question: it follows the
keep rule.

**(d) If a change is kept, before Phase 3 starts:**
- Redis suite, Contract on Redis, Core;
- `eng/conformance.sh redis`;
- one steady-kills run at 500/s on Redis, judged against a base run as described above;
- the Redis docs page (`redis.mdx`) and spec 22 updated for anything users can see;
- a fresh review of the diff.

### Phase 3: SQLite (plan section "Phase 3")

1. **Audit Wolverine's SQLite durability.** Find its journal mode, its `synchronous` setting, and whether a reply means the data
   is on disk (`eng/bench-compare/wolverine/`). Write a table into the report naming both sides' settings.
2. **`synchronous=NORMAL` as an opt-in profile.** Today only FULL is accepted (`src/Runwick.Sqlite/Store/SqFile.cs:84-111`,
   `SqRunner.cs:816-820`).
   - Add an option to `SqliteOptions.cs`, shaped like the Redis `everysec` option, plus a second acknowledgement profile name.
   - The caller-connection check must match.
   - The docs (`sqlite.mdx`, `delivery-guarantees.mdx`) get a plain warning: a power loss can lose the last commits, but never
     corrupts the file.
   - Off by default. Never change the default.
3. **Per-call cost inside today's schema**, one cut at a time, each through the keep rule:
   - the receipt as one write instead of insert-then-update (`SqRunner.cs:725-737`);
   - the gate reads;
   - the writer-thread hand-off;
   - group commit for finishes across calls (adds already share a transaction, `SqRunner.cs:153-237`).

   Profile first, the way `evidence/stage7/p1d-profile/` and `r2-client-profile/` did. Note that on Redis the per-call caching cut
   gained only 0–6%, because thread-pool hops dominated; check where SQLite's time really goes before you cut.
4. **Gate S1:**
   - SQLite suite;
   - Contract on SQLite;
   - `eng/conformance.sh sqlite`;
   - the `part2.py` soak;
   - steady kills at 100 and 500/s;
   - a `bench.yml` same-host run against Wolverine;
   - a fresh review of the diff by a reviewer who did not write it.

   If a test is still more than 1.3× behind and the profile shows that the stored rows per job are the cause, **stop and ask**
   (section 4) before any new layout work.

### Phase 4: worker defaults, all stores (plan section "Phase 4")

- **Candidates:**
  - `ClaimAhead` and `ClaimsInFlight` (`src/Runwick/Registration/Builders.cs:515-549`);
  - combined finish-and-claim on Redis.

  The drain on every store is bound by one claim at a time, so this is the main lever left for the drain. Phase 1 and Phase 2
  showed that fewer thread hops and fewer commands per claim do not help. Combined finish-and-claim was removed from PostgreSQL in
  1C. On Redis, a lean version was tried (step 3) and reverted (drain16 1.065), so Redis uses the generic path, which remains
  available.
- Measure a matrix per store at 1, 16 and 64 slots: rate, pickup p99, and jobs that ran again after a kill.
- **A default changes only if all of these hold:**
  - at least 10% faster at 1 and at 16 slots;
  - the recoverable runs and the steady load with kills pass with it;
  - no job lost;
  - the re-run window after a crash is measured.

  If a candidate fails qualification, **stop and ask** before changing that default.
- `delivery-guarantees.mdx`, `workers.mdx` and `configuration.mdx` state the new defaults and the re-run window in plain words.
  Rewrite or remove the "fast profile" section of `configuration.mdx` (lines 72-78) if it becomes the default.

### Phase 5: final qualification, documents, release (plan section "Phase 5")

1. **Final runs on the release candidate:**
   - all suites;
   - `eng/conformance.sh` on all stores;
   - G-2;
   - steady kills on all three stores at 100 and 500/s;
   - `SP029_SOAK_MIN=1440 eng/run-sp029.sh` (the 24-hour soak still owed);
   - `bench.yml` same-host for all stores.

   Copy every result into `docs/reports/evidence/stage7/final/`.
2. **Stage report** `docs/reports/queue-stage7.md`:
   - what changed;
   - before and after per test;
   - the comparison table;
   - what each trade-off costs the user;
   - for every unmet target, what it would take.
3. **Documents:** the table "Documents and READMEs to update" in the plan lists every file. Regenerate the docs site with
   `bun run generate:docs` in `docs/Runwick.Docs` and commit the generated files.
4. **Release** (section 6).

## 4. When to stop and ask the user

Stop and ask the user directly in the Codex chat, with the numbers, and wait for the answer, in these cases:

- **The S1 layout decision:** a new SQLite layout (fewer rows per job), or any other new store layout.
- **Any change to the event feed's content.**
- **A default change that fails qualification** (Phase 4), or any change that would weaken a default guarantee.
- **A target still unmet after every approved step for a store.** Name the next trade-off and its expected gain.
- **Anything outside the plan.**

How to ask:
- State the facts first: the test, both sides' numbers and the runner.
- Then give the options, each with its cost to users, and your recommendation.
- Record the question in `docs/plans/stage7-codex-status.md` and set the phase to "waiting for the user".
- Do not start the work in question while you wait. Other independent steps may continue.

**Decided after Phase 2: Redis targets.** Every approved Redis step was done and Redis was still 1.4–4.3× behind. On 2026-12-07
the user chose the thread-hop change (Phase 2b). The script-interface change that sends fewer bytes per call was not chosen; do
not build it.

## 5. Reporting

- **After every step,** update `docs/plans/stage7-codex-status.md` with:
  - phase and step;
  - last result, with numbers and evidence path;
  - next step;
  - anything waiting for the user;
  - a UTC timestamp.

  Keep older entries below the current one as a short log. Commit it with the step's other changes.
- **After every kept or reverted change,** add a section to `docs/reports/queue-stage7.md` like the existing ones: what the
  change was, the paired table, kept or reverted and why, and the evidence path. Write in plain sentences for a person, not in
  spec shorthand.
- **Push `stage7/pg-1b`** after each step, so the work is not only on this host.

## 6. v0.3.0 known issues and the release

**Known issues to carry into `docs/release/v0.3.0-notes.md`** (from G1 and R1; add any you find):
- PostgreSQL: Npgsql "Received unexpected backend message DataRow" was seen once, in a 500 jobs/s run with worker kills on a
  heavily loaded host.
  - It was not reproduced in 3 later runs or in the stress test (`ProtocolDesyncStressTests`, runs only with
    `RUNWICK_DESYNC_SECONDS`).
  - A management read failed; no job was lost.
  - If it comes back, the first fix to try: put the isolation level in a `BEGIN` instead of the `SET` that the one-trip add sends.
- The steady 500 jobs/s workload refuses more than 0.1% of offered jobs with `local_capacity_exceeded`, on every store; v0.2.0
  did the same.
- PostgreSQL throughput targets are not met (the user accepted this on 2026-12-06).
- Redis throughput targets are not met after every approved step (gate R1). The user's decision on the next trade-off may change
  this.
- Two minor review notes from G1:
  - `dispatch_one_v1` sends no wake inside its transaction, so a new job can wait for the next poll (latency only);
  - `PreparedEnvelopeCodec`'s pooled buffer is not returned when encoding throws.
- PostgreSQL layout 2 needs a fresh store; there is no in-place upgrade from v0.2.0 (`upgrades.mdx`).

**Known flaky tests, and how they are judged.** A failure counts as a flake only if it passes when rerun alone and does not
reproduce in a run of 10 or more on head and on base. Record it in the report.

| Test | Store | Status |
|---|---|---|
| ScheduleCaseTests, hosted-scheduler timeout | PostgreSQL | timing flake |
| PlanGuard `Only_driver_owned_function_calls_run_the_guard` | PostgreSQL 16 | flake, cause not known |
| RAB-04 lock timeout under conformance load | PostgreSQL | passed 15/15 on the branch and 15/15 on `main` |
| CAP-10 `CapacityFaultTests` timeout | Redis, seen once in CI | 0 of 50 local runs failed on the branch and `main` |
| The 4 Contract "No data found" theories on Redis | Redis | not flakes: listed in `norows.csv` |

Two earlier "flakes" were product bugs, now fixed: FC-11 and OUTBOX-09 (report, "Known flaky tests"). Treat a new intermittent
failure as a possible bug until shown otherwise.

**Release steps** (Phase 5, after the final runs pass and the report and docs are done):
1. Set the version to `0.3.0` in `Directory.Build.props` (line 15).
2. Write `docs/release/v0.3.0-notes.md`: what changed, the PostgreSQL fresh-store upgrade, the opt-in durability options, the
   measured standing against the competitors, and the known issues above.
3. Update `docs/release/release-checklist.md`; its version line is stale.
4. Run the local checks: `eng/check-package-graph.sh`, `eng/check-release.sh`, `eng/check-licenses.sh`,
   `dotnet test tests/Runwick.Core.Tests --filter Item=SP-030`, `eng/smoke-package-install.sh linux-x64` and
   `eng/smoke-cli-publish.sh linux-x64`.
5. Fast-forward local `main` to the release commit. Show the user the summary and **ask before pushing**: pushing `main` and the
   tag publishes to NuGet.
6. Push `main`, then the tag: `git push origin main` and `git push origin v0.3.0` (tag `v0.3.0` on the release commit).
7. Watch `release.yml` with `gh run watch <id> -R adzamkomladev/runwick --exit-status`.
8. Confirm the 13 packages show version 0.3.0 on nuget.org.
