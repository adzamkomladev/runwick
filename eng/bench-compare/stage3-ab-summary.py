#!/usr/bin/env python3
"""Report matched acceptance runs from stage2.py --fast-path (Stage 3 add rows and Stage 4 worker rows)."""
import argparse
from collections import defaultdict
import json
from pathlib import Path
import statistics

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("directory", type=Path)
p.add_argument("--run-id", help="report only the Stage 4 worker rows of this stage2.py invocation")
p.add_argument("--only-stage3", action="store_true", help="ignore Stage 4 worker rows")
a = p.parse_args()
workloads = defaultdict(lambda: defaultdict(dict))
workers = defaultdict(lambda: defaultdict(dict))
failed = False
fmt = lambda xs, digits: f"{statistics.median(xs):.{digits}f} ({min(xs):.{digits}f}–{max(xs):.{digits}f})" if xs else "—"
for path in [] if a.only_stage3 else sorted(a.directory.glob("stage4-*.json")):
    if a.run_id is not None and f"-{a.run_id}-" not in path.name:  # filter by name first: an archived broken file cannot fail this sweep
        continue
    with path.open() as stream:
        row = json.load(stream)
    if a.run_id is not None and row.get("runId") != a.run_id:
        continue
    arm = row["fastPath"] + (f" ca{row['claimAhead']} cif{row['claimsInFlightSetting']} buf{int(row['buffered'])} cap{row.get('finishCap', 32)}" if row["fastPath"] != "off" else "")
    # a row without a run id pairs with nothing
    workers[row["store"], row["storage"], row["slots"], row["jobs"], row.get("runId") or path.stem][arm][int(path.stem.rsplit("-r", 1)[1])] = row
for path in [] if a.run_id is not None else sorted(a.directory.glob("stage3-*.json")):
    with path.open() as stream:
        row = json.load(stream)
    payload = str(row["payloadBytes"]) + ("/65536@20%" if row.get("mixedPayload") else "")
    key = row["store"], row["storage"], row["callers"], row["batchItems"], row["producerCalls"], payload, row.get("renewEveryMs", 0), row["jobs"]
    workloads[key][row["fastPath"]][int(path.stem.rsplit("-r", 1)[1])] = row

if not workloads and not workers:
    p.error("no Stage 3 or Stage 4 runs found")

if workers:
    print("Store      Storage  Slots Jobs   Arm                  Good/All Confirmed/expected Jobs/s median (range)   Paired ratio (range)   Jobs/claim Jobs/finish Renew p99 ms Wait p99 ms Lease margin min ms Duplicates Writer stmts/job WAL B/job median (range)    WAL paired ratio (range)")
for (store, storage, slots, _, _), arms in sorted(workers.items(), key=lambda kv: tuple(str(x) for x in kv[0])):
    valid = lambda r: r["returncode"] == 0 and not r["idleGateTimedOut"] and r["confirmed"] == r["jobs"] and not r.get("drainTimedOut")
    for arm, rounds in sorted(arms.items(), key=lambda item: (item[0] != "off", item[0])):
        rows = list(rounds.values())
        good = [r for r in rows if valid(r)]
        control = arms.get("off", {})
        ratios = [r["jobsPerSec"] / control[i]["jobsPerSec"] for i, r in rounds.items()
                  if arm != "off" and i in control and valid(r) and valid(control[i])]
        pick = lambda k: [r[k] for r in good if r.get(k) is not None]
        wal_ratios = [r["walBytesPerJob"] / control[i]["walBytesPerJob"] for i, r in rounds.items()
                      if arm != "off" and i in control and valid(r) and valid(control[i]) and r.get("walBytesPerJob") and control[i].get("walBytesPerJob")]
        margin = min(pick("leaseMarginMinMs"), default=None)
        print(f"{store:10} {storage:7} {slots:5} {rows[0]['jobs']:6} {arm:20} {len(good)}/{len(rows):<6} "
              f"{sum(r['confirmed'] for r in rows)}/{sum(r['jobs'] for r in rows):<12} {fmt(pick('jobsPerSec'), 0):23} {fmt(ratios, 3):22} "
              f"{fmt(pick('jobsPerClaim'), 2):10} {fmt(pick('jobsPerFinish'), 2):11} {fmt(pick('renewP99Ms'), 2):12} {fmt(pick('localWaitP99Ms'), 2):11} "
              f"{'—' if margin is None else f'{margin:.0f}':19} {sum(pick('duplicateHandlerCalls')):<10} {'invalid' if any(r.get('writerCountsIncomplete') for r in good) else fmt(pick('writerStatementsPerJob'), 2):16} "
              f"{fmt(pick('walBytesPerJob'), 0):30} {fmt(wal_ratios, 3)}")
        failed |= len(good) != len(rows) or (arm != "off" and len(ratios) != len(rows))

if workloads:
    print("Store      Storage  C Batch Slots       Payload bytes Renew ms Arm                  Good/All Jobs seen/expected Receipts matched/expected Jobs/s median (range)   Paired ratio (range)   Renew p99 ms (range)")
for (store, storage, callers, batch, slots, payload, renewal, _), arms in sorted(workloads.items()):
    def valid(row):
        return (row["returncode"] == 0 and not row["idleGateTimedOut"]
                and row["confirmed"] == row["uniqueJobIds"] == row["jobs"]
                and row["confirmedReceipts"] == row["expectedReceipts"])

    for arm, rounds in sorted(arms.items(), key=lambda item: (item[0] != "off", item[0])):
        rows = list(rounds.values())
        rates = [r["jobsPerSec"] for r in rows if valid(r)]
        control = arms.get("off", {})
        ratios = [r["jobsPerSec"] / control[i]["jobsPerSec"] for i, r in rounds.items()
                  if arm != "off" and i in control and valid(r) and valid(control[i])]
        jobs = f"{sum(r['confirmed'] for r in rows)}/{sum(r['jobs'] for r in rows)}"
        receipts = f"{sum(r['confirmedReceipts'] for r in rows)}/{sum(r['expectedReceipts'] for r in rows)}"
        good = f"{len(rates)}/{len(rows)}"
        renew_p99 = [r["renewP99Ms"] for r in rows if valid(r) and r.get("renewP99Ms") is not None]
        print(f"{store:10} {storage:7} {callers:2} {batch:5} {slots:5} {payload:19} {renewal:8} {arm:20} {good:8} {jobs:18} {receipts:25} {fmt(rates, 0):23} {fmt(ratios, 3):22} {fmt(renew_p99, 2)}")
        failed |= len(rates) != len(rows) or (arm != "off" and len(ratios) != len(rows))

raise SystemExit(int(failed))
