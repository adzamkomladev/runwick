"""Reconcile a complete screen or confirmation, preserving every raw sample and pair."""
import hashlib
import json
import math
from pathlib import Path
from statistics import median
import sys

kind, directory = sys.argv[1:]
out = Path(directory)
blocks = int((out / "blocks").read_text()) if (out / "blocks").exists() else 1
assert blocks in (1, 20, 200)
def arm_name(n, i, j, arm):
    return f"{n}-{i}-{j}-{arm}" if blocks > 1 else f"{n}-{i}-{arm}"

rounds = {"control": 5, "screen": 5, "confirm": 7}[kind]
lines = [line.split()[1:] for line in (out / "order.log").read_text().splitlines()]
expected_order = []
expected_results = set()
witnesses = {}
summary = {}
counts = {}
fixture_digests = {}
versions = set()
for n in ((0,) if blocks == 200 else (150000, 0)):
    expected_order.append(["before", f"{n}-seed"])
    for i in range(1, rounds + 1):
        for j in range(1, blocks + 1):
            for arm in (("after", "before") if (i + j) % 2 == 1 else ("before", "after")):
                name = arm_name(n, i, j, arm)
                expected_order.append(["before" if kind == "control" else arm, name])
                path = out / (name + ".json")
                expected_results.add(path.name)
                data = json.loads(path.read_bytes())
                assert (data["action"], data["history"], data["pages"], data["rows"], data["warmup"]) == ("measure", n, 15, 40, 2)
                versions.add(data["engine"])
                for key in ("completedMs", "emptyFailedMs"):
                    assert len(data[key]) == 15 and all(math.isfinite(v) and v > 0 for v in data[key])
                witnesses[name] = {k: data[k] for k in ("completedMs", "emptyFailedMs")}
    for arm in ("before", "after"):
        name = f"{n}-counts-{arm}"
        expected_order.append(["before" if kind == "control" else arm, name])
        expected_results.add(name + ".json")
        work = json.loads((out / (name + ".json")).read_bytes())
        assert work["history"] == n and work["interval"] == 100
        assert [(p["start"],p["Rows"]) for p in work["pages"]] == [(i*100,100) for i in range(6)] + [(600,0)]
        assert all(p[k] > 0 for p in work["pages"] for k in ("completedCallbacks","emptyFailedCallbacks"))
        counts[name] = work
    fixture_digests[n] = (out / f"{n}.sha256").read_text().split()[0]
    with (out / f"{n}.db").open("rb") as stream:
        assert hashlib.file_digest(stream, "sha256").hexdigest() == fixture_digests[n]
    for key in ("completedMs", "emptyFailedMs"):
        arms = {arm: [median(v for j in range(1, blocks+1)
                             for v in witnesses[arm_name(n, i, j, arm)][key][2:]) for i in range(1, rounds + 1)] for arm in ("before", "after")}
        ratios = [a / b for a, b in zip(arms["after"], arms["before"])]
        summary[f"{n}-{key}"] = dict(armMedians=arms, afterOverBefore=ratios, medianRatio=median(ratios))
        if blocks == 200:
            def p99(i, arm):
                samples = sorted(v for j in range(1, blocks + 1)
                                 for v in witnesses[arm_name(n, i, j, arm)][key][2:])
                assert len(samples) == 2600
                return samples[2573]
            tails = {arm: [p99(i, arm) for i in range(1, rounds + 1)] for arm in ("before", "after")}
            ratios = [a / b for a, b in zip(tails["after"], tails["before"])]
            summary[f"{n}-{key}-p99"] = dict(armP99=tails, afterOverBefore=ratios, medianRatio=median(ratios))
assert lines == expected_order, lines
stamps = [line.split()[0] for line in (out / "order.log").read_text().splitlines()]
assert stamps == sorted(stamps)
loads = (out / "load").read_text().splitlines()
assert len(loads) == len(lines)
starts = {entry[1]: stamp for entry, stamp in zip(lines, stamps)}
load = {entry[1]: line.split("load average:")[-1].strip() for entry, line in zip(lines, loads)}
assert all(len(value.split(",")) == 3 and all(math.isfinite(float(x)) for x in value.split(",")) for value in load.values())
assert {p.name for p in out.glob("*.json") if p.name != "results.json"} == expected_results
assert len(versions) == 1
manifest = (out / "arms.sha256").read_bytes()
files = dict(line.split("  ", 1)[::-1] for line in manifest.decode().splitlines())
left, right = [{k[len(arm) + 1:]: v for k, v in files.items() if k.startswith(arm + "/")} for arm in ("before", "after")]
assert left.keys() == right.keys()
assert sorted(k for k in left if right[k] != left[k]) == ["Runwick.Sqlite.dll", "Runwick.Sqlite.pdb"]
print(json.dumps(dict(profile=kind, pairs=rounds, sqlite=versions.pop(), filesPerArm=len(left),
                      runwickSqliteBefore=left["Runwick.Sqlite.dll"], runwickSqliteAfter=(left if kind == "control" else right)["Runwick.Sqlite.dll"],
                      startsUtc=starts, loadAverages=load, sdk=(out / "sdk").read_text().strip(),
                      armsSha256=hashlib.sha256(manifest).hexdigest(), fixtureSha256=fixture_digests,
                      primary=("0-completedMs-p99" if blocks == 200 else "150000-completedMs"), unit="milliseconds of writer execution per cleanup batch",
                      rowsPerPage=40, completedPages=15, emptyFailedPages=15, warmupDiscardPerClass=2,
                      summary=summary, workCounts=counts, raw=witnesses,
                      **({"blocksPerPair": blocks} if blocks > 1 else {})), indent=2))
