#!/usr/bin/env python3
"""Report matched acceptance runs from stage2.py --fast-path."""
import argparse
from collections import defaultdict
import json
from pathlib import Path
import statistics

p = argparse.ArgumentParser(description=__doc__)
p.add_argument("directory", type=Path)
a = p.parse_args()
workloads = defaultdict(lambda: defaultdict(dict))
failed = False
for path in sorted(a.directory.glob("stage3-*.json")):
    with path.open() as stream:
        row = json.load(stream)
    payload = str(row["payloadBytes"]) + ("/65536@20%" if row.get("mixedPayload") else "")
    key = row["store"], row["storage"], row["callers"], row["batchItems"], row["producerCalls"], payload, row.get("renewEveryMs", 0), row["jobs"]
    workloads[key][row["fastPath"]][int(path.stem.rsplit("-r", 1)[1])] = row

if not workloads:
    p.error("no Stage 3 runs found")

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
        fmt = lambda xs, digits: f"{statistics.median(xs):.{digits}f} ({min(xs):.{digits}f}–{max(xs):.{digits}f})" if xs else "—"
        jobs = f"{sum(r['confirmed'] for r in rows)}/{sum(r['jobs'] for r in rows)}"
        receipts = f"{sum(r['confirmedReceipts'] for r in rows)}/{sum(r['expectedReceipts'] for r in rows)}"
        good = f"{len(rates)}/{len(rows)}"
        renew_p99 = [r["renewP99Ms"] for r in rows if valid(r) and r.get("renewP99Ms") is not None]
        print(f"{store:10} {storage:7} {callers:2} {batch:5} {slots:5} {payload:19} {renewal:8} {arm:20} {good:8} {jobs:18} {receipts:25} {fmt(rates, 0):23} {fmt(ratios, 3):22} {fmt(renew_p99, 2)}")
        failed |= len(rates) != len(rows) or (arm != "off" and len(ratios) != len(rows))

raise SystemExit(int(failed))
