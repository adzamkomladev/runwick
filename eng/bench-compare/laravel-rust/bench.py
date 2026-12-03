#!/usr/bin/env python3
"""Laravel + malak4web/laravel-rust-queue benchmark driver (pinned by setup.sh, phpredis; versions are read from the installed app).
  bench.py --redis 127.0.0.1:56391 --mode enqueue|bulk|drain|steady [--n 20000] [--calls 1] [--workers 16] [--rate 100] [--seconds 30] [--out f.json]
Producers are `php artisan bench:produce` processes. Consumers are --workers Rust daemons (one job at a time each: BLPOP, then a fresh
`php artisan rust-worker:execute` process per job). Completions are counted by the job itself (bench:done, bench:lat) because the daemon keeps no record.
The Redis instance is FLUSHALLed: dedicated, throwaway only."""
import argparse, json, os, socket, subprocess, sys, time

ap = argparse.ArgumentParser()
for k, d in [("redis", "127.0.0.1:56391"), ("mode", "drain"), ("n", 20000), ("calls", 1), ("workers", 16), ("rate", 100.0), ("seconds", 30.0), ("max-seconds", 1800.0), ("out", "")]:
    ap.add_argument("--" + k, default=d, type=type(d))
a = ap.parse_args()
host, port = a.redis.split(":"); port = int(port)
APP = os.path.join(os.path.dirname(os.path.abspath(__file__)), "app")
ENV = dict(os.environ, REDIS_HOST=host, REDIS_PORT=str(port), BENCH_WORKERS=str(a.workers))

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

def counts():  # waiting + retrying (the daemon's pop removes a job from the list before it runs)
    return r.cmd("LLEN", "queues:default") + r.cmd("ZCARD", "queues:default:delayed"), None

def producers(k, n_each, mode="single", extra=()):
    start = time.time() + 2.5  # php boot is ~0.3 s; everyone waits for this instant
    ps = [subprocess.Popen(["php", "artisan", "bench:produce", f"--n={n_each}", f"--mode={mode}", f"--start-at={start}", *extra], cwd=APP, env=ENV, stdout=subprocess.PIPE, text=True) for _ in range(k)]
    return [json.loads(p.communicate()[0].strip().splitlines()[-1]) for p in ps]

def pct(xs, p): return round(sorted(xs)[max(0, min(len(xs) - 1, int(p * len(xs)) - 1))], 2) if xs else 0

BIN = os.path.join(APP, "vendor/malak4web/laravel-rust-queue/bin/rust-worker-linux-x64")
def start_daemons():
    env = dict(ENV, RUST_QUEUE_CONNECTION="redis", RUST_QUEUE_NAME="default", PHP_PATH="php", ARTISAN_PATH=os.path.join(APP, "artisan"),
               RUST_REDIS_HOST=host, RUST_REDIS_PORT=str(port), BENCH_LAT="1" if a.mode == "steady" else "")
    return [subprocess.Popen([BIN], cwd=APP, env=env, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True) for _ in range(a.workers)]

def stop_daemons(ds):
    for d in ds:
        try: os.killpg(d.pid, 9)
        except ProcessLookupError: pass

def versions():  # what is actually installed, not what setup.sh asked for
    pk = json.load(open(os.path.join(APP, "vendor/composer/installed.json")))
    pk = {p["name"]: p["version"].lstrip("v") for p in (pk["packages"] if isinstance(pk, dict) else pk)}
    php = subprocess.run(["php", "-r", "echo PHP_VERSION;"], capture_output=True, text=True).stdout.strip()
    return f"laravel-rust-queue {pk.get('malak4web/laravel-rust-queue')} (framework {pk.get('laravel/framework')}, php {php}, phpredis)"
res = {"system": versions(), "mode": a.mode, "workers": a.workers, "redisAppendfsync": fsync, "phpProcessesPerJob": 1, "jobsInFlightPerDaemon": 1}
if a.mode in ("enqueue", "bulk"):
    k = a.calls if a.mode == "enqueue" else 1
    out = producers(k, a.n // k, "single" if a.mode == "enqueue" else "bulk")
    el = max(o["end"] for o in out) - min(o["start"] for o in out); lat = [x for o in out for x in o["lat"]]
    res.update(jobs=a.n, calls=k, insertsPerSec=round(sum(o["n"] for o in out) / el, 1))
    if lat: res["insertLatencyMs"] = {"p50": pct(lat, .5), "p99": pct(lat, .99)}
elif a.mode == "drain":
    producers(1, a.n, "bulk")  # backlog written before the daemons exist; not timed
    assert counts()[0] == a.n, counts()
    t0 = time.time(); ds = start_daemons(); first = None
    while time.time() - t0 < a.max_seconds:
        d = done()
        if first is None and d > 0: first = time.time()
        if d >= a.n: break
        time.sleep(0.02)
    t1 = time.time(); d = done(); stop_daemons(ds)
    res.update(jobs=a.n, finished=d, drainSeconds=round(t1 - t0, 3), completionsPerSec=round(d / (t1 - t0), 1),
               startupSeconds=round((first or t1) - t0, 2), completionsPerSecExcludingStartup=round(d / max(1e-9, t1 - (first or t0)), 1))
else:
    ds = start_daemons(); time.sleep(2 + a.workers * 0.05)
    out = producers(1, 0, "single", (f"--rate={a.rate}", f"--seconds={a.seconds}"))[0]
    dl = time.time() + 60
    while done() < out["n"] and time.time() < dl: time.sleep(0.05)
    el = time.time() - out["start"]
    lat = [float(x) for x in r.cmd("LRANGE", "bench:lat", 0, -1)]; fin = done()
    stop_daemons(ds)
    res.update(offeredPerSec=a.rate, inserted=out["n"], completed=fin, completionsPerSec=round(fin / el, 1),
               latencyMs={"p50": pct(lat, .5), "p95": pct(lat, .95), "p99": pct(lat, .99), "max": pct(lat, 1)})
txt = json.dumps(res, indent=2); print(txt)
if a.out: open(a.out, "w").write(txt)
