"""Verify the packed fork and edit against source history and keyed shipment IDs."""
import argparse
import hashlib
import json
import uuid
from pathlib import Path


def require(ok, message):
    if not ok:
        raise ValueError(message)


def step_id(name, key=None):
    # Spec 24 §2.4: canonical identity for the first occurrence of an inline step.
    def scalar(text, tag=b"\x03"):
        data = text.encode("ascii")
        return tag + len(data).to_bytes(4, "big") + data

    identity = (b"\x06\x00\x00\x00\x04" + scalar("key") + (scalar(key) if key else b"\x00")
                + scalar("kind") + scalar("step") + scalar("name") + scalar(name)
                + scalar("occurrence") + scalar("0", b"\x04"))
    return hashlib.sha256(b"runwick.workflow-identity.v1\0" + identity).hexdigest()


def replies(folder, command, suffix):
    prefix = "cli-admin_" + command.replace(" ", "_") + "_"
    for path in folder.glob(prefix + suffix + "*.json"):
        reply = json.loads(path.read_bytes())
        require(reply["ok"] is True and reply["command"] == command, f"invalid reply: {path.name}")
        yield path.name, reply


def verify(folder, fork, audit):
    kind, action, operation, effect = (("fork", "fork", "WorkflowFork", "forked") if fork else
                                      ("edit", "edit-and-rerun", "WorkflowEditAndRerun", "edited"))
    receipts = []
    for name, reply in replies(folder, "workflows " + action, ""):
        result = reply["result"]
        require(name.startswith(f"cli-admin_workflows_{action}_{result['runId']}_")
                and reply["commandId"] == result["commandId"], "command or source mismatch")
        receipts.append(result)
    first, replay = sorted(receipts, key=lambda x: x["replayed"])
    require(first["replayed"] is False and replay["replayed"] is True and replay == dict(first, replayed=True)
            and first["succeeded"] is True and first["effect"] == effect
            and first["state"] == "completed" and first["generation"] == 1, "wrong branch receipt pair")
    source, branch, command = first["runId"], first["newRunId"], first["commandId"]
    require(all(str(uuid.UUID(x)) == x for x in (source, branch, command)), "invalid branch IDs")
    revision = first["revision"]

    def snapshots(action, run):
        return [r["result"] for _, r in replies(folder, "workflows " + action, run + "_")]

    def matching(rows):
        return [row for row in rows if row["commandId"] == command or row["operation"] == operation]

    history, = matching(row for page in snapshots("history", source) for row in page["items"])
    expected = dict(commandId=command, operation=operation, actorSubject="admin",
                    expectedRevision=revision - 1, resultingRevision=revision)
    require(dict(expected, generation=1, effect=effect, newRunId=branch).items() <= history.items(),
            "branch history disagrees with receipt")
    if audit:
        page, = [r["result"] for _, r in replies(folder, "audit list", f"--target-kind_workflow_--target-id_{source}_")]
        row, = matching(page["items"])
        require(dict(expected, targetKind="workflow", targetId=source).items() <= row.items()
                and dict(effect=effect, generation=1, newRunId=branch).items() <= row["details"].items(),
                "branch audit disagrees with history")

    completed = [x for x in snapshots("get", source) if x["run"]["state"] == "completed"]
    require({x["run"]["revision"] for x in completed} == {revision - 1, revision}
            and all(x["run"]["runId"] == source and x["run"]["generation"] == 1
                    and x["steps"] == (2 if fork else 3) and x["hasResult"] is True for x in completed),
            "source completion changed or missing")
    states = set()
    for detail in snapshots("get", branch):
        run, lineage = detail["run"], detail["lineage"]
        require(run["runId"] == branch and run["generation"] == 1 and run["name"] == "order.fulfil"
                and detail["businessId"] == "packed-" + kind and lineage["sourceRunId"] == source
                and lineage["sourceKind"] == kind
                and lineage.get("sourceStepId") == (step_id("ship", "book") if fork else None),
                "wrong branch lineage")
        if run["state"] == "waiting" and detail["steps"] == 1:
            wait, = detail["openWaits"]
            require(wait["kind"] == "event" and wait["eventName"] == "approval", "missing fresh approval")
            states.add("approval")
        if run["state"] == "completed" and detail["steps"] == 2 and detail["hasResult"] is True:
            states.add("completed")
    require(states == {"approval", "completed"}, "incomplete branch lifecycle")

    before, after = sorted((p["items"] for p in snapshots("steps", branch)), key=len)
    charge, = before
    saved, ship = after
    # WorkflowStepSummary exposes Keyed, never the underlying business key.
    for ordinal, step in enumerate(after):
        require(step["kind"] == "step" and step["ordinal"] == ordinal and step["occurrence"] == 0
                and step["keyed"] is (ordinal == 1) and not {"key", "sku"}.intersection(map(str.lower, step)),
                "wrong step identity metadata or exposed business key")
    require(saved == charge and charge["stepId"] == step_id("charge") and charge["name"] == "charge"
            and charge["inherited"] is fork and charge["dependsOn"] == [], "wrong charge inheritance")
    require(ship["stepId"] == step_id("ship", "book" if fork else "map") and ship["name"] == "ship"
            and ship["inherited"] is False and ship["dependsOn"] == [charge["stepId"]], "wrong shipment")
    require(all(x["generation"] == 1 and x["attempts"] == 1 and x["state"] == "succeeded"
                and x["hasResult"] is True for x in after), "invalid branch checkpoints")
    return source, branch, command


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("--legacy-no-audit", action="store_true", help="older captures without source audit reads")
    args = parser.parse_args()
    fork, edit = [verify(args.folder, flag, not args.legacy_no_audit) for flag in (True, False)]
    original, = [line[4:] for line in (args.folder / "host.txt").read_text().splitlines() if line.startswith("RUN ")]
    require(edit[0] == original and len(set(fork + edit)) == 6, "original order mismatch or reused identity")
    print(f"{args.folder.name}: fork/book and edit/map reconciled; audits checked={not args.legacy_no_audit}")
