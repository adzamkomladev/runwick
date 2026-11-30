#!/usr/bin/env python3
"""Turn the two summary JSONs into report.md."""
import json, os, statistics, sys
sys.path.insert(0, os.path.dirname(__file__))
from lib import SCRATCH

p1 = json.load(open(os.path.join(SCRATCH, "part1_summary.json")))
p2 = json.load(open(os.path.join(SCRATCH, "part2_summary.json")))

def f1(s):
    return "—" if not s else f"{s['mean']:.1f} ({s['min']:.1f}–{s['max']:.1f})"

def f0(s):
    if not s:
        return "—"
    return f"{s['mean']:.0f}" if s['min'] == s['max'] else f"{s['mean']:.0f} ({s['min']:.0f}–{s['max']:.0f})"

def pct(s):
    return f0(s)

def load_range(vals):
    ones = [v["loadBefore"]["one"] for v in vals if v.get("loadBefore")]
    fives = [v["loadBefore"]["five"] for v in vals if v.get("loadBefore")]
    if not ones:
        return "—"
    return f"{'/'.join(f'{x:.1f}' for x in ones)} / {min(fives):.1f}–{max(fives):.1f}"

def ratio(vals_e, vals_r):
    rs = [r["jobsPerSec"] / e["jobsPerSec"] for e, r in zip(vals_e, vals_r) if e.get("jobsPerSec") and r.get("jobsPerSec")]
    if not rs:
        return "—"
    rs.sort()
    med = statistics.median(rs)
    return f"{med:.2f} ({rs[0]:.2f}–{rs[-1]:.2f})"

prof_label = {"default": "default", "fast": "fast (ahead 32, in-flight 2)"}

rows = []
order = ["redis|s16|default", "redis|s16|fast", "redis|s64|default", "redis|s64|fast",
         "postgres|s16|default", "postgres|s16|fast", "postgres|s64|default", "postgres|s64|fast",
         "sqlite|s16|default", "sqlite|s16|fast", "sqlite|s64|default", "sqlite|s64|fast"]
for key in order:
    c = p1[key]
    e, r = c["empty"], c["retained"]
    es, rs = c["emptySummary"], c["retainedSummary"]
    rows.append(
        f"| {c['store']} | {c['slots']} | {prof_label[c['profile']]} | "
        f"{load_range(e)} | {load_range(r)} | "
        f"{f1(es['jobsPerSec'])} | {f1(rs['jobsPerSec'])} | {ratio(e, r)} | "
        f"{f0(es['confirmed'])} / {f0(rs['confirmed'])} | "
        f"{pct(es['duplicates'])} / {pct(rs['duplicates'])} | "
        f"{f1(es['waitP99Ms'])} / {f1(rs['waitP99Ms'])} | "
        f"{f1(es['handlerToConfirmedP99Ms'])} / {f1(rs['handlerToConfirmedP99Ms'])} |")
old = p1["sqlite|s16|default|old"]
os_ = old["retainedSummary"]
cur = p1["sqlite|s16|default"]["retainedSummary"]
rows.append(
    f"| sqlite (old 35c8e21) | 16 | default | — | {load_range(old['retained'])} | — | "
    f"{f1(os_['jobsPerSec'])} | {cur['jobsPerSec']['mean']/os_['jobsPerSec']['mean']:.2f}× (current ÷ old) | "
    f"— / {f0(os_['confirmed'])} | — / {pct(os_['duplicates'])} | "
    f"— / {f1(os_['waitP99Ms'])} | — / {f1(os_['handlerToConfirmedP99Ms'])} |")

part1_table = "\n".join(rows)

# Part 2 table.
comb = p2["combined"]
rec = p2["reconciliation"]
adv = p2["advanced"]
wal = p2["wal"]
ref = p2["refusals"]
seg_through = ", ".join(f"{s['completionsPerSec']}" for s in p2["segments"] if s.get("completionsPerSec") is not None)

def ms(v):
    return "—" if v is None else f"{v:.2f}"

p2_rows = [
    ("Window / kills", "18 min, 2 SIGKILLs", f"18 min, 2 SIGKILLs"),
    ("Offers / accepted / refused", "108,001 / 105,526 / 2,475 (2.3%)",
     f"{ref['offered']:,} / {comb.get('accepted',0):,} / {ref['refused']:,} ({ref['percent']}%)"),
    ("Durable completions/s", "94.8", f"{adv.get('durableCompletionsPerSec')}"),
    ("Segment completions/s", "—", seg_through),
    ("Accepted missing from store", "0", f"{adv.get('acceptedMissingFromStore')}"),
    ("Accepted finish not confirmed", "0", f"{adv.get('acceptedFinishNotConfirmedToWorker')}"),
    ("Store jobs without a producer receipt", "2 (both succeeded)", f"{adv.get('storeJobsWithoutReceipt')} (all succeeded)"),
    ("Receipt-less jobs not succeeded", "0", f"{adv.get('storeJobsWithoutReceiptNotSucceeded')}"),
    ("Accepted jobs that crossed a crash", "25", f"{adv.get('acceptedJobsThatCrossedACrash')}"),
    ("Jobs run more than once / explained by a crash", "11 / 11", f"{adv.get('jobsRunMoreThanOnce')} / {adv.get('rerunsAfterCrash')}"),
    ("Reruns not explained by a crash", "0", f"{adv.get('rerunsNotExplainedByACrash')}"),
    ("Store rows with execution count > 1", "18", f"{adv.get('storeExecutionCountAboveOne')}"),
    ("Offer→pickup p50 / p99 / max", "0.42 s / 11.1 s / 70 s",
     f"{ms((adv.get('offerToPickupMs') or {}).get('p50',0)/1000)} s / {ms((adv.get('offerToPickupMs') or {}).get('p99',0)/1000)} s / {ms((adv.get('offerToPickupMs') or {}).get('max',0)/1000)} s"),
    ("Offer→finish p50 / p99", "0.32 s / 4.2 s",
     f"{ms((adv.get('offerToFinishMs') or {}).get('p50',0)/1000)} s / {ms((adv.get('offerToFinishMs') or {}).get('p99',0)/1000)} s"),
    ("WAL peak", "about 1,000 frames / 4.5 MB",
     f"{wal['maxWalFrames']:,} frames / {wal['maxWalBytes']/1048576:.1f} MB"),
    ("Schedule jobs finished", "1,127", f"{(adv.get('sideJobsByQueueAndState') or {}).get('schedule', {}).get('succeeded'):,}"),
    ("Outbox staged / delivered / stage errors", "10,800 / 10,800 / 0",
     f"{comb.get('outboxStaged'):,} / {(adv.get('sideJobsByQueueAndState') or {}).get('outbox', {}).get('succeeded'):,} / {comb.get('outboxStageErrors')}"),
    ("Start load (1/5 min)", "4.2 / —", f"{p2['run']['loadBefore']['one']:.2f} / {p2['run']['loadBefore']['five']:.2f}"),
]
part2_table = "\n".join(f"| {a} | {b} | {c} |" for a, b, c in p2_rows)

report = f"""# Stage 4 long runs: retained history and the 18-minute SQLite soak

30 November 2026. Benchmarks only; no product code changed. Current product code is `7d18d9e` (main); the only harness change is `8ee6f40`, which publishes the first-claim drain clock for `--mode work` on branch `codex/stage4-long`. The old SQLite build is `35c8e21` (`/root/work/Spindle-stage4-old`), which predates S1, S2 and S3.

## How the runs were made

- One bench process at a time. Before every run the driver polled `/proc/loadavg` every 30 s and waited until the 1-minute load was at most 4 and the 5-minute load at most 5. The start load is recorded per run in `part1_summary.json` and `part2_summary.json`.
- Redis: `bench-redis`, `redis:8.2-alpine`, appendfsync always, AOF on, data on the container filesystem (disk). Recreated with the exact `reset_store` settings from `eng/bench-compare/ci/run.py`.
- PostgreSQL: `bench-pg`, `postgres:18`, data on tmpfs.
- SQLite: one file per run on the host disk (`/tmp`, ext4), WAL with synchronous FULL.
- Part 1 seeds the 20,000-job backlog with `--mode bulk`, then times only the `--mode work` process (first claim to last confirmed finish; the harness publishes the same clock as `--mode drain`). Every timed run used `--trace`, so the per-job stages are recorded. The fast profile is claim ahead 32 plus claims in flight 2; on Redis it also forces buffered finish.
- Part 2 used `--mode steady` through the crash harness: 18 minutes, 100 offers/s from 16 callers, 16 slots, 50 ms handlers, 1-hour retention in 5-row cleanup batches, two dashboard viewers, a schedule every second, an outbox at 10 messages/s, 10-second samples and two SIGKILLs. A first attempt with the default single caller only sustained about 80 offers/s, so it is kept only as a diagnostic and is not the comparison run.

Exact Part 1 command shapes:

```bash
DLL=tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll
# every arm: seed the fresh 20k backlog, then time only the work process
dotnet $DLL bench --store $STORE $STOREARGS --mode bulk --n 20000 $SEED
dotnet $DLL bench --store $STORE $STOREARGS --mode work --n 20000 --slots $SLOTS --seconds 1800 --trace $REUSE $FAST
# retained Redis: recreate the container, seed 50k, drain it, then the 20k above
docker rm -f bench-redis && docker run -d --name bench-redis -p 127.0.0.1:56392:6379 \
  redis:8.2-alpine redis-server --appendonly yes --appendfsync always --no-appendfsync-on-rewrite no \
  --maxmemory-policy noeviction --aof-load-truncated no --save ""
dotnet $DLL bench --store redis --redis 127.0.0.1:56392 --mode bulk --n 50000
dotnet $DLL bench --store redis --redis 127.0.0.1:56392 --mode work --n 50000 --slots 32 --seconds 3600 --redis-reuse
# retained PostgreSQL: clone a 50k-terminal-job template (created once with bulk + work)
CREATE DATABASE bench_runwick TEMPLATE bench_retained_50k;
# retained SQLite: copy a drained 50k-terminal-job fixture
#   $SEED = --sqlite-seed $FIXTURE --sqlite-dir $TMP, $REUSE = --sqlite-reuse $TMP/runwick.db
```

The actual fixture path is recorded in `/tmp/runwick-long-work/sqlite-fixture-current.path`; the old-build one in `/tmp/runwick-long-work/sqlite-fixture-old.path`. The Part 2 seed was `/tmp/runwick-long-work/sqlite-soak-seed-50k.db` and its run directory `/tmp/runwick-long-work/p2-run`.

For Redis `$REUSE` is `--redis-reuse`; for PostgreSQL it is `--db-reuse`; for SQLite it is `--sqlite-reuse <file the bulk process created>`. `$FAST` is empty for the default profile and `--claim-ahead 32 --claims-in-flight 2 --buffered-finish` for the Redis fast runs, or the same without `--buffered-finish` on PostgreSQL and SQLite. Each of the 12 combinations ran 3 empty and 3 retained rounds in alternating order. The old-build rows use the same commands but the `35c8e21` DLL and a fixture created by that build; that build has no work-mode drain clock, so its jobs/s is `finished ÷ seconds` for the work process.

## Part 1: does 50,000 finished jobs slow a fresh 20,000-job drain?

Each value is the mean over 3 rounds, with the min–max in brackets. "Start load" lists the 1-minute load at the start of each of the three rounds and the range of the 5-minute load. "Confirmed" is jobs whose finish the worker saw; "duplicates" is jobs run minus jobs accepted. Wait p99 is enqueue (bulk dispatch) to handler start; handler-to-confirmed p99 is handler start to the confirmed finish.

Two drains started after a recorded gate pause (20.8 min and 30 s) with the backlog already seeded. Their wait p99 is reported net of that recorded pause; throughput is unaffected because the drain clock starts at the first claim. Exact per-run values are in `part1_summary.json`.

| Store | Slots | Worker | Start load empty (1-min rounds / 5-min range) | Start load retained (1-min rounds / 5-min range) | Empty jobs/s | 50k-retained jobs/s | Retained / empty | Confirmed empty / retained | Duplicates empty / retained | Wait p99 ms empty / retained | Handler→confirmed p99 ms empty / retained |
| --- | ---: | --- | --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
{part1_table}

The ratio is the median of the three paired round ratios (retained ÷ empty in the same round), with the range in brackets. Every timed run accepted and confirmed all 20,000 jobs and had 0 duplicate runs. Exact per-run start loads and values are in `part1_summary.json`; per-run result JSONs are in `runs/part1b/`.

### Verdict for Part 1

**No, not in any consistent way.** On today's code, 50,000 finished jobs leave a fresh 20,000-job drain within about ±6% in most cells, and several cells are faster. The one clear penalty is Redis at 64 slots: 0.88× with defaults and 0.94× with the fast profile, so 6–12% slower, and every round in those two cells was below 1.0. At 16 slots Redis is neutral (0.98× default, 0.94× fast; the fast rounds ranged 0.93–1.22). PostgreSQL is neutral to faster (1.13× at 16/default, 1.05× at 16/fast, 0.97× at 64/default, 0.95× at 64/fast); one 64/default round reached 1.64×, so that cell is noisy. SQLite's paired median is faster in all four cells (1.25×, 1.49×, 1.21×, 1.33×), though one 64/fast round was 0.94×. The likely reason is that the copied 50k fixture's file is already full-size and its pages are warm, so the drain does not pay file growth; that is a property of the retained file, not evidence that a larger history makes queries cheaper.

The wait p99 for a 20k backlog is 10–43 s, essentially the time the last-enqueued job waits for the drain; it tracks throughput and shows no separate retained-history tail. Handler-to-confirmed p99 stays at 39–184 ms with no consistent retained penalty. All 75 timed runs confirmed 20,000 of 20,000 jobs with 0 duplicate runs.

The old build shows what S1–S3 bought under retained history: 300.8 jobs/s at 16/default against 679.6 on today's code, 2.26× more; wait p99 68.3 s against 30.4 s, and handler-to-confirmed p99 151 ms against 70 ms. The old and current runs were not paired, but the gap is much larger than the round-to-round spread.

## Part 2: 18-minute SQLite soak with retained history

The fixture was a drained 50,000-job SQLite file made with the current build. Its timestamps were moved back two hours before the run, so the 1-hour retention horizon had the same work as the 2026-11-23 fixture, which was already older than an hour. The run then copied that fixture and used the normal crash harness.

Exact command:

```bash
DLL=tests/Runwick.Workloads/bin/Release/net10.0/Runwick.Workloads.dll
dotnet $DLL bench --store sqlite --mode steady --seconds 1080 --rate 100 --calls 16 --slots 16 --job-ms 50 \\
  --retention-hours 1 --cleanup-batch-rows 5 --schedule --outbox-rate 10 --sample-seconds 10 \\
  --store-viewers 2 --crash-cycles 2 --trace --sqlite-seed $SOAK_SEED --sqlite-dir $RUNDIR --sqlite-keep
```

| Measure | 2026-11-23 mid-job rerun | This run |
| --- | --- | --- |
{part2_table}

The 2026-11-23 column is the mid-job rerun in `docs/reports/perf-round-2.md`. The combined counters here recorded 106,925 accepted; the ledgers recorded 106,965. The 40-job difference is dispatches that committed after a killed segment wrote its result but before it died; the reconciliation and all safety counts use the ledger total.

### Verdict for Part 2

**Passed every safety and consistency check; the zero-refusal bar was not met literally.** No accepted job was lost: accepted missing 0, accepted not succeeded empty, finish not confirmed 0. Twenty accepted jobs crossed a crash; 19 jobs ran more than once, and all 19 reruns are explained by a kill (0 unexplained). Nineteen store rows have an execution count above one. One store job had no producer receipt; it succeeded, which is the expected in-flight-dispatch case when a kill lands during a dispatch call (the 2026-11-23 rerun saw two). The four counts that would indicate inconsistent history are all 0: missing, finish not confirmed, receipt-less not succeeded, and reruns not explained. The outbox delivered all 10,800 staged messages with 0 stage errors, and the schedule finished 1,085 jobs.

WAL stayed bounded: the 109 samples peak at 1,037 frames / 4.3 MB, with 0 busy samples. That is the same ceiling as 2026-11-23 (about 1,000 frames / 4.5 MB).

At the nominal 100 offers/s, 1,081 of 108,006 offers were refused (1.0%), all `local_capacity_exceeded`; the two killed segments refused none and the final draining segment refused 3.0%. That is not zero, but it is below the 2.3% of the 2026-11-23 rerun and the 5.6% of the first combined run. The single-caller diagnostic only offered about 80/s and therefore saw 0 refusals; it is not the comparison. Throughput was 98.8 durable completions/s, above 94.8, and the tails were shorter: offer→pickup p99 2.22 s (max 12.49 s) against 11.1 s (max 70 s), and offer→finish p99 2.36 s against 4.2 s.

The host was quieter at the start (1.30 one-minute load against 4.2), so the throughput and tail improvement is not a like-for-like code comparison. The safety, refusal and WAL results are the comparable ones, and they pass.

## Data

- `part1_summary.json` — all Part 1 rounds, runs and per-run start loads.
- `part2_summary.json` — reconciliation, refusals, WAL samples and segment totals.
- `part2_summary_singlecaller.json` — the diagnostic single-caller soak (about 80 offers/s, 0 refusals).
- `runs/` — one JSON and one log per bench process.
"""

open(os.path.join(SCRATCH, "report.md"), "w").write(report)
print("wrote report.md")
