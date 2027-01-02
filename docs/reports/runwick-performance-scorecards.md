# Runwick development performance scorecards

These are the acceptance criteria for the next comparisons. No store has a calibrated reference-host baseline yet. A shared-host timing result stays inconclusive whenever the identical-build control cannot distinguish a 5% regression.

The ordinary-job release control is v0.4.0 at `ddf9d55cc6310b676779f90f78e38b901aae5553`. The separate WF22 A comparison uses v0.3.0 at `f40bec523c0f53e5d6823f3b6cdb81dc86348c66` against the candidate with workflows unregistered and then registered but idle. WF22 B compares jobs and workflows from the same binary. A patch comparison uses two otherwise matching builds. Report absolute rates for both arms even when the ratio improves.

## Progress against the [implementation plan](../plans/next-performance-and-dashboard.md)

| Area | Evidence and decision |
| --- | --- |
| S1 · Baselines | The [ordinary job comparison](ordinary-job-screen-2026-12-26.md) reconciled 600 samples. Identical builds varied too much to resolve a 5% regression. |
| S2 · Admission | Each store finished 14,400 of 14,400 offers at 4/s on [one frozen Release build](checkpoint-screen-2026-12-26.md#three-stores-on-one-frozen-build). An earlier [SQLite run with competing jobs](short-workflows-2026-12-27.md#sqlite) refused seven of 2,400 offers at 20/s during hourly maintenance. All accepted work finished. The [SQLite cleanup experiment](sqlite-recovery-2026-12-28.md#longer-cleanup-samples) reduced large-store median writer time by 86.8%. Small-store p99 varied by 11.3% on identical builds, so the query stays isolated. |
| S3 · Index | PostgreSQL recorded [13.1% less WAL per step](checkpoint-screen-2026-12-26.md#decisions) in seven fresh pairs. The oldest-run read slowed under a large eligible backlog. The SQLite index experiment was reverted. |
| S4–S6 · Checkpoints | Every store missed the [one-step throughput target](checkpoint-screen-2026-12-26.md#jobs-and-workflows-in-the-same-build). The [PostgreSQL](checkpoint-screen-2026-12-26.md#five-pair-postgresql-screens) and [Redis](checkpoint-screen-2026-12-26.md#redis-paired-checkpoint-and-renewal-screens) screens identified slower claims and renewals. The [one-step experiments](short-workflows-2026-12-27.md) remain isolated. SQLite failed admission. PostgreSQL and Redis renewed every long job, but [identical builds](short-workflows-2026-12-27.md#identical-build-checks-on-28-december) varied too much to support a speed claim. |
| S7 · Workers | [Worker and dispatch experiments](checkpoint-screen-2026-12-26.md#worker-experiments) did not establish a safe improvement at both one and sixteen slots. Defaults are unchanged. |
| S8 · Load | The [capacity screens](checkpoint-screen-2026-12-26.md#initial-capacity-screen) are provisional. [SQLite failed sustained confirmation at 64/s](checkpoint-screen-2026-12-26.md#sustained-windows-on-the-recovery-build). The [PostgreSQL search](checkpoint-screen-2026-12-26.md#postgresql-capacity-search-incomplete) stopped on failed reconciliation. Further qualification is deferred. All three stores drained in the earlier [overload drills](checkpoint-screen-2026-12-26.md#overload-and-worker-replacement-at-the-screened-rates). [Replay](checkpoint-screen-2026-12-26.md#separating-decoding-from-store-reads) used 63 result pages per 1,000 steps. Page reads took much longer than decoding on all three stores. After an earlier Redis miss, all six [navigation measurements](dashboard-run-page-2026-12-26.md#after-the-inertianet-1152-upgrade) met the latency budgets on Inertia.Net 1.15.2. |
| S9 · Release | The [Linux regression checks](provider-regressions-2026-12-27.md#linux-checks-on-frozen-builds) cover several development builds. The [short restart drills](checkpoint-screen-2026-12-26.md#short-worker-recovery-drills) and [packaged recovery with named stops](packed-recovery-2026-12-27.md) passed. The [first SQLite drill](sqlite-recovery-2026-12-28.md) failed during cleanup in round 87. The [24-hour repeat](checkpoint-screen-2026-12-26.md#full-recovery-on-the-new-linux-build) finished all 96 rounds with four worker presence warnings. The [combined 24-hour checks](checkpoint-screen-2026-12-26.md#full-recovery-on-the-new-linux-build) passed on one frozen build across all three stores. [Sustained capacity and other release checks](checkpoint-screen-2026-12-26.md#open-release-checks) remain open. |
| D1–D6 · Dashboard | See the [run map, permissions and browser checks](dashboard-run-page-2026-12-26.md) and the [operator walkthrough](../Runwick.Docs/content/docs/dashboard.mdx#read-a-workflow-run). The five-second comprehension test still needs a first-time operator. |

## Per-store thresholds

| Store and durability | Ordinary jobs per second | Mixed offers per second | Start p99 | Pickup p99 | Settlement p99 | Additional check |
| --- | ---: | ---: | ---: | ---: | ---: | --- |
| PostgreSQL 18 with fsync and synchronous commit | 100 | 4 | 200 ms | 2,000 ms | 500 ms | Report producer queueing separately from checkpoint execution and WAL bytes per committed step. |
| Redis 8.2 with AOF always and no eviction | 100 | 4 | 200 ms | 2,000 ms | 500 ms | Report script time and lease margin. The primary also runs renewal scripts. |
| SQLite with local WAL and FULL synchronization | 100 | 4 | 200 ms | 2,000 ms | 500 ms | Correlate refusals with sampled writer ownership. Keep workflows experimental while long writer delays and refusals under competing load remain unresolved. |

The ordinary-job floor and latency limits come from [P-01](../architecture/performance-acceptance-plan.md). These scorecards use those same latency limits as provisional workflow engineering budgets until stable controls are available. Measure start from scheduled offer to acceptance, pickup from eligibility to Begin and settlement from pipeline end to confirmed finish. An end-to-end duration cannot establish any of these three by itself. A missing measurement leaves the corresponding gate open.

The [mixed hour](../../eng/bench-compare/wf-mixed-hour.jq) repeats the workload that previously refused work on SQLite. Use four slots, eight producer calls, two-step workflows and ordinary jobs, 10 ms bodies and 30 seconds of warm-up. Require 14,400 accepted and finished, at least 14,138 of 14,280 measured offers finished within the window, no unknown outcomes, no unaccounted work and no ownership loss. For capacity, repeat with 0 and 10 ms bodies and a separate job, workflow and mixed arm. Double demand from 4/s until the first miss and bisect to within 10%. If the first point fails, reduce demand to find a pass.

## Reading the results

The [ordinary-job screen](ordinary-job-screen-2026-12-26.md) covers the original comparison profile across all three stores. The [dashboard checks](dashboard-run-page-2026-12-26.md) cover browser behavior and layout separately from performance.

- Run [job controls](../../eng/bench-compare/ci/README.md#comparing-local-release-builds) with 1 KiB no-op jobs. Compare single adds at 1, 16 and 64 callers, native bulk and batches of 100, drains at 1, 16 and 64 slots, and steady traffic at 100 and 500/s. Keep at least 95% of the matched control rate with pickup and confirmed finish p99 at most 110% of control. A refusing control invalidates the pair.
- Use eight producer calls for product WF22 B, with two seed callers. Run 20,000 jobs, then 20,000 one-step, 2,000 ten-step and 200 hundred-step workflows with 128-byte step results. One-step runs must reach 75% of the matched ordinary job rate. For longer runs compare fresh committed steps per second to the full job rate.
- Screen each speed change in five alternating pairs, then repeat with seven fresh pairs. Require at least 10% improvement on the preselected metric and no regression above 5% elsewhere. A safety failure stops qualification. Publish each store separately.
- [Initial checkpoint evidence](checkpoint-screen-2026-12-26.md) includes the observed PostgreSQL identical-build range, index experiment, SQLite writer observations and [short accounting runs](evidence/wf22-b-smoke-2026-12-26.csv). The short runs do not set a capacity target. See the [five-round WF22 B comparison](checkpoint-screen-2026-12-26.md#jobs-and-workflows-in-the-same-build) for full-size runs.


## Finding the next capacity screen

Use one frozen Release workload for every rate on the same host and server version. The first screen starts at four offers per second. Repeat for each store separately.

```sh
WF22_PRODUCER_CALLS=8 WF22_RATE=4 bash eng/bench-compare/wf22.sh sqlite c 1 --evidence "$OUT/r4"
python3 eng/bench-compare/wf-capacity.py "$OUT/r4"
```

Supply the accumulated rate directories to the second command. It validates the ledgers, looks for a growing backlog across three equal blocks after warm-up, and reports a next rate for each body time and arm. A rate with unresolved outcomes or a failed safety check cannot establish a capacity bound. Once a passing point and the first miss differ by at most 10%, repeat the passing point with at least three sustained rounds. Keep that confirmation separate from the five-minute screens.

For a bounded local search, point to a frozen Release workload and a dedicated output directory. Each additional rate takes at least 30 minutes. Use the same command to resume. The runner uses fresh local stores and compares the six profiles separately.

```sh
python3 eng/bench-compare/wf-capacity.py --search sqlite "$OUT" "$DLL" --limit 3
```

The next rate is the lowest outstanding suggestion across the profiles. The search stops on missing observations, unsafe accepted work or inconsistent results. A screened bracket is still provisional until sustained confirmation.

If a different profile passes above an earlier miss, you can still narrow a consistent profile independently. For example, append `--focus wf-0ms` to choose the rate from the no-op workflow curve. All six profiles still run and appear in the report. An inconsistent curve remains inconclusive, and any missing or unsafe evidence stops even a focused search.

Export the completed rate directories from a single search with `python3 eng/bench-compare/wf-capacity.py --csv "$OUT"/rate-* > rates.csv`. The output includes a digest per raw result and keeps the physical capacity verdict separate from the latency budgets above. Inspect even a passing row for a high p99.

For new builds, `scheduledOldestOutstandingMsPerSecond` records the oldest unmet offer at each one-second cutoff. The age starts at its scheduled time and includes any delay waiting for admission. Confirmations exactly at the cutoff count as finished. An offer due exactly then belongs to the next interval. Refused or skipped offers remain unmet, and either also fails the capacity screen. The CSV includes the maximum age for each of the three post-warm-up blocks. Blank ages identify older builds that recorded only counts.

### Confirming a target rate

After screening, run three independent 20-minute windows for each of the six profiles. Reserve at least six hours per store and rate. Set `RATE` to the proposed target and use a build with the oldest-offer clock. Keep each run's raw files and hashes.

```sh
WF22_DLL="$DLL" WF22_PRODUCER_CALLS=8 WF22_RATE="$RATE" \
  bash eng/bench-compare/wf22.sh sqlite c 3 --sustained --evidence "$OUT/confirm"
python3 eng/bench-compare/wf-sustained.py "$OUT/confirm" > "$OUT/windows.json"
```

The [verifier](../../eng/bench-compare/wf-sustained.py) checks a scratch copy of the ledger and raw results. It requires safe settlement, no refused, skipped or unknown offers, at least 99% of measured offers completed inside each window and no strictly increasing sequence of three five-minute backlog medians. It cross-checks the age samples against the schedule. Inspect the age peaks, even when counts stay flat. One old offer can wait behind many short ones.

The report separates `windowsPassed` from `budgetsMet`. Without optional limits, the latter remains null. To enforce a predeclared service target, add `--budgets limits.json`. Its `store`, `slots` and `rate` must match the run. Under `profiles`, give each combination of `job`, `wf` and `mixed` with `-0ms` and `-10ms` its own `oldestMaxMs`, `acceptP99Ms` and `completionP99Ms`. The worst window decides each limit. The age maximum includes warm-up. Both p99s start at the scheduled offer and exclude the first five minutes. Completion includes all queueing and execution, so the settlement-only budget above cannot be used for it.

### Limits for the next sustained run

Use the 200 ms acceptance p99 on all three stores. For each of the six profiles also flag completion p99 above 1,000 ms and a sampled oldest outstanding offer above 3,000 ms. These two diagnostic limits are provisional. The worst completion p99 at earlier rates where all six profiles passed both load and acceptance checks was 407 ms across the [initial screens](evidence/checkpoint-screen-2026-12-26/capacity.csv) and [repeat](evidence/checkpoint-screen-2026-12-26/capacity-repeat.csv). One second allows more than twice that delay. Three seconds catches a single offer still waiting after three sample intervals. The old screens lack age samples. A one-second sampler can miss shorter stalls.

For the recovery drill, use the confirmed zero-delay one-step workflow rate on the same build. The runner multiplies it by 1.5 for the overload phase. Scenario G starts **two** worker processes, so each needs eight slots to match the sixteen slots in scenario C. Keep eight producer calls in both scenarios.

```sh
WF22_DLL="$DLL" WF22_PRODUCER_CALLS=8 WF22_SLOTS=8 WF22_RATE="${RATE:?confirmed one-step rate}" \
  bash eng/bench-compare/wf22.sh sqlite g 1 --evidence "$OUT/recovery"
```

## Reading the long-running load screens

Run D, E and F separately on each store. The summary records the checks under each relevant arm in `summary.json` and lists misses in `summary.md`. A successful runner exit indicates a valid ledger and safety checks. Review the limits separately. Quick runs, fewer than five rounds, incomplete pairs and alternate producer budgets cannot satisfy these screens.

| Scenario | Paired median limit | Additional evidence needed |
| --- | --- | --- |
| D, parked | Due-to-claim p99 with 100,000 parked is at most 1.20 times the value with 1,000 parked. | Inspect due-to-resume and early signals separately. |
| E, archive | With ten archived tails, cold and warm resume p99 are each at most 1.10 times the value with one tail. | Check store calls at 1, 10, 100 and 1,000 steps for per-step reads. |
| F, twenty viewers | Keep at least 90% of solo throughput for both one-step and three-step runs. | Every management operation must stay within 250 ms at p95 and 1,000 ms at p99 in every round. Measure page rendering and HTTP separately. |

A limit by itself says nothing about measurement noise. Apply the same identical-build and confirmation rules before making a release decision. Recheck hashes before resuming a capacity search. The runner rejects changes to the workload, Runwick assemblies and WF22 scripts at the original paths.

### Timing navigation with twenty viewers

Build the dashboard host in Release. Use a fresh output directory for each store. The runner starts an isolated demo on port 5807 and provisions a disposable SQLite database, PostgreSQL 18 container or Redis 8.2 container with AOF always.

```sh
dotnet build samples/Runwick.Dashboard.Host -c Release
browser=$(mktemp -d)
npm install --prefix "$browser" @playwright/cli@0.1.26
"$browser/node_modules/.bin/playwright-core" install chromium
NODE_PATH="$browser/node_modules" bash eng/bench-compare/dashboard-viewers.sh sqlite "$OUT/view-sqlite"
```

Twenty Chromium contexts sign in with the read-only workflow role. They alternate between the workflow list and the newest visible run every five seconds, staggered by 250 ms. Each route gets 120 samples. Each sample starts when the link is activated and ends one animation frame after the destination URL and visible run summary or list links appear. This approximates the first useful paint. It excludes login, cold startup, scrolling, optional history and any deferred details that arrive later.

Inspect `viewers.json` for browser version, assembly hashes, scheduling lag, completeness and route-specific timings. HTTP errors, script errors, missed visits and delays of a full polling interval invalidate the run. The browser shares the server machine and all sessions use the same demo identity. Use WF22 F separately for throughput under management reads.

## Worker restart drills

Set `WF22_DLL` to an absolute path to the frozen Release `Runwick.Workloads.dll`. The runner copies its containing build directory, checks the managed runtime files at the end and independently verifies the child process logs. Use a new directory outside the build for each invocation.

```sh
export WF22_DLL="$DLL"
bash eng/bench-compare/wf-soak.sh sqlite "$OUT/sqlite" --quick
```

Repeat separately in `$OUT/postgres` and `$OUT/redis`. Run the following check on the three directories at their original locations.

```sh
python3 eng/bench-compare/wf-soak-report.py "$OUT" --quick >"$OUT/report.json"
```

The [short drill report](evidence/checkpoint-screen-2026-12-26/closed153-restarts-report.json) covers startup, replay and stale ownership. The checker compares runtime files and runner hashes across stores, reconciles each controller result with its round ledger and child logs, and checks for duplicate recovery IDs across the three stores.

For the 24-hour test, use a fresh output root and omit `--quick` from all four commands. Each store must complete 96 rounds of 1,000 checkpoints and expire the first workflow's details through retention. To check the saved ledgers against a full report later, run the following command.

```sh
python3 eng/bench-compare/wf-soak-canaries.py "$OUT" "$OUT/report.json" --epochs 96
```

### Observing the SQLite writer during restarts

On Linux x86-64 with Python 3.9 or later and `pidfd_open`, add `WF_SOAK_CAPTURE_WRITERS=1` to the SQLite invocation above. Use a persistent evidence directory outside the build. Omit `--quick` for the full drill.

```sh
WF_SOAK_CAPTURE_WRITERS=1 bash eng/bench-compare/wf-soak.sh sqlite "$OUT/sqlite" --quick
dir="$OUT/sqlite/wal-owners"
python3 -B eng/bench-compare/wf-soak-writers.py --identities "$dir/identities.jsonl" "$dir"/trace-*.jsonl.gz
```

The recorder samples the WAL writer every 50 ms and rotates compressed traces hourly. It matches the controller and its workers by process ID and start time, checking the run arguments and the worker's database path. A series of matching samples cannot prove uninterrupted ownership or identify a SQL statement. Keep raw traces private because they contain local paths and host identifiers.

Check `$OUT/sqlite/writer-exit-code` separately. A missing or nonzero value means the capture is incomplete. See `writer.log` for details. The recorder cannot turn a failed drill into a pass or invalidate a completed drill. After an interruption use `--allow-partial` on the summary command for diagnostics only.
