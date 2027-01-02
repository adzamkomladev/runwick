"""Summarize wf-checkpoint-pairs.sh CONTROL [SCREEN [CONFIRM]] without pooling slot counts."""
import csv
import json
import math
from pathlib import Path
import statistics
import sys

metrics = ("stepsPerSec", "checkpointP99Ms", "claimP99Ms", "runP99Ms", "walBytesPerStep")


def ratios(rows, phase):
    rounds = 7 if phase == "confirm" else 5
    pairs = {}
    versions, lengths = set(), set()
    for row in rows:
        slots, rnd, arm = int(row["slots"]), int(row["round"]), row["arm"]
        completed, steps = int(row["completed"]), int(row["steps"])
        if row["phase"] != phase or int(row["authorityLost"]) or completed <= 0 or steps % completed:
            raise ValueError("phase, ownership or completion mismatch")
        length = steps // completed
        if completed != {(1, 16): 256, (1, 1): 64, (100, 16): 64, (100, 1): 12}.get((length, slots)):
            raise ValueError("unexpected step count or concurrency")
        versions.add(row["serverVersion"])
        lengths.add(length)
        key = slots, rnd, arm
        if key in pairs:
            raise ValueError("duplicate arm")
        pairs[key] = {m: float(row[m]) for m in metrics}
        if not all(math.isfinite(x) and x > 0 for x in pairs[key].values()):
            raise ValueError("missing or nonpositive metric")
    expected = [(s, r, a) for s in (16, 1) for r in range(1, rounds + 1)
                for a in (("base", "candidate") if r % 2 else ("candidate", "base"))]
    if list(pairs) != expected or len(versions) != 1 or "" in versions or len(lengths) != 1:
        raise ValueError("incomplete, reordered or mismatched comparison")
    result = {}
    for slots in (16, 1):
        for metric in metrics:
            values = [(pairs[slots, r, "base"][metric], pairs[slots, r, "candidate"][metric]) for r in range(1, rounds + 1)]
            changes = [b / a for a, b in values]
            result[f"{slots}/{metric}"] = dict(base=statistics.median(a for a, _ in values),
                                               candidate=statistics.median(b for _, b in values),
                                               median=statistics.median(changes), low=min(changes), high=max(changes))
    return (versions.pop(), lengths.pop()), result


def summarize(dirs):
    if not 1 <= len(dirs) <= 3:
        raise ValueError("expected CONTROL [SCREEN [CONFIRM]]")
    identity = driver = None
    report = {}
    for phase, d in zip(("control", "screen", "confirm"), dirs):
        if (d / "phase").read_text().strip() != phase:
            raise ValueError("unexpected phase")
        hashes = {"base": {}, "candidate": {}}
        for line in (d / "hashes").read_text().splitlines():
            digest, path = line.split()
            arm, name = path.split("/")
            hashes[arm][name] = digest
        with (d / "pairs.csv").open() as f:
            profile, result = ratios(csv.DictReader(f), phase)
        current = profile, hashes["base"], (d / "server").read_text(), (d / "runtime").read_text()
        if identity is not None and current != identity:
            raise ValueError("control does not match test workload, runtime or server")
        identity = current
        candidate = hashes["candidate"]
        if not {"Runwick.Workloads.dll", "Runwick.Postgres.dll"} <= hashes["base"].keys():
            raise ValueError("missing workload or driver hash")
        if phase == "control":
            if candidate != hashes["base"]:
                raise ValueError("different builds in identical-build control")
        else:
            changed = candidate.get("Runwick.Postgres.dll")
            if (not changed or changed == hashes["base"]["Runwick.Postgres.dll"]
                    or candidate != dict(hashes["base"], **{"Runwick.Postgres.dll": changed})
                    or (driver and changed != driver)):
                raise ValueError("expected exactly one matching driver change")
            driver = changed
        report[phase] = result
    noisy = [key for key, x in report["control"].items() if x["low"] < .95 or x["high"] > 1.05]
    misses = []
    for phase in ("screen", "confirm"):
        for key, x in report.get(phase, {}).items():
            if key == "16/stepsPerSec":
                missed = x["median"] < 1.1
            elif key == "1/stepsPerSec":
                missed = x["median"] < 1
            else:
                missed = x["median"] > 1.05
            if missed:
                misses.append(f"{phase}/{key}")
    status = ("inconclusive" if noisy else "control only" if len(dirs) == 1 else "miss" if misses
              else "needs confirmation" if len(dirs) == 2 else "timing thresholds met")
    return dict(status=status, noisyControls=noisy, missedThresholds=misses, comparisons=report)


if __name__ == "__main__":
    print(json.dumps(summarize([Path(d) for d in sys.argv[1:]]), indent=2))
