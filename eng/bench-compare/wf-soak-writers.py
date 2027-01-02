"""Summarize wf-sqlite-writer.py traces for one SQLite recovery drill.

Pass files in chronological order, for example
  python3 -B wf-soak-writers.py --identities wal-owners/identities.jsonl wal-owners/trace-*.jsonl.gz

The duration spans observations of the same process. It cannot establish
continuous lock ownership, identify SQL or verify that the workload passed.
Missing start ticks, an unlocked sample or a long gap ends the sequence.
No host, process ID, device or database path is included in the summary.
"""
import argparse
from collections import Counter
import gzip
import json
from pathlib import Path


def rows(path, partial=False):
    """Only tolerate a torn last record or unfinished gzip stream on request."""
    opener = gzip.open if path.suffix == ".gz" else open
    with opener(path, "rb") as stream:
        try:
            for number, line in enumerate(stream, 1):
                if not line.endswith(b"\n"):
                    if partial:
                        break
                    raise ValueError(f"unfinished record on line {number}")
                row = json.loads(line)
                if not isinstance(row, dict):
                    raise ValueError(f"expected an object on line {number}")
                yield row
        except EOFError:
            if not partial:
                raise


def number(value):
    if type(value) is not int or value < 0:
        raise ValueError("expected a nonnegative integer")
    return value


def identity(pid, ticks):
    if not number(pid):
        raise ValueError("expected a positive PID")
    return pid, number(ticks)


def roles(path, partial):
    result = {}
    if path:
        for record in rows(path, partial):
            key = identity(record["pid"], record["startTicks"])
            role = record["role"]
            if role not in ("controller", "worker") or result.setdefault(key, role) != role:
                raise ValueError("invalid or conflicting process role")
    return result


def summarize(paths, identities=None, max_gap_ms=200, allow_partial=False):
    if not number(max_gap_ms):
        raise ValueError("expected a positive gap limit")
    known = roles(identities, allow_partial)
    counts = Counter()
    source = previous = owner = longest = None
    max_gap = gaps = 0
    widest = None
    for index, path in enumerate(paths):
        partial = allow_partial and index == len(paths) - 1
        trace = rows(path, partial)
        header = next(trace, None)
        if header is None:
            if partial:
                break
            raise ValueError("missing trace header")
        current = header["boot"], header["database"], header["files"]
        if not all(current) or (source is not None and current != source):
            raise ValueError("missing or different boot, database or WAL file identities")
        source = current
        samples = 0
        for row in trace:
            start, now, utc = (number(row[k]) for k in ("startNs", "observedNs", "utcNs"))
            if start > now or (previous is not None and (start < previous or now <= previous)):
                raise ValueError("invalid monotonic sample order")
            if previous is None:
                first_utc = utc
            else:
                gap = now - previous
                if gap > max_gap:
                    max_gap = gap
                    widest = dict(fromUtcNs=last_utc, toUtcNs=utc)
                if gap > max_gap_ms * 1_000_000:
                    gaps += 1
                    owner = None
            previous, last_utc = now, utc
            samples += 1
            pid, ticks = row["writerPid"], row["startTicks"]
            if pid is None or ticks is None:
                if ticks is not None or (pid is not None and not number(pid)):
                    raise ValueError("invalid writer identity")
                counts["unlocked" if pid is None else "missingStartTicks"] += 1
                owner = None
                continue
            key = identity(pid, ticks)
            role = known.get(key, "unmatched")
            counts[role] += 1
            if key != owner:
                owner, since, since_utc, consecutive = key, now, utc, 0
            consecutive += 1
            span = (now - since) / 1_000_000
            if longest is None or span > longest["spanMs"]:
                longest = dict(role=role, samples=consecutive, spanMs=span,
                               fromUtcNs=since_utc, toUtcNs=utc)
        if not samples and not partial:
            raise ValueError("trace has no observations")
    if previous is None:
        raise ValueError("no observations")
    return dict(partial=allow_partial, samples=sum(counts.values()), counts=counts,
                firstUtcNs=first_utc, lastUtcNs=last_utc, gapLimitMs=max_gap_ms,
                gapsOverLimit=gaps, maxGapMs=max_gap / 1_000_000,
                widestGap=widest, longestSampledOwner=longest)


if __name__ == "__main__":
    cli = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    cli.add_argument("paths", type=Path, nargs="+", help="trace files (.jsonl or .jsonl.gz)")
    cli.add_argument("--identities", type=Path, help="identities.jsonl from this drill")
    cli.add_argument("--max-gap-ms", type=int, default=200, help="split when observations are further apart (default 200)")
    cli.add_argument("--allow-partial", action="store_true",
                     help="allow an unfinished last trace or identity record and mark the report partial")
    try:
        print(json.dumps(summarize(**vars(cli.parse_args())), indent=2))
    except (OSError, EOFError, KeyError, ValueError) as error:
        cli.error(str(error))
