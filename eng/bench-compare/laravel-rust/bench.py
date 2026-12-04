#!/usr/bin/env python3
"""Laravel for Rust (laravel.com/rust, crate laravel-rust, version read from app/Cargo.lock) benchmark driver; Redis queue driver.
  bench.py --redis 127.0.0.1:56391 --mode enqueue|bulk|drain|steady [--n 20000] [--calls 1] [--workers 16] [--rate 100] [--seconds 30] [--out f.json]
Producers are `app bench:produce` (--calls tasks in one process). The consumer is `app queue:work --concurrency <workers>`: one process, <workers> jobs at once.
Completions are counted by the job itself (bench:done, bench:lat) next to the framework's own state (queues:{default}* keys).
The Redis instance is FLUSHALLed: dedicated, throwaway only."""
import argparse, json, os, socket, subprocess, sys, time

ap = argparse.ArgumentParser()
for k, d in [("redis", "127.0.0.1:56391"), ("mode", "drain"), ("n", 20000), ("calls", 1), ("workers", 16), ("rate", 100.0), ("seconds", 30.0), ("max-seconds", 1800.0), ("batch", 1000), ("out", "")]:
    ap.add_argument("--" + k, default=d, type=type(d))
a = ap.parse_args()
host, port = a.redis.split(":"); port = int(port)
APP = os.path.join(os.path.dirname(os.path.abspath(__file__)), "app")
ENV = dict(os.environ, REDIS_URL=f"redis://{host}:{port}")
BIN = os.path.join(APP, "target/release/app")

class R:
    def __init__(s): s.f = socket.create_connection((host, port)).makefile("rwb", buffering=0) if False else None; s.s = socket.create_connection((host, port)); s.b = s.s.makefile("rb")
    def cmd(s, *args):
        out = b"*%d\r\n" % len(args) + b"".join(b"$%d\r\n%s\r\n" % (len(x := str(y).encode()), x) for y in args); s.s.sendall(out); return s.read()
    def read(s):
        l = s.b.readline(); t, v = l[:1], l[1:-2]
        if t in b"+-": return v.decode()
        if t == b":": return int(v)
        if t == b"$": n = int(v); return None if n < 0 else s.b.read(n + 2)[:-2].decode()
        return [s.read() for _ in range(int(v))]
r = R()
r.cmd("FLUSHALL")
fsync = r.cmd("CONFIG", "GET", "appendfsync")[1]

def done(): return int(r.cmd("GET", "bench:done") or 0)

def counts():  # jobs the framework still holds: waiting, delayed (retry backoff) or reserved by a worker
    return r.cmd("LLEN", "queues:{default}") + r.cmd("ZCARD", "queues:{default}:delayed") + r.cmd("ZCARD", "queues:{default}:reserved"), None

def producers(k, n_each, mode="single", extra=()):
    p = subprocess.run([BIN, "bench:produce", f"--n={n_each}", f"--mode={mode}", f"--calls={k}", *extra], cwd=APP, env=ENV, capture_output=True, text=True)
    return [json.loads(p.stdout.strip().splitlines()[-1])]

def pct(xs, p): return round(sorted(xs)[max(0, min(len(xs) - 1, int(p * len(xs)) - 1))], 2) if xs else 0

def start_worker():
    return subprocess.Popen([BIN, "queue:work", f"--concurrency={a.workers}"], cwd=APP, env=(dict(ENV, BENCH_LAT="1") if a.mode == "steady" else {k: v for k, v in ENV.items() if k != "BENCH_LAT"}),
                            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)

def stop_worker(w):
    try: os.killpg(w.pid, 15); w.wait(timeout=15)
    except Exception: os.killpg(w.pid, 9)

def versions():  # what is actually built, not what setup.sh asked for
    lock = open(os.path.join(APP, "Cargo.lock")).read()
    v = lock.split('name = "laravel-rust"\nversion = "')[1].split('"')[0]
    return f"laravel-rust {v} (Rust, redis queue driver)"
res = {"system": versions(), "mode": a.mode, "workers": a.workers, "redisAppendfsync": fsync, "workerProcesses": 1, "concurrencyPerProcess": a.workers}
if a.mode in ("enqueue", "bulk"):
    k = a.calls if a.mode == "enqueue" else 1
    out = producers(k, a.n, "single" if a.mode == "enqueue" else "bulk", [f"--chunk={a.batch}"])
    el = max(o["end"] for o in out) - min(o["start"] for o in out); lat = [x for o in out for x in o["lat"]]
    res.update(jobs=a.n, calls=k, insertsPerSec=round(sum(o["n"] for o in out) / el, 1))
    if lat: res["insertLatencyMs"] = {"p50": pct(lat, .5), "p99": pct(lat, .99)}
elif a.mode == "drain":
    producers(1, a.n, "bulk")  # backlog written before the daemons exist; not timed
    assert counts()[0] == a.n, counts()
    t0 = time.time(); w = start_worker(); first = None
    while time.time() - t0 < a.max_seconds:
        d = done()
        if first is None and d > 0: first = time.time()
        if d >= a.n: break
        time.sleep(0.02)
    t1 = time.time(); d = done(); stop_worker(w)
    res.update(jobs=a.n, finished=d, drainSeconds=round(t1 - t0, 3), completionsPerSec=round(d / (t1 - t0), 1),
               startupSeconds=round((first or t1) - t0, 2), completionsPerSecExcludingStartup=round(d / max(1e-9, t1 - (first or t0)), 1))
else:
    w = start_worker(); time.sleep(2)
    out = producers(1, 0, "single", (f"--rate={a.rate}", f"--seconds={a.seconds}"))[0]
    dl = time.time() + 60
    while done() < out["n"] and time.time() < dl: time.sleep(0.05)
    el = time.time() - out["start"]
    lat = [float(x) for x in r.cmd("LRANGE", "bench:lat", 0, -1)]; fin = done()
    stop_worker(w)
    res.update(offeredPerSec=a.rate, inserted=out["n"], completed=fin, completionsPerSec=round(fin / el, 1),
               latencyMs={"p50": pct(lat, .5), "p95": pct(lat, .95), "p99": pct(lat, .99), "max": pct(lat, 1)})
res["settings"] = {"store": "redis", "queueDriver": "redis", "blockFor": "5 s", "payloadBytes": 1024, "workerSlots": a.workers, "redisAppendfsync": fsync}
res["outcome"] = {"succeeded": done(), "waiting": r.cmd("LLEN", "queues:{default}"), "delayed": r.cmd("ZCARD", "queues:{default}:delayed"), "reserved": r.cmd("ZCARD", "queues:{default}:reserved")}
txt = json.dumps(res, indent=2); print(txt)
if a.out: open(a.out, "w").write(txt)
