# Stage 4, Redis drain

28 November 2026 · Redis 8.2, AOF always, data on disk (tmpfs as a diagnostic) · [Plan](../plans/queue-throughput-stage-4-plan.md) · [Method](queue-stage3-harness.md) · Evidence: [R1 settings](evidence/stage4/redis-r1/), [R2 profile](evidence/stage4/redis-r2-profile/), [R3 narrow finish](evidence/stage4/redis-r3/), [safety checks](evidence/stage4/safety/)

"Drain" means how fast one worker empties a backlog of 20,000 ready 1 KiB jobs with a no-op handler. A finish counts only once Redis has stored it. Every run below confirmed all 20,000 finishes.

**How to read the numbers.** The host is a shared 8 vCPU machine. Each run waited for the CPU to be at least 80% idle, and the run scripts waited for a 1-minute load of 4 or less before starting. The default settings and the candidate ran in alternating order in the same round. The "paired ratio" is the median of candidate ÷ default over those pairs, so it can differ from the ratio of the two medians. Ranges are the lowest and highest pair.

## R0. Crash test no longer takes 17 minutes

The `Kill_9 DispatchMany60` crash test used to take about 17 minutes because the client reconnected slowly after each Redis kill. The test now pipelines its state reads and uses a fast-reconnecting client, and runs in about 100 to 120 seconds. This is a test-only change; product code is unchanged.

## R1. The existing fast-worker settings

No new code. These settings already exist and are opt-in: buffered finish (start the next job before Redis confirms the last finish), claim ahead (claim extra jobs that wait in memory for a free slot), and claims in flight (ask for more jobs while the previous request is still out). Redis on disk with every write flushed (`appendfsync always`), 5 rounds per setting.

| Settings | 16 slots: default → setting, jobs/s | 16 slots: paired ratio | 64 slots: default → setting, jobs/s | 64 slots: paired ratio |
| --- | ---: | ---: | ---: | ---: |
| Buffered finish | 695 → 1,001 | 1.43× (1.15–1.68) | 1,530 → 1,878 | 1.27× (0.88–1.74) |
| Claim ahead 16 | 580 → 1,085 | 1.79× (1.53–2.02) | 1,308 → 1,518 | 1.21× (0.85–1.36) |
| Claim ahead 16 + buffered | 808 → 1,443 | 1.96× (1.21–2.06) | 1,426 → 1,633 | 1.16× (0.94–1.66) |
| Claim ahead 16 + buffered + 2 claims in flight | 658 → 1,552 | 2.36× (1.77–2.92) | 1,729 → 2,338 | 1.52× (1.18–1.76) |
| **Claim ahead 32 + buffered + 2 claims in flight** | 732 → 1,985 | **2.61×** (1.48–2.79) | 1,383 → 2,314 | **1.57×** (1.28–1.84) |

The last row is the measured fast profile. With Redis kept in memory (tmpfs) it was 1.66× (1.61–2.60) at 16 slots, 962 → 2,164 jobs/s.

What else the runs show:

- **No duplicates.** Every arm of every run had 0 duplicate handler calls.
- **Bigger calls.** At 16 slots the fast profile carried about 17 jobs per claim (default about 7) and 31 jobs per finish (default about 3.4).
- **Jobs wait a little longer in the worker.** The slowest 1% of claimed jobs waited about 3.5 ms for a free slot at 16 slots (default about 1.8 ms), and about 6 ms at 64 slots (default about 4 ms).
- **Leases were never close.** The smallest lease margin seen was about 299 s. The runs were too short for any lease renewal, so the harness has no renewal p99 to report.
- **Noise.** At 64 slots, three settings had a pair below 1.0×, so their medians are less certain. The "claim ahead 16 + buffered" block at 64 slots started at a 1-minute load of 8.9, above the usual limit of 4; the per-run idle check still passed. Its 1.16× is the least reliable number in the table.

## Safety with the fast profile

Claim ahead 32, 2 claims in flight, buffered finish, 16 slots (4 for cancel), compared with the defaults. Full details are in the [safety summary](evidence/stage4/safety/summary.md).

| Check | What it does | Default settings | Fast profile |
| --- | --- | --- | --- |
| Kill the worker | Kill a worker mid-drain, let a second worker finish | Passed: 0 jobs run twice, none lost | Passed: 25 jobs run twice, none lost. Every one of them had no stored finish when the worker died. |
| Cancel | Cancel jobs, including ones waiting in the worker | Passed | Passed, with the strict check that no handler starts after a cancel. 32 of the cancels hit jobs waiting in the worker; none of them ran. |
| Two workers | Two workers on one queue: does one starve the other? | Jobs split about 50/50 | Jobs split 45/55 to 50/50 |
| Mixed | Short and slow handlers together | Passed, no misses | Passed, no misses |
| Steady 100 jobs/s | Pickup delay at a fixed arrival rate | Passed | Passed |
| Steady 500 jobs/s | Same, at 500 jobs/s | Passed (99.9% finished in the window, but 1,075 offers refused and pickup p99 2.5 s) | Passed (99.9%, 0 refused, pickup p99 159 ms) |

The cancel result depends on a worker fix made during Stage 4: before a job that waited for a slot starts, the worker renews its lease once, and the reply says whether it was cancelled. Before the fix, 1 to 7 such jobs per run started and were then stopped.

The two-worker check was recorded as failed in 5 of 6 Redis runs. That was a harness fault, not starvation: the check's count of remaining jobs on Redis never returned, so it waited until its timeout. All 20,000 jobs finished in every run. The harness has since been fixed so the count no longer waits forever.

## R2. Smaller claim reply: dropped

The idea was to send a shorter reply when Redis hands out jobs. An old profile said building the reply was the biggest cost of a claim. We profiled the claim and finish scripts again inside Redis (CPU time in the script, 40 calls × 3 runs, disk; tmpfs matched within noise).

| Part of an 8-job claim | Microseconds per call |
| --- | ---: |
| Fixed cost of every call (setup, reading the queue's settings) | about 140 |
| Choosing the jobs (reading and checking each job) | 406 |
| Planning the writes and building the reply, of which the reply text alone | 444, of which about 120 |
| The writes to Redis | 300 |
| Reading payloads and other bookkeeping | about 160 |
| **Whole claim script** | **1,448** |

An 8-job finish costs 1,290 µs, with the same shape. Across calls the fixed cost was about 110 to 140 µs (about 130 µs typical), whatever the number of jobs.

The reply text is about 8% of a claim. Removing all of it could not reach the 1.15× gate, so R2 was not built. The fixed cost per call is a better reason to send larger batches, which claim ahead already does.

## R3. Read only the fields finish needs: dropped

Finish reads the whole job record (`HGETALL`), which grows with every retry. The candidate read only the fields it needs (`HMGET`). Gate: 1.10× at 16 slots on fresh jobs, and no loss on jobs with a long history.

| Jobs | Storage | Rounds | Default → candidate, jobs/s | Paired ratio |
| --- | --- | ---: | ---: | ---: |
| Fresh | Disk | 7 | 797 → 717 | 1.00× (0.82–1.36) |
| Fresh | Memory | 7 | 1,419 → 1,359 | 0.95× (0.64–1.14) |
| 40 earlier attempts | Disk | 5 | 637 → 679 | 1.09× (0.76–1.21) |
| 40 earlier attempts | Memory | 5 | 817 → 884 | 0.99× (0.82–1.56) |

Fresh jobs did not get faster, so R3 misses its gate. It helped a little only for jobs with a long history on disk. The code is kept, unmerged, on branch `codex/stage4-r3`.

## Long runs

With 50,000 finished jobs kept, Redis drained a fresh 20,000-job backlog at about the same speed at 16 slots (0.98× defaults, 0.94× fast profile) and 6–12% slower at 64 slots (0.88× and 0.94×, every round below 1). Every job was confirmed with no duplicates. Details: [Stage 4 long runs](queue-stage4-long-runs.md).

## Decisions and open items

- **Keep:** the R1 fast profile as a documented opt-in. The docs describe it in [configuration](../Runwick.Docs/content/docs/configuration.mdx). The defaults are unchanged (decided 29 November): the profile lets one worker hold jobs another could run.
- **Dropped:** R2 (too little to gain) and R3 (no gain on fresh jobs).
- **Open:** a separate fix for reading queue stats is on branch `claude/redis-stats-pages`, not merged; it is waiting on its crash and failover suites before review.
