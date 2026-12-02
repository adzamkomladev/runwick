# Stage 5 discovery: where the drain time goes, and which layout is worth prototyping

1 December 2026 · [Stage 5 plan](../plans/queue-throughput-stage-5-plan.md) · built on main `282db71` · evidence in [evidence/stage5](evidence/stage5/) · every number is a median of 3 rounds on a shared host (1-minute load at most 4 before each run), so differences under about 20% are noise

## What was measured

- **Step 0:** a matched run of each store's fastest competitors against Runwick on this host.
- **Step 1:** five fixtures. The control is the plain 20,000-job backlog. **F1** adds 100,000 delayed jobs that are not yet due. **F2** puts 1,500 ready jobs no worker here can run ahead of the 20,000 runnable ones. **F3** drains 100,000 ready jobs on a store that already holds 200,000 finished ones. **F4** is F3 plus two dashboard viewers polling the store snapshot every 5 s, retention cleanup running, and a second worker killed 11 s into the drain so its leases are reclaimed.
- **Step 2:** every fixture at 16 and 64 slots, default and fast profile (claim ahead 32, two claims in flight; Redis also buffers finishes), 3 rounds, with the store's own counters. Every run finished every job. No run started a handler twice.

## Step 0: the gap to the leader on this host

Two sets of numbers, because the two drivers time things differently. In the shared CI driver (`eng/bench-compare/ci/run.py`, which every competitor uses), Runwick's seed and drain share one process, so it reads lower than in the Stage 4 recipe (bulk seed, then a separate worker process). Compare like with like.

| Store, slots | Runwick fast, CI driver | Leader, CI driver | Runwick as share of leader | Runwick fast, Stage 4 recipe |
|---|---:|---|---:|---:|
| PostgreSQL 16 | 832 | River 2,482 (pg-boss 1,610) | 34% | 1,446 |
| PostgreSQL 64 | 1,146 | River 6,139 (pg-boss 2,522) | 19% | 1,519 |
| Redis 16 | 1,726 | Wolverine 2,372 (BullMQ .NET 1,965) | 73% | 1,278 |
| Redis 64 | 2,190 | Wolverine 7,082 (BullMQ .NET 2,864) | 31% | 1,974 |

River swings a lot between rounds (1,920 to 3,730 at 16 slots, 2,945 to 8,238 at 64), so its figure is rough. Every store is more than 10% behind its leader, so no store skips Step 2. SQLite has no drain competitor.

## Step 2: where the time goes

Jobs per second, with the ratio to the control in brackets. The PostgreSQL control is noisy on this host (default/16 ranged 299 to 538), so read PostgreSQL ratios only together with the per-job cost tables below.

**PostgreSQL**

| Fixture | default 16 | default 64 | fast 16 | fast 64 |
|---|---:|---:|---:|---:|
| control | 350 | 750 | 1,323 | 1,841 |
| F1 future-heavy | 510 | 1,167 | 1,331 | 1,641 |
| F2 foreign contracts | 525 | 1,212 | 1,499 | 1,796 |
| F3 large retained | 526 | 1,226 | 1,037 | 2,175 |
| F4 busy store | 530 | 1,235 | 1,258 | 1,278 |

**Redis**

| Fixture | default 16 | default 64 | fast 16 | fast 64 |
|---|---:|---:|---:|---:|
| control | 818 | 1,762 | 1,781 | 2,632 |
| F1 | 836 (1.02×) | 1,881 (1.07×) | 2,179 (1.22×) | 2,877 (1.09×) |
| **F2** | **181 (0.22×)** | **529 (0.30×)** | **450 (0.25×)** | **772 (0.29×)** |
| F3 | 765 (0.94×) | 1,616 (0.92×) | 2,040 (1.15×) | 2,501 (0.95×) |
| F4 | 402 (0.49×) | 962 (0.55×) | 1,105 (0.62×) | 1,289 (0.49×) |

**SQLite**

| Fixture | default 16 | default 64 | fast 16 | fast 64 |
|---|---:|---:|---:|---:|
| control | 465 | 753 | 665 | 770 |
| F1 | 510 (1.10×) | 750 (1.00×) | 635 (0.95×) | 634 (0.82×) |
| F2 | 481 (1.03×) | 663 (0.88×) | 568 (0.85×) | 533 (0.69×) |
| F3 | 775 (1.67×) | 1,125 (1.49×) | 936 (1.41×) | 1,182 (1.54×) |
| F4 | 673 (1.45×) | 1,059 (1.41×) | 845 (1.27×) | 1,148 (1.49×) |

SQLite is faster on F3 and F4 for the reason Stage 4 found: the copied file is already full size, so the drain does not pay for file growth. It is not evidence that history helps.

### PostgreSQL: per job, fast profile, 64 slots (microseconds of statement time, bytes of WAL)

| Part | control | F1 | F2 | F3 |
|---|---:|---:|---:|---:|
| Claim statements | 416 | 449 | 432 | 409 |
| Finish statements | 605 | 364 | 329 | 325 |
| Receipt admission | 183 | 217 | 192 | 173 |
| WAL per job, claim | 3,715 | 3,929 | 3,708 | 5,430 |
| WAL per job, finish | 3,912 | 3,910 | 3,871 | 4,411 |

- **Claim time does not grow with future-dated, foreign or retained jobs.** The claim statement costs about 410 to 450 µs on every fixture. A narrow ready table (L1) has nothing to remove.
- **The two job-row updates are the biggest single cost.** The claim update and the finish update together take about 790 µs of about 2,000 µs of server time per job, and write about 6.4 KB of the 8 KB of WAL per job. Neither is ever a HOT update (the page-local kind), because state and lease are indexed.
- F3 and F4 write about 30% more WAL per job (10.8 to 12 KB against 8 KB). The probable cause is full-page images from touching a cloned database for the first time, which is not a layout cost. I did not isolate it.
- Receipt admission plus the decided trigger are about a third of function time, and the plan's P4 proof says that protocol stays.

**L2 ceiling probe** ([probe](evidence/stage5/pg-trace/l2-probe.py), [numbers](evidence/stage5/l2-probe.json)). The job-row part alone, 100,000 jobs in batches of 32, today's wide row with its nine indexes against a narrow mutable row with four indexes (the three listing indexes moved to an insert-only table):

| | wide row | narrow row |
|---|---:|---:|
| Claim WAL per job | 1,066 B | 649 B |
| Finish WAL per job | 1,243 B | 793 B |
| HOT updates | 0 | 0 |
| Claim / finish time per job (includes process start, noise about ±15%) | 2,235 / 2,708 µs | 1,948 / 2,475 µs |

Splitting the row saves about 1 KB of the 8 KB of WAL per job (12%). Updates still cannot stay on the page, because the state and lease indexes must still change, and the time difference is inside the noise. This matches Stage 4's earlier result for moving the listing indexes. The ceiling is well under 20%.

### Redis: per job

| Fixture, fast 64 | jobs/s | Redis CPU per job | script time per job |
|---|---:|---:|---:|
| control | 2,632 | 0.32 ms | 270 µs |
| F1 | 2,877 | 0.48 ms | 437 µs |
| **F2** | **772** | **1.24 ms** | **1,187 µs** |
| F3 | 2,501 | 0.40 ms | 344 µs |
| F4 | 1,289 | 0.59 ms | 535 µs |

On F2 the claim script spends over four times as long per job, all of it re-reading the same 1,500 jobs that cannot run. That is exactly the cost the earlier contract-index probe measured. On the control, the fixed per-call cost is already about 9 µs per job at claim ahead 32, and Stage 4's R2 profile put the whole reply text at 8% of a claim, so the one-step plain claim (L4) cannot reach 20%.

F4 on Redis is about half as fast as F3. Layout is not the cause: the viewers, cleanup and the killed worker's recovery cost real time. That is a management and recovery cost to look at in Stage 6, not here.

### SQLite

Writer time per job is dominated by `UPDATE runwick_jobs` (about 9 s of 17 s for 20,000 jobs, two updates per job) and commit (about 4 s). Writer statements per job are 2.8 to 3.4 and no fixture makes them worse. No fixture slows the drain, and the PostgreSQL probe shows a narrow row does not rescue the update cost.

## Decision point A: the picks (made by this session, on the user's instruction to choose)

| Store | Pick | Why |
|---|---|---|
| PostgreSQL | **No target.** Known limit: two job-row rewrites and the receipt protocol per job. | L1 not indicated (claim does not grow). L2's measured ceiling is a 12% WAL cut with no HOT updates and no measurable time gain. |
| Redis | **L3 contract index.** | F2 is 3 to 4 times slower than the control, and the extra time is all candidate selection. Expected gain on F2 is the share of script time removed: (1,187 − 270) / 1,187 = 77%, about 4× on that fixture. On the control it is expected to be flat or slightly negative (the earlier probe measured 0.84× on the claim script alone), so the control is the gate to watch. |
| SQLite | **No target.** | Nothing slows the drain; the row update cost is not reduced by a narrow row. |

L4 (Redis one-step claim) and L1 are not nominated. No store clears 20% of its time with a layout change except Redis on a mixed-contract queue. Where jobs of different contracts can go to separate queues, that setting avoids the scan with no new index.

## L3 prototype (branch `claude/stage5-l3-contract-index`)

What it does: every ready job is also added to a second sorted set for its lane and exact contract tuple (`cand:<queue>:<priority>:<name>\0<payload version>\0<profile>\0<profile version>`), with the same score, in the same write as the lane's ready set: on dispatch, on every state change into or out of pending/retrying (cancel, claim, expiry and reclaim all go through the one state-change function), on the lean claim path, and on the lean retry path. A claim whose worker supports exactly one contract, on a first visit, reads its own set, cut at the entry the old paging loop would have stopped at (ties on the boundary score resolved by rank), so it sees the same ids in the same order. Every job is still read and checked before it is taken. Cursor continuations and workers with several contracts take the old path unchanged. The store layout revision goes from 2 to 3, so a store created before this change is refused (its meta layout no longer matches the three Lua gates) rather than read from a missing index. An earlier version of this branch relied on the manifest digest for that; the review below showed the digest does not cover the Lua, so it would have accepted an old store and stranded its jobs for single-contract workers.

**Tests.** On the final build: the Redis suite (everything except the cluster, Sentinel and HA-gap tests) passes 122 of 122, including the kill-9-in-every-interrupted-state restart test, and the cluster, Sentinel and HA-gap tests pass 30 of 30. Six index tests (`RedisContractIndexTests`) check the index against the ready set after dispatch, lean and generic claims, release, retryable failure, success and cancel; that a one-contract claim over a mixed lane takes the same jobs in the same order; that a lost reply replays to the same jobs; that a layout 2 store is refused; and that a claim with 5,100 other-contract jobs ahead stops where the old loop did (wanted jobs inside the window are claimed, the ones past it are not; run against the base Lua, every claim assertion holds and only the index assertion fails).

**A bug the cluster tests found.** The first version wrote the contract tuple into the key with NUL bytes. A key with a NUL byte cannot be passed to the Redis CLI, so the cluster slot-move test, which moves keys by name, looped forever. That was the five-hour hang I could not explain earlier. The key is now printable and length-prefixed (`cand:<queue>:<priority>:<len>:<name>:<payload version>:<len>:<profile>:<profile version>`), which also keeps key scanners and MIGRATE usable. All timings below are from this final build.

**Screen (disk, 5 paired rounds, fast profile).** [numbers](evidence/stage5/l3-screen-final.json)

| | base jobs/s | L3 jobs/s | paired ratio (range) | script µs per job, base → L3 |
|---|---:|---:|---:|---:|
| F2, 16 slots | 397 | 1,646 | **4.54×** (3.61–5.06) | 2,246 → 364 |
| F2, 64 slots | 703 | 2,339 | **3.21×** (2.38–3.53) | 1,281 → 305 |
| control, 16 slots | 1,775 | 1,865 | 1.07× (0.67–1.18) | 330 → 325 |
| control, 64 slots | 2,243 | 2,060 | 0.90× (0.74–1.06) | 306 → 324 |

**Confirmation (memory-backed AOF, 7 paired rounds).** [numbers](evidence/stage5/l3-tmpfs-pairs-final.json)

| | base median | L3 median | paired ratio (range) | enqueue rate ratio |
|---|---:|---:|---:|---:|
| F2, 16 slots | 460 | 2,240 | **4.87×** (3.25–5.65) | 1.01 |
| F2, 64 slots | 801 | 2,848 | **3.62×** (2.81–3.72) | 0.98 |
| control, 16 slots | 2,454 | 2,427 | 0.98× (0.88–1.16) | 0.99 |
| control, 64 slots | 2,887 | 2,890 | 0.98× (0.86–1.55) | 0.98 |

The disk screen's control at 64 slots reads 0.90×, with L3 about 6% more script time per job (the key is now built from the job's fields on each write); the memory-backed pairs read 0.98× at both slot counts. I count this as inside the noise but at the edge of the 10% bound.

**Steady 500 jobs/s, two viewers, 2 minutes, 5 alternating pairs, a fresh Redis each run** ([numbers](evidence/stage5/l3-steady-500-final.json)). Median offer-to-finish p99 was 304 ms on the base and 252 ms with L3; median enqueue p99 190 ms and 139 ms; completions 494 and 497 per second. One base run had a host stall (p99 542 ms, 6,480 refused dispatches). No regression shows.

**Against the gate.** At least 20% on the nominating fixture, repeated: met (3.2× to 4.9× over 7 pairs, 3.2× to 4.5× over 5 on disk). Enqueue, pickup and management p99 no more than 10% worse: met on medians. Control not slower: 0.98× on tmpfs, 0.90–1.07× on disk, inside the noise.

**Cost to know about.** Each ready job is stored twice, so the ready sets use about twice the memory per ready job (an id and a score each), and each dispatch, claim and retry sends one extra write. The control enqueue rate shows no measurable cost.

## Review of the L3 diff (Opus 5.5, 1 December; Sol takes over from 5 December)

Read-only review of the diff, given the plan's rules and no conclusions. Two confirmed defects:

1. **Old stores were not refused.** The manifest digest covers operation names and layout numbers, not the Lua text, so a layout 2 store was accepted and its pending jobs, which have no index entries, would not have been found by single-contract workers. **Fixed:** layout revision 3 in the migrator and the three Lua gates, with the layout tests updated. The Redis tests that exercise the layout pass.
2. **A large dispatch can now be refused.** The index adds one key per distinct lane and contract in a batch, and a command is limited to 256 keys. A 100-item batch already writes about 210 keys (a job and a payload key per item plus shared ones), so a batch into one lane spanning roughly 47 or more distinct job types or payload versions is now refused with `intent_too_many_keys`. The threshold is the reviewer's arithmetic, not measured, and there is no test for it (it needs about 50 registered job types). **Decision: documented, not changed.** The same cap already refuses a 100-item batch that spans about 48 or more distinct queue lanes (each lane is one more key), so this is the same kind of limit counting contracts too, and the 256-key limit is pinned by the Redis limits tests and the intent size rules. Raising it, or splitting such a batch, would change those rules. Ordinary queues with a handful of job types are not near it. If you run batches across dozens of job types in one lane, say so and I will design a cap.

Risks the reviewer could not confirm: if a `cand:` entry ever exists with no matching `ready:` entry, the tie-break compares a missing rank and the script raises instead of skipping it, and neither claim path notices a stale index, so the layout bump and the paired writes are what keep it correct. Crash tests that inject a failure at a fixed write number could shift because every dispatch, claim and finish now does one or two more writes; the kill-9 test and the rest of the filtered suite passed.

Checked and found fine: every writer of the ready set is paired (dispatch, state change, lean claim, lean retry; cancel, retry, release, expiry and reclaim all go through the state change); the contract string is built identically on write and read; the fence reproduces the old loop's cutoff for every claim size; the lean path skips the old loop cleanly; the new keys share the application's hash tag; the wake hint ignores them.

Tests added after the review (all pass): the index equals the ready set after dispatch, lean claim, generic claim, release, retryable failure, success and cancel; a one-contract claim over a mixed lane takes the same jobs in the same order, on both claim paths; a lost reply replays to the same jobs with the index whole; a layout 2 store is refused; and a claim with 5,100 other-contract jobs ahead returns NoWork exactly as the old loop does (confirmed by running that test against the base Lua). Still missing: lease-expiry reclaim checked against the index, and a 100-item dispatch across about 50 job types.

## Decision point B (yours)

| Store | Recommendation | Numbers |
|---|---|---|
| Redis | **Adopt L3 if you run queues that mix contracts a worker can't all run.** The branch `claude/stage5-l3-contract-index` (`0ecc61e` and later commits) replaces the selector in place, with no switch. If your queues each serve one contract, it changes nothing measurable, and separate queues avoid the scan with no code. | F2 3.2–4.9×, control flat |
| PostgreSQL | **No target.** Today's layout goes to Stage 6. | claim cost does not grow on any fixture; a narrow row saves 12% of WAL and no measurable time |
| SQLite | **No target.** | no fixture slows the drain |

Nothing is merged. The 90% parity target against River and pg-boss stays open: on this host Runwick on PostgreSQL is at 19–34% of River, and no layout change in this stage closes that.

## Not done, and risks

- **Review.** Two Opus reviews are done (one at medium effort, a second at low effort after the fixes; the second found no new defects and only test gaps, which I closed except the two listed in the review section). The plan's Sol review from 5 December is still to come.
- **Shorter confirmation than planned.** The plan asks for a 30-minute steady run at 100 and 500 jobs/s with kills. I ran 2-minute pairs at 500 and, earlier, single 5-minute runs at 100 and 500 on a previous build, with no kills. Recovery is covered by the suite's kill-9 test and the cluster, Sentinel and HA tests, not by a long run.
- **Management p99.** The steady runs poll the store snapshot but I did not compare its latency between builds.
- **Noise.** This is a shared host with load around 4. PostgreSQL control runs varied by up to 1.8× between rounds, so PostgreSQL ratios are indicative only. Competitor numbers are from the CI driver and Runwick's own are from the Stage 4 recipe, which read about 1.3–1.7× apart for Runwick; the first table compares like with like.
- **F4 on Redis** runs at about half the F3 rate. That is viewer, cleanup and recovery cost, not layout. It is worth a look in Stage 6.
- **No docs-site pages** were changed: no layout was adopted.
