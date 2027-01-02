"""Optional Linux WAL recorder for wf-soak.sh. The controller owns the lifetime."""
from contextlib import closing, ExitStack
import gzip
import json
import os
from pathlib import Path
import runpy
import select
import sys
import time

sampler = runpy.run_path(str(Path(__file__).with_name("wf-sqlite-writer.py")))


def identity(process, controller, root, database=None):
    """Match the exact soak command between two parent and start-time reads."""
    def stat():
        fields = (process / "stat").read_bytes().rsplit(b")", 1)[1].split()
        return int(fields[1]), int(fields[19])

    try:
        parent, ticks = stat()
        args = (process / "cmdline").read_bytes().split(b"\0")[1:-1]
        if (parent, ticks) != stat():
            return None
    except (FileNotFoundError, ProcessLookupError):
        return None
    prefix = [os.fsencode(root / "bin/Runwick.Workloads.dll"), b"wf", b"--scenario"]
    pid = int(process.name)
    if database is None:
        if (pid != controller or args[:8] != prefix + [b"soak", b"--store", b"sqlite", b"--sqlite-dir", os.fsencode(root)]
                or args[-2:] != [b"--out", os.fsencode(root / "result.json")]):
            return None
        role = "controller"
    else:
        if (parent != controller or args[:8] != prefix + [b"worker", b"--soak-worker", b"--store", b"sqlite", b"--store-reuse"]
                or args[-2:] != [b"--sqlite-file", os.fsencode(database)]):
            return None
        role = "worker"
    return dict(role=role, pid=pid, startTicks=ticks, seenAt=time.time_ns())


def children(process):
    # Process.Start may run on any CLR thread, not just the group leader.
    for path in (process / "task").glob("*/children"):
        try:
            yield from path.read_text().split()
        except (FileNotFoundError, ProcessLookupError):
            continue


def record(root, pid, stopped):
    controller = Path("/proc") / str(pid)
    owner = identity(controller, pid, root)
    if not owner or stopped(0):
        raise ValueError("expected the live SQLite soak controller")
    folder = root / "wal-owners"
    folder.mkdir()
    with (folder / "identities.jsonl").open("x") as identities:
        print(json.dumps(owner), file=identities, flush=True)
        for _ in range(300):
            matches = list(root.glob("bench-runwick-s2-*/runwick.db"))
            if matches or stopped(100):
                break
        database, = matches
        if database.parent.is_symlink():
            raise ValueError("unexpected database directory")
        seen = set()
        scan_at = 0
        # Keep the same WAL inodes pinned when rotating the trace.
        with closing(sampler["observations"](database, None, 50, 30)) as rows, ExitStack() as opened:
            header = next(rows)
            index = rotate = 0
            while not stopped(0):
                try:
                    row = next(rows)
                except sampler["FilesChanged"]:
                    # Stage2Mode deletes the database directory before exit.
                    if stopped(5000) and not database.exists():
                        break
                    raise
                now = time.monotonic()
                if now >= rotate:
                    opened.close()
                    index += 1
                    rotate = now + 3600
                    trace = opened.enter_context(gzip.open(folder / f"trace-{index:03}.jsonl.gz", "xt", compresslevel=1))
                    print(json.dumps(header), file=trace)
                print(json.dumps(row), file=trace)
                if now >= scan_at:
                    for child in children(controller):
                        worker = identity(Path("/proc") / child, pid, root, database)
                        if worker and (worker["pid"], worker["startTicks"]) not in seen:
                            seen.add((worker["pid"], worker["startTicks"]))
                            print(json.dumps(worker), file=identities, flush=True)
                    trace.flush()
                    scan_at = now + 1
        if not seen:
            raise RuntimeError("no soak workers identified")


if __name__ == "__main__":
    controller_pid = int(sys.argv[2])
    poll = select.poll()
    poll.register(os.pidfd_open(controller_pid), select.POLLIN)
    record(Path(sys.argv[1]), controller_pid, poll.poll)
