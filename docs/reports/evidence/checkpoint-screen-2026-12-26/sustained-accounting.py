"""Reproduce the accounting for rejected WF22 C windows. Never qualifies a rate.

From the repo root, pass the raw confirmation directory and its frozen limits.
Use eng/bench-compare/wf-sustained.py for the actual qualification decision.
"""
import argparse
import hashlib
import json
from pathlib import Path
import runpy
import subprocess
import sys
import tempfile

BENCH = Path(__file__).resolve().parents[4] / "eng/bench-compare"
sys.path.insert(0, str(BENCH))
from wf_evidence import snapshot

window = runpy.run_path(str(BENCH / "wf-sustained.py"))["window"]


def account(source, limits, scratch):
    meta, runs, hashes = snapshot(source, scratch)
    if (any(meta[k] != limits[k] for k in ("rate", "store", "slots"))
            or meta["scenario"] != "c" or meta["producerCalls"] != 8
            or meta["pairs"] != 3 or meta["sustained"] != 1 or meta["quick"]):
        raise ValueError("unexpected confirmation settings")
    check = subprocess.run([sys.executable, BENCH / "wf22-summary.py", scratch], capture_output=True)
    failed = json.loads((scratch / "summary.json").read_bytes())["failedRuns"]
    if check.returncode != int(bool(failed)):
        raise ValueError("inconsistent summary status")

    rows = []
    versions = set()
    for entry in runs:
        file = entry["file"]
        raw = (scratch / file).read_bytes()
        j = json.loads(raw)
        versions.add(j["serverVersion"])
        key = f"{entry['arm']}-{j['bodyMs']:g}ms"
        metrics = window(j)
        rec, safe = j["reconcile"], j["safety"]
        issues = ("authorityLost", "lostCommittedEffects", "orphanActivations", "stuckEligibleRuns",
                  "doubleResolutions", "stepBodiesReexecuted", "completionSeenTwice", "acceptedNeverCompleted")
        if j["arm"] != "wf":
            issues += ("acceptedJobIdsMissing", "unexpectedOrRepeatedJobIds",
                       "invalidJobExecutions", "ordinaryReturnMismatches")
        if j["arm"] != "job":
            issues += ("acceptedWorkflowIdsMissing", "unexpectedOrRepeatedWorkflowIds")
        mixed_refusal = rec["refused"] and j["arm"] == "mixed"
        if (rec["accepted"] != rec["completed"] or rec["offered"] != rec["accepted"] + rec["refused"]
                or any(rec[k] for k in ("remaining", "unknown", "skippedInFlightCap", "earlyCalls"))
                or any(safe[k] for k in issues)
                or (safe["pass"], j["exitCode"]) != ((False, 3) if mixed_refusal else (True, 0))):
            raise ValueError(f"{file}: inspect incomplete or unsafe outcomes directly")
        rows.append(dict(file=file, sha256=hashlib.sha256(raw).hexdigest(), profile=key, round=entry["round"],
                         wf22Passed=file not in failed, safetyPassed=safe["pass"],
                         acceptedWorkSafe=safe["acceptedWorkSafe"], authorityLost=safe["authorityLost"],
                         offered=rec["offered"], completed=rec["completed"], refused=rec["refused"],
                         budgetMisses=[k for k, limit in limits["profiles"][key].items() if metrics[k] > limit],
                         **metrics))
    if len(versions) != 1 or len({(r["profile"], r["round"]) for r in rows}) != 18:
        raise ValueError("inconsistent server version or incomplete profiles")
    return dict(scope="Diagnostic accounting, no capacity certification", limits=limits, commit=meta["commit"],
                serverVersion=versions.pop(), inputsSha256=hashes, failedRuns=failed, windows=rows)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("limits", type=Path)
    args = parser.parse_args()
    with tempfile.TemporaryDirectory() as temp:
        result = account(args.source, json.loads(args.limits.read_bytes()), Path(temp))
    print(json.dumps(result, indent=2, allow_nan=False))
