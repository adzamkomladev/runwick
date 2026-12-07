"""Script text of one write operation as RxScript.Write composes it (src/Runwick.Redis/Store/RxClient.cs): the generic frame (prelude,
jobs.lua, the op body) and, for the operations with a lean path, that frame wrapped as GENERIC() ahead of lean/frame.lua (plus
lean/frame_worker.lua for all but dispatch) and the lean body. A Lua directory without lean/ (an older baseline) gives the generic text."""
import functools, hashlib, json, re
from pathlib import Path

LEAN = {"reserve_and_begin", "finish", "finish_many", "renew", "dispatch"}


def ended(lua):
    """ended.lua (ENDED_ROW) with its newline, or '' for an older baseline without it."""
    f = Path(lua) / "ended.lua"
    return f.read_text() + "\n" if f.exists() else ""


def frame(lua, op):
    """The lean frame for op: frame.lua, plus frame_worker.lua for the worker operations (the lean add gets frame.lua only)."""
    lua = Path(lua)
    worker = lua / "lean/frame_worker.lua"
    text = (lua / "lean/frame.lua").read_text() + "\n"
    return text if op == "dispatch" or not worker.exists() else text + worker.read_text() + "\n"


def generic(lua, op, write=True):
    lua = Path(lua)
    return (ended(lua) if write else "") + (lua / "prelude.lua").read_text() + "\n" + (lua / "jobs.lua").read_text() + "\n" + (lua / f"ops/{op}.lua").read_text()


def compose(lua, op, lean=True):
    lua = Path(lua)
    if lean and op in LEAN and (lua / "lean" / f"{op}.lua").exists():
        worker = (lua / "lean/frame_worker.lua").exists()
        head = "" if op == "dispatch" and worker else ended(lua)
        return (head + "local function GENERIC()\n" + generic(lua, op) + "\nend\n" + frame(lua, op) + (lua / f"lean/{op}.lua").read_text())
    return generic(lua, op)


def library(lua, wrap=None):
    """The Redis Functions library of the lean operations as RxScript.Library composes it: (library name, text). wrap(op, body) may
    replace each lean body (the profile tool times it); the name is then that of the wrapped text."""
    lua = Path(lua)
    ops = sorted(LEAN)
    body = "local KEYS, ARGV\n" + ended(lua) + "local G = {}\n"
    for op in ops:
        body += f"G['{op}'] = function()\n" + generic(lua, op) + "\nend\n"
    body += frame(lua, None)
    for op in ops:
        lean = (lua / f"lean/{op}.lua").read_text()
        body += (f"do\nlocal GENERIC = G['{op}']\nredis.register_function('{{LIB}}_{op}', function(keys, args)\nKEYS, ARGV = keys, args\n"
                 + (wrap(op, lean) if wrap else lean) + "\nend)\nend\n")
    name = "rw_" + hashlib.sha1(body.encode()).hexdigest()[:16]
    return name, "#!lua name=" + name + "\n" + body.replace("{LIB}", name)


def read(lua, op):
    """A read-only script (RxScript.Read): prelude, jobs.lua and the op body."""
    return "#!lua flags=no-writes\n" + generic(lua, op, write=False)


def layout(lua):
    """The layout revision the directory's scripts accept (the gate in prelude.lua): 1 on main before 2026-11-20, 2 after."""
    return int(re.search(r"m\.layout ~= '(\d+)'", (Path(lua) / "prelude.lua").read_text()).group(1))


def hint(lua):
    """The per-item hint argument of FinishMany/FinishAndClaim items ([''] when the scripts take one, else [])."""
    return [""] if "hint" in (Path(lua) / "ops/finish_many.lua").read_text() else []


@functools.lru_cache(maxsize=None)
def flat_items(lua):
    """Whether the directory's dispatch script takes each item as flat values (ITEM_ARGS, 2026-12-07) rather than one JSON object."""
    return "ITEM_ARGS" in (Path(lua) / "ops/dispatch.lua").read_text()


def dispatch_item(lua, body):
    """One Dispatch/DispatchMany item's arguments before its payload, from the item JSON body (RedisStore.ItemJson's fields), in the form
    the directory's dispatch script reads (RedisStore.AddItemArgs): flat values, or the JSON object for an older baseline."""
    if not flat_items(str(lua)):
        return [json.dumps(body)]
    p, num = body["policy"], (lambda v: "" if v is None else str(v))
    rare = body.get("akey") is not None or body.get("wkey") is not None or body.get("scopes") or body.get("rates")
    extra = json.dumps({k: body.get(k) for k in ("akey", "wkey", "wms", "biz", "pol", "scopes", "rates")}) if rare else ""
    return [body["jobId"], body["name"], str(body["pver"]), body["profile"], str(body["profver"]), body["queue"], body["priority"],
            num(body.get("notBefore")), body["headers"], str(p["maxExec"]), str(p["maxUn"]), num(p.get("timeout")), p["retry"], p["uretry"], extra]
