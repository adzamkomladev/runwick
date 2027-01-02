"""Find the next WF22 C screen rate per profile from matching evidence directories.

python3 wf-capacity.py /path/to/first-rate /path/to/second-rate ...
Use the suggested rates with WF22_RATE and WF22_PRODUCER_CALLS=8. Keep
sustained confirmation separate. An invalid observation stops its search.
"""
import argparse
import csv
from datetime import datetime
import hashlib
import json
import math
import os
from pathlib import Path
import statistics
import subprocess
import sys
import tempfile

from wf_evidence import scheduled, check_producers, check_window, snapshot

PROFILES = {f"{arm}-{body}ms" for arm in ("job", "wf", "mixed") for body in (0, 10)}


def bracket(points):
    if any(value is None for value in points.values()):
        return {"status": "invalid evidence"}
    low = max((rate for rate, ok in points.items() if ok), default=None)
    high = min((rate for rate, ok in points.items() if not ok), default=None)
    bounds = {"passed": low, "missed": high}
    if low is not None and high is not None:
        if high <= low:
            return dict(bounds, status="inconsistent")
        if high <= 1.1 * low:
            return dict(bounds, status="screened")
        rate = (low + high) / 2
    else:
        rate = low * 2 if low else high / 2 if high else 4
    # The scheduler needs a whole number of arrivals in every 60 s warm-up.
    rate = round(rate * 10) / 10
    if rate == 0 or rate in points:
        return dict(bounds, status="insufficient resolution")
    return dict(bounds, status="probe", nextRate=int(rate) if rate.is_integer() else rate)


def verdict(j, passed):
    rec = j["reconcile"]
    safety = j["safety"]
    missed = rec["refused"] + rec["skippedInFlightCap"]
    # A mixed run with refusals still fails its strict all-offers gate (exit 3).
    # Only independently reconciled accepted work can establish an upper bound.
    exit_code, strict_pass = (3, False) if j.get("arm") == "mixed" and missed > 0 else (0, True)
    if (j["exitCode"] != exit_code or safety["pass"] is not strict_pass
            or j["drained"] is not True or j.get("completionClock") != "settlement"
            or safety.get("acceptedWorkSafe") is not True or safety["authorityLost"]
            or any(safety.get(k, 0) != 0 for k in ("lostCommittedEffects", "orphanActivations", "stuckEligibleRuns",
                   "doubleResolutions", "stepBodiesReexecuted", "completionSeenTwice", "acceptedNeverCompleted",
                   "acceptedJobIdsMissing", "acceptedWorkflowIdsMissing", "unexpectedOrRepeatedJobIds",
                   "unexpectedOrRepeatedWorkflowIds", "invalidJobExecutions", "ordinaryReturnMismatches"))
            or any(type(n) is not int or n < 0 for n in (rec["accepted"], rec["refused"], rec["skippedInFlightCap"],
                                                       rec["measuredCompletedInWindow"], rec["measuredOffers"]))
            or rec["accepted"] <= 0 or rec["measuredOffers"] <= 0
            or rec["measuredOffers"] > rec["offered"]
            or rec["measuredCompletedInWindow"] > min(rec["measuredOffers"], rec["accepted"])
            or any(rec[k] for k in ("remaining", "unknown", "earlyCalls"))
            or rec["accepted"] != rec["completed"]
            or rec["accepted"] + rec["refused"] + rec["skippedInFlightCap"] != rec["offered"]):
        return None
    if rec["refused"] or rec["skippedInFlightCap"] or rec["measuredCompletedInWindow"] * 100 < rec["measuredOffers"] * 99:
        return False
    if not passed:
        return None
    series = j["scheduledOutstandingPerSecond"]
    if len(series) != 300 or series[-1] != rec["offered"] - rec["completedInWindow"]:
        return None
    # Three equal, disjoint blocks after the 60 s warm-up, as in sustained confirmation.
    medians = [statistics.median(series[i:i + 80]) for i in (60, 140, 220)]
    return not medians[0] < medians[1] < medians[2]


def backlog_metrics(j):
    counts, ages = scheduled(j, 300, require_age=False)
    result = {f"outstandingMedian{i+1}": statistics.median(counts[offset:offset+80])
              for i, offset in enumerate((60, 140, 220))}
    for i, offset in enumerate((60, 140, 220)):
        result[f"oldestMaxMs{i+1}"] = None if ages is None else max(ages[offset:offset+80])
    return result


def sample(meta, entry, j, digest, result, backlog):
    row = {k: j[k] for k in ("store", "serverVersion", "startedUtc", "slots", "producerCalls", "rate", "bodyMs",
                             "arm", "steps", "seconds", "warmupSeconds", "completionClock", "drained", "exitCode")}
    row.update(commit=meta["commit"], trackedInputsModified=meta["trackedInputsModified"],
               loadBefore=entry["before"]["loadavg"].split()[0], loadAfter=entry["after"]["loadavg"].split()[0])
    rec = j["reconcile"]
    row.update({k: rec[k] for k in ("offered", "accepted", "refused", "unknown", "skippedInFlightCap", "completed",
                                    "remaining", "measuredOffers", "measuredCompletedInWindow")})
    row.update(acceptP99Ms=rec["measuredOfferToAcceptMs"]["p99"], completionP99Ms=rec["offerToCompletionMs"]["p99"],
               safety=j["safety"]["pass"], authorityLost=j["safety"]["authorityLost"])
    admission = j.get("admission") or {}
    row.update(queueFull=admission.get("queueFull"), waitExpired=admission.get("waitExpired"),
               acceptedWorkSafe=j["safety"].get("acceptedWorkSafe"))
    row.update(backlog)
    row.update(screen={True: "pass", False: "miss", None: "invalid"}[result], sha256=digest)
    return row


def analyze(directories, rows=None):
    points = {}
    identity = None
    versions = set()
    intervals = []
    for d in directories:
        # Run the existing ledger and safety validation. A saturation miss can exit 1.
        with tempfile.TemporaryDirectory() as temp:
            scratch = Path(temp)
            meta, runs, hashes = snapshot(d, scratch)
            if meta["scenario"] != "c" or meta["quick"] or meta["sustained"] or meta["producerCalls"] != 8:
                raise ValueError(f"{d}: expected a full eight-call scenario C screen")
            fingerprint = (meta["store"], meta["slots"], meta["commit"], meta["host"], meta["cores"], meta["sdk"], hashes)
            if identity is not None and fingerprint != identity:
                raise ValueError(f"{d}: different store, binary, host or settings")
            identity = fingerprint
            check = subprocess.run([sys.executable, Path(__file__).with_name("wf22-summary.py"), scratch], stdout=subprocess.DEVNULL)
            summary = scratch / "summary.json"
            if check.returncode not in (0, 1) or not summary.exists():
                raise ValueError(f"{d}: summary validation failed")
            failed = set(json.loads(summary.read_text())["failedRuns"])
            raw = [(r, (scratch / r["file"]).read_bytes()) for r in runs]
        for entry, data in raw:
            j = json.loads(data)
            versions.add(j["serverVersion"])
            if len(versions) != 1 or not j["serverVersion"]:
                raise ValueError(f"{d}: inconsistent server version")
            rate, body, arm = meta["rate"], j["bodyMs"], entry["arm"]
            if (arm not in ("job", "wf", "mixed") or body not in (0, 10)
                    or j["reconcile"]["measuredOffers"] != int(300 * rate) - math.ceil(60 * rate)
                    or entry["rc"] != j["exitCode"] or j["rate"] != rate or entry["test"] != f"steady-r{rate:g}-body{body:g}"
                    or j["arm"] != arm or j["store"] != meta["store"] or j["producerCalls"] != 8
                    or j["reconcile"]["offered"] != int(300 * rate) or j["slots"] != meta["slots"] or j["seconds"] != 300 or j["warmupSeconds"] != 60
                    or j["steps"] != int(arm != "job") or j["scenario"] != "c"):
                raise ValueError(f"{d}: mismatched run profile")
            profile = points.setdefault(f"{arm}-{body:g}ms", {})
            try:
                check_producers(j)
                backlog = backlog_metrics(j)
                check_window(j)
                stamp = datetime.fromisoformat(j["startedUtc"].replace("Z", "+00:00"))
                if stamp.tzinfo is None:
                    raise ValueError("missing timestamp offset")
                start = stamp.timestamp()
            except (KeyError, ValueError, TypeError) as error:
                raise ValueError(f"{d / entry['file']}: {error}") from error
            intervals.append((start, start + j["elapsedSeconds"], d / entry["file"]))
            result = verdict(j, entry["file"] not in failed)
            if rows is not None:
                rows.append(sample(meta, entry, j, hashlib.sha256(data).hexdigest(), result, backlog))
            if profile.get(rate, result) != result:
                result = None
            profile[rate] = result
    # The input directories may be sorted by rate, not by acquisition time.
    # A renamed duplicate or two simultaneous runs cannot narrow the bracket.
    intervals.sort()
    for previous, current in zip(intervals, intervals[1:]):
        if current[0] < previous[1]:
            raise ValueError(f"overlapping screens: {previous[2]} and {current[2]}")
    return {name: bracket(series) for name, series in points.items()}


def next_rate(results, focus=None):
    # A backlog miss below a higher pass invalidates that curve. An explicit
    # focus can narrow a different curve, but it never excuses unsafe work.
    if set(results) != PROFILES or (focus is not None and focus not in PROFILES):
        raise ValueError("Missing or unknown capacity profile.")
    for name, result in results.items():
        if focus and name != focus and result["status"] == "inconsistent":
            continue
        if result["status"] not in ("probe", "screened"):
            raise ValueError(f"Inconclusive capacity profile {name}. Inspect the results before continuing.")
    if focus:
        return results[focus].get("nextRate")
    # All six arms share the same offered rate. Narrow the lowest bracket first.
    return min((v["nextRate"] for v in results.values() if v["status"] == "probe"), default=None)


def check_inputs(evidence, dll):
    # Recreate the file list instead of trusting paths in an evidence file.
    here = Path(__file__).resolve().parent
    files = {here / name for name in ("wf22.sh", "wf22-summary.py", "wf22_limits.py")}
    files.update(dll.parent.glob("Runwick*.dll"))
    files.add(dll)
    expected = {f"{hashlib.sha256(path.read_bytes()).hexdigest()}  {path}" for path in files}
    if set((evidence / "sha256sums").read_text().splitlines()) != expected:
        raise ValueError("Workload, providers or runner changed. Start a new search.")


def search(store, folder, dll, limit, focus=None):
    if not dll.is_file() or limit <= 0:
        raise ValueError("Supply a built workload DLL and a positive probe limit.")
    if any(os.getenv(k) for k in ("WF22_EXTRA", "WF22_PG", "WF22_REDIS")):
        raise ValueError("Automatic searches require disposable local stores and no extra flags.")
    folder.mkdir(parents=True, exist_ok=True)
    evidence = sorted(p for p in folder.glob("rate-*") if p.is_dir())
    if evidence:
        meta = json.loads((evidence[0] / "meta.json").read_text())
        if (meta["store"], meta["candidateDll"], meta["slots"]) != (store, str(dll), 16):
            raise ValueError("Resume with the original store, workload path and slot count.")
    env = dict(os.environ, WF22_DLL=str(dll), WF22_PRODUCER_CALLS="8", WF22_SLOTS="16")
    rate = next_rate(analyze(evidence), focus) if evidence else 4
    for _ in range(limit):
        if rate is None:
            return
        if evidence:
            check_inputs(evidence[0], dll)
        output = folder / f"rate-{rate:g}"
        print(f"Screening {store} at {rate:g}/s in {output}", flush=True)
        cmd = ["bash", str(Path(__file__).with_name("wf22.sh")), store, "c", "1", "--evidence", str(output)]
        run = subprocess.run(cmd, env=dict(env, WF22_RATE=f"{rate:g}"))
        if run.returncode not in (0, 1):
            raise RuntimeError(f"WF22 runner failed with status {run.returncode}")
        evidence.append(output)
        results = analyze(evidence)
        (folder / "capacity.json").write_text(json.dumps(results, indent=2) + "\n")
        rate = next_rate(results, focus)
    if rate is not None:
        print(f"Probe limit reached. Next rate is {rate:g}/s. Resume with the same command.")


if __name__ == "__main__":
    if sys.argv[1:2] == ["--csv"]:
        parser = argparse.ArgumentParser(description="Export validated WF22 C screen rows with per-arm hashes.")
        parser.add_argument("--csv", type=Path, nargs="+", required=True, help="Rate directories from one search")
        rows = []
        analyze(parser.parse_args().csv, rows)
        writer = csv.DictWriter(sys.stdout, rows[0], lineterminator="\n")
        writer.writeheader()
        writer.writerows(rows)
        sys.exit(0)
    if sys.argv[1:2] == ["--search"]:
        parser = argparse.ArgumentParser(description="Run bounded local WF22 C capacity screens.")
        parser.add_argument("--search", choices=["postgres", "sqlite", "redis"], required=True)
        parser.add_argument("folder", type=Path)
        parser.add_argument("dll", type=Path)
        parser.add_argument("--limit", type=int, default=1, help="Maximum new rates to run in this invocation")
        parser.add_argument("--focus", choices=sorted(PROFILES),
                            help="Choose the rate for one profile while still running and validating all six")
        args = parser.parse_args()
        search(args.search, args.folder.resolve(), args.dll.resolve(), args.limit, args.focus)
        sys.exit(0)
    if len(sys.argv) < 2:
        sys.exit("Start with WF22_RATE=4 WF22_PRODUCER_CALLS=8 bash wf22.sh STORE c 1")
    print(json.dumps(analyze(map(Path, sys.argv[1:])), indent=2))
