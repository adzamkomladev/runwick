#!/usr/bin/env python3
"""WF22 summary (eng/bench-compare/wf22.sh): reads <evidence>/runs.jsonl and the raw run JSON, writes summary.md and summary.json.

Per test and arm: sample counts, the median of each metric, its p50/p95/p99 latency summaries, safety passes, and for every arm but the
baseline the median of the per-round paired ratios (arm / baseline of the same round) with their spread (min..max).
Numbers are only as good as the host: the load columns are the 1-minute load average before each run.
usage: wf22-summary.py <evidence-dir>
"""
import json, math, os, statistics, sys
from collections import Counter
sys.dont_write_bytecode = True
from wf22_limits import screen, viewer_calls
from datetime import datetime

d = sys.argv[1]
runs = [json.loads(l) for l in open(os.path.join(d, "runs.jsonl")) if l.strip()]
meta = json.load(open(os.path.join(d, "meta.json")))


def get(o, path):
    for p in path.split("."):
        if not isinstance(o, dict) or p not in o:
            return None
        o = o[p]
    return o


# (label, path, higher_is_better) per scenario; the first entry is the pair metric.
METRICS = {
    "a": [("completions/s", "completionsPerSec", True), ("latency p99 ms", "latencyMs.p99", False), ("failed dispatch", "failedDispatch", False)],
    "b": [("completions/s", "completionsPerSec", True), ("committed steps/s", "committedStepsPerSec", True),
          ("checkpoint p99 ms", "latencies.checkpointMs.p99", False), ("PG tx/step", "storeCalls.transactionsPerStep", False),
          ("Redis cmds/step", "storeCalls.commandCallsPerStep", False), ("checkpoints/step", None, False)],
    "c": [("end-to-end completions/s", "completionsPerSec", True), ("window completions/s", "windowCompletionsPerSec", True),
          ("offer->accept p50", "reconcile.measuredOfferToAcceptMs.p50", False),
          ("offer->accept p95", "reconcile.measuredOfferToAcceptMs.p95", False),
          ("offer->accept p99", "reconcile.measuredOfferToAcceptMs.p99", False),
          ("offer->done p50", "reconcile.offerToCompletionMs.p50", False),
          ("offer->done p95", "reconcile.offerToCompletionMs.p95", False), ("offer->done p99", "reconcile.offerToCompletionMs.p99", False),
          ("refused", "reconcile.refused", False), ("unknown", "reconcile.unknown", False), ("done in window %", "reconcile.measuredCompletedInWindowPct", True)],
    "d": [("due->claim p99 ms", "wakeToReadyMs.p99", False), ("due->claim p50", "wakeToReadyMs.p50", False), ("due->claim p95", "wakeToReadyMs.p95", False),
          ("due->resume p99", "dueToResumeMs.p99", False), ("signal->resume p99", "signalToResumeMs.p99", False), ("seed s", "seedSeconds", False)],
    "e": [("cold resume p99 ms", "cold.signalToResumeMs.p99", False), ("cold p50", "cold.signalToResumeMs.p50", False),
          ("warm resume p99 ms", "warm.signalToResumeMs.p99", False), ("warm p50", "warm.signalToResumeMs.p50", False),
          ("bytes decoded p99", "cold.historyBytesDecoded.p99", False), ("PG tx/resume", "cold.storeCallsPerResume.transactionsPerRun", False),
           ("Redis cmds/resume", "cold.storeCallsPerResume.commandCallsPerRun", False),
           ("Redis EVALSHA/resume", "cold.storeCallsPerResume.calls:evalshaPerRun", False),
           ("cold history reads/run", "cold.historyReadsPerRun", False), ("warm history reads/run", "warm.historyReadsPerRun", False),
           ("cold history bytes/run", "cold.historyBytesPerRun", False), ("warm history bytes/run", "warm.historyBytesPerRun", False),
           ("cold allocated B/run", "coldResources.processAllocatedBytesPerRun", False),
           ("warm allocated B/run", "warmResources.processAllocatedBytesPerRun", False),
           ("cold CPU ms/run", "coldResources.processCpuMsPerRun", False),
           ("warm CPU ms/run", "warmResources.processCpuMsPerRun", False),
           ("process peak RSS B", "warmResources.processPeakWorkingSetBytes", False)],
    "f": [("completions/s", "completionsPerSec", True), ("list p95 ms", "viewers.calls.list.p95", False), ("list p99 ms", "viewers.calls.list.p99", False),
          ("detail p95 ms", "viewers.calls.detail.p95", False), ("detail p99 ms", "viewers.calls.detail.p99", False),
          ("timeline p95 ms", "viewers.calls.timeline.p95", False), ("next page p95 ms", "viewers.calls.nextPage.p95", False),
          ("compare p95 ms", "viewers.calls.compare.p95", False), ("stats p95 ms", "viewers.calls.stats.p95", False)],
    "g": [("recovery after overload s", "recoveryAfterOverloadS", False), ("recovery after kill s", "recoveryAfterKillS", False),
          ("accepted", "reconcile.accepted", True), ("completed", "reconcile.completed", True), ("refused", "reconcile.refused", False),
          ("offer->done p99", "reconcile.offerToCompletionMs.p99", False), ("oldest ready age max s", "oldestReadyAgeMaxS", False)],
}
metrics = METRICS[meta["scenario"]]
if meta["scenario"] == "a" and meta.get("traced"):
    metrics.append(("pickup p99 ms", "pickupMs.p99", False))


def value(j, path, label):
    if path is None and label == "checkpoints/step":  # checkpoint spans per committed step
        c, s = (j.get("counters") or {}).get("spans:runwick.workflow.checkpoint"), j.get("committedSteps")
        return round(c / s, 3) if c and s else None
    v = get(j, path)
    return v if type(v) in (int, float) and math.isfinite(v) else None


def sustained_backlog(j):
    # Three non-overlapping five-minute blocks after warm-up. Unlike the
    # live queue gauge this series also counts producers behind schedule.
    series = j.get("scheduledOutstandingPerSecond")
    if not isinstance(series, list) or len(series) != 1200:
        return None
    rate = value(j, "rate", "")
    if (not rate or any(type(n) is not int or n < 0 or n > math.ceil(i * rate)
                        or n - (series[i - 2] if i > 1 else 0) > math.ceil(i * rate) - math.ceil((i - 1) * rate)
                        for i, n in enumerate(series, 1))):
        return None
    return [statistics.median(series[i:i + 300]) for i in (300, 600, 900)]


def valid_ordinary(r, j):
    # The released job-only binary reports outcomes, not workflow safety.
    # A refused offer can still give exit 0 and a high rate for the rest.
    slots = int(r["test"].rsplit("-s", 1)[1])
    if (value(j, "workers", "") != slots or value(j, "settings.workerSlots", "") != slots
            or value(j, "settings.producerSlots", "") != 8 or value(j, "settings.callers", "") != 8
            or value(j, "settings.jobMs", "") != 0 or value(j, "settings.slowEvery", "") != 0):
        return False
    if meta["traced"]:
        if ((p99 := value(j, "pickupMs.p99", "")) is None or p99 < 0
                or value(j, "trace.stage:due->handlerInvoked.p99Ms", "") != p99):
            return False
    elif "trace" in j or "pickupMs" in j:
        return False
    if r["arm"] == "control":
        if "workflowsRegistered" in j:
            return False  # the tagged control predates workflow registration
    elif j.get("workflowsRegistered") is not (r["arm"] == "idle") or value(j, "producerCalls", "") != 8:
        return False
    if (j.get("store") != meta["store"] or value(j, "payloadBytes", "") != 1024
            or value(j, "failedDispatch", "") != 0 or (value(j, "completionsPerSec", "") or 0) <= 0):
        return False
    if r["test"].startswith("drain-s"):
        n = 1000 if meta["quick"] else 20000
        if (j.get("mode") != "drain"
                or value(j, "insertCalls", "") != 8 or j.get("drained") is not True
                or any(value(j, key, "") != n for key in ("jobs", "accepted", "finished"))):
            return False
    else:
        rate, seconds = (50, 10) if meta["quick"] else (meta["rate"], 60)
        n = j.get("offered")
        # The old offer clock stops by elapsed time, not exact offer count.
        if (j.get("mode") != "steady" or value(j, "dispatchCalls", "") != 8
                or value(j, "offeredPerSec", "") != rate or value(j, "seconds", "") != seconds
                or type(n) is not int or n <= 0 or abs(n - rate * seconds) > max(1, rate * seconds * 0.01)
                or any(value(j, key, "") != n for key in ("inserted", "completed", "latencySamples"))
                or (p99 := value(j, "latencyMs.p99", "")) is None or p99 < 0):
            return False
    if meta["traced"] and value(j, "trace.stage:due->handlerInvoked.count", "") != n:
        return False
    return (value(j, "invocations", "") == n and value(j, "outcome.succeeded", "") == n
            and all(value(j, "outcome." + state, "") == 0 for state in
                    ("pending", "reserved", "running", "retrying", "failed", "cancelled")))


def valid_drain(r, j):
    steps = {"job": 0, "wf1": 1, "wf10": 10, "wf100": 100}.get(r["arm"])
    if steps is None or r["test"] != "drain" or r["baseline"] != "job":
        return False
    n = (300 if meta["quick"] else 20000) // max(1, steps)
    return (all(type(j.get(k)) is int and j[k] == meta[k] for k in ("producerCalls", "seedCallers"))
            and value(j, "payloadBytes", "") == 1024 and value(j, "resultBytes", "") == 128
            and value(j, "bodyMs", "") == 0 and valid_finishes(j, n, steps))


def valid_finishes(j, n, steps):
    # B and F use the same seeder, worker hooks and checkpoint accounting.
    if (j.get("drained") is not True
            or j.get("arm") != ("wf" if steps else "job") or value(j, "slots", "") != meta["slots"]
            or value(j, "exitCode", "") != 0 or value(j, "safety.authorityLost", "") != 0
            or value(j, "n", "") != n or value(j, "completed", "") != n or value(j, "steps", "") != steps
            or value(j, "committedSteps", "") != n * steps or (value(j, "seconds", "") or 0) <= 0):
        return False
    # The workload rounds elapsed seconds to milliseconds and rates to tenths.
    for key, count in (("completionsPerSec", n), ("committedStepsPerSec", n * steps)):
        rate = value(j, key, "")
        if (rate is None or rate < 0 or (count == 0 and rate != 0)
                or abs(rate * j["seconds"] - count) > 0.05 * j["seconds"] + 0.0005 * rate + 0.000025):
            return False
    if not steps:
        return (get(j, "safety.seededJobIdsMatched") is True
                and all(value(j, "safety." + key, "") == n for key in ("ordinaryJobsFinished", "ordinaryBodiesReturned")))
    p99 = value(j, "latencies.checkpointMs.p99", "")
    off = meta["scenario"] == "f" and meta["listeners"] == 0
    return (get(j, "safety.seededWorkflowIdsMatched") is True
            and all(value(j, "safety." + key, "") == n for key in ("observedCompleted", "storeCompleted"))
            and 0 < (value(j, "safety.sampledRuns", "") or 0) <= n
            and (j.get("latencies") == {} if off else
                 value(j, "latencies.checkpointMs.count", "") == n * steps and p99 is not None and p99 >= 0))


def valid_steady(r, j):
    # Saturation samples can be safe after drain without meeting the sustained
    # target. Keep their evidence but never use them in paired rate ratios.
    arm = r["arm"]
    calls = meta.get("producerCalls")
    if type(calls) is not int or calls <= 0 or value(j, "producerCalls", "") != calls:
        return False
    if (arm not in ("job", "wf", "mixed") or j.get("arm") != arm or j.get("drained") is not True
            or any((v := value(j, key, label)) is None or v < 0 for label, key, _ in metrics)
            or any(value(j, "reconcile." + key, "") != 0 for key in
                   ("remaining", "unknown", "refused", "skippedInFlightCap", "earlyCalls"))):
        return False
    rate, seconds, warm, elapsed = (value(j, key, "") for key in ("rate", "seconds", "warmupSeconds", "elapsedSeconds"))
    profile = (30, 8, 2) if meta["quick"] else (meta["rate"], 300, 60)
    if meta.get("sustained"):
        if meta["quick"] or meta["pairs"] < 3:
            return False
        profile = (meta["rate"], 1200, 300)
    if (None in (rate, seconds, warm, elapsed) or (rate, seconds, warm) != profile or elapsed <= 0 or rate <= 0
            or j.get("scenario") != "c" or j.get("store") != meta["store"] or value(j, "slots", "") != meta["slots"]
            or value(j, "steps", "") != (0 if arm == "job" else 1) or value(j, "bodyMs", "") not in (0, 10)
            or r["test"] != f"steady-r{rate:g}-body{j['bodyMs']:g}" or value(j, "exitCode", "") != 0):
        return False
    total = int(rate * seconds)
    measured = total - math.ceil(rate * warm)
    for field, count in (("offerToAcceptMs", total), ("measuredOfferToAcceptMs", measured), ("offerToCompletionMs", measured)):
        prefix = "reconcile." + field + "."
        percentiles = [value(j, prefix + q, "") for q in ("p50", "p95", "p99", "max")]
        if (value(j, prefix + "count", "") != count or None in percentiles
                or percentiles[0] < 0 or percentiles != sorted(percentiles)):
            return False
    done = get(j, "reconcile.measuredCompletedInWindow")
    window = get(j, "reconcile.completedInWindow")
    if (measured <= 0 or elapsed + 1e-6 < (total - 1) / rate
            or type(done) is not int or type(window) is not int
            or not measured * 99 <= done * 100 <= measured * 100 or not done <= window <= done + total - measured
            or value(j, "reconcile.measuredOffers", "") != measured
            or j["reconcile"].get("refusalSamples", []) != []
            or any(value(j, "reconcile." + key, "") != total for key in ("offered", "accepted", "completed"))
            or not math.isclose(j["reconcile"]["measuredCompletedInWindowPct"], 100 * done / measured, abs_tol=0.00051)
            or not math.isclose(j["completionsPerSec"], total / max(seconds, elapsed))
            or not math.isclose(j["windowCompletionsPerSec"], window / seconds)):
        return False
    jobs = total if arm == "job" else (total + 1) // 2 if arm == "mixed" else 0
    if meta.get("sustained"):
        blocks = sustained_backlog(j)
        if (blocks is None or j["scheduledOutstandingPerSecond"][-1] != total - window
                or blocks[0] < blocks[1] < blocks[2]):
            return False
    if arm != "wf" and (any(value(j, "safety." + key, "") != jobs for key in
                            ("ordinaryJobsAccepted", "ordinaryJobsFinished", "ordinaryBodiesReturned"))
                        or any(value(j, "safety." + key, "") != 0 for key in
                               ("acceptedJobIdsMissing", "unexpectedOrRepeatedJobIds", "invalidJobExecutions",
                                "ordinaryReturnMismatches"))
                        or get(j, "safety.ordinaryReturnSamples") != []):
        return False
    return (value(j, "safety.authorityLost", "") == 0
            and all(value(j, "safety." + key, "") == total - jobs for key in ("storeCompleted", "observedCompleted", "committedSteps"))
            and (arm == "job" or all(value(j, "safety." + key, "") == 0 for key in
                                     ("acceptedWorkflowIdsMissing", "unexpectedOrRepeatedWorkflowIds"))))


def valid_parked(r, j):
    small, large, due, early = (200, 2000, 20, 5) if meta["quick"] else (1000, 100000, 100, 20)
    parked = value(j, "parked", "")
    if (r["test"] != "parked" or parked not in (small, large) or r["arm"] != f"p{parked}"
            or r["baseline"] != f"p{small}" or j.get("scenario") != "d" or j.get("store") != meta["store"]
            or value(j, "slots", "") != meta["slots"] or value(j, "exitCode", "") != 0
            or any(j.get(key) is not True for key in ("seeded", "sleepsParkedBeforeDue", "woke"))
            or any((v := value(j, key, label)) is None or v < 0 for label, key, _ in metrics)):
        return False
    expected = {"due": due, "earlySignals": early, "seedParked": parked,
                "safety.earlySignalsAccepted": early, "safety.committedSteps": due + early,
                "safety.authorityLost": 0, "safety.acceptedWorkflowIdsMissing": 0, "safety.unexpectedOrRepeatedWorkflowIds": 0,
                "counters.parked:single": parked, "counters.parked:sleep": due,
                "wakeToReadyMs.count": due, "dueToResumeMs.count": due, "signalToResumeMs.count": early,
                "safety.runStates.waiting": parked - early, "safety.runStates.completed": due + early,
                "safety.observedCompleted": due + early, "safety.storeCompleted": due + early,
                "safety.expectedCompleted": due + early}
    return all(value(j, key, "") == count for key, count in expected.items())


def recovery_samples_match(j, accepted, overload_s, killed, restarted):
    # A queue can briefly recover before the replacement is ready. Derive
    # those timings separately from confirmation of drain with both workers.
    samples = j.get("samples")
    if not isinstance(samples, list) or not samples or j.get("drainConfirmed") is not True:
        return False
    last_t, last_accepted, oldest = -1, 0, 0
    after_drain = False
    stable = confirmed = 0
    starts, recovered = [], []
    for row in samples:
        t, count = value(row, "t", ""), value(row, "accepted", "")
        if (t is None or t <= last_t or type(count) is not int or not last_accepted <= count <= accepted
                or type(row.get("afterDrain")) is not bool or (after_drain and not row["afterDrain"])):
            return False
        last_t, last_accepted, after_drain = t, count, row["afterDrain"]
        if after_drain and (t < restarted or count != accepted):
            return False
        if "statsError" in row:
            starts.clear()
            stable = 0
            continue
        age = value(row, "oldestReadyAgeS", "")
        if age is None or age < 0 or any(type(row.get(k, 0)) is not int or row.get(k, 0) < 0
                                        for k in ("ready", "waiting", "running", "completed")):
            return False
        oldest = max(oldest, age)
        if row.get("ready", 0) <= 2 * meta["slots"]:
            starts.append(t)
        else:
            starts.clear()
        if len(starts) >= 5:
            recovered.append(starts[-5])
        rss = row.get("childRssMb")
        empty = all(row.get(k, 0) == 0 for k in ("ready", "running", "waiting"))
        if (after_drain and empty and row.get("completed") == accepted and isinstance(rss, list) and len(rss) == 2
                and all(type(mb) in (float, int) and math.isfinite(mb) and mb > 0 for mb in rss)):
            stable += 1
            confirmed = max(confirmed, stable)
        else:
            stable = 0
    for start, key in ((overload_s, "recoveryAfterOverloadS"), (killed, "recoveryAfterKillS")):
        first = next((t for t in recovered if t >= start), None)
        if first is None or value(j, key, "") != round(first - start, 1):
            return False
    return confirmed >= 5 and value(j, "oldestReadyAgeMaxS", "") == oldest


def valid_recovery(j):
    rate, overload_s, recover_s, kill_s, restart_s = (20, 6, 12, 9, 2) if meta["quick"] else (meta["rate"], 120, 240, 180, 5)
    if type(rate) not in (int, float) or not math.isfinite(rate) or rate <= 0:
        return False
    # Match OfferAsync's separate truncation of each phase. A local harness
    # cap is not store backpressure: skipped offers never reached the client.
    offered = int(rate * 1.5 * overload_s) + int(rate * recover_s)
    accepted = value(j, "reconcile.accepted", "")
    refused = value(j, "reconcile.refused", "")
    killed = value(j, "killedAtS", "")
    restarted = value(j, "restartedAtS", "")
    if (j.get("drained") is not True or type(accepted) is not int or accepted < 1
            or type(refused) is not int or refused < 0 or accepted + refused != offered
            or value(j, "rate", "") != rate or value(j, "overloadRate", "") != rate * 1.5
            or value(j, "reconcile.offered", "") != offered or value(j, "reconcile.skippedInFlightCap", "") != 0
            or killed is None or restarted is None or not kill_s <= killed < overload_s + recover_s
            or restarted < killed + restart_s
            or any((v := value(j, key, label)) is None or v < 0 for label, key, _ in metrics)
            or any(value(j, key, "") != accepted for key in
                   ("reconcile.completed", "safety.storeCompleted", "safety.observedCompleted"))
            or any(value(j, key, "") != 0 for key in ("reconcile.unknown", "reconcile.remaining",
                   "safety.survivorReexecutions", "safety.sampledRunsShort"))
            or not 0 < (value(j, "safety.sampledRuns", "") or 0) <= accepted
            or value(j, "safety.survivorReports", "") != 2):
        return False
    for worker in ("worker-2", "worker-3"):
        prefix = "survivorBodies." + worker + "."
        count = value(j, prefix + "bodies", "")
        if count is None or count < 0 or value(j, prefix + "reexecuted", "") != 0:
            return False
    return recovery_samples_match(j, accepted, overload_s, killed, restarted)


def valid_safety(j):
    # Do not let a stale pass flag mask a partial or contradictory ledger.
    s = j.get("safety")
    if not isinstance(s, dict) or s.get("pass") is not True:
        return False
    expected = s.get("expectedCompleted")
    sampled = s.get("sampledRuns")
    if (type(expected) is not int or expected < 0 or type(sampled) is not int
            or not 0 <= sampled <= expected or (expected and not sampled)):
        return False
    states = s.get("runStates")
    jobs = s.get("activationJobsLive")
    if not isinstance(states, dict) or not isinstance(jobs, dict):
        return False
    return (all(type(s.get(k)) is int and s[k] == expected for k in ("observedCompleted", "storeCompleted"))
            and all(type(s.get(k)) is int and s[k] == 0 for k in (
                "stuckEligibleRuns", "orphanActivations", "lostCommittedEffects", "sampledRunsShort",
                "acceptedNeverCompleted", "doubleResolutions", "stepBodiesReexecuted", "completionSeenTwice"))
            and all(type(n) is int and n >= 0 for n in states.values())
            and states.get("completed", 0) == expected
            and all(n == 0 or k == "completed" or (k == "waiting" and meta["scenario"] == "d")
                    for k, n in states.items())
            and all(type(jobs.get(k)) is int and jobs[k] == 0 for k in ("pending", "reserved", "running")))


def valid_replay(r, j):
    keyed = r["test"] == "keyed"
    archive = r["test"] == "archive"
    tails = int(r["arm"][1:]) if archive else 0
    width = int(r["arm"][1:]) if keyed else 1
    checkpoints = 100 if keyed else 10 if archive else int(r["arm"][1:])
    runs = {1: 20, 10: 20, 100: 5, 1000: 1} if meta["quick"] else {1: 200, 10: 200, 100: 100, 1000: 20}
    n = (2 if meta["quick"] else 20) if keyed else runs[checkpoints]
    if archive:
        n = 2 if meta["quick"] else 100
    return (j.get("seeded") is True and j.get("parkedBeforeWarm") is True
            and value(j, "archivedTailsPerRun", "") == tails and value(j, "distinctBodies", "") == n * (checkpoints + tails + 2)
            and value(j, "fanOut", "") == width and value(j, "checkpoints", "") == checkpoints
            and all(value(j, key, "") == n for key in ("runs", "cold.signalToResumeMs.count", "warm.signalToResumeMs.count",
                                                       "safety.storeCompleted", "safety.observedCompleted"))
            and all((v := value(j, key, label)) is not None and v >= 0 for label, key, _ in metrics[:4] + metrics[8:]))


def valid_operators(r, j):
    steps = {"viewers-s1": 1, "viewers-s3": 3}.get(r["test"])
    if not steps or j.get("versions") != 2 or not valid_finishes(j, (1000 if meta["quick"] else 20000) // steps, steps):
        return False
    listening = bool(meta["listeners"])
    counters = j.get("counters")
    if (j.get("listeners") is not listening or not isinstance(counters, dict)
            or value(j, "settledActivations", "") != j["n"] or counters.get("jobsFinished") != j["n"]):
        return False
    for key in ("spans:runwick.workflow.checkpoint", "step.attempts:succeeded"):
        if (listening and counters.get(key) != j["committedSteps"]) or (not listening and key in counters):
            return False
    if r["arm"] == "alone":
        return j.get("viewers") is None
    if (r["arm"] != "viewers" or get(j, "viewers.complete") is not True or get(j, "viewers.errors") != {}
            or get(j, "viewers.active") != 20 or get(j, "viewers.viewers") != 20
            or value(j, "pollSeconds", "") != (1 if meta["quick"] else 5)
            or (value(j, "viewers.readErrors", "") != 0 if listening else j["viewers"].get("readErrors", -1) is not None)):
        return False
    for name in viewer_calls(steps):
        prefix = "viewers.calls." + name + "."
        count = value(j, prefix + "count", "")
        if count is None or count < (20 if name in ("list", "detail") else 1):
            return False
        p95, p99 = (value(j, prefix + p, "") for p in ("p95", "p99"))
        if p95 is None or p99 is None or not 0 <= p95 <= p99:
            return False
    return True


def paired(valid, base_by_round, path, baseline_path):
    ratios = []
    for r, j in valid:
        control = base_by_round.get(r["round"])
        v = value(j, path, "")
        bv = value(control, baseline_path, "")
        if v is not None and bv:
            ratios.append(v / bv)
    return {"metric": path, "median": statistics.median(ratios) if ratios else None,
            "min": min(ratios) if ratios else None, "max": max(ratios) if ratios else None, "pairs": len(ratios)}


def spread(p):
    if not p["pairs"]:
        return "—"
    return f"{p['median']:.3f} ({p['min']:.3f}..{p['max']:.3f}, n={p['pairs']})"


rows = {}
bad = []
plan_path = os.path.join(d, "plan.json")
if not os.path.exists(plan_path):
    sys.exit("missing WF22 plan.json; use the matching harness revision for historical evidence")
plan = json.load(open(plan_path))
# The ledger and plan can lose the same arm together. Check the planned
# populations and baseline independently before accepting any paired ratio.
quick = meta["quick"]
if (type(meta["pairs"]) is not int or meta["pairs"] < 1 or type(quick) is not int or quick not in (0, 1)
        or meta["store"] not in ("postgres", "sqlite", "redis")
        or type(meta["slots"]) is not int or meta["slots"] < 1
        or (value(meta, "rate", "") or 0) <= 0):
    sys.exit("invalid WF22 run profile")
plans = {
    "a": {f"{test}-s{slots}": ["control", "unreg", "idle"] for slots in (16, 64)
          for test in ("drain", f"steady-r{50 if quick else meta['rate']}")},
    "b": {"drain": ["job", "wf1", "wf10", "wf100"]},
    "c": {f"steady-r{30 if quick else meta['rate']}-body{body}": ["job", "wf", "mixed"] for body in (0, 10)},
    "d": {"parked": ["p200", "p2000"] if quick else ["p1000", "p100000"]},
    "e": {"resume": ["k1", "k10", "k100", "k1000"], "keyed": ["w32", "w100"], "archive": ["a1", "a10"]},
    "f": {f"viewers-s{steps}": ["alone", "viewers"] for steps in (1, 3)},
    "g": {"overload": ["g"]},
}
if meta["scenario"] == "a" and (type(meta.get("traced")) is not int or meta["traced"] not in (0, 1)):
    sys.exit("missing or invalid WF22 A trace profile")
if meta["scenario"] == "f" and (type(meta.get("listeners")) is not int or meta["listeners"] not in (0, 1)):
    sys.exit("missing or invalid WF22 F listener profile")
if meta["scenario"] in ("b", "d", "e", "f") and (
        type(meta.get("producerCalls")) is not int or meta["producerCalls"] < 2
        or type(meta.get("seedCallers")) is not int or meta["seedCallers"] != 2):
    sys.exit("invalid WF22 producer or seed profile")
if meta["scenario"] in ("c", "g") and (type(meta.get("producerCalls")) is not int or meta["producerCalls"] <= 0):
    sys.exit("invalid WF22 producer profile")
if plan != plans[meta["scenario"]]:
    sys.exit(f"incomplete or mismatched WF22 {meta['scenario'].upper()} plan")
expected = Counter((i, test, arm, arms[0]) for test, arms in plan.items() for arm in arms
                   for i in range(1, meta["pairs"] + 1))
actual = Counter((r["round"], r["test"], r["arm"], r["baseline"]) for r in runs)
if actual != expected or len({r["file"] for r in runs}) != len(runs):
    sys.exit(f"incomplete or duplicated WF22 ledger: missing {expected - actual}, extra {actual - expected}")
if meta.get("sustained") and meta["scenario"] != "c":
    sys.exit("only WF22 C has sustained windows")
previous_end = None
for r in runs:
    path = os.path.join(d, r["file"])
    j = json.load(open(path)) if os.path.exists(path) else {}
    # A runs the ordinary-job harness (including the released binary), which
    # has no workflow safety object. Missing results are never a passing run.
    recovery_missing = meta["scenario"] == "g" and not valid_recovery(j)
    replay_missing = meta["scenario"] == "e" and not valid_replay(r, j)
    steady_missing = meta["scenario"] == "c" and not valid_steady(r, j)
    if meta.get("sustained") and not steady_missing:
        # A renamed copy of a successful window must not count as another
        # independent observation. The wrapper runs each arm serially;
        # startedUtc precedes setup, so this is a lower bound on its end.
        try:
            stamp = datetime.fromisoformat(j["startedUtc"].replace("Z", "+00:00"))
            if stamp.tzinfo is None:
                raise ValueError("missing offset")
            start = stamp.timestamp()
        except (KeyError, AttributeError, ValueError, OverflowError):
            steady_missing = True
        else:
            if previous_end is not None and start < previous_end:
                steady_missing = True
            else:
                previous_end = start + j["elapsedSeconds"]
    setup_missing = meta["scenario"] == "d" and not valid_parked(r, j)
    wrong_profile = (meta["scenario"] != "a" and (type(j.get("producerCalls")) is not int or j["producerCalls"] != meta["producerCalls"])
                     or meta["scenario"] in ("b", "d", "e", "f") and (type(j.get("seedCallers")) is not int or j["seedCallers"] != 2))
    if (r["rc"] != 0 or not j or wrong_profile or recovery_missing or replay_missing or steady_missing or setup_missing
            or (meta["scenario"] == "a" and not valid_ordinary(r, j))
            or (meta["scenario"] == "b" and not valid_drain(r, j))
            or (meta["scenario"] == "f" and not valid_operators(r, j))
            or (meta["scenario"] != "a" and (not valid_safety(j) or j.get("scenario") != meta["scenario"]
                or j.get("store") != meta["store"] or value(j, "slots", "") != meta["slots"] or value(j, "exitCode", "") != 0))):
        bad.append(r)
    rows.setdefault(r["test"], {}).setdefault(r["arm"], []).append((r, j))

out = {"meta": meta, "failedRuns": [r["file"] for r in bad], "tests": {}}
if meta.get("sustained"):
    out["outstandingFiveMinuteMedians"] = {r["file"]: sustained_backlog(j)
                                           for arms in rows.values() for items in arms.values() for r, j in items}
profile = "quick smoke, not a result" if meta["quick"] else "sustained windows" if meta.get("sustained") else "screen"
md = [f"# WF22 {meta['scenario'].upper()} on {meta['store']} ({profile})", "",
      f"Commit {meta['commit'][:10]}, host {meta['host']} ({meta['cores']} cores), SDK {meta['sdk']}, {meta['pairs']} rounds, started {meta['startedUtc']}.", ""]
if meta["scenario"] == "a":
    md += ["Stage tracing enabled (pickup measured)." if meta["traced"] else "Stage tracing disabled (pickup not measured).", ""]
if meta["scenario"] == "f":
    md += ["Viewer timings cover management calls only. HTTP and rendering require separate page measurements.", ""]
    md += ["Workflow listeners enabled." if meta["listeners"] else "Workflow listeners disabled (no span or meter samples).", ""]
if meta["scenario"] in ("b", "d", "e", "f"):
    calls = meta["producerCalls"]
    label = {8: "public default", 2: "historical"}.get(calls, "tuned")
    md += [f"Producer concurrency: {calls} ({label}). Seed callers: {meta['seedCallers']}.", ""]
elif meta["scenario"] in ("c", "g"):
    calls = meta.get("producerCalls")
    md += [f"Producer concurrency: {calls} ({'public default' if calls == 8 else 'non-default'}).", ""]
if bad:
    md += ["**Failed samples excluded from performance metrics and ratios:** " + ", ".join(r["file"] for r in bad), ""]
for test, arms in rows.items():
    base = runs[[x["test"] for x in runs].index(test)]["baseline"]
    md += [f"## {test} (baseline {base})", "",
           "| arm | runs | ok | safety | load1 | " + " | ".join(m[0] for m in metrics) + " | paired ratio (median, spread) |",
           "|---|---|---|---|---|" + "---|" * len(metrics) + "---|"]
    t = out["tests"][test] = {}
    # Keep failed rows visible but exclude them from both sides of each pair.
    base_by_round = {r["round"]: j for r, j in arms.get(base, []) if r not in bad}
    for arm, items in arms.items():
        valid = [(r, j) for r, j in items if r not in bad]
        a = t[arm] = {"runs": len(items), "ok": len(valid),
                      "safetyPass": sum(1 for _, j in items if valid_safety(j)),
                      "load1": [float(r["before"]["loadavg"].split()[0]) for r, _ in items], "metrics": {}}
        cells = []
        for label, path, _ in metrics:
            vals = [v for _, j in valid if (v := value(j, path, label)) is not None]
            med = statistics.median(vals) if vals else None
            a["metrics"][label] = {"median": med, "values": vals}
            cells.append("—" if med is None else f"{med:g}")
        label, path, _ = metrics[0]
        # B: a workflow arm's newly committed steps/s against the job arm's jobs/s (for one step that is workflows/s)
        arm_path = "committedStepsPerSec" if meta["scenario"] == "b" and arm.startswith("wf") else path
        a["pairedRatio"] = paired(valid if arm != base else [], base_by_round, arm_path, path)
        ratio = "baseline" if arm == base else spread(a["pairedRatio"])
        if test == "archive" and arm != base:
            warm = "warm.signalToResumeMs.p99"
            a["warmP99Ratio"] = paired(valid, base_by_round, warm, warm)
            ratio += f"<br>warm p99: {spread(a['warmP99Ratio'])}"
        if meta["scenario"] == "a" and arm != base:
            # Compare tails within each round: a ratio of independently
            # pooled medians can include rounds whose control was refused.
            for name, field in (("finish", "latencyMs.p99"), ("pickup", "pickupMs.p99")):
                if (name == "finish" and test.startswith("steady-")) or (name == "pickup" and meta["traced"]):
                    latency = paired(valid, base_by_round, field, field)
                    a[name + "P99Ratio"] = latency
                    ratio += f"<br>{name} p99: {spread(latency)}"
        limits = screen(meta, test, arm, a, valid)
        if limits:
            a["screen"] = limits
            ratio += "<br>S8 screen " + limits["status"]
            for name, check in limits.get("checks", {}).items():
                if not check["met"]:
                    ratio += f"<br>{name} {check['value']:g} (target {check['operator']} {check['limit']:g})"
        safety = "n/a" if meta["scenario"] == "a" else f"{a['safetyPass']}/{a['runs']}"
        md.append(f"| {arm} | {a['runs']} | {a['ok']} | {safety} | {statistics.median(a['load1']):.2f} | "
                  + " | ".join(cells) + f" | {ratio} |")
    md.append("")
md += ["Safety: a run passes when, after settling, no run is ready or running, no activation job is eligible and unfinished, every run seen "
       "complete is completed in the store (and a sample has all its steps), and no step body or completion happened twice.", ""]
open(os.path.join(d, "summary.md"), "w").write("\n".join(md))
json.dump(out, open(os.path.join(d, "summary.json"), "w"), indent=1)
print("\n".join(md))
sys.exit(1 if bad or not runs else 0)
