"""Sample the default Unix SQLite WAL writer lock from a separate Linux process.

Run against one live diagnostic database. F_GETLK queries a conflict without
taking a lock. A sample identifies a process, not its thread or SQL statement;
matching adjacent samples do not prove uninterrupted ownership.
"""
import argparse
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


def sample(db, seconds, interval_ms):
    if platform.system() != 'Linux' or platform.machine() != 'x86_64' or ctypes.sizeof(Flock) != 32:
        raise RuntimeError('expected Linux x86-64 flock ABI')
    shm = Path(str(db) + '-shm')
    wal = Path(str(db) + '-wal')
    paths = (db, wal, shm)
    original = [p.lstat() for p in paths]
    if not all(stat.S_ISREG(s.st_mode) for s in original) or original[-1].st_size < 32768:
        raise ValueError('expected live SQLite WAL files')
    fd = os.open(shm, os.O_RDONLY | os.O_NOFOLLOW)
    try:
        if not os.path.samestat(os.fstat(fd), original[-1]):
            raise RuntimeError('shared memory replaced before observation')
        print(json.dumps(dict(boot=Path('/proc/sys/kernel/random/boot_id').read_text().strip(),
                              database=str(db), files=[[s.st_dev, s.st_ino] for s in original],
                              intervalMs=interval_ms, seconds=seconds)), flush=True)
        end = time.monotonic() + seconds
        while time.monotonic() < end:
            start = time.monotonic_ns()
            pid = owner(fd)
            observed = time.monotonic_ns()
            ticks = None
            if pid is not None:
                try:
                    ticks = int(Path(f'/proc/{pid}/stat').read_text().rsplit(')', 1)[1].split()[19])
                except (FileNotFoundError, ProcessLookupError):
                    pass
            if not all(os.path.samestat(p.lstat(), s) for p, s in zip(paths, original)):
                raise RuntimeError('database files replaced during observation')
            print(json.dumps(dict(startNs=start, observedNs=observed, utcNs=time.time_ns(),
                                  writerPid=pid, startTicks=ticks)), flush=True)
            time.sleep(interval_ms / 1000)
    finally:
        os.close(fd)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('database', type=Path)
    parser.add_argument('--seconds', type=int, default=30)
    parser.add_argument('--interval-ms', type=int, default=50)
    args = parser.parse_args()
    if not 1 <= args.seconds <= 3600 or not 10 <= args.interval_ms <= 1000:
        parser.error('expected 1–3600 seconds, interval 10–1000 ms')
    sample(args.database.absolute(), args.seconds, args.interval_ms)
