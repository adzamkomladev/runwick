#!/usr/bin/env python3
"""Step 5 cut check: does the lean DispatchMany still decide on the lean path and list its writes in the same order? For each batch
(random 32-digit hex ids sharing prefixes of 0 to 31 digits, and ids that are not 32 lowercase hex digits) it runs the call once through
--base and once through --new Lua with FailAfter 1, so the script stores its intent (the op list in write order) and fails, then compares
the two op lists as JSON. A batch that went to GENERIC() has no lean intent marker and fails the check.
Usage: orderchk.py --port P --base DIR [--new DIR] [--batches 200]"""
import argparse, json, random, re, sys
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))
from luatime import Redis, STORE, PREFIX, META, ROOT, compose, dispatch_item, layout, item  # noqa: E402

UNPACK = "local i = cmsgpack.unpack(redis.call('HGET', KEYS[1], 'intent')) return cjson.encode(i.ops)"


def ops(db, lua, ids):
    db.call("FLUSHALL")
    db.call("HSET", META, "store", STORE, "mode", "normal", "layout", layout(lua), "epoch", 1, "admission", "open", "bf", "done")
    db.call("HSET", PREFIX + "queues", "default", "{}")
    text = compose(lua, "dispatch").replace("local function GENERIC()\n", "local function GENERIC()\nerror('GENERIC')\n", 1)
    sec, usec = map(int, db.call("TIME"))
    args = ["EVAL", text, 1, META, 1, STORE, "DispatchMany", "c" * 32, "ef" * 32, sec * 1000 + usec // 1000 + 300_000, 600_000, 86_400_000,
            "durable", "c", "", 0, 1, "initial", "", len(ids)]
    for jid in ids:
        args += [*dispatch_item(str(lua), json.loads(item(jid))), b"p"]
    try:
        db.call(*args)
        raise AssertionError("no injected failure")
    except RuntimeError as e:
        assert "INJECTED" in str(e), str(e)
    return re.sub(r"\d{13}", "T", db.call("EVAL", UNPACK, 1, META).decode())  # the decision time differs between the two runs


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, required=True)
    ap.add_argument("--base", required=True)
    ap.add_argument("--new", default=str(ROOT / "src/Runwick.Redis/Lua"))
    ap.add_argument("--batches", type=int, default=200)
    a = ap.parse_args()
    db, rnd = Redis(a.port), random.Random(11)
    bad = 0
    for b in range(a.batches):
        n = rnd.choice((2, 3, 17, 100))
        base = f"{rnd.getrandbits(128):032x}"
        ids = list({base[:rnd.randint(0, 31)] + f"{rnd.getrandbits(128):032x}"[:32] for _ in range(n)})
        ids = [x[:32] for x in ids]
        if b % 10 == 9:  # not the client's form: the byte-compare sort
            ids = [x.upper() if i % 2 else x[:rnd.randint(1, 40)] + "z" for i, x in enumerate(ids)]
        ids = list(dict.fromkeys(ids))
        o, w = ops(db, Path(a.base), ids), ops(db, Path(a.new), ids)
        if o != w:
            bad += 1
            print("DIFF batch", b, ids[:4])
    print(f"{a.batches} batches; {bad} op-order differences")
    sys.exit(1 if bad else 0)


if __name__ == "__main__":
    main()
