"""Cross-check raw WF22 C windows independently of capacity and latency targets."""
from bisect import bisect_left
from collections import Counter
import json
import math
from pathlib import Path
import re
import shutil


def snapshot(source, scratch):
    """Run both checks on the same bytes. Ignore old summaries. Keep the
    recorded binary hashes, but never open paths from another host's manifest."""
    for name in ("meta.json", "runs.jsonl", "plan.json", "sha256sums"):
        shutil.copyfile(source / name, scratch / name)
    meta = json.loads((scratch / "meta.json").read_text())
    hashes = {}
    for line in (scratch / "sha256sums").read_text().splitlines():
        digest, _, path = line.partition("  ")
        name = Path(path).name
        if not name or not re.fullmatch("[0-9a-f]{64}", digest) or name in hashes:
            raise ValueError(f"{source}: malformed or duplicate build hash")
        hashes[name] = digest
    provider = f"Runwick.{meta['store'].capitalize()}.dll"
    required = {"Runwick.Workloads.dll", "Runwick.Harness.dll", "Runwick.dll", provider,
                "wf22.sh", "wf22-summary.py", "wf22_limits.py"}
    if not required <= hashes.keys():
        raise ValueError(f"{source}: missing build hashes for {sorted(required - hashes.keys())}")
    runs = [json.loads(line) for line in (scratch / "runs.jsonl").read_text().splitlines()]
    if len(runs) != 6 * meta["pairs"]:
        raise ValueError(f"{source}: incomplete WF22 C ledger")
    for run in runs:
        name = run["file"]
        if Path(name).name != name or not name.startswith("r") or not name.endswith(".json"):
            raise ValueError(f"{source}: invalid run filename")
        shutil.copyfile(source / name, scratch / name)
    return meta, runs, hashes


def number(value):
    return type(value) in (float, int) and math.isfinite(value) and value >= 0


def scheduled(j, seconds, *, require_age):
    counts = j["scheduledOutstandingPerSecond"]
    # A missing property identifies a legacy build. An explicitly null
    # property is never a valid trace.
    key = "scheduledOldestOutstandingMsPerSecond"
    ages = j.get(key)
    if type(counts) is not list or len(counts) != seconds:
        raise ValueError(f"expected {seconds} outstanding counts")
    if (require_age or key in j) and (type(ages) is not list or len(ages) != seconds):
        raise ValueError(f"expected {seconds} oldest ages")
    rate = j["rate"]
    refusals = sorted(r["sequence"] for r in j.get("reconcile", {}).get("refusalSamples", []))
    oldest_ids = []
    for second, count in enumerate(counts, 1):
        due = math.ceil(second * rate)
        arrivals = due - math.ceil((second - 1) * rate)
        previous_count = counts[second-2] if second > 1 else 0
        # A refused ID never settles. Its due time counts even if the
        # producer had to wait for admission before learning the outcome.
        if type(count) is not int or not bisect_left(refusals, due) <= count <= previous_count + arrivals:
            raise ValueError(f"impossible outstanding count at second {second}")
        if ages is None:
            continue
        age = ages[second-1]
        if not number(age) or age > second * 1000 or (age == 0) != (count == 0):
            raise ValueError(f"inconsistent outstanding age at second {second}")
        oldest = due
        if count:
            # OfferAsync schedules offer i at floor(i * frequency / rate) ticks.
            # The oldest pending ID must leave room for every other pending ID.
            oldest = round((second - age / 1000) * rate)
            if (oldest < 0 or oldest + count > due
                    or abs(age - (second - oldest / rate) * 1000) > .00011):
                raise ValueError(f"age does not fit offer schedule at second {second}")
        # An advancing oldest ID means at least one previous offer settled.
        # An empty interval establishes that every ID due so far settled.
        if (oldest_ids and (oldest < oldest_ids[-1] or
                (previous_count and oldest > oldest_ids[-1] and count == previous_count + arrivals))):
            raise ValueError(f"oldest ID contradicts arrivals at second {second}")
        oldest_ids.append(oldest)
    if oldest_ids:
        # Every ID observed as oldest later must still be outstanding now if
        # already due. Compare only observed IDs, never allocate by offer rate.
        required = sorted(set(refusals).union(o for o, n in zip(oldest_ids, counts) if n))
        for second, (oldest, count) in enumerate(zip(oldest_ids, counts), 1):
            due = math.ceil(second * rate)
            if ((refusals and oldest > refusals[0]) or
                    bisect_left(required, due) - bisect_left(required, oldest) > count):
                raise ValueError(f"missing outstanding IDs at second {second}")
    return counts, ages


def check_window(j):
    """WF22 excludes every miss from ratios. Before treating one as an
    upper bound, verify that its only failures were capacity thresholds."""
    rec, safety = j["reconcile"], j["safety"]
    seconds, warmup, elapsed = j["seconds"], int(j["warmupSeconds"]), j["elapsedSeconds"]
    offered, accepted = rec["offered"], rec["accepted"]
    measured = rec["measuredOffers"]
    in_window, done = rec["completedInWindow"], rec["measuredCompletedInWindow"]
    measured_ok = rec["measuredOfferToAcceptMs"]["count"]
    warm_offers, warm_ok, warm_done = offered - measured, accepted - measured_ok, in_window - done
    warm_pending = warm_offers - warm_done
    warm_refusals = sum(s["sequence"] < warm_offers for s in rec["refusalSamples"])
    measured_refusals = len(rec["refusalSamples"]) - warm_refusals
    counts = j["scheduledOutstandingPerSecond"]
    ages = j.get("scheduledOldestOutstandingMsPerSecond")
    if (any(type(n) is not int or n < 0 for n in (offered, accepted, measured, in_window, done, measured_ok,
            rec["completed"], rec["remaining"], rec["unknown"], rec["earlyCalls"], rec["refused"], rec["skippedInFlightCap"]))
            # Task.Delay can round the last fractional millisecond down.
            or not number(elapsed) or elapsed < seconds - .001
            or not 0 < measured <= offered or not done <= measured_ok <= measured - measured_refusals
            or not 0 <= warm_done <= warm_ok <= warm_offers - warm_refusals
            or counts[-1] != offered - in_window or min(counts[warmup-1:]) < warm_pending
            or (ages and (ages[-1] > (seconds-warmup)*1000) != (warm_pending > 0))
            or not all(map(number, (rec["measuredCompletedInWindowPct"], j["completionsPerSec"], j["windowCompletionsPerSec"])))
            or not math.isclose(rec["measuredCompletedInWindowPct"], 100 * done / measured, abs_tol=.00051)
            or not math.isclose(j["completionsPerSec"], accepted / max(seconds, elapsed))
            or not math.isclose(j["windowCompletionsPerSec"], in_window / seconds)):
        raise ValueError("window timings contradict offer reconciliation")
    for key, expected in (("offerToAcceptMs", accepted), ("measuredOfferToAcceptMs", measured_ok),
                          ("offerToCompletionMs", measured_ok)):
        stats = rec[key]
        times = [stats[k] for k in ("p50", "p95", "p99", "max")]
        if (type(stats["count"]) is not int or stats["count"] != expected
                or not all(map(number, times)) or sorted(times) != times):
            raise ValueError(f"invalid {key} distribution")

    completed = safety["expectedCompleted"]
    sampled = safety["sampledRuns"]
    states, active = safety["runStates"], safety["activationJobsLive"]
    zeros = ["authorityLost", "stuckEligibleRuns", "orphanActivations", "lostCommittedEffects", "sampledRunsShort",
             "acceptedNeverCompleted", "doubleResolutions", "stepBodiesReexecuted", "completionSeenTwice"]
    if j["arm"] != "job":
        zeros += ["acceptedWorkflowIdsMissing", "unexpectedOrRepeatedWorkflowIds"]
    if j["arm"] != "wf":
        zeros += ["acceptedJobIdsMissing", "unexpectedOrRepeatedJobIds", "invalidJobExecutions", "ordinaryReturnMismatches"]
    if (any(type(safety[k]) is not int or safety[k] != 0 for k in zeros)
            or (j["arm"] != "wf" and safety["ordinaryReturnSamples"] != [])
            or type(sampled) is not int or not 0 <= sampled <= completed or (completed and not sampled)
            or states.get("completed", 0) != completed
            or any(type(n) is not int or (state != "completed" and n != 0) for state, n in states.items())
            or not {"pending", "reserved", "running"} <= active.keys()
            or any(type(n) is not int or n != 0 for n in active.values())):
        raise ValueError("incomplete or contradictory settlement evidence")


def check_producers(j):
    """The ordinary WF22 validator rejects refusals. To use one as an
    upper bound, check what happened to the remaining IDs independently."""
    rec, safety = j["reconcile"], j["safety"]
    total = rec["offered"]
    jobs = total if j["arm"] == "job" else (total+1)//2 if j["arm"] == "mixed" else 0
    accepted = refused = 0
    denied_by_kind = {}
    for kind, expected in (("job", jobs), ("wf", total-jobs)):
        timings = j["producerTiming"][kind]
        called, ok, denied, denied_lag = (timings[k]["count"] for k in (
            "scheduleLagMs", "acceptedCallMs", "refusedCallMs", "refusedScheduleLagMs"))
        if (any(type(n) is not int or n < 0 for n in (called, ok, denied, denied_lag))
                or called > expected or called != ok + denied or denied != denied_lag or (expected and not ok)):
            raise ValueError(f"{kind} timing counts contradict scheduled offers")
        accepted += ok
        refused += denied
        denied_by_kind[kind] = denied
        if expected or kind == "wf":
            fields = (("ordinaryJobsAccepted", "ordinaryJobsFinished", "ordinaryBodiesReturned") if kind == "job"
                      else ("expectedCompleted", "observedCompleted", "storeCompleted", "committedSteps"))
            if any(type(safety[k]) is not int or safety[k] != ok for k in fields):
                raise ValueError(f"{kind} accepted count contradicts completion evidence")
    if (accepted != rec["accepted"] or refused != rec["refused"]
            or accepted + refused + rec["skippedInFlightCap"] != total
            or any(not k or type(n) is not int or n <= 0 for k, n in rec["refusedByCode"].items())
            or sum(rec["refusedByCode"].values()) != refused or rec["unknownByType"] != {}
            or type(rec["refusalSamples"]) is not list or len(rec["refusalSamples"]) != min(20, refused)):
        raise ValueError("producer counts contradict offer reconciliation")
    codes = Counter(rec["refusedByCode"])
    previous = -1
    for sample in rec["refusalSamples"]:
        seq = sample["sequence"]
        due, start, end = (sample[k] for k in ("dueMs", "startMs", "endMs"))
        kind = j["arm"] if j["arm"] != "mixed" else ("job" if seq % 2 == 0 else "wf")
        codes[sample["code"]] -= 1
        denied_by_kind[kind] -= 1
        if (type(seq) is not int or not previous < seq < total or kind != sample["kind"]
                or codes[sample["code"]] < 0 or denied_by_kind[kind] < 0
                or not all(map(number, (due, start, end))) or not due <= start <= end
                or abs(due - seq * 1000 / j["rate"]) > .00011):
            raise ValueError("refusal sample contradicts offer schedule or counts")
        previous = seq
    gate = j["admission"]
    if (type(gate["slots"]) is not int or gate["slots"] != 8
            or any(type(gate[k]) is not int or gate[k] < 0 for k in ("queueFull", "waitExpired"))
            or gate["queueFull"] + gate["waitExpired"] != rec["refusedByCode"].get("local_capacity_exceeded", 0)):
        raise ValueError("admission counters contradict local refusals")
