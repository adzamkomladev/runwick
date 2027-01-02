"""Reconcile three finished wf-soak.sh directories from a single build.

Use a root containing postgres/, redis/ and sqlite/. Existing directories
may be linked under those names. Keep the originals and rerun the report
to verify both binaries and observations. Never include a connection string.
"""
import argparse
import hashlib
import json
from pathlib import Path
import re
import runpy
import subprocess
import sys

HERE = Path(__file__).resolve().parent
STORES = ("postgres", "redis", "sqlite")
VALIDATORS = ("wf-soak.jq", "wf-soak-workers.py", "wf-mixed-hour.jq", "wf-soak.sh")


def digest(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def check_files(folder, manifest, paths):
    expected = {p.relative_to(folder).as_posix(): digest(p) for p in paths}
    supplied = {}
    for line in (folder / manifest).read_text().splitlines():
        checksum, name = line.split("  ", 1)
        if name in supplied:
            raise ValueError(f"{manifest}: duplicate entry for {name}")
        supplied[name] = checksum
    if not supplied or supplied != expected:
        raise ValueError(f"{folder.name}: files differ from {manifest}")
    return supplied


def unique(pairs):
    obj = dict(pairs)
    if len(obj) != len(pairs):
        raise ValueError("duplicate JSON field")
    return obj


def check_store(folder, store, quick):
    seconds, count, history = (60, 2, 12) if quick else (86400, 96, 1000)
    if (folder / "exit-code").read_text().strip() != "0":
        raise ValueError(f"{store}: failed workload")
    result = folder / "result.json"
    data = json.loads(result.read_bytes(), object_pairs_hook=unique)
    if ("error" in data or data["store"] != store or data["system"] != "runwick" or data["arm"] != "wf"
            or data["requestedSeconds"] != seconds or len(data["epochs"]) != count
            or any(not isinstance(data.get(k), str) or not data[k].strip() for k in ("serverVersion", "runtime"))):
        raise ValueError(f"{store}: wrong store, duration, epoch count or runtime")
    # Check every argument, including the actual store and output binding.
    location = folder.resolve()
    connection = {"sqlite": f"--sqlite-dir {location}", "redis": "--redis <redacted>",
                  "postgres": "--conn <redacted> --db workflow_soak"}[store]
    expected = (f"--scenario soak --store {store} {connection} --seconds {seconds} --epoch-s {seconds//count}"
                f" --slots 4 --body-ms 10 --checkpoints {history} --pairs-per-s 1 --out {location}/result.json")
    if data["args"] != expected:
        raise ValueError(f"{store}: unexpected workload arguments")
    runtime = check_files(folder, "runtime.sha256",
                          (p for glob in ("*.dll", "*.deps.json", "*.runtimeconfig.json")
                           for p in (folder / "bin").glob(glob)))
    for name in ("Runwick.dll", "Runwick.Workloads.dll", "Runwick.Postgres.dll", "Runwick.Redis.dll",
                 "Runwick.Sqlite.dll", "Runwick.Workloads.deps.json", "Runwick.Workloads.runtimeconfig.json"):
        if f"bin/{name}" not in runtime:
            raise ValueError(f"{store}: missing {name}")
    check_files(folder, "binaries.sha256", (folder / "bin").glob("Runwick*.dll"))
    validators = check_files(folder, "validators.sha256", (folder / f for f in VALIDATORS))
    # Execute only the trusted local validators. Don't run code from the evidence.
    for name in ("wf-soak.jq", "wf-soak-workers.py"):
        if digest(HERE / name) != validators[name]:
            raise ValueError(f"{store}: {name} has changed since capture")
    ledger, = folder.glob("result.json.workers-*/epochs.jsonl")
    rows = [json.loads(line, object_pairs_hook=unique) for line in ledger.read_bytes().splitlines()]
    if rows != data["epochs"]:
        raise ValueError(f"{store}: epoch ledger disagrees with result")
    subprocess.run(["jq", "-e", "--arg", "store", store, "--argjson", "seconds", str(seconds),
                    "--slurpfile", "ledger", str(ledger), "-f", str(HERE / "wf-soak.jq"), str(result)],
                   check=True, stdout=subprocess.DEVNULL)
    if data["safety"].keys() != {"pass", "storeCompleted", "liveActivations"}:
        raise ValueError(f"{store}: unexpected safety fields")
    # jq checks each expected outcome. An extra outcome would be impossible
    # even if all four expected counters were correct.
    outcomes = {"signals:accepted", "signals:duplicate", "interventions:applied", "interventions:refused"}
    for key in data["counters"]:
        if key.startswith(("signals:", "interventions:")) and key not in outcomes:
            raise ValueError(f"{store}: unexpected outcome {key}")
    # Only the killed worker disconnects its listener. The controller records
    # the policy edit, two signals per canary and each dispatch and start.
    spans = {"spans:runwick.management.command": 1, "spans:runwick.workflow.signal": 2 * count,
             "spans:send": data["completedPairs"], "spans:runwick.workflow.start": data["completedPairs"] + count}
    for key, expected_count in spans.items():
        actual = data["counters"].get(key)
        if type(actual) is not int or actual != expected_count:
            raise ValueError(f"{store}: {key} disagrees with epoch ledger")
    workers = subprocess.run([sys.executable, str(HERE / "wf-soak-workers.py"), str(ledger)],
                             check=True, capture_output=True, text=True)
    logs = sorted(ledger.parent.glob("*.log"))
    log_index = "".join(f"{digest(p)}  {p.name}\n" for p in logs)
    if workers.stderr:
        print(f"{store}: {workers.stderr.rstrip()}", file=sys.stderr)
    head = (folder / "commit").read_text().strip()
    if not re.fullmatch("[a-f0-9]{40}", head):
        raise ValueError(f"{store}: missing source revision")
    build = dict(head=head, runtime=data["runtime"], runtimeSha256=digest(folder / "runtime.sha256"),
                 validatorsSha256=digest(folder / "validators.sha256"), workloadSha256=runtime["bin/Runwick.Workloads.dll"])
    summary = dict(epochs=count, prefixSha256=digest(ledger), resultSha256=digest(result),
                   sourceStatusSha256=digest(folder / "status"), dirty=bool((folder / "status").stat().st_size),
                   workerLogIndexSha256=hashlib.sha256(log_index.encode()).hexdigest(),
                   workerVerification=workers.stdout.strip(), serverVersion=data["serverVersion"],
                   startedUtc=data["startedUtc"], elapsedSeconds=data["elapsedSeconds"],
                   pairs=data["completedPairs"], prefixBodies=count*history,
                   replayedPrefixBodies=sum(r["replayedPrefixBodies"] for r in rows),
                   staleRefused=sum(r["staleRefused"] for r in rows), peakWorkerMiB=max(r["workerRssMiB"] for r in rows),
                   cleanupRows=sum(r["cleanupRows"] for r in rows), firstDetailExpired=data["firstDetailExpired"],
                   firstRemainingRecords=data["firstRemainingRecords"], safety=data["safety"])
    if store != "sqlite":
        image, options = (folder / "server").read_text().strip().split(" ", 1)
        expected_options = (["-c", "max_connections=400"] if store == "postgres" else
                            ["redis-server", "--appendonly", "yes", "--appendfsync", "always",
                             "--no-appendfsync-on-rewrite", "no", "--maxmemory-policy", "noeviction",
                             "--aof-load-truncated", "no", "--save", ""])
        if not re.fullmatch("sha256:[0-9a-f]{64}", image) or json.loads(options) != expected_options:
            raise ValueError(f"{store}: unexpected database configuration")
        summary.update(serverImage=image, serverArgs=expected_options)
    return build, summary


def report(root, quick=False):
    stores = {}
    candidate = None
    for store in STORES:
        build, stores[store] = check_store(root / store, store, quick)
        if candidate is not None and build != candidate:
            raise ValueError(f"{store}: different candidate or runner")
        candidate = build
    canaries = runpy.run_path(str(HERE / "wf-soak-canaries.py"))["verify"](root, stores, 2 if quick else 96)
    key = "quick" if quick else "soak1440Minutes"
    return {"profile": "quick" if quick else "24h", "build": candidate, key: stores, "canaries": canaries}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path)
    parser.add_argument("--quick", action="store_true", help="require two 30-second epochs per store, never a 24h pass")
    args = parser.parse_args()
    print(json.dumps(report(args.root, args.quick), indent=2))
