"""One independent durable file write per second on the same local volume as a Runwick workload."""
import argparse
from datetime import datetime, timezone
import fcntl
import json
import os
from pathlib import Path
import tempfile
import time


def utc():
    return datetime.now(timezone.utc).isoformat(timespec="microseconds")


def counters(device):
    # Linux block stat fields 12, 14 and 15. Discard sectors are always 512 bytes.
    values = [int(value) for value in (device / "stat").read_text().split()]
    pressure = Path("/proc/pressure/io").read_text().splitlines()[0]
    return values[11], values[13], values[14], int(pressure.split("total=")[1])


def sample(directory, seconds):
    dev = directory.stat().st_dev
    ident = f"{os.major(dev)}:{os.minor(dev)}"
    partition = Path("/sys/dev/block", ident).resolve(strict=True)
    device = partition.parent if (partition / "partition").exists() else partition
    initial = counters(device)
    print(json.dumps(dict(start=utc(), blockBytes=4096, durationSeconds=seconds,
                          majorMinor=ident, wholeDisk=device.name,
                          columns=["second", "utc", "writeMs", "fsyncMs", "discardCount",
                                   "discardSectors", "discardMs", "hostIoPressureSomeUs"])), flush=True)
    with tempfile.TemporaryFile(dir=directory) as handle:
        start = time.monotonic_ns()
        for i in range(seconds):
            delay = start + i * 1_000_000_000 - time.monotonic_ns()
            if delay < -1_000_000_000:
                continue  # a blocked sync must never produce a burst of catch-up writes
            if delay > 0:
                time.sleep(delay / 1e9)
            block = i.to_bytes(4, "little") * 1024
            stamp = utc()
            before = time.monotonic_ns()
            actual = os.write(handle.fileno(), block)
            written = time.monotonic_ns()
            if actual != len(block):
                raise OSError("short write")
            os.fsync(handle.fileno())
            synced = time.monotonic_ns()
            deltas = [v - base for v, base in zip(counters(device), initial, strict=True)]
            print(json.dumps([i, stamp, (written-before)/1e6, (synced-written)/1e6, *deltas]), flush=True)
    print(json.dumps(dict(end=utc())), flush=True)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("directory", type=Path)
    cli.add_argument("--seconds", type=int, default=540)
    args = cli.parse_args()
    if args.seconds <= 0 or not args.directory.is_dir():
        cli.error("use an existing local directory and positive duration")
    with open("/tmp/runwick-bench.lock", "a") as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        sample(args.directory, args.seconds)
