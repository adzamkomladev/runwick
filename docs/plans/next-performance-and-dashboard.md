# Runwick: the next plan, speed and dashboard

25 December 2026 · proposed · starts from v0.4.0 (`ddf9d55c`)

This is the one plan to work from. It combines the [23 December performance plan](performance-after-v0.4.0.md), the later code and research review, and a redesign of the dashboard. The 23 December file stays as the detailed test manual: exact commands, source reviews and test protocols.

## In short

1. **Workflows are the slow part, and we know why.** On PostgreSQL, a one-step workflow takes about 20 separate trips to the database, one run at a time. Ordinary jobs already share trips and commits. Giving workflows the same treatment is the main speed work.
2. **One small fix is ready now.** An index on the workflow table contains a timestamp that changes on every save. That forces PostgreSQL to do extra index work each time. Removing it is a small change, and a probe confirmed the effect.
3. **The dashboard shows too much and explains too little.** The run page becomes one picture of the process: every step is a box you can click, steps still to come are dashed, and you can stop a run before a chosen step. Everything else moves one click away.
4. **Fix the benchmark first.** It currently runs workflows with 2 store calls at a time, while the product ships with 8. Until that is fixed, we cannot trust a before-and-after number.

[Open the clickable mock-up of the new run page](dashboard-run-page-mockup.html). Its timings are made up.

## Order of work

Speed and dashboard work can run side by side, because they touch different files until D4 and D5.

| When | Speed | Dashboard |
|---|---|---|
| **First** | S1 fix the benchmark and freeze the starting numbers | D1 sidebar keeps its place |
| **v0.4.1** | S2 SQLite stalls and refused work · S3 index fix | D2 new run page with the process map · D3 expected steps |
| **v0.4.2** | S4 one trip per save · S5 share commits between runs · S6 Redis single save | D4 show what is running now · D5 stop before a step |
| **v0.5** | S7 worker and queue speed · S8 long-running load | D6 calmer pages everywhere else |
| **Before each release** | S9 full confirmation | Browser, keyboard and phone checks |

A stage can ship without waiting for the other column.

---

# Part 1: Speed

## Where we stand

**Workflows compared with ordinary jobs.** Older run (`63a98ca7`) on a shared machine, using the 2-call setting. Longer runs count newly saved steps per second.

| Store | Jobs/s | One-step runs/s | 1 step | 10 steps | 100 steps | Gap to the one-step target |
|---|---:|---:|---:|---:|---:|---:|
| PostgreSQL | 610.7 | 31.9 | 5.5% | 18.8% | 24.2% | about 13.6× |
| Redis | 580.7 | 52.8 | 9.1% | 34.9% | 47.9% | about 8.2× |
| SQLite | 697.5 | 136.1 | 19.5% | 81.7% | 124.9% | about 3.8× |
| **Target** | | | **75%** | **100%** | **100%** | |

**Ordinary jobs compared with the fastest rival.** Runwick / rival, jobs per second, same machine, v0.3.0 candidate.

| Store | Add, 1 caller | Add, 16 callers | Bulk add | Drain, 16 slots | Refused at 500/s |
|---|---:|---:|---:|---:|---:|
| PostgreSQL (River) | 788 / 2,257 | 2,252 / 8,741 | 7,956 / 52,144 | 1,889 / 8,479 | 0.38% |
| Redis (BullMQ, Wolverine at 16 callers) | 1,297 / 3,292 | 4,805 / 20,023 | 8,601 / 17,363 | 2,622 / 9,225 | 1.65% |
| SQLite (Wolverine) | 855 / 2,395 | 2,405 / 2,651 | 4,730 / — | 2,393 / 1,472 | 27.3% |

The rivals do not all give the same guarantees: BullMQ trims finished history, and the SQLite rival used a weaker disk setting. The refusal figures come from separate 30-minute runs with worker crashes. You accepted the remaining PostgreSQL job gap on 6 December in order to keep every guarantee, so this plan does not trade guarantees for speed.

## What costs the time

Read from the current code:

| Finding | Why it matters |
|---|---|
| **About 20 trips per one-step run on PostgreSQL.** Claiming the run takes about 7, saving the step about 6, finishing about 7. | Each trip waits for the network and holds the run's lock longer. |
| **Workflow SQL is planned again on every call.** Job SQL lives in database functions, whose plans are cached. | Extra database CPU on every trip. |
| **A changing timestamp sits in an index.** `updated_at` is in `wf_runs_active_ix` and changes at every save. | PostgreSQL cannot update the row in place, so it writes new entries in the row's other indexes too. |
| **Nothing is shared between runs on PostgreSQL.** Each save is its own commit. | The disk flush at commit is paid once per run and step. SQLite already groups up to 16 writes. |
| **Finishing updates the same row twice**, and a brand-new run still loads a history it cannot have. | Work that can simply be removed. |
| **Workflow saves use the same 8 slots as callers adding jobs** (PostgreSQL). | Busy workflows can slow or refuse new jobs, and the reverse. |
| **Redis reads, then writes, in two scripts** and retries if anything changed in between. It rewrites the whole run record each time. | More commands, plus wasted work under contention. |
| **Some wake-up messages are sent inside the transaction.** | PostgreSQL makes such commits queue behind one another. |

### What the probe showed

I tested one checkpoint on a throwaway PostgreSQL 18 database with the real workflow tables ([scripts and raw numbers](../reports/evidence/checkpoint-probe-2026-12-25/README.md)).

| | Updated in place | Log written per save | Saves/s, run 1 | Saves/s, run 2 |
|---|---:|---:|---:|---:|
| Today, 6 trips | 0% | 2.7 KB | 1,233 | 2,601 |
| One call | 0% | 2.6 KB | 2,475 | 4,366 |
| 16 runs per commit | 0% | 2.6 KB | 5,974 | 6,693 |
| One call + index fix | 100% | 2.2 KB | 2,854 | 5,785 |
| 16 runs per commit + index fix | 100% | 2.2 KB | 7,578 | 8,524 |

The first two number columns repeated in both runs. **Treat the speeds as direction only.** The machine was very busy, "today" itself doubled between runs, and the grouped rows used a different number of clients. On its own, the index fix was faster in one run and slower in the other. The probe suggests that sharing commits is the largest lever, with one call per save next.

## S1. Fix the benchmark and freeze the starting numbers

- [ ] Teach `eng/bench-compare/wf22.sh` and `wf22-summary.py` to set and check the number of store calls. Use 8 for product numbers and keep the old 2-call profile for history. Add failing examples: swapped settings, missing runs, broken controls.
- [ ] Record the real settings, commit, file hashes, machine load and server version with every result.
- [ ] Keep three questions apart: did ordinary jobs get slower since v0.3.0, how do workflows compare with jobs in one build, and did this patch help?
- [ ] Rerun the job comparison against v0.4.0: single adds at 1, 16 and 64 callers, bulk and bulk-100, drains at 1, 16 and 64 slots, steady 100/s and 500/s.
- [ ] Run the same build against itself. If the noise hides a 5% loss, fix the setup before judging small gains.
- [ ] Write down one scorecard per store before tuning: minimum rate, longest acceptable waits, and why.

**Done when** identical builds agree and every job and run is accounted for.

*A quick smoke check on 23 December (one run each, noisy host) gave PostgreSQL 23.9 → 53.3 one-step runs/s when moving from 2 to 8 calls, Redis 42.6 → 68.0, and SQLite 96.1 → 55.5. This is not a verdict, but it shows the setting matters.*

## S2. Stop refusing work, starting with SQLite

A one-hour mixed test refused 7 of 14,400 requests on SQLite, and a separate long test failed waiting for the writer. We do not know yet what held it.

- [ ] Trace one request from the caller to the confirmed finish on all three stores, with the time spent at each stop.
- [ ] Use `eng/bench-compare/wf-sqlite-writer.py` to find who holds the SQLite writer.
- [ ] Fix the cause found. If large groups hold it, limit groups by bytes as well as count. If it is log clean-up, test smaller, more regular clean-ups. If the wait comes earlier, fix the slot limit.
- [ ] On PostgreSQL, test moving workflow saves off the slots used for adding jobs.

**Done when** the mixed hour passes on every store: all 14,400 accepted and finished, and at least 14,138 of the 14,280 measured ones finished inside the window. SQLite workflows stay marked experimental until then.

## S3. Take the timestamp out of the index

- [ ] New migration for PostgreSQL that rebuilds `wf_runs_active_ix` without `updated_at` and leaves free space on each page. Released migrations stay untouched.
- [ ] Try the same on SQLite, which has the same index. Its storage works differently, so measure it separately.
- [ ] Check the one query that used the timestamp there: the "oldest waiting run" gauge. Give it a bounded alternative if it slows down with 100,000 parked runs.

**Done when** step saves are nearly all in-place in the real workload (claims and finishes change the run's state, so they are not), log volume falls, and the gauge stays within its time budget. Small change.

## S4. One trip per save on PostgreSQL

- [ ] Move claim, save and finish for the plain case into database functions, each sent together with its commit. The same trick on adding jobs gave 1.53–1.66× in Stage 7.
- [ ] Combine the two finish updates, and skip the history load on a run's first activation.
- [ ] Send wake-up messages after the commit wherever Runwick owns the transaction. Polling remains the safety net.
- [ ] Leave retries, compensation, caller-owned transactions and unknown commit results on their current paths at first.

**Must still hold:** wrong or expired owner refused, early signals kept, and the same answer after a lost reply. **Done when** S4 passes the keep-or-revert rule below.

## S5. Share commits between runs

This is the change I expect most from. When several workflows are saving at the same moment, put those saves in one transaction. Each run keeps its own ownership check and its own result. Nobody waits for a group to fill: it takes only what is already queued.

This keeps today's promise. A step is still on disk before the code after it continues. Ordinary job completion and SQLite already work this way. A Microsoft research engine, [Netherite](https://arxiv.org/abs/2103.00033), built around this kind of batching with partitioned state, reported up to 7.5× the throughput of the engine it replaced. That is their system, not a forecast for ours.

- [ ] Group saves first, then finishes, then claims. Measure each one separately.
- [ ] Lock runs in a fixed order, so two groups cannot block each other.
- [ ] One bad run must fail alone, without failing its group.
- [ ] After a lost commit reply, look up each run's result separately.
- [ ] Limit groups by count and bytes, so one large result cannot delay small ones.

**Done when** throughput rises at 16 slots with no slower single run at 1 slot. S4 and S5 together may still miss the 75% target. If so, publish the remaining cost and take the next largest item.

## S6. One script per save on Redis

- [ ] Measure slot wait, script time, retries, disk time and bytes first.
- [ ] For a plain successful step, check and write in one script. Everything else falls back to the current path before writing anything.
- [ ] Store fast-changing fields separately, so the whole run record is not rewritten each time.
- [ ] Stop if lease renewals or other work get slower: a running script blocks the rest of Redis.

## S7. Workers and ordinary jobs

| Idea | What we know | Next step |
|---|---|---|
| **Two claims at once, without extra reserved jobs** | 0.999× / 1.238× / 1.186× on PostgreSQL at 1 / 16 / 64 slots. A crash strands no extra jobs. | Give it its own test run. Best candidate for a new default. |
| **Claiming ahead** | 1.24× / 1.60× / 1.21× on PostgreSQL and 1.57× / 1.72× / 1.27× on Redis. It caused a few refusals, and a crash can hold jobs for 65–83 s. | Switch it off automatically when finishes back up. Return jobs that never started. |
| **PostgreSQL bulk add** | Four filters run even when every job is new. | Skip them only when that is guaranteed. Compare 1, 100 and full-size batches. |
| **Redis queue selection** | It may read jobs this worker cannot run. | Count them first. Add a filter only if they dominate. |
| **Finish writes** | Job results are checked and written in separate passes. | Combine only what comes after each job's own decision. |
| **Splitting a very busy queue** | DBOS reported [12,100 → 30,600 workflows/s](https://dbos.dev/blog/benchmarking-workflow-execution-scalability-on-postgres) from one queue to many partitioned ones, on a 96-core server. | Later, and only if workers are seen fighting over the front of one queue. |
| **.NET 11 async and Npgsql 11** | The new runtime cuts the cost of async calls. The old driver bug with automatic preparation is still open. | Try both on a branch. Keep automatic preparation off. |

New worker defaults have a higher bar: at least 10% faster at both 1 and 16 slots, no harm at 64, no failed adds, and at most 0.1% refusals in the crash tests at 100/s and 500/s.

## S8. Long-running load

- [ ] **Capacity.** Raise the rate until something is refused or the queue grows, then narrow it down to within 10%.
- [ ] **Parked runs.** Waking runs with 100,000 parked should be at most 20% slower than with 1,000. One earlier PostgreSQL pair was 59% slower.
- [ ] **Replay.** No trip per saved step when a run resumes. Ten times more old history may add at most 10%. If decoding dominates, try a size-limited cache that always checks the version first.
- [ ] **People watching.** 20 dashboard viewers may cost at most 10% of throughput. Pages: 95% within 250 ms, 99% within 1 s.
- [ ] **Recovery.** Push to 150% of capacity, kill a worker, replace it, and confirm that everything drains.

## S9. Confirmation before a release

One build passes every item below, and the results are published including misses:

- Ordinary jobs keep at least 95% of their speed, with waits at most 10% longer.
- Workflow ratios and capacity are measured per store and never averaged together.
- Full test suites, crash and outage tests, and 24-hour runs with recovery drills on each store.
- Telemetry costs at most 10% and keeps a safe lease margin.
- No lost saved work, no write from a former owner, nothing unaccounted for. One failure here stops the release.

The pre-release runs you cancelled stay cancelled. These are new runs.

## Rules for every speed change

- **Keep** a change if its main number improves by at least 10%, nothing else loses more than 5%, and all safety checks pass. Otherwise revert it.
- Five alternating before-and-after pairs to screen, seven new pairs to confirm. Name the main number before starting.
- One change per experiment, one timing test at a time. Noisy result: "inconclusive", never "pass".

**Closed unless new evidence appears:** staged COPY, weaker disk settings, client-only allocation cuts, SQLite wake changes, and fetching the next job during a finish (only helped with one slot). An adaptive limit controller waits until simple limits are shown to fail.

---

# Part 2: Dashboard

## What is wrong today

I ran the sample dashboard and checked your points:

| You said | What I found |
|---|---|
| The sidebar jumps back up | **Confirmed.** Scrolled to 311 px, clicked Retention, back at 0. Every page builds its own sidebar, so a click throws the old one away. |
| I can't see the steps as elements | A graph exists, but it is two clicks deep (Waterfall, then Graph). It has plain text boxes, no real connecting lines, no waits, and nothing about what comes next. |
| Too much at once | A waiting run with **one** step shows 12 fields, 14 buttons, 4 tabs and 3 side cards. "Waiting" appears in five places. The list page adds two full search forms below the table. |
| Pause and resume, but flat | You can pause only a whole run. Step actions exist (retry, enter a result, rerun from here), but they sit on a separate page. |

## The design rule

**Each page answers one question. Details open when you ask for them.** For the run page, the question is "where is this process, and does it need me?"

Your earlier dashboard rules still hold: loading placeholders shaped like the real page, exact counts, a row of key numbers on list pages, our own inputs, no visible scrollbars.

## D1. The sidebar keeps its place

- [ ] Use one shared frame for the sidebar and header, and swap only the page inside it. This also stops the sidebar from redrawing on every click.
- [ ] Keep the loading placeholders and the live indicator working.
- [ ] Browser test: scroll the menu, click an item, same scroll position and same element.

## D2. The run page becomes a process map

- [ ] **Top:** name, state, one plain sentence ("Waiting for someone to approve this order") and one main button for what is needed now. Other actions go in a menu.
- [ ] **Middle:** the map. Steps, waits, sleeps, child workflows and the end are boxes with real lines between them. Parallel steps sit side by side. Large fan-outs collapse into one box with a count.
- [ ] **Click a box:** a side panel opens with its state, time, attempts, result and step actions. The separate step page goes away, and links open the map with that step selected.
- [ ] The map shrinks to fit and wraps on long workflows, top to bottom on a phone. No sideways scrolling.
- [ ] **Second view:** a timeline of the same steps, for "what took so long?".
- [ ] **Run details**, closed by default: IDs, version, history, audit and related runs.
- [ ] A list view of the same steps for keyboards and screen readers. State is never shown by colour alone.

We draw the lines ourselves from the step links Runwick already records. The usual graph libraries do not fit your MIT/Apache rule.

## D3. Show the steps still to come

Workflows are ordinary code, so Runwick cannot know the future for certain. It can learn from earlier runs.

- [ ] Take recent finished runs of the same workflow and version, and draw their remaining steps as dashed boxes with the usual time.
- [ ] Mark steps that only sometimes happen, such as "in 12 of 20 runs".
- [ ] For the first run of a new version, say that there is no history yet.
- [ ] Show the same map on the Definitions page, so you can see a workflow's steps without opening a run.
- [ ] Limit the history read and cache it per version, so viewers do not slow workers.

Reading step names out of the code at build time could come later, if learning from runs is not enough.

## D4. Show what is running now

Today a step is normally saved only when it ends, so the dashboard cannot tell which one is running.

- [ ] Send the running step's name along with the lease renewal the worker already makes. No extra write per step.
- [ ] Very short steps will finish before they show as running. The map then goes straight to "done".

## D5. Stop before a step

- [ ] Choose "Stop before this step" on a step that has not started. The run stops there, shows it clearly, and continues when you press Resume.
- [ ] **A step that is already running is never frozen.** It may be halfway through charging a card. It finishes, and the run stops at the next step.
- [ ] If the step starts just before your click arrives, the dashboard says so.
- [ ] Same permissions and audit trail as pausing a run. Works on all three stores.
- [ ] Runs without a stop pay no extra trip: the check travels with the existing claim and save.

D5 changes the engine, so it needs the same safety tests as the speed work. Build it after S4, because both change the same calls.

## D6. Calmer pages everywhere else

- [ ] **Workflows list:** one search box, with extra filters behind a button. Bulk buttons appear only when rows are selected.
- [ ] **Overview:** first "is anything wrong?", then one chart. Counts that are zero stay quiet.
- [ ] **Menu:** Overview, Workflows, Jobs, Queues, Schedules and Workers stay visible. Store, Pools, Scaling, Audit, Retention and Settings fold under System. Runs, Definitions and Compare become tabs of the pages they belong to.
- [ ] Replace the remaining built-in browser dropdowns with our own component.

## How we know the dashboard is better

- Someone new to it can say within five seconds where a run is and what it needs.
- The waiting-run page shows at most two buttons outside the map, down from 14.
- Every step action is at most two clicks from the run page.
- 100 parallel steps stay readable. It works on a phone, with a keyboard, and with reduced motion.
- The existing browser tests are updated and pass. The browser tool here is 0.1.26 while the test script requires 0.1.22, so fix that first.

---

# What needs your decision

| Question | My recommendation |
|---|---|
| Is "stop before a step" what you want from pausing steps? | **Yes.** Stopping in the middle of a step is not safe. |
| May workflow code run ahead while a step is still being saved? It would shorten each workflow, but today's rule says "saved first, then continue", and code that does its own I/O between steps could be exposed. | **Not now.** Do S4 and S5 first; they keep the rule. In the research above, running ahead mainly cut waiting time and added only 6–13% throughput. |
| Should a new worker default ship if it is faster but refuses a few more jobs? | **No.** Keep it opt-in until it passes the crash tests. |

# Risks

- **The speed targets may not be reachable** without weakening a guarantee. If so, we publish the miss.
- **Sharing commits touches the most sensitive code.** A mistake could lose or repeat a step, so it lands alone and goes through the crash tests.
- **Learned steps can be wrong** when a workflow branches. They must always look different from what really happened.
- **This machine is noisy.** Final numbers need a quiet one.

# Sources

[Netherite paper](https://arxiv.org/abs/2103.00033) · [DBOS workflow benchmark](https://dbos.dev/blog/benchmarking-workflow-execution-scalability-on-postgres) · [DBOS on wake-up messages](https://dbos.dev/blog/postgres-listen-notify-scalability) · [Graphile Worker performance](https://worker.graphile.org/docs/performance) · [.NET 11 runtime](https://learn.microsoft.com/en-us/dotnet/core/whats-new/dotnet-11/runtime) · [Npgsql driver fix, still open](https://github.com/npgsql/npgsql/pull/6772) · run pages studied: [Inngest](https://www.inngest.com/docs/platform/monitor/traces), [Trigger.dev](https://trigger.dev/changelog/run-page-timeline), [Temporal](https://temporal.io/blog/lets-visualize-a-workflow), [Vercel](https://vercel.com/changelog/redesigned-trace-viewer-for-vercel-workflows). Reviews of Durable Task SQL, River, Oban, pg-boss, BullMQ, RocksDB and Netflix's limiter are in the [23 December plan](performance-after-v0.4.0.md#4-borrow-algorithms-where-the-profile-supports-them).
