"""Cross-check three same-candidate soak ledgers against a recorded prefix.

Supplementary identity check only. Run wf-soak.jq and wf-soak-workers.py
separately for the final duration, safety, pruning and worker evidence.
"""
import argparse
import hashlib
import json
import uuid
from datetime import datetime, timedelta, timezone
from pathlib import Path

MS = timedelta(milliseconds=1)
UNIX_EPOCH = datetime(1970, 1, 1, tzinfo=timezone.utc)


def verify(root, checkpoint, count):
    seen = {}
    stores = {}
    for store in ("postgres", "sqlite", "redis"):
        expected = checkpoint[store]
        if expected["epochs"] != count:
            raise ValueError(f"{store}: wrong checkpoint length")
        ledger, = (root / store).glob("result.json.workers-*/epochs.jsonl")
        with ledger.open("rb") as stream:
            lines = [stream.readline() for _ in range(count)]
        if not all(line.endswith(b"\n") for line in lines):
            raise ValueError(f"{store}: missing or incomplete epoch")
        digest = hashlib.sha256(b"".join(lines)).hexdigest()
        if digest != expected["prefixSha256"]:
            raise ValueError(f"{store}: prefix digest mismatch")
        delays = []
        prior_ms = None
        for index, line in enumerate(lines, 1):
            row = json.loads(line)
            label = f"{store} epoch {index}"
            canary = uuid.UUID(row["canary"])
            if row["epoch"] != index or canary.version != 7 or str(canary) != row["canary"]:
                raise ValueError(f"{label}: invalid epoch or UUIDv7")
            if canary in seen:
                raise ValueError(f"{label}: duplicate canary from {seen[canary]}")
            seen[canary] = label
            start = datetime.fromisoformat(row["startedUtc"].replace("Z", "+00:00"))
            if start.utcoffset() != timedelta(0):
                raise ValueError(f"{label}: expected UTC epoch start")
            # Guid.CreateVersion7 encodes Unix milliseconds. Compare at that
            # precision, without floating-point rounding at a millisecond edge.
            start_ms = (start - UNIX_EPOCH) // MS
            created_ms = canary.int >> 80
            if created_ms < start_ms or (prior_ms is not None and prior_ms > start_ms):
                raise ValueError(f"{label}: canary and epoch start out of order")
            prior_ms = created_ms
            delays.append(created_ms - start_ms)
        stores[store] = dict(prefixSha256=digest, minStartToIdMs=min(delays), maxStartToIdMs=max(delays))
    return dict(epochsPerStore=count, distinctCanaries=len(seen), stores=stores)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("root", type=Path, help="directory containing postgres/, sqlite/ and redis/")
    parser.add_argument("record", type=Path, help="candidate evidence JSON with soak<N>Minutes checkpoints")
    parser.add_argument("--epochs", type=int, required=True)
    args = parser.parse_args()
    if not 1 <= args.epochs <= 96:
        parser.error("expected 1 to 96 full-profile epochs")
    prefix = json.loads(args.record.read_bytes())[f"soak{15 * args.epochs}Minutes"]
    print(json.dumps(verify(args.root, prefix, args.epochs), indent=2))
