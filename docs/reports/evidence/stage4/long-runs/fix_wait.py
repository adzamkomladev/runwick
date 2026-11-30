#!/usr/bin/env python3
"""Remove the harness's load-gate pause from wait p99.

The backlog is seeded by one process and drained by the next. The driver must gate the drain process on load,
so on a busy host the seeded jobs can sit in the store while the driver waits. That pause is not queueing caused
by retained history. Each work result records the gate wait; subtract it from its due-to-handler p99.
"""
import json, os, statistics, sys
sys.path.insert(0, os.path.dirname(__file__))
from lib import SCRATCH, summarize

path = os.path.join(SCRATCH, "part1_summary.json")
p = json.load(open(path))

def cell_summary(vals):
    return {
        "jobsPerSec": summarize([v["jobsPerSec"] for v in vals]),
        "confirmed": summarize([v["confirmed"] for v in vals]),
        "duplicates": summarize([v["duplicatesJobsRunMinusAccepted"] for v in vals]),
        "finishReplayed": summarize([v["finishReplayed"] for v in vals]),
        "waitP99Ms": summarize([v["waitP99Ms"] for v in vals]),
        "handlerToConfirmedP99Ms": summarize([v["handlerToConfirmedP99Ms"] for v in vals]),
        "drainSeconds": summarize([v["drainSeconds"] for v in vals]),
    }

for key, cell in p.items():
    arms = ("retained",) if key.endswith("|old") else ("empty", "retained")
    for arm in arms:
        for v in cell[arm]:
            gate_ms = ((v.get("loadBefore") or {}).get("waitedSeconds", 0) or 0) * 1000
            if v.get("waitP99Ms") is not None and gate_ms:
                v["waitP99Ms"] = max(0.0, v["waitP99Ms"] - gate_ms)
        cell[arm + "Summary"] = cell_summary(cell[arm])
    if not key.endswith("|old"):
        e = cell["emptySummary"]["jobsPerSec"]["mean"]
        rt = cell["retainedSummary"]["jobsPerSec"]["mean"]
        cell["retainedOverEmpty"] = round(rt / e, 3) if e else None

json.dump(p, open(path, "w"), indent=1)
print("corrected wait p99 for gate pauses")
