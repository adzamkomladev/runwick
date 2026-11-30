# Stage 4, PostgreSQL drain

28–29 November 2026 · PostgreSQL in a container, data on tmpfs · [Plan](../plans/queue-throughput-stage-4-plan.md) · [Method](queue-stage3-harness.md) · Evidence: [P1 settings](evidence/stage4/postgres-p1/), [P2 trace](evidence/stage4/postgres-p2-trace/report.md), [P3 and P5 runs](evidence/stage4/postgres-p3-p5/), [P4 proof test](evidence/stage4/postgres-p4/test-output.txt), [safety checks](evidence/stage4/safety/)

"Drain" means how fast one worker empties a backlog of 20,000 ready 1 KiB jobs with a no-op handler. A finish counts only once PostgreSQL has stored it. Every timed run below confirmed all 20,000 finishes and had 0 duplicate handler calls.

**How to read the numbers.** The host is a shared 8 vCPU machine. Each run waited for the CPU to be at least 80% idle. The default settings and the candidate ran in alternating order in the same round, 7 rounds each. The "paired ratio" is the median of candidate ÷ default over those pairs, so it can differ from the ratio of the two medians. Ranges are the lowest and highest pair. Because the data is on tmpfs, nothing waits for a disk flush; the relative results carry over to disk better than the absolute jobs/s.

## P1. The existing fast-worker settings

No new code. Claim ahead (claim extra jobs that wait in memory for a free slot) and claims in flight (ask for more jobs while the previous request is still out) already exist and are opt-in. Buffered finish (start the next job before PostgreSQL confirms the last finish) is already on by default on PostgreSQL, so both arms have it.

| Settings | 16 slots: default → setting, jobs/s | 16 slots: paired ratio | 64 slots: default → setting, jobs/s | 64 slots: paired ratio |
| --- | ---: | ---: | ---: | ---: |
| 2 claims in flight | 497 → 868 | 1.60× (0.79–3.55) | 970 → 1,980 | 1.82× (1.31–2.20) |
| Claim ahead 16 + 2 claims in flight | 531 → 1,290 | 2.77× (1.72–3.17) | 979 → 1,907 | 1.57× (0.94–4.04) |
| **Claim ahead 32 + 2 claims in flight** | 438 → 1,459 | **3.17×** (2.73–4.72) | 1,226 → 2,047 | **1.70×** (1.10–3.57) |

The last row is the measured fast profile. It is the only setting with every pair above 1.0× at both slot counts; at 16 slots its worst pair was still 2.73×.

What else the runs show:

- **No duplicates**, and leases were never close: the smallest lease margin was about 299 s.
- **Bigger calls.** At 16 slots the fast profile carried about 16 jobs per claim (default about 8.4) and 29.5 jobs per finish (default about 17). At 64 slots both arms already fill a claim of 32, which is why the gain is smaller there.
- **Jobs wait a little longer in the worker.** The slowest 1% of claimed jobs waited 4.7 ms for a free slot at 16 slots (default 3.9 ms) and 6.7 ms at 64 slots (default 4.9 ms).
- **Noise.** The default arm itself swung widely (for example 309 to 579 jobs/s within one block), so single pairs range far. Five of the six blocks started at a 1-minute load above 4 (4.7 to 8.0); the per-run idle check still passed.

## P2. Where the drain time goes

A clean trace on a private PostgreSQL 18.7 server: counters reset after seeding, then one drain at 16 slots with the defaults and with the fast profile, 3 rounds each. The full write-up is the [P2 report](evidence/stage4/postgres-p2-trace/report.md). The table splits the server's time and WAL (the write-ahead log, which is what PostgreSQL writes to make each change durable) per finished job:

| Part of the work | Defaults: server time per job | Share | Fast profile: server time per job | Share | WAL per job, defaults / fast |
| --- | ---: | ---: | ---: | ---: | ---: |
| Receipt admission | 0.614 ms | 23.8% | 0.430 ms | 25.3% | 781 / 687 B |
| Decided trigger | 0.320 ms | 12.4% | 0.222 ms | 13.1% | 0 / 0 B |
| Claim | 0.897 ms | 34.8% | 0.556 ms | 32.4% | 3,464 / 3,648 B |
| Finish | 0.580 ms | 22.5% | 0.419 ms | 23.6% | 3,274 / 3,623 B |
| Other (gates, startup) | 0.167 ms | 6.5% | 0.092 ms | 5.4% | 34 / 23 B |
| **Total** | **2.577 ms** | | **1.719 ms** | | **7,554 / 7,973 B** |

In this trace the fast profile drained at 1,603 jobs/s against 479 for the defaults.

What the trace found:

- **Receipts do not shrink with batching.** Every command leaves a durable receipt so a retry gets the same answer. Every finished job has its own Finish receipt, so the receipt work and the decided trigger (the check that each receipt was decided before commit) happen once per job however big the batches are. Claim ahead removes most claim receipts but none of the 20,000 finish receipts. Together they are 36% of server time with the defaults and 38% with the fast profile, more than claim alone.
- **WAL comes mostly from claim and finish**, about 90% of the 7.5 to 8.0 kB per job. Each job row is updated twice (claim and finish) and none of those updates can reuse the same page. Receipts are only about 10% of WAL.
- **Full-page images appear only after a checkpoint.** In the normal runs there were 4 to 8 per drain (about 3 bytes per job). With a checkpoint forced between seeding and draining, they added 2.37 kB per job and WAL rose by 25%. It is a cost of where the drain falls in the checkpoint cycle, not a fixed cost per job.
- **The second write of the attempt row** (recording resource usage after the attempt is already closed) is about 10 to 12% of drain WAL (817 B per job in that one statement) but only about 0.08 ms per job of server time. That made P3 a storage saving, not a speed fix.
- **No lock waits and no commit waits** in the main runs. On tmpfs a commit costs nothing to flush; on a disk it would.

**The planning observation, and its caveat.** The store tells PostgreSQL to plan every statement afresh on every call (a deliberate earlier choice). In one extra round with planning measured, the two small per-receipt checks were each planned on every call, at about 0.2 ms each, about 0.4 ms per job against 0.03 ms of actual execution. That looked like a quarter of the fast profile's server time. The caveat: that round ran while the host was under load (its drain took 26 s instead of about 12), so the planning milliseconds were inflated. The call counts were exact; the times were not. P5 tested this and found the real effect was too small to see.

## P3. Write usage when the attempt closes: saves storage, misses the latency gate; removed

Finish now can write resource usage in the same update that closes the attempt, instead of updating the closed row a second time. It was migration 0031, picked by an internal switch, off by default. After the long runs below it was removed again, so no unused migration ships; the code stays on branch `codex/stage4-p3`. Replies, receipts, rows and lock order are unchanged.

7 rounds, tmpfs, 16 slots, default worker settings, usage recording on in both arms:

| Measure | Default → usage at close | Paired ratio |
| --- | ---: | ---: |
| WAL per job | 7,683 → 7,186 B | 0.935× (0.932–0.941) |
| Jobs/s | 613 → 597 | 1.044× (0.779–1.079) |
| Slowest 1% wait for a free slot | 3.04 → 3.15 ms | |

| Gate | Result |
| --- | --- |
| At least 2.5% less WAL per job | Met: 6.5% less, and every pair agreed |
| p99 no more than 5% worse | Met on the wait for a free slot (+3.6%). The slowest 1% from handler return to stored finish went from 95 to 103 ms (+8%), but that number swung from 69 to 119 ms between rounds of the default arm alone. |

This is a storage saving, about 500 bytes less WAL per job. It is not a speed change.

- **Tests.** The PostgreSQL suite first passed 436 of 437. The one failure was a test setup that rolls the schema back to revision 29 and did not yet know about 0031; it was fixed. The contract suite passed 533 of 533. The reviewer found no bugs.

### Long runs

Four more blocks, each started on a quiet host, every job confirmed, no duplicates. [Raw runs and the full write-up](evidence/stage4/postgres-p3-long/).

| Block | WAL per job | Slowest 1% wait for a slot | Slowest 1% handler return → stored finish |
| --- | ---: | ---: | ---: |
| Memory, 64 slots, 7 rounds | 8,086 → 7,365 B (−8.9%) | +7.6% | −2.9% |
| Memory, 16 slots, fast profile, 7 rounds | 7,943 → 7,398 B (−6.9%) | +31.8% | +24.1% |
| Disk, 16 slots, 3 rounds | 7,664 → 7,183 B (−6.3%) | +2.4% | **+20.0%, worse in 3 of 3 rounds** |
| Disk, 64 slots, 3 rounds | 8,056 → 7,329 B (−9.0%) | −28.7% | +27.3% |

The storage saving holds everywhere: 6 to 9% less WAL per job. But no block clears the latency gate on both p99s, and the steadiest one (disk, 16 slots) shows the finish confirmation getting slower in every round. Throughput moved up to 3× within a single arm on this shared host, so the speed numbers are not trusted either way. **Verdict: P3 is removed.** It saves storage but costs finish latency, and the gate says latency must not get more than 5% worse.

## P4. Receipt batching: proof test, stopped here

Batching the receipt inserts of a FinishMany call (admitting them as a group instead of one ID at a time) could make a lower-ID command wait behind a higher one, and change what a later retry sees. The test (`ReceiptBatchOrderTests`, branch `codex/stage4-p4`, test only, no product SQL change) holds the middle ID H in a second session and compares both ways for every item. All 4 tests passed.

| Case | Lowest ID | Held ID | Highest ID |
| --- | --- | --- | --- |
| The lowest ID's deadline expires during the wait | Same: expired both ways | Same | Same |
| The other session commits the lowest ID in the other class first | **Differs:** Applied one ID at a time; CommandConflict when grouped | Same | Same |
| The session holding the middle ID rolls back | Same | Same | Same |
| A receipt that was never decided tries to commit | Rejected both ways (RWR01) | | |

Why the second case differs: one ID at a time, the lowest ID is admitted before the held ID is released (33 ms earlier in this run), so it wins. Grouped, it waits behind the held ID, the other session gets there first, and the item ends as a conflict with no effect. So grouped admission changes a result the user can see.

As the plan says, P4 stops here. Any change to the receipt protocol needs the user's approval.

## P5. Cached plans for the two per-receipt checks: dropped

The idea came from the P2 planning observation. Migration 0032 lets the two per-receipt checks keep one cached plan instead of being planned on every call; claim and finish keep fresh plans. Branch `codex/stage4-p5`, behind an internal switch, not merged.

- **It did what it set out to do.** In a test container the two checks went from one plan per call to one plan in total. The full PostgreSQL suite passed 442 of 442.
- **It did not make the drain faster.** 7 rounds, tmpfs, 16 slots:

| Worker settings | Default → cached plans, jobs/s | Paired ratio | WAL paired ratio |
| --- | ---: | ---: | ---: |
| Defaults | 656 → 619 | 0.934× (0.898–1.140) | 0.998× |
| Fast profile | 1,406 → 1,647 | 1.050× (0.498–2.130) | 0.993× |

Removing the plans did not speed up the drain, and WAL did not change. The 0.4 ms per job of planning that the trace showed was mostly the host being busy at the time, not real cost. P5 is dropped; the branch is kept.

**A discarded run.** The first P3 and P5 run was thrown away because another project had the host heavily loaded (load averages up to about 87 over 15 minutes; four runs could not even find an idle CPU). It gave 0.84× for P3 and 1.33× for P5, both just noise. Its log is kept as [noisy-first-run-log.txt](evidence/stage4/postgres-p3-p5/noisy-first-run-log.txt). The numbers above come from a re-run that waited for a quiet host first.

## Safety with the fast profile

Claim ahead 32, 2 claims in flight, buffered finish, 16 slots (4 for cancel), compared with the defaults. Full details are in the [safety summary](evidence/stage4/safety/summary.md).

| Check | What it does | Default settings | Fast profile |
| --- | --- | --- | --- |
| Kill the worker | Kill a worker mid-drain, let a second worker finish | Passed: 16 jobs run twice, none lost | Passed: 48 jobs run twice, none lost |
| Cancel | Cancel jobs, including ones waiting in the worker | Passed | Passed, with the strict check that no handler starts after a cancel. 32 of the 44 cancels hit jobs waiting in the worker; none of them ran. |
| Two workers | Two workers on one queue: does one starve the other? | Jobs split 50.5/49.5 | Jobs split 50.7/49.2 |
| Mixed | Short and slow handlers together | Passed, no misses | Passed, no misses |
| Steady 100 jobs/s | Pickup delay at a fixed arrival rate | Passed | Passed |
| Steady 500 jobs/s | Same, at 500 jobs/s; the bar is 95% finished in the window | Failed 3 of 3 (56% to 64% finished, pickup p99 23 to 28 s) | Failed 3 of 3 (65% to 71% finished, pickup p99 17 to 21 s) |

What this means:

- **Crash safety held.** Every job that ran twice had no stored finish when the worker died. No accepted job was lost in any run.
- **Cancel held.** As on the other stores, this depends on the worker fix made during Stage 4: before a job that waited for a slot starts, the worker renews its lease once and learns whether it was cancelled.
- **Two workers share evenly** with either setting.
- **500 jobs/s is a capacity limit, not a safety fault.** One worker with 16 slots cannot keep up with 500 jobs/s on PostgreSQL with either setting. Nothing accepted was lost, and the fast profile fell behind less. Two of the three repeats per setting started at a higher host load (1-minute load 12.9 to 22.6).

## Long runs

With 50,000 finished jobs kept, PostgreSQL drained a fresh 20,000-job backlog at the same speed or faster (0.95× to 1.13× across slots and settings). Every job was confirmed with no duplicates. Details: [Stage 4 long runs](queue-stage4-long-runs.md).

## Decisions and open items

- **Removed:** P3, usage at close. 6–9% less WAL per job, but finish confirmation p99 got worse (+20% on disk at 16 slots, every round). Migration 0031 was taken back out so no unused schema ships; the code is on branch `codex/stage4-p3`.
- **Dropped:** P5 (no speed gain). The branch is kept.
- **Stopped at the proof:** P4. Grouped receipt admission changes a visible result.
- **Decided, 29 November:** keep the defaults; the fast profile stays an opt-in. Reason: it lets one worker hold jobs another could run. Earlier open question was whether to make the fast profile (claim ahead 32, 2 claims in flight) the default on PostgreSQL. It measured 3.17× at 16 slots and 1.70× at 64 and passed the crash and cancel checks. The docs describe it as an opt-in in [configuration](../Runwick.Docs/content/docs/configuration.mdx).
- **Decided, 29 November:** no change to the receipt protocol. It is the only way to make per-job receipts cheaper with batching, and it would change a result clients can see.
- **Finish cap 64** (experiment branch `codex/stage4-fcap`, not merged): with the fast profile, 64 slots drained about 10% faster with cap 64 (2,080 → 2,288 jobs/s, separate runs, not paired); at 16 slots it was no better (1,649 → 1,550). Raising the cap changes a protocol limit, worker validation and a migration, so it stays at 32. [Runs](evidence/stage4/postgres-finish-cap/)
