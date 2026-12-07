#!/usr/bin/env python3
"""Makes the section-marked copy of a lean dispatch body for luatime.py: mark.py IN OUT (IN = a copy of src/Runwick.Redis/Lua/lean/dispatch.lua)."""
import sys

s = open(sys.argv[1]).read()


def rep(a, b):
    global s
    assert s.count(a) == 1, (a, s.count(a))
    s = s.replace(a, b)


rep("local m = L.frame()\n", "local c = AC('chunk', C0)\nlocal m = L.frame()\nc = AC('frame', c)\n")
rep("local null = cjson.null\n", "local null = cjson.null\nc = AC('head', c)\n")
rep("  local it = cjson.decode(ARGS(4 + 2 * i))\n", "  c = OC()\n  local it = cjson.decode(ARGS(4 + 2 * i))\n  c = AC('decode', c)\n")
rep("  local registered = queues[queue]\n", "  c = AC('validate', c)\n  local registered = queues[queue]\n")
rep("  if not registered or redis.call('EXISTS', P .. 'job:' .. id) == 1 then return GENERIC() end\n",
    "  c = AC('hexists', c)\n  if not registered or redis.call('EXISTS', P .. 'job:' .. id) == 1 then return GENERIC() end\n  c = AC('exists', c)\n")
rep("  t[1] = t[1] + 1\n", "  c = AC('hget', c)\n  t[1] = t[1] + 1\n")
rep("  items[i] = it\nend\n", "  items[i] = it\n  c = AC('item_rest', c)\nend\nc = OC()\n")
rep("if not L.can_commit(m) then return GENERIC() end\n", "c = AC('results_events', c)\nif not L.can_commit(m) then return GENERIC() end\n")
rep("local reason = ARGS(3)\n", "c = AC('sort', c)\nlocal reason = ARGS(3)\n")
rep("  L.put(k, job)\n", "  c = AC('jobtable', c)\n  L.put(k, job)\n")
rep("    types[it.f] = nil\n  end\n", "    types[it.f] = nil\n  end\n  c = AC('put_zadd', c)\n")
rep("  L.zadd('cand:' .. queue .. ':' .. priority .. ':' .. L.tuple_key(name, pver, profile, profver), e, id)\nend\n",
    "  L.zadd('cand:' .. queue .. ':' .. priority .. ':' .. L.tuple_key(name, pver, profile, profver), e, id)\n  c = AC('ready_cand', c)\nend\n")
rep("local reply = L.reply(text)\n", "c = AC('receipt_text', c)\nlocal reply = L.reply(text)\n")
rep("local ops = L.seal(m)\n", "local ops = L.seal(m)\nc = AC('seal', c)\n")
rep("L.commit(m, reply, ops)\n", "c = AC('limits', c)\nL.commit(m, reply, ops)\nc = AC('commit', c)\n")
rep("return L.with_payloads(reply, nil, nil)", "local R = L.with_payloads(reply, nil, nil)\nc = AC('with_payloads', c)\nreturn FIN(R)")
open(sys.argv[2], "w").write(s)
