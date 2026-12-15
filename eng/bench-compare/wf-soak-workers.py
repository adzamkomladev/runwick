"""Reconcile ChildProcess stdout with the epoch ledger after wf-soak.jq."""

import json
import sys
from pathlib import Path


def verify(ledger):
    rows = [json.loads(line) for line in ledger.read_text().splitlines()]
    if not rows:
        sys.exit("empty soak ledger")
    expected = {}
    for i, row in enumerate(rows, 1):
        if row["epoch"] != i:
            sys.exit(f"out-of-order soak epoch at line {i}")
        expected[f"before-{i}.log"] = [
            "ready", "disconnected", f"prefix {row['prefixBodies']} spans 0",
        ]
        expected[f"after-{i}.log"] = [
            "ready", "canaryParts 0", f"checkpoints {row['checkpointSpans']}",
            f"ordinary {row['ordinaryBodies']}", f"bodies {row['workflowBodies']} reexecuted 0",
        ]

    actual = {p.name for p in ledger.parent.glob("*.log")}
    if actual != expected.keys():
        sys.exit(f"missing or unexpected worker logs: {sorted(actual ^ expected.keys())}")

    warnings = 0
    for name, markers in expected.items():
        # ChildProcess prefixes stdout with two spaces and stderr with "! ".
        # Keep warning records visible, but never accept stderr as a witness.
        lines = (ledger.parent / name).read_text().splitlines()
        observed = []
        for line in lines:
            if line.startswith("  warn: "):
                warnings += 1
                print(f"{name}: {line[2:]}", file=sys.stderr)
            else:
                observed.append(line)
        if observed != ["  " + marker for marker in markers]:
            sys.exit(f"{name}: worker output disagrees with epoch ledger")
    print(f"Verified {len(expected)} worker logs across {len(rows)} epochs; {warnings} warnings")


if __name__ == "__main__":
    verify(Path(sys.argv[1]))
