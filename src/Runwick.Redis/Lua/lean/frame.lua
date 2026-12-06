-- Lean worker paths (22 §4.1, REDIS-22): claim, finish, renew and plain adds (Dispatch, DispatchMany) written by hand for their
-- usual case. The script holds the whole generic frame as GENERIC() (prelude, jobs.lua and the operation body, defined but not run); the lean path only reads until it
-- knows it can decide the command itself, and calls GENERIC() whenever it cannot: a gate or admission refusal, a receipt to replay,
-- an expired or far deadline, a job with concurrency or rate scopes, a cancel request, an exhausted budget, a refused ownership,
-- duplicate items or a counter at its limit. Nothing is written before that choice, so GENERIC() starts from the same store.
-- What the lean path writes is exactly the after-image the generic path writes (the same keys, fields, members and texts; diffcheck.py
-- and REDIS-22 compare them), applied as one direct projection with the same crash rule: the intent is stored only if a write fails.
-- Nothing below runs a Redis command or reads the call's arguments until L.frame(): the same text is the tail of an EVALSHA script and
-- the body of the Redis Functions library (22 §4.1), where these definitions run once per server and every call's state is set (and
-- reset) by L.frame(). Per-call state: the frame (META to NOWS) and the after-image records (REC to writes).
-- This file holds only what the lean add (dispatch.lua) uses, so a single add defines nothing more; the helpers only the worker
-- paths use are in frame_worker.lua, which follows this text in their scripts and in the Functions library (RxScript.Write, Library).
local META, P, FAIL, STORE, OP, CMD, FP, NOT_AFTER, CAP, FLOOR, CLS, GATE, NOW, NOWS
local REC, KO, JR, EV, QS, writes = {}, {}, {}, {}, {}, 0
local function ARGS(i) return ARGV[11 + i] end
local sformat, sfind, sgsub, ssub, byte, concat
local MAX_SCORE = 9007199254740991
local L = {}

-- The string and table functions, read at each call: a Functions library cannot read globals while it loads.
function L.libs()
  sformat, sfind, sgsub, ssub, byte, concat = string.format, string.find, string.gsub, string.sub, string.byte, table.concat
end

-- The L3 contract-set tuple, printable and length-prefixed (U.tuple_key in prelude.lua writes the same bytes); no NUL bytes in a key name.
function L.tuple_key(name, pver, profile, profver) return #name .. ':' .. name .. ':' .. pver .. ':' .. #profile .. ':' .. profile .. ':' .. profver end

-- Exact +1 on a non-negative int64 decimal string; nil past the int64 maximum (U.inc).
function L.inc(s)
  s = s or '0'
  if s == '9223372036854775807' then return nil end
  local out, i = '', #s
  while i >= 1 do
    local c = byte(s, i) - 48
    if c < 9 then return ssub(s, 1, i - 1) .. (c + 1) .. out end
    out = '0' .. out
    i = i - 1
  end
  return '1' .. out
end

-- Bytewise a < b (U.blt).
function L.blt(a, b)
  local n, m = #a, #b
  if m < n then n = m end
  for i = 1, n do
    local x, y = byte(a, i), byte(b, i)
    if x ~= y then return x < y end
  end
  return #a < #b
end

local esc = { ['"'] = '\\"', ['\\'] = '\\\\', ['\n'] = '\\n', ['\r'] = '\\r', ['\t'] = '\\t' }
local function escape(c) return esc[c] or sformat('\\u%04x', byte(c)) end
-- A JSON string (U.str).
function L.str(s)
  local q = QS[s]
  if q then return q end
  if not sfind(s, '[%c"\\]') then q = '"' .. s .. '"' else q = '"' .. sgsub(s, '[%c"\\]', escape) .. '"' end
  QS[s] = q
  return q
end
local q = L.str

-- The gates, the receipt check and the deadline checks of U.run; meta when the lean path may decide, nil to hand over to GENERIC().
function L.frame()
  L.libs()
  META = KEYS[1]
  if not string.match(META, '^rw:{[0-9a-f][0-9a-f]+}:meta$') or #META > 266 then return nil end
  P = string.sub(META, 1, #META - 4)
  FAIL = tonumber(ARGV[1]) or 0
  STORE, OP, CMD, FP = ARGV[2], ARGV[3], ARGV[4], ARGV[5]
  NOT_AFTER, CAP, FLOOR, CLS, GATE = tonumber(ARGV[6]), tonumber(ARGV[7]), tonumber(ARGV[8]), ARGV[9], ARGV[10]
  local t0 = redis.call('TIME')
  NOW = tonumber(t0[1]) * 1000 + math.floor(tonumber(t0[2]) / 1000)
  NOWS = sformat('%d', NOW)
  REC, KO, JR, EV, QS, writes = {}, {}, {}, {}, {}, 0
  -- Only the meta fields the frame and the lean bodies read (rev and nextevent for the commit), not the whole hash.
  local mr = redis.call('HMGET', META, 'store', 'guard', 'mode', 'layout', 'epoch', 'reqepoch', 'caps', 'admission', 'rev', 'nextevent')
  local m = { store = mr[1] or nil, guard = mr[2] or nil, mode = mr[3] or nil, layout = mr[4] or nil, epoch = mr[5] or nil,
    reqepoch = mr[6] or nil, caps = mr[7] or nil, admission = mr[8] or nil, rev = mr[9] or nil, nextevent = mr[10] or nil }
  if m.store ~= STORE or (m.guard and m.guard ~= '') or m.mode ~= 'normal' or m.layout ~= '3' or m.epoch ~= '1' then return nil end
  if CMD == '' or sfind(CMD, '[|\n]') then return nil end -- not packable as an event pack's command id (U.flush_events writes rows)
  if GATE == 'c' then
    local re = tonumber(m.reqepoch or '1')
    if not re or re > 1 then return nil end
  end
  -- No required capability (caps absent or '{}', what RegisterApplication writes) needs no parsing of either side.
  if GATE == 'c' and m.caps and m.caps ~= '{}' then
    local known = {}
    for name, v in string.gmatch(ARGV[11] or '', '([^=;]+)=(%d+)') do known[name] = tonumber(v) end
    for name, need in pairs(cjson.decode(m.caps or '{}')) do
      if not known[name] or tonumber(need) > known[name] then return nil end
    end
  end
  if not (m.admission == 'open' or (m.admission == 'drain' and GATE == 'd')) then return nil end
  if FP ~= '' and redis.call('HEXISTS', P .. 'rcpt:' .. CMD, 'cls') == 1 then return nil end
  if not NOT_AFTER or NOW >= NOT_AFTER then return nil end
  if FP ~= '' and not (CAP and NOT_AFTER - NOW <= CAP) then return nil end
  return m
end

-- ------------------------------------------------------------------ the after-image, in the intent's op form

-- Per key: a deletion op and a set op ({ 'HD'|'ZR', key, ... }, { 'H'|'Z', key, ... }), in first-touch order, as build_ops lists them.
-- The lean paths touch each (key, field) and (key, member) at most once, so no op needs the overlay's bookkeeping.
local function rec(k)
  local r = REC[k]
  if not r then
    r = {}
    REC[k] = r
    KO[#KO + 1] = k
  end
  return r
end
function L.hset(k, f, v)
  local r = rec(k)
  local op = r.set
  if not op then
    op = { 'H', k }
    r.set = op
  end
  op[#op + 1] = f
  op[#op + 1] = v
end
function L.zadd(k, s, m)
  local r = rec(k)
  local op = r.set
  if not op then
    op = { 'Z', k }
    r.set = op
  end
  op[#op + 1] = s
  op[#op + 1] = m
end
-- A key's whole set op ({ 'H', k, field, value, ... } or { 'S', k, value }), for a key this command has not touched yet.
function L.put(k, op)
  rec(k).set = op
end

-- Event rows, written at commit as flush_events writes them.
function L.event(kind, job, attempt, details)
  EV[#EV + 1] = { kind, job, attempt, details }
end

-- ------------------------------------------------------------------ commit: one direct projection (22 §4.1)

function L.reply(text)
  return { 'R', 'Applied', 'A', '0', '', '', NOWS, text, '', '', '', '' }
end

local function w(...)
  if FAIL > 0 and writes >= FAIL then error('INJECTED failure after write ' .. writes) end
  writes = writes + 1
  return redis.call(...)
end

local function apply(op)
  local c, k = op[1], P .. op[2]
  if c == 'S' then return w('SET', k, op[3]) end
  local cmd = (c == 'H' and 'HSET') or (c == 'HD' and 'HDEL') or (c == 'Z' and 'ZADD') or (c == 'ZR' and 'ZREM')
  local i = 3
  while i <= #op do
    local last = math.min(#op, i + 999)
    w(cmd, k, unpack(op, i, last))
    i = last + 1
  end
end

-- U.wake: a hint per queue that just received a due job or a new earliest not-yet-due job.
local function wake(ops)
  local seen = {}
  for i = 1, #ops do
    local op = ops[i]
    local queue = op[1] == 'Z' and ssub(op[2], 1, 6) == 'ready:' and string.match(op[2], '^ready:(.*):[^:]*$')
    if queue and not seen[queue] then
      local first
      for k = 3, #op, 2 do
        if tonumber(op[k]) > NOW then
          first = first or redis.call('ZRANGE', P .. op[2], '(' .. NOWS, '+inf', 'BYSCORE', 'LIMIT', 0, 1)[1] or ''
        end
        if tonumber(op[k]) <= NOW or op[k + 1] == first then
          seen[queue] = true
          redis.call('PUBLISH', P .. 'wake', queue)
          break
        end
      end
    end
  end
end

-- Whether the counters this commit advances are below their limits (else GENERIC() gives the counter_limit refusal).
function L.can_commit(m)
  return L.inc(m.rev or '0') ~= nil and tonumber(m.nextevent or '1') + #EV - 1 <= MAX_SCORE
end

-- The event pack into the after-image, then the op list (U.flush_events, then build_ops): nothing is written yet.
function L.seal(m)
  if #EV > 0 then
    -- One event pack per call (layout 2, U.flush_events): no actor and the call's own command id on every lean event.
    local first = tonumber(m.nextevent or '1')
    local parts, i = { '~1|' .. NOWS .. '|' .. CMD }, 1
    while i <= #EV do
      local e, f = EV[i], EV[i + 1]
      local g, n, x, g2
      if not e.rs and e[1] == 'attempt_reserved' and f and f[1] == 'attempt_started' and f[2] == e[2] and f[3] == e[3] then
        g, n = string.match(e[4], '^{"generation":(%d+),"reservationNumber":(%d+)}$')
        x, g2 = string.match(f[4], '^{"executionNumber":(%d+),"generation":(%d+)}$')
      end
      if e.rs then
        parts[#parts + 1] = e.rs
        i = i + 2
      elseif g and x and g == g2 then
        parts[#parts + 1] = '~rs|' .. e[2] .. '|' .. e[3] .. '||0|' .. g .. ',' .. n .. ',' .. x
        i = i + 2
      else
        parts[#parts + 1] = e[1] .. '|' .. e[2] .. '|' .. e[3] .. '||0|' .. e[4]
        i = i + 1
      end
    end
    local fs = sformat('%d', first)
    L.zadd('events', fs, fs)
    L.hset('events:data', fs, concat(parts, '\n'))
    L.hset('meta', 'nextevent', sformat('%d', first + #EV))
  end
  local ops = {}
  for _, k in ipairs(KO) do
    local r = REC[k]
    if r.del then ops[#ops + 1] = r.del end
    if r.set then ops[#ops + 1] = r.set end
  end
  return ops
end

-- The op list (L.seal's, or sealed here), the writes, the revision and the wake hint, with the crash rule of U.run's direct
-- projection: if a write fails partway the intent (the same table the generic path would pack) is stored after the fact with ipos 1,
-- and the error goes on.
function L.commit(m, reply, ops)
  ops = ops or L.seal(m)
  local intent = { id = CMD, op = OP, rev = L.inc(m.rev or '0'), decided = NOWS, ops = ops, reply = reply }
  writes = writes + 1 -- the guard's place, as in U.run
  local ok, err = pcall(function()
    -- The event pack's meta op (nextevent, always the last op) goes out with the revision as one HSET.
    local n, last = #ops, ops[#ops]
    if last and last[1] == 'H' and last[2] == 'meta' then n = n - 1 else last = nil end
    for i = 1, n do apply(ops[i]) end
    if last then
      -- U.project writes the meta op and the revision as two writes; FailAfter counts them so (the first one's place).
      if FAIL > 0 and writes >= FAIL then error('INJECTED failure after write ' .. writes) end
      writes = writes + 1
      local a = { 'HSET', META }
      for i = 3, #last do a[#a + 1] = last[i] end
      a[#a + 1] = 'rev'
      a[#a + 1] = intent.rev
      w(unpack(a))
    else
      w('HSET', META, 'rev', intent.rev)
    end
    wake(ops)
  end)
  if not ok then
    local bytes = cmsgpack.pack(intent)
    redis.pcall('HSET', META, 'guard', CMD, 'intent', bytes, 'intentsha', redis.sha1hex(bytes), 'ipos', '1')
    error(err, 0)
  end
  if FAIL > 0 and writes >= FAIL then error('INJECTED reply lost after write ' .. writes) end
end

-- The reply with its payload rows (with_payloads): known[id] = { headers, created } read by the claim.
function L.with_payloads(reply, ids, known)
  local a = {}
  for i = 1, #reply do a[i] = reply[i] end
  local n, tail = 0, {}
  for _, id in ipairs(ids or {}) do
    local j = known[id]
    local p = redis.call('GET', P .. 'pay:' .. id)
    if j[1] and p then
      n = n + 1
      tail[#tail + 1] = id
      tail[#tail + 1] = p
      tail[#tail + 1] = j[1]
      tail[#tail + 1] = j[2]
    end
  end
  a[#a + 1] = sformat('%d', n)
  for _, v in ipairs(tail) do a[#a + 1] = v end
  return a
end
