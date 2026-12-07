#!/usr/bin/env python3
"""Where does the lean DispatchMany script spend its Lua time? (Stage 7 Phase 2 step 5.) Composes the dispatch script as RxScript.Write
does (luascript.compose) from a Lua directory, with os.clock section accumulators from dispatch.timed.lua (made from dispatch.orig.lua)
and a wake mark in frame.lua's commit, runs DispatchMany calls of --k items (1 KB payload, item JSON shaped like ItemJson) against a
disposable Redis, and prints the median µs per section per call and per job. --plain times only the whole script (no section marks).
os.clock is process CPU time. Usage: luatime.py --port P [--lua DIR] [--calls 60] [--k 100] [--plain] [--timed FILE]"""
import argparse, json, random, shutil, statistics, sys, tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = Path("/root/work/Spindle/.claude/worktrees/stage7-main-b242e9")
sys.path.insert(0, str(ROOT / "eng/bench-compare/redis-group"))
import socket  # noqa: E402

STORE = "11" * 16
PREFIX = "rw:{" + b"diffapp".hex() + "}:"
META = PREFIX + "meta"


class Redis:  # diffcheck.py's client (importing diffcheck would run its main)
    def __init__(self, port):
        self.s = socket.create_connection(("127.0.0.1", port), timeout=120)
        self.f = self.s.makefile("rb")

    def read(self):
        line = self.f.readline()
        kind, value = line[:1], line[1:-2]
        if kind == b"+": return value
        if kind == b"-": raise RuntimeError(value.decode())
        if kind == b":": return int(value)
        size = int(value)
        if size < 0: return None
        if kind == b"$":
            data = self.f.read(size); self.f.read(2); return data
        return [self.read() for _ in range(size)]

    def call(self, *values):
        enc = [v if isinstance(v, bytes) else str(v).encode() for v in values]
        self.s.sendall(b"*%d\r\n" % len(enc) + b"".join(b"$%d\r\n%s\r\n" % (len(v), v) for v in enc))
        return self.read()
from luascript import compose, dispatch_item, layout  # noqa: E402

HEAD = ("local OC = os.clock\nlocal C0 = OC()\nlocal PA = {}\n"
        "local function AC(n, c) local t = OC() PA[n] = (PA[n] or 0) + (t - c) return OC() end\n"
        "local function FIN(r) local o = {} for k, v in pairs(PA) do o[#o + 1] = k .. ':' .. math.floor(v * 1e6 + 0.5) end "
        "redis.call('SET', 'prof:last', table.concat(o, ',')) return r end\n")


def item(jid):
    retry = json.dumps({"backoff": "exponential", "evaluatorVersion": 1, "initialDelay": 1000, "jitterKind": "equal", "maximumDelay": 60000},
                       separators=(",", ":"))
    body = {"jobId": jid, "name": "Runwick.Workloads.LoadJob", "pver": 1, "profile": "runwick.json.v1", "profver": 1,
            "queue": "default", "priority": "medium", "notBefore": None, "akey": None, "wkey": None, "wms": None, "biz": "ab" * 32,
            "pol": "cd" * 32, "headers": '{"business":{},"diagnostic":{}}',
            "policy": {"maxExec": 5, "maxUn": 5, "timeout": None, "retry": retry, "uretry": retry}, "scopes": [], "rates": []}
    return json.dumps(body, separators=(",", ":"))


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--lua", default=str(ROOT / "src/Runwick.Redis/Lua"))
    ap.add_argument("--timed", default=str(HERE / "dispatch.timed.lua"), help="the marked lean body (ignored with --plain)")
    ap.add_argument("--calls", type=int, default=60)
    ap.add_argument("--k", type=int, default=100)
    ap.add_argument("--plain", action="store_true")
    a = ap.parse_args()
    tmp = Path(tempfile.mkdtemp())
    lua = tmp / "Lua"
    shutil.copytree(a.lua, lua)
    if a.plain:
        body = (lua / "lean/dispatch.lua").read_text()
        body = body.replace("return L.with_payloads(reply, nil, nil)", "return FIN(L.with_payloads(reply, nil, nil))")
        body = body.replace("local m = L.frame()\n", "local c = AC('chunk', C0)\nlocal m = L.frame()\n", 1)
        (lua / "lean/dispatch.lua").write_text(body)
    else:
        shutil.copy(a.timed, lua / "lean/dispatch.lua")
        fr = (lua / "lean/frame.lua").read_text()
        fr = fr.replace("    wake(ops)\n  end)", "    local cw = OC()\n    wake(ops)\n    AC('wake', cw)\n  end)", 1)
        (lua / "lean/frame.lua").write_text(fr)
    text = HEAD + compose(lua, "dispatch")
    if a.plain:
        text = text.replace("return FIN(", "AC('body', c)\nreturn FIN(")
    db = Redis(a.port)
    db.call("FLUSHALL")
    db.call("HSET", META, "store", STORE, "mode", "normal", "layout", layout(lua), "epoch", 1, "admission", "open", "bf", "done")
    db.call("HSET", PREFIX + "queues", "default", "{}")
    sha = db.call("SCRIPT", "LOAD", text).decode()
    payload = b"x" * 1024
    rows = []
    rnd = random.Random(7)
    for call in range(a.calls):
        sec, usec = map(int, db.call("TIME"))
        args = ["EVALSHA", sha, 1, META, 0, STORE, "DispatchMany", f"{call:032x}", "ef" * 32, sec * 1000 + usec // 1000 + 300_000, 600_000,
                86_400_000, "durable", "c", "", 0, 1, "initial", "", a.k]
        # UUIDv7 in "N" form as Hex(Guid.CreateVersion7()) gives: one millisecond prefix, random tail, so the items are in no id order.
        ms = sec * 1000 + usec // 1000 + call
        for i in range(a.k):
            args += [*dispatch_item(a.lua, json.loads(item(f"{ms:012x}7{rnd.getrandbits(76):019x}"))), payload]
        db.call("DEL", "prof:last")
        r = db.call(*args)
        assert r[1] == b"Applied", r[:3]
        marks = db.call("GET", "prof:last")
        assert marks, "no marks: the call went GENERIC()"
        rows.append({k: int(v) for k, v in (m.split(":") for m in marks.decode().split(","))})
    rows = rows[5:]  # warm-up
    keys = sorted(rows[0], key=lambda k: -statistics.median(r[k] for r in rows))
    total = 0
    print(f"{'section':16} {'us/call':>9} {'us/job':>8}   (median of {len(rows)} calls, k={a.k})")
    for k in keys:
        med = statistics.median(r[k] for r in rows)
        if k != "wake":
            total += med
        print(f"{k:16} {med:9.0f} {med / a.k:8.2f}")
    print(f"{'sum (excl wake)':16} {total:9.0f} {total / a.k:8.2f}")
    shutil.rmtree(tmp)


if __name__ == "__main__":
    main()
