"""Reconcile per-offer timing diagnostics for a single WF22 C SQLite process on Linux.

python3 queue-analyze.py result.json cpu.csv > report.json
"""
import csv
import hashlib
import json
import math
import statistics
import sys
from collections import Counter, defaultdict
from pathlib import Path


def summarize(values):
    values = sorted(values)
    def pct(q):
        return round(values[math.ceil(q*len(values))-1], 3)
    return dict(count=len(values), mean=round(statistics.mean(values), 3),
                p50=pct(.5), p95=pct(.95), p99=pct(.99), max=pct(1))


def span(row, a, b):
    start, end = row[a], row[b]
    if type(start) is not int or type(end) is not int or end < start:
        raise ValueError(f"invalid {a} to {b} interval {row}")
    return (end-start)/1e6


def analyze(j, cpu):
    clock = j["sqliteClock"]
    if clock["ticksPerSecond"] != 1_000_000_000 or j["scenario"] != "c" or j["store"] != "sqlite":
        raise ValueError("expected WF22 C Linux SQLite nanosecond clock")
    t0 = clock["startTicks"]
    offers, rec = j["sqliteOffers"], j["reconcile"]
    if (len(offers) != rec["offered"] or not j["safety"]["acceptedWorkSafe"]
            or rec["unknown"] or rec["skippedInFlightCap"]
            or rec["accepted"] != rec["completed"]):
        raise ValueError("incomplete or unsafe run")
    counts = Counter(r["outcome"] for r in offers)
    if any(counts[k] != rec[k] for k in ("refused", "accepted")):
        raise ValueError("offer accounting mismatch")
    stats = defaultdict(lambda: defaultdict(list))
    reasons = Counter()
    retries = commit_retries = 0
    peak = 0
    intervals = []
    for i, r in enumerate(offers):
        if r["invalid"] or r["sequence"] != i or r["due"] != t0+int(i*1_000_000_000/j["rate"]):
            raise ValueError("offer sequence mismatch")
        if j["arm"] == "mixed" and r["kind"] != ("job" if i%2 == 0 else "wf"):
            raise ValueError("mixed arm mismatch")
        v = stats[r["kind"]+"-"+r["outcome"]]
        v["scheduleLag"].append(span(r,"due","start"))
        v["call"].append(span(r,"start","end"))
        v["toAdmission"].append(span(r,"start","admissionRequest"))
        if r["outcome"] == "refused" and r["admissionGrant"] is None:
            v["admissionWait"].append(span(r, "admissionRequest","admissionRefused"))
            v["throw"].append(span(r, "admissionRefused", "end"))
            reasons[r["admissionReason"]] += 1
            if r["attempts"] or r["laneRequest"] is not None:
                raise ValueError("locally refused offer entered the writer")
            continue
        v["admissionWait"].append(span(r,"admissionRequest","admissionGrant"))
        v["admissionHeld"].append(span(r,"admissionGrant","admissionRelease"))
        intervals.extend([(r["admissionGrant"], 1), (r["admissionRelease"], -1)])
        v["toLane"].append(span(r,"admissionGrant","laneRequest"))
        v["laneWait"].append(span(r,"laneRequest","laneGrant"))
        v["laneHeld"].append(span(r,"laneGrant","laneRelease"))
        attempts = r["attempts"]
        if not attempts:
            raise ValueError("admitted offer has no writer attempt")
        retries += len(attempts) - 1
        v["toEnqueue"].append(span(dict(a=r["laneGrant"],b=attempts[0]["enqueue"]), "a","b"))
        for idx,a in enumerate(attempts):
            if a["duplicateCompletion"] or idx != a["index"]:
                raise ValueError(f"duplicate writer reply or missing attempt {i}")
            commit_retries += len(a["commitRetries"])
            v["writerQueue"].append(span(a,"enqueue","start"))
            v["writerUntilReply"].append(span(a,"start","complete"))
            if a.get("backoffStart") is not None:
                v["backoff"].append(span(a,"backoffStart","backoffEnd"))
        v["lastReplyToLaneRelease"].append(span(dict(a=attempts[-1]["complete"],b=r["laneRelease"]), "a","b"))
        v["laneToAdmissionRelease"].append(span(r,"laneRelease","admissionRelease"))
        v["afterRelease"].append(span(r,"admissionRelease","end"))
    if any(reasons[key] != j["admission"][key] for key in ("queueFull", "waitExpired")):
        raise ValueError("admission refusal counts mismatch")
    active = 0
    for _, delta in sorted(intervals):
        active += delta
        peak = max(active, peak)
    if active or peak > j["admission"]["slots"]:
        raise ValueError("implausible slot occupancy")
    samples = [r for r in cpu if t0 <= int(r["atNs"]) <= t0 + j["elapsedSeconds"] * 1e9]
    if len(samples) < 2 or any(int(r["tid"]) != int(clock["writerTid"]) for r in samples):
        raise ValueError("insufficient or mismatched schedstat samples")
    def delta(key, units):
        return round((int(samples[-1][key])-int(samples[0][key]))/units,3)
    return dict(offers=len(offers), accepted=counts["accepted"], refused=counts["refused"], admissionReasons=reasons,
                retryAttempts=retries, commitRetries=commit_retries, peakObservedSlots=peak,
                scheduler=dict(seconds=delta("atNs",1e9), threadCpuSeconds=delta("cpuNs",1e9),
                               threadRunnableSeconds=delta("runnableNs",1e9),
                               systemCpuPressureSeconds=delta("cpuPressureUs",1e6),
                               systemIoPressureSeconds=delta("ioPressureUs",1e6)),
                phasesMs={key:{stage:summarize(values) for stage,values in v.items()} for key,v in stats.items()})


if __name__ == "__main__":
    data, trace = map(Path, sys.argv[1:])
    result = analyze(json.loads(data.read_text()), csv.DictReader(trace.read_text().splitlines()))
    result["sha256"] = {p.name:hashlib.sha256(p.read_bytes()).hexdigest() for p in (data, trace)}
    print(json.dumps(result, indent=2))
