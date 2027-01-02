"""Validate a complete paired Runwick job screen before reporting ratios."""
import json
import math
import statistics
from pathlib import Path
import sys


def measures(row):
    result = row["result"]
    mode = result["mode"]
    if mode == "drain":
        return {"confirmedPerSec": row["derived"]["confirmedPerSec_workerStart"]}
    if mode == "steady":
        return {"completionsPerSec": result["completionsPerSec"], "finishP99Ms": result["latencyMs"]["p99"]}
    metrics = {"insertsPerSec": result["insertsPerSec"]}
    if mode == "enqueue":
        metrics["insertP99Ms"] = result["insertLatencyMs"]["p99"]
    return metrics


def paired(values):
    if any(type(x) not in (int, float) or not math.isfinite(x) or x <= 0 for pair in values for x in pair):
        raise ValueError("Missing or nonpositive timing measurement")
    ratios = [head / base for base, head in values]
    return dict(baseMedian=statistics.median(x for x, _ in values),
                headMedian=statistics.median(y for _, y in values),
                pairedMedian=statistics.median(ratios), low=min(ratios), high=max(ratios),
                withinFivePercent=all(0.95 <= ratio <= 1.05 for ratio in ratios), pairs=len(values))


def check_profile(row):
    """Check the effective local 1 KiB comparison profile, including what was actually timed."""
    r, test, outcome = row["result"], row["test"], row["outcome"]
    mode, settings = r["mode"], r.get("settings") or {}
    system = row["system"].removesuffix("@base")
    store = {"runwick-pg": "postgres", "runwick-redis": "redis", "runwick-sqlite": "sqlite"}[system]
    callers = (int(test.split("-c")[1]) if mode == "enqueue" else 16 if mode == "steady"
               else 8 if mode == "drain" and store != "redis" else 1)
    workers = int(test.split("-w")[1]) if mode == "drain" else 16
    expected = dict(store=store, mode=mode, payloadBytes=1024, workerSlots=workers, callers=callers, jobMs=0, usage=True)
    if store == "sqlite":
        expected.update(sqliteJournalMode="WAL", sqliteSynchronous="FULL")
    if (any(settings.get(k) != v for k, v in expected.items())
            or type(settings.get("producerSlots")) is not int or settings["producerSlots"] < 1
            or r.get("producerCalls", settings["producerSlots"]) != settings["producerSlots"]):
        raise ValueError(f"Wrong effective settings for {test}")
    if "fullCountError" in r.get("outcome", {}):
        raise ValueError(f"Missing full store count for {test}")
    if mode == "drain":
        if (r.get("readyBeforeStart", {}).get("pending") != outcome["accepted"] or not r.get("drained")
                or r.get("finished") != outcome["succeeded"] or r.get("invocations") != outcome["succeeded"]):
            raise ValueError(f"Unfinished or incorrectly seeded drain for {test}")
    if mode == "steady":
        completed = outcome["succeeded"]
        if (r.get("completed") != completed or r.get("invocations") != completed
                or r.get("latencySamples") != completed):
            raise ValueError(f"Missing completions or latency samples for {test}")
        during, clocks = r.get("completedByEndOfOffers"), r.get("clocks") or {}
        if (type(during) is not int or not 0 <= during <= completed or clocks.get("completedDuringOffers") != during
                or not clocks.get("secondsToClearAfterOffers", -1) >= 0):
            raise ValueError(f"Inconsistent offer window for {test}")
    return settings


def control_diagnostics(rows, metrics, identical_builds, identical_settings):
    """Only an A/A case with every pair intact can bound noise. Keep all measurements for diagnosis."""
    issues = []
    if not identical_builds:
        issues.append("different builds")
    if not identical_settings:
        issues.append("different settings")
    if not metrics:
        issues.append("refused or off schedule")
    else:
        issues.extend(f"{name} outside 0.95–1.05" for name, m in metrics.items() if not m["withinFivePercent"])
    timing = [row.get("derived", {}).get("timed") or {} for row in rows]
    if any(not t.get("seconds", 0) > 0 for t in timing):
        issues.append("missing timed phase")
    windows = {}
    for row, t in zip(rows, timing):
        arm = "base" if row["system"].endswith("@base") else "head"
        window = {"seconds": t.get("seconds"), "hostPressureSomeMs": t.get("hostPressureSomeMs")}
        if row["result"]["mode"] == "steady":
            window["completedDuringOffers"] = row["result"]["completedByEndOfOffers"]
            window["completed"] = row["result"]["completed"]
            window["secondsToClearAfterOffers"] = row["result"]["clocks"]["secondsToClearAfterOffers"]
        if row["result"]["settings"]["store"] == "redis":
            delta = t.get("counters", {}).get("aof_current_size")
            window.update(aofSizeDelta=delta, aofRewriteObserved=t.get("aofRewriteObserved"))
        windows[f"{arm}-r{row['round']}"] = window
    if any(w.get("aofSizeDelta") is not None and w["aofSizeDelta"] < 0 for w in windows.values()):
        issues.append("AOF shrank")
    if any(w.get("aofRewriteObserved") for w in windows.values()):
        issues.append("AOF rewrite observed")
    if any("aofRewriteObserved" in w and w["aofRewriteObserved"] is None for w in windows.values()):
        issues.append("missing AOF rewrite observations")
    diagnostic = dict(controlIssues=issues, windows=windows)
    if rows[0]["result"]["mode"] == "bulk":
        r = rows[0]["result"]
        calls = math.ceil(r["jobs"] / r["settings"]["bulkChunk"])
        diagnostic["bulkCallsPerArm"] = calls
        # BenchMode uses ceil(.99 * count), which is the maximum below 100 samples.
        if calls < 100:
            issues.append("fewer than 100 bulk calls")
        elif metrics:
            by_round = {(row["round"], row["system"].endswith("@base")): row["result"]["callLatencyMs"]["p99"]
                        for row in rows}
            p99 = paired([(by_round[i, True], by_round[i, False]) for i in range(1, len(rows) // 2 + 1)])
            diagnostic["bulkCallP99Ms"] = p99
            if not p99["withinFivePercent"]:
                issues.append("bulkCallP99Ms outside 0.95–1.05")
    return diagnostic


def report(directory, tests, rounds):
    if rounds not in (5, 7) or not tests:
        raise ValueError("Expected a complete screen or confirmation")
    files = list(directory.glob("*--r[0-9]*.json"))
    expected_cells = {(base, test, f"r{rnd}") for test in tests
                      for base in (True, False) for rnd in range(1, rounds + 1)}
    cells = {("@base--" in f.name, *f.stem.split("--")[-2:]) for f in files if not f.name.endswith(".raw.json")}
    files = [f for f in files if not f.name.endswith(".raw.json")]
    if cells != expected_cells or len(files) != len(expected_cells):
        raise ValueError(f"Missing or duplicate results, expected {len(expected_cells)}, found {len(files)}")
    starts, builds, chunks, samples = {}, {}, {}, {}
    settings, servers, images = {}, set(), set()
    systems = set()
    jobs, refusals, off_schedule = {}, {}, {}
    for file in files:
        row = json.loads(file.read_text())
        if not (row["ok"] and row["complete"] and row["build"]["commit"] and row["build"]["sha256"]):
            raise ValueError(f"Incomplete cell {file}")
        base = "@base--" in file.name
        system = row["system"].removesuffix("@base")
        systems.add(system)
        expected_name = f"{row['system']}--normal--{row['test']}--r{row['round']}.json"
        if (len(systems) != 1 or file.name != expected_name or row["trace"] or row["workload"] != "normal"
                or row["system"].endswith("@base") != base):
            raise ValueError(f"Wrong store, test, round or profile in {file}")
        samples[row["test"], row["round"], base] = row
        if row["build"] != builds.setdefault(base, row["build"]):
            raise ValueError(f"Changed binaries during comparison in {file}")
        starts[row["startedNs"]] = (row["round"], row["test"], base)
        result, outcome = row["result"], row["outcome"]
        if result["mode"] != row["test"].split("-")[0]:
            raise ValueError(f"Wrong work mode in {file}")
        if result["mode"] == "bulk":
            chunk = result["settings"]["bulkChunk"]
            if chunk < 1 or chunks.setdefault(row["test"], chunk) != chunk:
                raise ValueError(f"Invalid or inconsistent effective batch size in {file}")
            if row["test"] != "bulk" and chunk != int(row["test"].split("-")[1]):
                raise ValueError(f"Wrong batch size in {file}")
        if not outcome or outcome["failed"]:
            raise ValueError(f"Missing outcome or failed job in {file}")
        if result["mode"] == "steady":
            # The last tick can fall just outside the 30-second window. Compare
            # scheduled rates and reconcile each ledger to its actual offer count.
            rate = int(row["test"].split("-")[1])
            expected = result["offered"]
            if (result["offeredPerSec"] != rate or result["seconds"] != 30
                    or result["inserted"] != outcome["accepted"]):
                raise ValueError(f"Wrong steady profile or accepted count in {file}")
            if abs(expected - rate * 30) > 1:
                off_schedule.setdefault(row["test"], []).append(dict(file=file.name, offered=expected, target=rate * 30))
        else:
            expected = result["jobs"]
            if jobs.setdefault(row["test"], expected) != expected:
                raise ValueError(f"Different job counts in {file}")
        refused = result.get("failedDispatch", 0)
        if expected <= 0 or type(refused) is not int or refused < 0 or outcome["accepted"] + refused != expected:
            raise ValueError(f"Store count disagrees with offers in {file}")
        if result["mode"] in ("drain", "steady") and outcome["succeeded"] != outcome["accepted"]:
            raise ValueError(f"Unfinished jobs in {file}")
        profile = check_profile(row)
        if profile != settings.setdefault((row["test"], base), profile):
            raise ValueError(f"Effective settings changed during comparison in {file}")
        server = row.get("freshStore")
        if server is not None:
            if not server.get("id") or not server.get("imageId") or server["id"] in servers:
                raise ValueError(f"Missing or reused disposable server in {file}")
            servers.add(server["id"])
            images.add(server["imageId"])
        if refused:
            refusals.setdefault(row["test"], []).append(dict(file=file.name, count=refused,
                                                            byCode=result.get("failedDispatchByCode")))
    order = [(rnd, test, base) for rnd in range(1, rounds + 1) for test in tests
             for base in ((False, True) if rnd % 2 else (True, False))]
    if [starts[t] for t in sorted(starts)] != order:
        raise ValueError("Results did not alternate adjacent head and base runs")
    if servers and (len(servers) != len(files) or len(images) != 1):
        raise ValueError("Expected distinct fresh stores on the same image in every cell")
    system = systems.pop()
    manifest_path = directory / f"manifest-{system}-normal.json"
    if manifest_path.exists() and system != "runwick-sqlite":
        manifest = json.loads(manifest_path.read_text())
        if manifest["freshStores"] != bool(servers):
            raise ValueError("Fresh-store evidence disagrees with the manifest")
        if servers and manifest["stores"][system.replace("runwick-", "bench-")]["imageId"] not in images:
            raise ValueError("Store image differs from the manifest")

    results, diagnostics = {}, {}
    identical = builds[True] == builds[False]
    for test in tests:
        base, head = settings[test, True], settings[test, False]
        # The worker experiment intentionally changes just this setting on one binary.
        if base != head and not (identical and base.get("claimsInFlight") == 1 and base.get("claimAhead") == 0
                                 and head == dict(base, claimsInFlight=2)):
            raise ValueError(f"Different effective settings across {test}")
        if test not in refusals and test not in off_schedule:
            pairs = [(measures(samples[test, i, True]), measures(samples[test, i, False]))
                     for i in range(1, rounds + 1)]
            keys = pairs[0][0].keys()
            if any(before.keys() != keys or after.keys() != keys for before, after in pairs):
                raise ValueError(f"Different metrics across {test}")
            results[test] = {key: paired([(before[key], after[key]) for before, after in pairs]) for key in keys}
        rows = [samples[test, rnd, arm] for rnd, name, arm in order if name == test]
        diagnostics[test] = control_diagnostics(rows, results.get(test), identical, base == head)
    return dict(system=system, jobs=jobs, refusedCases=refusals, offSchedule=off_schedule,
                identicalBuilds=identical, freshStoreImage=next(iter(images), None), tests=results, diagnostics=diagnostics)


if __name__ == "__main__":
    root = Path(sys.argv[1])
    summary = report(root, sys.argv[2].split(","), int(sys.argv[3]))
    (root / "pairs.json").write_text(json.dumps(summary, indent=2) + "\n")
    invalid = summary["refusedCases"].keys() | summary["offSchedule"].keys()
    if invalid:
        sys.exit("Refusals or missed offer counts invalidate cases: " + ", ".join(sorted(invalid)))
