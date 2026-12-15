"""Reconcile a WF43 store's retained CLI bulk receipts with its audit snapshots."""
import hashlib
import json
import sys
import uuid
from collections import Counter
from pathlib import Path


def item_id(batch, run):
    # CLI §5.4: UUIDv8 from the domain and two network-order UUIDs.
    data = b"runwick.cli.bulk.v1\0" + uuid.UUID(batch).bytes + uuid.UUID(run).bytes
    raw = bytearray(hashlib.sha256(data).digest()[:16])
    raw[6] = 0x80 | (raw[6] & 15)
    raw[8] = 0x80 | (raw[8] & 63)
    return str(uuid.UUID(bytes=bytes(raw)))


def require(ok, message):
    if not ok:
        raise ValueError(message)


def verify(folder, complete):
    receipts = {}
    seen = Counter()
    batches = {}
    targets = {}
    for path in folder.glob("cli-admin_workflows_bulk_*.json"):
        reply = json.loads(path.read_text())
        require(reply["ok"] is True, f"bulk failed: {path.name}")
        batch = reply["result"]["commandId"]
        require(f"--command-id_{batch}" in path.name, "response batch differs from CLI invocation")
        items = reply["result"]["items"]
        effects = []
        flags = []
        for item in items:
            run = item["runId"]
            if item["status"] == "rejected":
                require(item["code"] == "stale_revision", "unexpected rejection")
                effects.append("stale")
                continue
            result = item["result"]
            effect = result["effect"]
            effects.append(effect)
            require(item["status"] == "applied" and result["succeeded"] is True and result["runId"] == run,
                    "invalid applied receipt")
            require(result["commandId"] == item_id(batch, run), "wrong per-run command ID")
            replay = result.pop("replayed")
            require(type(replay) is bool, "missing replay flag")
            require(receipts.setdefault(effect, result) == result, "receipt changed on replay")
            flags.append(replay)
        group = tuple(effects)
        require(group in (("stale", "paused"), ("stale", "resumed"), ("retrying",), ("retrying", "cancelled")),
                "unexpected target order")
        runs = [i["runId"] for i in items]
        require(targets.setdefault(group, runs) == runs, "batch targets changed")
        kind = group[1] if group[0] == "stale" else "repair"
        require(batches.setdefault(kind, batch) == batch, "batch ID changed")
        seen[group, tuple(flags)] += 1

    expected = Counter()
    for action in ("paused", "resumed"):
        expected[("stale", action), (False,)] = 1
        expected[("stale", action), (True,)] = 1
    expected[("retrying",), (False,)] = 1
    expected[("retrying", "cancelled"), (True, False)] = 1
    expected[("retrying", "cancelled"), (True, True)] = 1
    require(seen == expected and len(set(batches.values())) == 3, "wrong batch or replay sequence")
    runs = targets["retrying", "cancelled"]
    require(len(set(runs)) == 2 and targets["retrying",] == runs[:1] and
            targets["stale", "paused"] == targets["stale", "resumed"] == runs, "wrong target set")

    # The same audit row can appear in several GET snapshots. Count its
    # persistent ID once and reject inconsistent copies.
    audits = {}
    for path in folder.glob("cli-admin_audit_list_*.json"):
        for row in json.loads(path.read_text())["result"]["items"]:
            if row["targetId"] in runs:
                require(audits.setdefault(row["auditId"], row) == row, "audit changed between reads")
    # Other operations (start, reveal, supply) legitimately share these runs.
    decisions = {"paused": "WorkflowPause", "resumed": "WorkflowResume", "retrying": "WorkflowRetryStep",
                 "cancelled": "WorkflowCancel"}
    operations = set(decisions.values())
    # Harness 90862f20 captured the second run's audit only before cancellation.
    if not complete:
        del decisions["cancelled"]
    require(sum(row["operation"] in operations for row in audits.values()) == len(decisions),
            "missing or extra bulk decision in the captured audit snapshots")
    for effect, operation in decisions.items():
        receipt = receipts[effect]
        matches = [r for r in audits.values() if r["commandId"] == receipt["commandId"]]
        require(len(matches) == 1, f"expected one {operation} audit")
        row = matches[0]
        require(row["targetKind"] == "workflow" and row["operation"] == operation and row["targetId"] == receipt["runId"] and
                row["actorSubject"] == "admin" and row["resultingRevision"] == receipt["revision"],
                f"{operation} audit differs from receipt")
        # This target remains at needs_attention until cancellation. No worker
        # transition can advance its revision between these decisions.
        prior = {"resumed": "paused", "cancelled": "resumed"}.get(effect)
        if complete and prior:
            require(row["expectedRevision"] == receipts[prior]["revision"], f"broken {prior} -> {effect} revision chain")
    if complete:
        for run in runs:
            paths = list(folder.glob(f"cli-admin_workflows_history_{run}_*.json"))
            require(paths, f"missing history for {run}")
            expected = [r for r in audits.values() if r["targetId"] == run and r["operation"] in operations]
            for path in paths:
                reply = json.loads(path.read_text())
                history = [h for h in reply["result"]["items"] if h["operation"] in operations]
                require(reply["ok"] is True and len(history) == len(expected), "wrong history count")
                for audit in expected:
                    entries = [h for h in history if h["commandId"] == audit["commandId"]]
                    require(len(entries) == 1, "missing or repeated history decision")
                    entry = entries[0]
                    fields = ("operation", "actorSubject", "expectedRevision", "resultingRevision")
                    require(all(entry[k] == audit[k] for k in fields) and entry["effect"] == audit["details"]["effect"]
                            and entry["resultingRevision"] > entry["expectedRevision"],
                            "history differs from audit")
                    require(entry["effect"] in receipts and receipts[entry["effect"]]["commandId"] == entry["commandId"]
                            and entry["generation"] == receipts[entry["effect"]]["generation"], "history differs from receipt")
    print(f"{folder.name}: 4 derived command IDs, 5 replays, {len(decisions)} audited decisions"
          + (", 4 history decisions" if complete else " (legacy partial evidence)"))


if __name__ == "__main__":
    if len(sys.argv) not in (2, 3) or sys.argv[2:] not in ([], ["--legacy-90862f20"]):
        sys.exit("usage: wf43-bulk.py STORE_DIR [--legacy-90862f20]")
    verify(Path(sys.argv[1]), len(sys.argv) == 2)
