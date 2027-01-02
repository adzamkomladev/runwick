"""Verify three or more independent WF22 C windows at one target rate.

WF22_PRODUCER_CALLS=8 WF22_RATE=4 bash eng/bench-compare/wf22.sh sqlite c 3 --sustained --evidence DIR
python3 eng/bench-compare/wf-sustained.py DIR [--budgets frozen.json] > report.json

Use predeclared limits in ms. Example file shape (illustrative limits only):
{"store":"sqlite","slots":16,"rate":4,"profiles":{
 "job-0ms":{"oldestMaxMs":500,"acceptP99Ms":100,"completionP99Ms":300}}}
With --budgets supply all three limits for job, wf and mixed at 0ms and 10ms.
Oldest age includes warm-up. Both p99s start at the scheduled offer and
exclude warm-up. Exit 0 requires every window to pass. When --budgets is
given, exit 1 indicates missed or incomplete budgets. Exit 2 indicates
invalid inputs or failed run evidence.
"""
import argparse
import hashlib
import json
from pathlib import Path
import statistics
import subprocess
import sys
import tempfile

from wf_evidence import scheduled, check_producers, check_window, number, snapshot


def backlog(j):
    counts, ages = scheduled(j, 1200, require_age=True)
    blocks = []
    for offset in (300, 600, 900):
        block = ages[offset:offset+300]
        blocks.append(dict(outstandingMedian=statistics.median(counts[offset:offset+300]),
                           oldestMedianMs=statistics.median(block), oldestMaxMs=max(block)))
    return blocks, max(ages)


def window(j):
    rec = j["reconcile"]
    if j["completionClock"] != "settlement" or j["safety"]["acceptedWorkSafe"] is not True:
        raise ValueError("settlement evidence failed")
    check_producers(j)
    blocks, oldest = backlog(j)
    check_window(j)
    return dict(blocks=blocks, oldestMaxMs=oldest, acceptP99Ms=rec["measuredOfferToAcceptMs"]["p99"],
                completionP99Ms=rec["offerToCompletionMs"]["p99"], accepted=rec["accepted"],
                measuredOffers=rec["measuredOffers"], measuredCompletedInWindow=rec["measuredCompletedInWindow"],
                completionsPerSec=j["completionsPerSec"], startedUtc=j["startedUtc"])


def validate(source, scratch):
    meta, runs, hashes = snapshot(source, scratch)
    if (meta["scenario"] != "c" or type(meta["sustained"]) is not int or meta["sustained"] != 1
            or meta["quick"] or meta["pairs"] < 3 or meta["producerCalls"] != 8):
        raise ValueError("expected at least three sustained WF22 C rounds with eight producer slots")
    # Includes serial start times, six profiles per round, safety, 99% in
    # window, final outstanding count and non-growing five-minute medians.
    check = subprocess.run([sys.executable, Path(__file__).with_name("wf22-summary.py"), scratch],
                           capture_output=True, text=True)
    if check.returncode:
        report = scratch / "summary.json"
        failures = json.loads(report.read_text())["failedRuns"] if report.exists() else check.stderr.strip()
        raise ValueError(f"WF22 summary rejected evidence: {failures}")
    return meta, runs, hashes


def analyze(source, budgets=None):
    with tempfile.TemporaryDirectory() as temp:
        scratch = Path(temp)
        meta, runs, hashes = validate(source, scratch)
        settings = {k: meta[k] for k in ("store", "slots", "rate")}
        if budgets is not None and any(budgets[k] != v for k, v in settings.items()):
            raise ValueError("budget store, slots or rate mismatch")
        limits = {} if budgets is None else budgets["profiles"]
        profiles = {}
        versions = set()
        for run in runs:
            name = run["file"]
            data = (scratch / name).read_bytes()
            j = json.loads(data)
            versions.add(j["serverVersion"])
            if len(versions) != 1 or not j["serverVersion"]:
                raise ValueError("missing or inconsistent server version")
            key = f"{run['arm']}-{j['bodyMs']:g}ms"
            try:
                row = window(j)
            except (KeyError, ValueError, TypeError) as error:
                raise ValueError(f"{name}: {error}") from error
            row.update(round=run["round"], file=name, sha256=hashlib.sha256(data).hexdigest())
            profiles.setdefault(key, {"windows": []})["windows"].append(row)

    missed = incomplete = False
    for key, profile in profiles.items():
        checks = profile["budgets"] = {}
        for metric in ("oldestMaxMs", "acceptP99Ms", "completionP99Ms"):
            worst = max(w[metric] for w in profile["windows"])
            limit = limits.get(key, {}).get(metric)
            if limit is not None and not number(limit):
                raise ValueError(f"invalid {key} {metric} budget")
            met = None if limit is None else worst <= limit
            checks[metric] = dict(worst=worst, limit=limit, met=met)
            missed |= met is False
            incomplete |= met is None
    return dict(**settings, serverVersion=versions.pop(), producerCalls=8, commit=meta["commit"],
                host=meta["host"], cores=meta["cores"], sdk=meta["sdk"], inputsSha256=hashes,
                rounds=meta["pairs"], profiles=profiles, windowsPassed=True,
                budgetsMet=False if missed else None if incomplete else True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("source", type=Path)
    parser.add_argument("--budgets", type=Path)
    args = parser.parse_args()
    try:
        result = analyze(args.source, json.loads(args.budgets.read_text()) if args.budgets else None)
        print(json.dumps(result, indent=2, allow_nan=False))
        sys.exit(0 if args.budgets is None or result["budgetsMet"] is True else 1)
    except (OSError, ValueError, TypeError, KeyError, AttributeError, OverflowError) as error:
        parser.error(str(error))
