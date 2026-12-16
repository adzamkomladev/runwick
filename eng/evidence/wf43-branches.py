"""Verify the packed fork and edit against source history and keyed shipment IDs."""
import argparse
import hashlib
import http.client
import json
import time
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


def refusals(folder, fork, edit, capture):
    # Run inside the same loopback-only namespace as the CLI. Reconstruct
    # each request from the successful CLI receipts on offline verification.
    directory = folder / "branch-refusals"
    if capture:
        directory.mkdir()

    def unique(pairs):
        result = dict(pairs)
        require(len(result) == len(pairs), "duplicate evidence key")
        return result

    commands = {fork[2], edit[2]}

    def exchange(name, route, actor="admin", status=200, body=None):
        path = directory / (name + ".json")
        saved = None if capture else json.loads(path.read_bytes(), object_pairs_hook=unique)
        if body is not None:
            command = str(uuid.uuid4()) if capture else saved["body"]["commandId"]
            require(str(uuid.UUID(command)) == command and command not in commands, "invalid or reused command")
            commands.add(command)
            body = dict(body, commandId=command)
        expected = dict(route=route, actor=actor, status=status, body=body)
        if capture:
            if body is not None and actor == "admin":
                time.sleep(2)  # Same mutation pacing as the packed CLI.
            connection = http.client.HTTPConnection("127.0.0.1", 5800, timeout=15)
            try:
                connection.request("POST" if body else "GET", "/api/runwick/v1/workflows" + route,
                                   json.dumps(body) if body else None,
                                   {"Authorization": "Bearer token-for-" + actor, "Content-Type": "application/json"})
                response = connection.getresponse()
                saved = dict(expected, status=response.status, raw=response.read().decode())
                path.write_text(json.dumps(saved) + "\n")
            finally:
                connection.close()
        require(saved == dict(expected, raw=saved["raw"]), f"{name}: wrong request or HTTP status")
        return json.loads(saved["raw"], object_pairs_hook=unique)

    def orders(stage):
        page = exchange(stage, "?name=order.fulfil")
        rows = page["items"]
        require(len(rows) == 4 and {r["runId"] for r in rows} == set(fork[:2] + edit[:2])
                and all(r["name"] == "order.fulfil" and r["state"] == "completed" and r["generation"] == 1 for r in rows)
                and not page.get("next"), f"{stage}: wrong order population")
        return {r["runId"]: r for r in rows}

    initial = orders("before")
    for kind, source in (("fork", fork[0]), ("edit", edit[0])):
        action = "fork" if kind == "fork" else "edit-and-rerun"
        require({r["result"]["revision"] for _, r in replies(folder, "workflows " + action, "")}
                == {initial[source]["revision"]}, f"{kind}: source revision differs from CLI")
        route = f"/{source}/" + ("steps/" + step_id("ship", "book") + "/fork" if kind == "fork" else "edit-and-rerun")
        request = dict(expectedRevision=initial[source]["revision"], expectedGeneration=1,
                       acknowledge=True, businessId="refused-" + kind, reason="packed refusal")
        cases = [("source", "branch-source", 403, "forbidden"),
                 ("destination", "branch-destination", 403, "forbidden"),
                 ("hidden", "elsewhere", 404, "workflow_not_found")]
        if kind == "edit":
            request["input"] = dict(orderId="b76621ce-e27b-479c-b669-f15a4e191417", amount=18,
                                    lines=[dict(sku="private-edit-71f4", quantity=1)], coolOff="00:00:01")
            cases.append(("invalid", "admin", 400, "invalid_input"))
        cases.append(("conflict", "admin", 409, "workflow_start_conflict"))
        for case, actor, status, code in cases:
            body = request.copy()
            if case == "invalid":
                body["input"] = dict(request["input"], amount={"private": "invalid-edit-71f4"})
            if case == "conflict":
                body["businessId"] = "packed-" + kind
            name = kind + "-" + case
            reply = exchange(name, route, actor, status, body)
            require(reply["code"] == code and not any(s in json.dumps(reply) for s in
                    ("private-edit-71f4", "invalid-edit-71f4", "newRunId")), f"{name}: wrong refusal or disclosure")
            require(orders(name + "-after") == initial, f"{name}: orders changed")
    print(f"{folder.name}: nine branch refusals, four unchanged orders")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("--legacy-no-audit", action="store_true", help="older captures without source audit reads")
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--capture-refusals", action="store_true", help="issue negative API cases inside the packed namespace")
    mode.add_argument("--check-refusals", action="store_true", help="verify saved negative API cases offline")
    args = parser.parse_args()
    fork, edit = [verify(args.folder, flag, not args.legacy_no_audit) for flag in (True, False)]
    original, = [line[4:] for line in (args.folder / "host.txt").read_text().splitlines() if line.startswith("RUN ")]
    require(edit[0] == original and len(set(fork + edit)) == 6, "original order mismatch or reused identity")
    if args.capture_refusals or args.check_refusals:
        refusals(args.folder, fork, edit, args.capture_refusals)
    print(f"{args.folder.name}: fork/book and edit/map reconciled; audits checked={not args.legacy_no_audit}")
