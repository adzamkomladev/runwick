"""Reconcile WF43 partial-group API and dashboard refusals with CLI delivery and completion."""
import json
import argparse
import uuid
from pathlib import Path


def require(ok, message):
    if not ok:
        raise ValueError(message)


def unique_fields(pairs):
    result = dict(pairs)
    require(len(result) == len(pairs), "duplicate JSON field")
    return result


def load(path):
    return json.loads(path.read_bytes(), object_pairs_hook=unique_fields)


def snapshot(detail, *, dashboard=False):
    run = detail["run"]
    require(run["name"] == "consumer.release" and run["state"] == "waiting"
            and run["generation"] == 1 and run["paused"] is False, "wrong release state")
    waits = detail["openWaits"]
    if dashboard:
        # Inertia includes null WorkflowOpenWait properties that the API omits.
        # Keep unknown fields and every non-null value in the comparison.
        optional = {"eventName", "dueAt", "members", "received", "dependsOn"}
        waits = [{k: v for k, v in wait.items() if v is not None or k not in optional} for wait in waits]
    return run["runId"], run["revision"], sorted(waits, key=lambda w: w["waitId"])


def verify_stop(folder, stock_run):
    """Match the second release to both peers' receipts and the operator log."""
    def ticket(name):
        return load(folder / f"ticket-{name}.json")

    pause, armed = ticket("pause"), ticket("armed")
    run = armed["runId"]
    require(str(uuid.UUID(run)) == run and run != stock_run, "missing independent stop run")
    require(ticket("refused")["code"] == "forbidden" and pause["stopBefore"] == "ticket"
            and pause["expectedGeneration"] == 1 and armed["commandId"] == pause["commandId"]
            and armed["revision"] > pause["expectedRevision"] and armed["state"] == "waiting"
            and ticket("replay") == dict(armed, replayed=True), "wrong stop receipt")
    recovered, held = ticket("recovered"), ticket("held")
    for detail, state, paused in [(recovered, "waiting", False), (held, "ready", True)]:
        head = detail["run"]
        require(head["runId"] == run and head["generation"] == 1 and head["name"] == "consumer.release"
                and head["state"] == state and head["paused"] is paused and detail["stopBefore"] == "ticket"
                and detail["stopTargetStarted"] is False and detail["steps"] == 0, "ticket passed the stop")
    require(recovered["run"]["revision"] == armed["revision"] < held["run"]["revision"], "wrong stop revision")

    def replies(action):
        for path in folder.glob(f"cli-admin_workflows_{action}_{run}_*.json"):
            reply = load(path)
            require(reply["ok"] is True and reply["command"] == f"workflows {action}", path.name)
            yield reply["result"]

    resume, replay = sorted(replies("resume"), key=lambda r: r["replayed"])
    require(replay == dict(resume, replayed=True) and resume["commandId"] != armed["commandId"], "wrong resume replay")
    history, audit = ticket("history"), ticket("audit")
    operations = [("WorkflowPause", "stop_requested", pause["expectedRevision"], armed),
                  ("WorkflowResume", "resumed", held["run"]["revision"], resume)]
    for (operation, effect, expected, receipt), row, entry in zip(operations, history, audit, strict=True):
        command = receipt["commandId"]
        require(str(uuid.UUID(command)) == command and receipt["succeeded"] is True and receipt["replayed"] is False
                and receipt["generation"] == row["generation"] == 1 and receipt["runId"] == entry["targetId"] == run
                and receipt["effect"] == row["effect"] == entry["details"]["effect"] == effect
                and expected == row["expectedRevision"] < row["resultingRevision"] == receipt["revision"]
                and row["operation"] == entry["operation"] == operation and row["commandId"] == entry["commandId"] == command
                and row["actorSubject"] == entry["actorSubject"] == "admin", f"{operation} disagrees with audit or history")
    step, = ticket("steps")
    saved, = replies("steps")
    require(saved["items"] == [step] and step["name"] == "ticket" and step["inherited"] is False
            and step["state"] == "succeeded" and step["attempts"] == 1, "wrong ticket attempt")
    require(any(d["run"]["runId"] == run and d["run"]["state"] == "completed" and d["run"]["revision"] > resume["revision"]
                and d["steps"] == 1 and not d.get("stopBefore") for d in replies("get")), "missing stopped run completion")
    print(f"{folder.name}: {run} stop survived restart, pause and resume replayed, one ticket succeeded")


def verify(folder, *, restart=False, named_stop=False):
    initial = snapshot(load(folder / "stock-before.json"))
    run, revision, waits = initial
    require(str(uuid.UUID(run)) == run and type(revision) is int and revision > 0, "invalid run identity")
    group, stock = sorted(waits, key=lambda w: w["kind"])
    require(group["kind"] == "all" and group["received"] == 1 and group["members"] == 2
            and stock["kind"] == "member" and stock["eventName"] == "stock"
            and stock["waitId"] and stock["waitId"] != group["waitId"], "expected only stock outstanding")
    if restart or named_stop:
        require((folder / "group-cut.exit").read_text().splitlines() == ["137"], "missing killed peer")
        markers = [line for line in (folder / "host.txt").read_text().splitlines() if line.startswith("RESUMED GROUP ")]
        require(markers == [f"RESUMED GROUP {run}"], "wrong replacement run")
        for stage in ("cut", "resumed"):
            require(snapshot(load(folder / f"group-{stage}.json")) == initial, f"{stage}: partial group changed")
        body, status = (folder / "group-duplicate.txt").read_text().rstrip("\n").rsplit("\n", 1)
        require(status == "200" and json.loads(body, object_pairs_hook=unique_fields) == {"disposition": "Duplicate"},
                "approval was not deduplicated after restart")
        if named_stop:
            verify_stop(folder, run)
    lookup, = load(folder / "stock-lookup.json")["items"]
    require(lookup["runId"] == run and lookup["name"] == "consumer.release"
            and lookup["revision"] == revision and lookup["state"] == "waiting", "wrong business binding")
    refusals = [
        ("reader", "reader", 403, "forbidden"),
        ("hidden", "elsewhere", 404, "workflow_not_found"),
        ("stale", "admin", 409, "stale_wait"),
        ("invalid", "admin", 400, "workflow_signal_type_mismatch"),
    ]
    cases = [(route, *refusal) for route in ("run", "business") for refusal in refusals]
    require((folder / "stock-status.txt").read_text().splitlines() ==
            [f"{route} {case} {actor} {status}" for route, case, actor, status, _ in cases], "wrong refusal sequence")
    for route, case, _, _, code in cases:
        prefix = f"stock-{route}-{case}"
        request = load(folder / f"{prefix}.request.json")
        address = dict(name="consumer.release", businessId="packed-stock") if route == "business" else {}
        payload = {"private": "invalid-stock-71f4"} if case == "invalid" else 7
        require(request == dict(eventName="stock", messageId="inventory", waitId=stock["waitId"],
                                expectedRevision=revision - int(case == "stale"), payload=payload, **address),
                f"{prefix}: wrong signal binding")
        response = load(folder / f"{prefix}.response.json")
        require(response["code"] == code and all(marker not in json.dumps(response)
                for marker in ("invalid-stock-71f4", "packed-note-71f4")), f"{prefix}: wrong error or disclosure")
        require(snapshot(load(folder / f"{prefix}.after.json")) == initial, f"{prefix}: wait changed")

    # Dashboard denials are HTTP errors, while a stale or malformed
    # signal renders the same run with an Inertia outcome.
    statuses = (folder / "stock-dashboard-status.txt").read_text().splitlines()
    command = statuses[0].split()[-1]
    require(str(uuid.UUID(command)) == command and uuid.UUID(command).int != 0, "invalid dashboard command")
    require(statuses == [f"{case} {actor} {200 if actor == 'admin' else status} {command}"
                         for case, actor, status, _ in refusals], "wrong dashboard sequence")
    for case, actor, _, code in refusals:
        prefix = f"stock-dashboard-{case}"
        expected = load(folder / f"stock-run-{case}.request.json")
        del expected["messageId"]
        require(load(folder / f"{prefix}.request.json") == expected, f"{prefix}: wrong wait binding")
        response = load(folder / f"{prefix}.response.json")
        require(all(marker not in json.dumps(response) for marker in ("invalid-stock-71f4", "packed-note-71f4")),
                f"{prefix}: disclosure")
        if actor == "admin":
            props = response["props"]
            require(response["component"] == "WorkflowRun" and props["outcome"]["commandId"] == command
                    and props["outcome"]["code"] == code and snapshot(props["run"], dashboard=True) == initial,
                    f"{prefix}: wrong outcome or run")
        else:
            require(response["code"] == code and "props" not in response, f"{prefix}: wrong denial")
        require(snapshot(load(folder / f"{prefix}.after.json")) == initial, f"{prefix}: wait changed")

    def replies(action):
        target = f"--run_{run}_--event_stock" if action == "signal" else run
        for path in folder.glob(f"cli-admin_workflows_{action}_{target}_*.json"):
            reply = load(path)
            require(reply["ok"] is True and reply["command"] == f"workflows {action}", path.name)
            result = reply["result"]
            if action in ("signal", "wake"):
                require(result["runId"] == run and result["commandId"] == reply["commandId"]
                        and str(uuid.UUID(result["commandId"])) == result["commandId"], path.name)
            yield result

    signal, = replies("signal")
    require(signal["messageId"] == "inventory" and signal["disposition"] == "accepted", "ID not reusable")
    first, replay = sorted(replies("wake"), key=lambda r: r["replayed"])
    require(first["replayed"] is False and replay["replayed"] is True and replay == dict(first, replayed=True)
            and first["succeeded"] is True and first["effect"] == "woken"
            and first["commandId"] != signal["commandId"], "wrong wake replay")
    history, = replies("history")
    row, = history["items"]
    require(row["operation"] == "WorkflowWake" and row["actorSubject"] == "admin"
            and row["commandId"] == first["commandId"] and row["resultingRevision"] == first["revision"]
            and revision < row["expectedRevision"] < first["revision"], "wrong wake history")
    details = list(replies("get"))
    require(all(d["run"]["runId"] == run for d in details), "wrong CLI run")
    require(any(snapshot(d) == initial for d in details if d["run"]["state"] == "waiting"),
            "CLI lacks matching partial group")
    require(any(d["run"]["revision"] == row["expectedRevision"] and d["run"]["state"] == "waiting"
                and [w["kind"] for w in d["openWaits"]] == ["sleep"] for d in details), "missing hold")
    require(any(d["run"]["revision"] > first["revision"] and d["run"]["state"] == "completed"
                and d["openWaits"] == [] for d in details), "missing completion")
    steps, = replies("steps")
    ticket, = steps["items"]
    require(ticket["name"] == "ticket" and ticket["attempts"] == 1 and ticket["state"] == "succeeded",
            "ticket did not succeed once")
    if "dependsOn" in group:
        require(group["dependsOn"] == [ticket["stepId"]], "group must follow the saved ticket")
    print(f"{folder.name}: {run} twelve refusals, inventory accepted, wake replayed, release completed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("--restart", action="store_true", help="require the partial-group restart witnesses")
    parser.add_argument("--named-stop", action="store_true", help="also check the second release across the restart")
    args = parser.parse_args()
    verify(args.folder, restart=args.restart, named_stop=args.named_stop)
