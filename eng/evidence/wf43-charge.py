"""Reconcile both payment ledgers with the original packed order's durable step."""
import argparse
import hashlib
import json
import re
import uuid
from pathlib import Path


def require(condition, message):
    if not condition:
        raise ValueError(message)


def payment_digest(run, step):
    # Spec 02 §7 and 24 §13.5. The fixture records SHA-256 of the hex key,
    # not the key itself. Only the original order, generation 1, is in scope.
    def scalar(value, tag=b"\x03"):
        data = value.encode("ascii")
        return tag + len(data).to_bytes(4, "big") + data

    encoded = (b"\x06\x00\x00\x00\x04" + scalar("application") + scalar("consumer")
               + scalar("generation") + scalar("1", tag=b"\x04")
               + scalar("run") + scalar(run) + scalar("step") + scalar(step))
    key = hashlib.sha256(b"runwick.workflow-effect.v1\0" + encoded).hexdigest()
    return hashlib.sha256(key.encode("ascii")).hexdigest()


def verify(folder, profile):
    def marker(file, prefix):
        values = [line[len(prefix):] for line in (folder / file).read_text().splitlines() if line.startswith(prefix)]
        require(len(values) == 1, f"expected one {prefix} marker in {file}")
        return values[0]

    order = marker("host-env.txt", "RW_ORDER_ID=")
    run = marker("first-host.txt", "BOUND ")
    require(str(uuid.UUID(order)) == order and str(uuid.UUID(run)) == run, "invalid order or run UUID")
    require(marker("host.txt", "BOUND ") == marker("host.txt", "RUN ") == run, "peer run mismatch")
    cut = "checkpoint" if profile == "checkpoint" else "before"
    require(marker("first-host.txt", "CUT ") == f"charge {cut}", "wrong cut")

    # Match the run UUID in the CLI invocation, excluding forks and edited orders.
    steps = set()
    sizes = set()
    for path in folder.glob(f"cli-admin_workflows_steps_{run}_-*.json"):
        reply = json.loads(path.read_bytes())
        items = reply["result"]["items"]
        sizes.add(len(items))
        charge, = [item for item in items if item["name"] == "charge"]
        require(reply["ok"] is True and charge["state"] == "succeeded" and charge["inherited"] is False
                and charge["generation"] == 1 and charge["attempts"] == 1, "wrong charge checkpoint")
        steps.add(charge["stepId"])
    require(sizes == {1, 3} and len(steps) == 1, "missing or inconsistent charge snapshots")
    step = steps.pop()
    require(re.fullmatch("[0-9a-f]{64}", step), "invalid step ID")
    digest = payment_digest(run, step)
    call = f"{order} {digest}\n".encode("ascii")

    def ledger(name, calls):
        path = folder / name
        require((path / "calls").read_bytes() == call * calls, f"wrong invocation or key in {name}")
        effects = {f.name for f in path.iterdir() if f.name != "calls"}
        if profile == "nonidempotent":
            require(len(effects) == calls and all(re.fullmatch("[0-9a-f]{32}", e) for e in effects),
                    f"expected a distinct effect per call in {name}")
        else:
            require(effects == {digest}, f"wrong effect key in {name}")
        require(all((path / e).read_bytes() == order.encode("ascii") for e in effects), "wrong external order")
        return effects

    first = ledger("charge-cut", 1)
    calls = 1 if profile == "checkpoint" else 2
    final = ledger("charge-completed", calls)
    require(first <= final, "original external effect disappeared during recovery")
    print(f"{folder.name}: {profile}, derived key matched, calls={calls}, effects={len(final)}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("folder", type=Path)
    parser.add_argument("profile", choices=["checkpoint", "before", "nonidempotent"])
    args = parser.parse_args()
    verify(args.folder, args.profile)
