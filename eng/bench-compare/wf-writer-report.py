"""Correlate sampled Linux WAL writer PIDs with WF22 C refusal windows.

Only samples fully inside an offer's call interval count. A missing observation
is not evidence that the file was unlocked. No SQL statement can be inferred.
"""
from collections import Counter
import json
from pathlib import Path
import sys


def report(result, lines):
    rows = (json.loads(line) for line in lines)
    header = next(rows)
    clock = result.get("sqliteClock")
    if result.get("store") != "sqlite" or result.get("scenario") != "c" or not clock:
        raise ValueError("expected a SQLite C result with a recorded monotonic origin")
    db = Path(header["database"])
    if db.name != "runwick.db" or db.parent.name != clock["directory"] or not db.parent.name.startswith("bench-runwick-s2-"):
        raise ValueError("writer trace belongs to another database")
    if clock["ticksPerSecond"] != 1_000_000_000:
        raise ValueError("expected Linux Stopwatch nanoseconds")
    rec = result["reconcile"]
    windows = rec["refusalSamples"]
    if len(windows) != min(20, rec["refused"]):
        raise ValueError("missing refusal windows")
    counts = [Counter() for _ in windows]
    totals = Counter()
    last = -1
    for row in rows:
        start, end = row["startNs"], row["observedNs"]
        if not last <= start <= end:
            raise ValueError("invalid monotonic sample order")
        last = end
        start -= clock["startTicks"]
        end -= clock["startTicks"]
        if start < 0 or end > result["elapsedSeconds"] * 1e9:
            continue
        pid = row["writerPid"]
        owner = "unlocked" if pid is None else "workload" if pid == clock["pid"] else f'{pid}@{row["startTicks"]}'
        totals[owner] += 1
        for window, observed in zip(windows, counts):
            if window["startMs"] * 1e6 <= start and end <= window["endMs"] * 1e6:
                observed[owner] += 1
    if not totals:
        raise ValueError("no samples overlap the workload")
    details = [dict(w, samples=c) for w, c in zip(windows, counts)]
    output = {"intervalMs": header["intervalMs"], "samples": totals, "refused": rec["refused"], "windows": details}
    if "sqliteWriter" in result:
        probe = result["sqliteWriter"]
        groups = probe["longest"]
        if len(groups) != min(128, probe["slowGroups"]):
            raise ValueError("incomplete slow writer groups")
        output["slowGroups"] = probe["slowGroups"]
        output["minimumMs"] = probe["minimumMs"]
        output["omitted"] = probe["slowGroups"] - len(groups)
        for w in details:
            w["overlappingGroups"] = [g for g in groups if g["startMs"] < w["endMs"] and g["endMs"] > w["startMs"]]
    return output


if __name__ == "__main__":
    with open(sys.argv[1]) as result, open(sys.argv[2]) as trace:
        print(json.dumps(report(json.load(result), trace), indent=2))
