"""Reconcile the isolated, settled order against its expected durable history."""
import json
import sqlite3
import subprocess
import sys
import uuid


store, holder, db, run, *options = sys.argv[1:]
if options not in ([], ["--held"]):
    sys.exit("expected optional --held")
identity = uuid.UUID(run)


def docker(*args):
    return subprocess.check_output(["docker", "exec", holder, *args], text=True)


def sql(table, fields):
    if store == "postgres":
        query = f"SELECT {fields} FROM runwick.wf_{table} WHERE run_id='{identity}'"
        rows = docker("psql", "-XAt", "-U", "postgres", "-v", "ON_ERROR_STOP=1", "-c", query)
        return [line.split("|") for line in rows.splitlines()]
    query = f"SELECT {fields} FROM runwick_wf_{table} WHERE run_id=?"
    return [[str(v) if v is not None else "" for v in row] for row in conn.execute(query, (identity.bytes,))]


def records(part):
    key = f"rw:{{636f6e73756d6572}}:wf:{identity.hex}:{part}"
    return json.loads(docker("redis-cli", "--json", "-e", "HGETALL", key))


def expect(label, actual, expected):
    if actual != expected:
        sys.exit(f"{label}: expected {expected}, observed {actual}")


if store == "redis":
    steps = [[s["StepId"], s["Name"], s.get("Key", ""), ",".join(s["DependsOn"])]
             for s in map(json.loads, records("s").values())]
    waits = [[w["WaitId"], w["Kind"], w["State"], w.get("MessageId", ""), ",".join(w["DependsOn"])]
             for w in map(json.loads, records("w").values())]
    attempts = [[*key.rsplit("|", 1), json.loads(value)["Outcome"]] for key, value in records("t").items()]
    activations = [[str(a["Seq"]), a["Reason"], a.get("WaitId", "")]
                   for a in map(json.loads, records("v").values())]
    expect("pending inbox", len(records("i")), 0)
    consumed = records("c")
    messages = [[m["MessageId"], m["EventName"], m["ConsumedBy"]]
                for k, v in consumed.items() if not k.startswith("m:") for m in [json.loads(v)]]
    expect("deduplication index", list(k for k in consumed if k.startswith("m:")), ["m:approve-" + run])
else:
    if store == "sqlite":
        conn = sqlite3.connect(f"file:{db}?mode=ro", uri=True)
    steps = sql("steps", "step_id,name,key,depends_on")
    waits = sql("waits", "wait_id,kind,state,message_id,depends_on")
    attempts = sql("step_attempts", "step_id,attempt,outcome")
    activations = sql("activations", "seq,reason,wait_id")
    messages = sql("inbox", "message_id,event_name,consumed_by_wait")

# Resolve physical record IDs to model labels without assuming sibling order.
names = {sid: key or name for sid, name, key, _ in steps}
names.update({wid: kind for wid, kind, *_ in waits})
approval = "approve-" + run
if options:
    # A timeout can also leave the paused run ready with no open waits.
    # Require the actual message-to-wait association before resuming.
    expect("held steps", [name for _, name, _, _ in steps], ["charge"])
    expect("held waits", [(kind, state, message) for _, kind, state, message, _ in waits],
           [("event", "resolved", approval)])
    expect("held approval", messages, [[approval, "approval", waits[0][0]]])
    expect("held activations", [reason for _, reason, _ in activations], ["start"])
    print("held approval consumed by the resolved event before resume")
    sys.exit(0)
expect("identities", sorted(names.values()), ["book", "charge", "event", "job", "pen", "sleep"])


def dependencies(ids):
    return sorted(names[k] for k in ids.split(",")) if ids else []


model = {
    "steps": sorted([names[sid], name, dependencies(deps)] for sid, name, _, deps in steps),
    "waits": sorted([kind, state, message, dependencies(deps)] for _, kind, state, message, deps in waits),
    "messages": [[message, event, names[wid]] for message, event, wid in messages],
    "attempts": sorted([names[sid], int(n), outcome] for sid, n, outcome in attempts),
    "activations": [[reason, names[wid] if wid else None] for _, reason, wid in sorted(activations, key=lambda a: int(a[0]))],
}
expect("order", model, {
    "steps": [["book", "ship", ["event"]], ["charge", "charge", []], ["pen", "ship", ["event"]]],
    "waits": [["event", "resolved", approval, ["charge"]], ["job", "resolved", "", ["sleep"]],
              ["sleep", "resolved", "", ["book", "pen"]]],
    "messages": [[approval, "approval", "event"]],
    "attempts": [["book", 1, "succeeded"], ["charge", 1, "succeeded"],
                 ["pen", 1, "exception"], ["pen", 2, "succeeded"]],
    "activations": [["start", None], ["wake", None], ["timer", "sleep"], ["wake", None]],
})
print(json.dumps(model))
