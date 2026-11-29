# Stage 4, SQLite drain

28 November 2026 · SQLite WAL, database on tmpfs · [Plan](../plans/queue-throughput-stage-4-plan.md) · [Method](queue-stage3-harness.md) · Evidence: [S1 and S2 runs](evidence/stage4/sqlite-s1s2/), [safety checks](evidence/stage4/safety/)

"Drain" means how fast one worker empties a backlog of 20,000 ready 1 KiB jobs with a no-op handler. A finish counts only once SQLite has stored it. Every run below confirmed all 20,000 finishes and had 0 duplicate handler calls.

SQLite has one writer, so Stage 2 found that no worker setting helps it. Stage 4 therefore works on the store itself: fewer write statements per finished job (about 22 today).

**How to read the numbers.** The host is a shared 8 vCPU machine. Each run waited for the CPU to be at least 80% idle; the 1-minute load at the start of each block was 2.8 to 4.1. Both arms use the default worker settings and differ only by the internal switch being tested. They ran in alternating order, 7 rounds each. The "paired ratio" is the median of candidate ÷ default over those pairs, so it can differ from the ratio of the two medians. Ranges are the lowest and highest pair.

## S1 and S2 results

- **S1** reads the payloads of all jobs in a claim with one query, instead of one query per job.
- **S2** includes S1. When every job on a claim page is plain (no rate or concurrency rules, not cancelled, and so on), it moves each job straight to running in one step instead of two. Any other page uses the old code.

| Change | Slots | Default → change, jobs/s | Paired ratio | Write statements per job, default → change |
| --- | ---: | ---: | ---: | ---: |
| S1 | 16 | 584 → 523 | 1.02× (0.76–1.26) | 22.7 → 21.8 |
| S1 | 64 | 584 → 590 | 1.03× (0.91–1.30) | 21.5 → 20.6 |
| S2 | 16 | 557 → 668 | 1.21× (0.97–1.47) | 22.7 → 11.1 |
| S2 | 64 | 617 → 898 | 1.59× (1.06–1.81) | 21.5 → 9.7 |

S1 does what it set out to do: about one statement less per job, and no slower. S2 halves the write statements and is clearly faster at 64 slots.

## S2 against its gate

| Gate (S1 and S2 together) | Result |
| --- | --- |
| 16 or fewer write statements per finished job | Met: 11.1 at 16 slots, 9.7 at 64 |
| At least 1.25× finishes per second at 16 slots | **Missed:** 1.21× (one pair below 1.0×) |
| Single caller no more than 5% slower | Not measured |
| p99 no more than 10% worse | Not checked directly. The time a claimed job waits in the worker for a slot (p99) went from 1.6 to 2.3 ms at 16 slots and from 3.6 to 4.1 ms at 64. |

S1 and S2 are now the only SQLite claim behaviour: every claim reads its payloads in one query, and a claim page of only plain jobs goes straight to running in one pass (a page with any other job takes the per-job path). There is no switch. S3 (finishing a whole batch in one set-based write) is not yet decided.

## Safety with faster worker settings

The safety sweep ran the SQLite worker with claim ahead 16 plus buffered finish (buffered finish is already on by default for SQLite), against the defaults, at 16 slots (4 for cancel). This sweep ran before S1 and S2 became the only behaviour, so it used the older per-job claim. Full details are in the [safety summary](evidence/stage4/safety/summary.md).

| Check | What it does | Default settings | Claim ahead 16 + buffered |
| --- | --- | --- | --- |
| Kill the worker | Kill a worker mid-drain, let a second worker finish | Passed: 19 jobs run twice, none lost | Passed: 32 jobs run twice, none lost |
| Cancel | Cancel jobs, including ones waiting in the worker | Passed | Passed, with the strict check that no handler starts after a cancel. 16 of the cancels hit jobs waiting in the worker; none of them ran. |
| Two workers | Two workers on one queue: does one starve the other? | Passed, but uneven: 27/73 | Uneven: 85/15 (failed, one worker starved), then 37/63 and 56/44 |
| Mixed | Short and slow handlers together | Passed, no misses | Passed, no misses |
| Steady 100 jobs/s | Pickup delay at a fixed arrival rate | Passed | Passed |
| Steady 500 jobs/s | Same, at 500 jobs/s; the bar is 95% finished in the window | Failed 2 of 3 runs (74%, 74%, one pass at 99%) | Failed 1 of 3 runs (94.8%, then 96.0% and 95.1%) |

What this means:

- **Crash safety held.** Every job that ran twice had no stored finish when the worker died. No accepted job was lost in any run.
- **Cancel held.** The result depends on a worker fix made during Stage 4: before a job that waited for a slot starts, the worker renews its lease once, and the reply says whether it was cancelled. Before the fix, 1 to 7 such jobs per run started and were then stopped.
- **Two workers do not share well.** SQLite has one writer, so the two workers wait for each other and the split drifts. With claim ahead, one worker can also hold jobs the other could have run.
- **500 jobs/s is a capacity limit, not a safety fault.** SQLite refused 12,000 to 15,000 of the 30,000 offers in every 500 jobs/s run, with either setting. Nothing accepted was lost. PostgreSQL also fell behind at 500 jobs/s with both settings; Redis kept up.

### Rerun on the new claim path

After S1 and S2 became the only behaviour, the checks ran again with default worker settings ([runs](evidence/stage4/safety-sqlite-onepath/)):

| Check | Result |
| --- | --- |
| Kill a worker mid-drain | Passed: 20,000 accepted, none lost, 16 jobs ran twice, all explained by the kill |
| Cancel (strict start) | Passed: 12 of 12 cancels accepted, none started after the cancel |
| Mixed load (every 10th job 500 ms) | Passed: 6,000 accepted, no missed pickups |
| Two workers on one queue | Passed: 55/45 split (10,931 and 9,069 jobs), no starvation |
| Steady 100 jobs/s | Kept up: 5,995 of 6,000 finished in the window, p99 540 ms |
| Steady 500 jobs/s | Fell behind, as before S1/S2: 8,789 of 15,078 finished in the window |

The two-worker split is more even than the earlier default run (27/73). 500 jobs/s is still beyond what one SQLite writer sustains on this host.

## Decisions and open items

- **Merged, off by default:** S1 and S2.
- **Decided:** S1 and S2 ship as the only behaviour (no opt-in), even though S2 missed the 1.25× gate at 16 slots; it gained 1.59× at 64.
- **Not measured yet:** S2 with a single caller.
- **Not decided:** S3, bulk finish.
- **Settings advice:** the docs ([configuration](../Runwick.Docs/content/docs/configuration.mdx)) tell users not to use the fast worker profile on SQLite, because two workers split unevenly. The defaults are unchanged.
