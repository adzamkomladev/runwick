"""Sample the default Unix SQLite WAL writer lock from a separate Linux process.

Run against one live diagnostic database. F_GETLK queries a conflict without
taking a lock. A sample identifies a process, not its thread or SQL statement;
matching adjacent samples do not prove uninterrupted ownership.
"""
import argparse
from contextlib import contextmanager, ExitStack
import ctypes
import fcntl
import json
import os
import platform
import stat
import time
from pathlib import Path


class Flock(ctypes.Structure):
    # Linux x86-64 struct flock; SQLite's Unix SHM lock base is 120, WRITE is 0.
    _fields_ = [('kind', ctypes.c_short), ('whence', ctypes.c_short),
                ('start', ctypes.c_long), ('length', ctypes.c_long), ('pid', ctypes.c_int)]


def owner(fd):
    query = Flock(fcntl.F_RDLCK, os.SEEK_SET, 120, 1, 0)
    reply = Flock.from_buffer_copy(fcntl.fcntl(fd, fcntl.F_GETLK, bytes(query)))
    if reply.kind == fcntl.F_UNLCK:
        return None
    if reply.kind != fcntl.F_WRLCK or reply.pid <= 0:
        raise RuntimeError('unidentified writer lock')
    return reply.pid


def still_live(paths, files):
    try:
        current = [p.lstat() for p in paths]
    except FileNotFoundError:
        return False
    return current[-1].st_size >= 32768 and all(map(os.path.samestat, files, current))


@contextmanager
def ready_files(paths, wait_seconds):
    # Provider initialization can create a temporary WAL and close the last
    # connection before the real writer starts. Wait only before observation.
    deadline = time.monotonic() + wait_seconds
    while True:
        with ExitStack() as opened:
            # Keep each inode pinned across checks and sampling. Linux can
            # recycle its number immediately after unlink if we only lstat.
            files = []
            for path in paths:
                try:
                    pin = os.open(path, os.O_PATH | os.O_NOFOLLOW)
                except FileNotFoundError:
                    break
                opened.callback(os.close, pin)
                info = os.fstat(pin)
                if not stat.S_ISREG(info.st_mode):
                    raise ValueError('expected regular SQLite WAL files')
                files.append(info)
            if wait_seconds:
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                time.sleep(min(.25, remaining))
            if len(files) == len(paths) and files[-1].st_size >= 32768 and still_live(paths, files):
                fd = os.open(paths[-1], os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK)
                opened.callback(os.close, fd)
                if not os.path.samestat(os.fstat(fd), files[-1]):
                    raise RuntimeError('shared memory replaced before observation')
                yield files, fd
                return
            if not wait_seconds:
                break
    raise ValueError('expected live SQLite WAL files')


class FilesChanged(RuntimeError):
    pass


def observations(db, seconds, interval_ms, wait_seconds=0):
    if platform.system() != 'Linux' or platform.machine() != 'x86_64' or ctypes.sizeof(Flock) != 32:
        raise RuntimeError('expected Linux x86-64 flock ABI')
    shm = Path(str(db) + '-shm')
    wal = Path(str(db) + '-wal')
    paths = (db, wal, shm)
    with ready_files(paths, wait_seconds) as (original, fd):
        yield dict(boot=Path('/proc/sys/kernel/random/boot_id').read_text().strip(),
                   database=str(db), files=[[s.st_dev, s.st_ino] for s in original],
                   intervalMs=interval_ms, seconds=seconds)
        end = time.monotonic() + seconds if seconds is not None else None
        while end is None or time.monotonic() < end:
            start = time.monotonic_ns()
            pid = owner(fd)
            observed = time.monotonic_ns()
            ticks = None
            if pid is not None:
                try:
                    ticks = int(Path(f'/proc/{pid}/stat').read_text().rsplit(')', 1)[1].split()[19])
                except (FileNotFoundError, ProcessLookupError):
                    pass
            if not still_live(paths, original):
                raise FilesChanged('database files replaced or no longer live during observation')
            yield dict(startNs=start, observedNs=observed, utcNs=time.time_ns(), writerPid=pid, startTicks=ticks)
            time.sleep(interval_ms / 1000)


def sample(db, seconds, interval_ms, wait_seconds=0):
    for row in observations(db, seconds, interval_ms, wait_seconds):
        print(json.dumps(row), flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('database', type=Path)
    parser.add_argument('--seconds', type=int, default=30)
    parser.add_argument('--interval-ms', type=int, default=50)
    parser.add_argument('--wait-ready', type=int, default=0, metavar='SECONDS',
                        help='wait for the same database, WAL and SHM files on two successive checks')
    args = parser.parse_args()
    if not 1 <= args.seconds <= 3600 or not 10 <= args.interval_ms <= 1000:
        parser.error('expected 1–3600 seconds, interval 10–1000 ms')
    if not 0 <= args.wait_ready <= 120:
        parser.error('expected 0–120 seconds for --wait-ready')
    sample(args.database.absolute(), args.seconds, args.interval_ms, args.wait_ready)
