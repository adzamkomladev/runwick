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
function L.nul_tuple_key(t)
  local parts, from = {}, 1
  for i = 1, 3 do
    local at = string.find(t, '\0', from, true)
    parts[i] = string.sub(t, from, at - 1)
    from = at + 1
  end
  return L.tuple_key(parts[1], parts[2], parts[3], string.sub(t, from))
end

function L.S(n)
  if type(n) == 'string' then return n end
  return sformat('%d', n)
end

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

-- rw_ownership_v1 (U.ownership): nil when the lease owns the job in one of the states, else status, code.
function L.ownership(j, lease, states)
  if not j.state then return 'NotFound', 'job_not_found' end
  if j.attempt ~= lease.attempt then
    if j.state == 'succeeded' or j.state == 'failed' or j.state == 'cancelled' then return 'InvalidState', 'job_terminal' end
    return 'StaleLease', 'stale_lease'
  end
  if j.token ~= lease.token or j.worker ~= lease.worker or j.gen ~= lease.gen then return 'StaleLease', 'ownership_mismatch' end
  if not (tonumber(j.lease) > NOW) then return 'StaleLease', 'lease_expired' end
  if not states[j.state] then return 'InvalidState', 'invalid_state' end
  return nil
end

-- A lease from its JSON object (U.lease_of); nil when a field is not the text it should be.
function L.lease_of(t)
  if type(t) ~= 'table' then return nil end
  local g = t.generation
  local l = { job = t.jobId, attempt = t.attemptId, worker = t.workerInstanceId, token = t.ownershipToken,
    gen = (type(g) == 'number' or type(g) == 'string') and L.S(g) or nil }
  if type(l.job) ~= 'string' or type(l.attempt) ~= 'string' or type(l.worker) ~= 'string' or type(l.token) ~= 'string' or not l.gen then
    return nil
  end
  return l
end

function L.job(id)
  local a = redis.call('HGETALL', P .. 'job:' .. id)
  local t = {}
  for i = 1, #a, 2 do t[a[i]] = a[i + 1] end
  t.id = id
  return t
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
function L.hdel(k, f)
  local r = rec(k)
  local op = r.del
  if not op then
    op = { 'HD', k }
    r.del = op
  end
  op[#op + 1] = f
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
function L.zrem(k, m)
  local r = rec(k)
  local op = r.del
  if not op then
    op = { 'ZR', k }
    r.del = op
  end
  op[#op + 1] = m
end

-- A job field as U.jw writes it, given its final value in this command: nothing when unchanged, a deletion when cleared.
function L.jw(j, f, v)
  if j[f] == v then return end
  j[f] = v
  local r = JR[j] -- the job's record, found once per job rather than by building its key for every field
  if not r then
    r = rec('job:' .. j.id)
    JR[j] = r
  end
  if v == nil then
    local op = r.del
    if not op then
      op = { 'HD', 'job:' .. j.id }
      r.del = op
    end
    op[#op + 1] = f
  else
    local op = r.set
    if not op then
      op = { 'H', 'job:' .. j.id }
      r.set = op
    end
    op[#op + 1] = f
    op[#op + 1] = v
  end
end

-- Event rows, written at commit as flush_events writes them.
function L.event(kind, job, attempt, details)
  EV[#EV + 1] = { kind, job, attempt, details }
end

-- A claim's attempt_reserved and attempt_started events (two event ids), given as the folded '~rs' line U.flush_events writes for
-- them, so the pack needs no JSON details and no parsing back. gen, rnum and xnum are decimal digits.
function L.event_rs(job, attempt, gen, rnum, xnum)
  EV[#EV + 1] = { rs = '~rs|' .. job .. '|' .. attempt .. '||0|' .. gen .. ',' .. rnum .. ',' .. xnum }
  EV[#EV + 1] = false
end

-- ------------------------------------------------------------------ texts shared with jobs.lua (same functions, same bytes)

function L.claim_text(ordinal, v, b)
  local job, att, worker, token = q(v.job), q(v.att), q(v.worker), q(v.token)
  local gen, lease = v.gen or '{}', v.lease or '{}'
  local begin = '{"begin":{"attemptId":' .. att .. ',"authorizedAt":' .. (b.auth or '{}') .. ',"executionNumber":' .. (b.xnum or '{}')
    .. ',"generation":' .. gen .. ',"jobId":' .. job .. ',"leaseExpiresAt":' .. lease .. ',"ownershipToken":' .. token
    .. ',"revision":' .. (b.brev or '{}') .. ',"state":"running","totalExecutionNumber":' .. (b.txnum or '{}')
    .. ',"workerInstanceId":' .. worker .. '},"code":null,"jobId":' .. job .. ',"ordinal":' .. sformat('%d', ordinal)
  local reserve = ',"reserve":{"attemptId":' .. att .. ',"contract":{"name":' .. q(v.name) .. ',"payloadVersion":' .. (v.pver or '{}')
    .. ',"serializerProfileId":' .. q(v.profile) .. ',"serializerProfileVersion":' .. (v.profver or '{}') .. '},"cursor":{"eligibleAt":'
    .. (v.elig or '{}') .. ',"jobId":' .. job .. '},"fences":[],"generation":' .. gen .. ',"jobId":' .. job .. ',"leaseExpiresAt":' .. lease
    .. ',"ownershipToken":' .. token
  local policy = ',"policy":{"executionTimeout":' .. (v.timeout or 'null') .. ',"fingerprintVersion":1,"maxConsecutiveUnstartedAbandonments":'
    .. (v.maxun or '{}') .. ',"maxExecutions":' .. (v.max or '{}') .. ',"retry":' .. (v.retry or '{}') .. ',"unstartedRetry":' .. (v.uretry or '{}')
    .. '},"priority":' .. q(v.priority) .. ',"queue":' .. q(v.queue) .. ',"reservationNumber":' .. (v.rnum or '{}') .. ',"revision":'
    .. (v.rrev or '{}') .. ',"state":"reserved","workerInstanceId":' .. worker .. '},"status":"Applied"}'
  return begin .. reserve .. policy
end

function L.finish_text(v)
  local state = q(v.state)
  return '{"attemptId":' .. q(v.att) .. ',"attemptOutcome":' .. q(v.outcome) .. ',"disposition":' .. state .. ',"eligibleAt":' .. (v.elig or 'null')
    .. ',"generation":' .. (v.gen or '{}') .. ',"jobId":' .. q(v.job) .. ',"retryDelay":' .. (v.delay or 'null') .. ',"revision":' .. (v.rev or '{}')
    .. ',"state":' .. state .. ',"terminalReason":' .. (v.reason and q(v.reason) or 'null') .. '}'
end

-- Codec 1 lists (22 §3.2): the key lists of jobs.lua (U.RKEYS, U.BKEYS, U.FKEYS) and its texts().
L.RKEYS = { 'job', 'gen', 'rrev', 'att', 'worker', 'token', 'lease', 'rnum', 'name', 'pver', 'profile', 'profver', 'queue', 'priority',
  'elig', 'timeout', 'maxun', 'max', 'retry', 'uretry' }
L.BKEYS = { 'brev', 'xnum', 'txnum', 'auth' }
L.FKEYS = { 'att', 'outcome', 'state', 'elig', 'gen', 'job', 'delay', 'rev', 'reason' }
function L.texts(v, keys, prev)
  local out = {}
  for i = 1, #keys do
    local k = keys[i]
    local x = v[k]
    out[i] = (x == nil and 'null') or (prev and prev[k] == x and '0') or q(x)
  end
  return '[' .. concat(out, ',') .. ']'
end

-- The receipt row of an applied command (U.hset_sorted on rcpt:<command>, compact op: no code or detail field).
function L.receipt(cmd, cls, op, fp, na, floor, result)
  local k = 'rcpt:' .. cmd
  L.hset(k, 'cls', cls)
  L.hset(k, 'op', op)
  L.hset(k, 'ver', '1')
  L.hset(k, 'fp', fp)
  L.hset(k, 'notafter', sformat('%d', na))
  L.hset(k, 'retain', sformat('%d', na + floor))
  L.hset(k, 'status', 'Applied')
  L.hset(k, 'decided', NOWS)
  L.hset(k, 'result', result)
  L.zadd('rcpt:exp:' .. cls, sformat('%d', na + floor), cmd)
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

-- ------------------------------------------------------------------ finish (U.finish_job and U.close), in two halves

local RUNNING = { running = true }
local TERMINAL = { succeeded = true, failed = true, cancelled = true }

-- The decision for one finish body (reads only): a plan, or nil to hand the command over to GENERIC().
function L.finish_plan(body, draw)
  if type(body) ~= 'table' then return nil end
  local lease = L.lease_of(body.lease)
  local outcome, elapsed = body.outcome, body.elapsed
  if not lease or type(outcome) ~= 'string' or type(elapsed) ~= 'number' then return nil end
  local err, usage, requested = body.error, body.usage, body.requested
  if err == cjson.null then err = nil end
  if usage == cjson.null then usage = nil end
  if requested == cjson.null then requested = nil end
  if (err ~= nil and type(err) ~= 'string') or (usage ~= nil and type(usage) ~= 'string') then return nil end
  local j = L.job(lease.job)
  if L.ownership(j, lease, RUNNING) or (j.scopes and j.scopes ~= '') or j['a:' .. lease.attempt]
    or not j.created or not j.ares then return nil end
  local started, max = tonumber(j['g:' .. j.gen .. ':started']), tonumber(j['g:' .. j.gen .. ':max'])
  local rev = L.inc(j.rev)
  if not started or not max or not rev or not tonumber(j.gen) then return nil end
  -- finish_plan
  local state, reason
  if outcome == 'succeeded' then state, reason = 'succeeded', 'succeeded'
  elseif outcome == 'user_cancelled' then state, reason = 'cancelled', 'user_cancelled'
  elseif j.cancelat ~= nil then state, reason = 'cancelled', 'cancellation_requested'
  elseif outcome == 'permanent_failure' then state, reason = 'failed', 'permanent_failure'
  elseif started < max then state = 'retrying'
  else state, reason = 'failed', 'execution_budget_exhausted' end
  local delay, eligible
  if state == 'retrying' then
    local rt = j['g:' .. j.gen .. ':retry']
    if not rt then return nil end
    local retry = cjson.decode(rt)
    if outcome == 'retryable_failure' and requested then
      delay = math.min(math.max(1, requested), retry.maximumDelay)
    else
      -- rw_retry_delay_v1 (U.retry_delay)
      if started < 1 then return nil end
      local initial, maxd = retry.initialDelay, retry.maximumDelay
      local b
      if started - 1 >= 52 or initial * (2 ^ (started - 1)) > maxd then b = maxd else b = math.min(maxd, initial * (2 ^ (started - 1))) end
      local low = math.floor((b + 1) / 2)
      delay = low + math.floor(draw * (b - low + 1))
    end
    eligible = NOW + delay
  end
  return { j = j, lease = lease, outcome = outcome, state = state, reason = reason, delay = delay, eligible = eligible, elapsed = elapsed,
    err = err, usage = usage, rev = rev }
end

-- U.attempt_record: the closed attempt's packed record (layout 2).
local ATT_KEYS = { 'gen', 'res', 'exec', 'worker', 'reserved', 'auth', 'fin', 'outcome', 'disp', 'reason', 'elapsed', 'delay', 'next' }
local ATT_TEXT = { worker = true, outcome = true, disp = true, reason = true }
function L.attempt_record(j, outcome, state, reason, elapsed, delay, eligible)
  local v = { gen = j.gen, res = j.rcount, exec = j.aauth and j['g:' .. j.gen .. ':started'] or nil, worker = j.worker, reserved = j.ares,
    auth = j.aauth, fin = NOWS, outcome = outcome, disp = state, reason = reason, elapsed = elapsed and L.S(elapsed),
    delay = delay and L.S(delay), next = eligible and L.S(eligible) }
  local parts = {}
  for i, k in ipairs(ATT_KEYS) do
    local x = v[k]
    parts[i] = x == nil and 'null' or (ATT_TEXT[k] and q(x) or x)
  end
  return '[' .. concat(parts, ',') .. ']'
end

-- The after-image of one planned finish; returns the result's values (U.finish_job's v).
function L.finish_write(p)
  local j, lease, state, reason, eligible = p.j, p.lease, p.state, p.reason, p.eligible
  local id, att, old = j.id, lease.attempt, j.state
  local a = 'a:' .. att .. ':'
  local terminal = TERMINAL[state]
  L.jw(j, 'a:' .. att, L.attempt_record(j, p.outcome, state, reason, p.elapsed, p.delay, eligible))
  L.jw(j, 'ares', nil)
  L.jw(j, 'aauth', nil)
  L.jw(j, a .. 'error', p.err)
  if eligible then L.jw(j, 'eligible', L.S(eligible)) end
  L.jw(j, 'attempt', nil)
  L.jw(j, 'worker', nil)
  L.jw(j, 'token', nil)
  L.jw(j, 'lease', nil)
  L.jw(j, 'terminalat', terminal and NOWS or nil)
  L.jw(j, 'reason', reason)
  L.jw(j, 'rev', p.rev)
  L.jw(j, 'updated', NOWS)
  L.jw(j, 'state', state)
  if terminal then L.jw(j, 'es', ENDED_ROW(j, L.blt)) end
  -- U.set_state from running. A running job is in no ready set and not in idx:terminal (every state change goes through
  -- U.set_state), so the generic path's removals from those change nothing and are not sent.
  L.zrem('idx:created:s:' .. old, id)
  L.zadd('idx:created:s:' .. state, j.created, id)
  if state == 'retrying' then
    L.zadd('ready:' .. j.queue .. ':' .. j.priority, j.eligible, id)
    L.zadd('cand:' .. j.queue .. ':' .. j.priority .. ':' .. L.tuple_key(j.name, j.pver, j.profile, j.profver), j.eligible, id)
  end
  L.zrem('leases', id)
  if terminal then L.zadd('idx:terminal', tonumber(j.created) > NOW and j.created or NOWS, id) end
  if terminal and j.akey then
    local f = j.name .. '\0' .. j.akey
    if redis.call('HGET', P .. 'keys:active', f) == id then L.hdel('keys:active', f) end
  end
  local g = tonumber(j.gen)
  L.event('attempt_finished', id, att, '{"disposition":' .. q(state) .. (eligible and ',"eligibleAt":' .. sformat('%d', eligible) or '')
    .. ',"generation":' .. sformat('%d', g) .. ',"outcome":' .. q(p.outcome) .. (reason and ',"terminalReason":' .. q(reason) or '') .. '}')
  if p.usage then L.jw(j, a .. 'usage', p.usage) end
  return { att = att, outcome = p.outcome, state = state, elig = eligible and L.S(eligible), gen = j.gen, job = id,
    delay = p.delay and L.S(p.delay), rev = p.rev, reason = reason }
end

function L.finish_compact(v) return '{"~":1,"f":' .. L.texts(v, L.FKEYS) .. '}' end

-- ------------------------------------------------------------------ FinishMany items (U.finish_items with U.finish_job), in two halves

-- The plans of the finish items at ARGS(base) (n, then per item: command id, fingerprint, NotAfter ms, body JSON, retry draw, hint),
-- or nil to hand over: at most max items, every one a first send (no receipt yet, deadline not passed and within a minute, no hint),
-- bodies of at most limit bytes in all, distinct commands and jobs, and each a finish by the lease's owner of a job with no scope.
function L.finish_items_plan(base, max, limit)
  local n = tonumber(ARGS(base))
  if not n or n < 1 or n > max then return nil end
  local plans, cmds, jobs, bytes = {}, {}, {}, 0
  for i = 1, n do
    local b = base + 1 + (i - 1) * 6
    local cmd, fp, na, body = ARGS(b), ARGS(b + 1), tonumber(ARGS(b + 2)), ARGS(b + 3)
    bytes = bytes + #body
    -- A hint marks a resend: the generic path looks its receipt up and keeps writing it in the per-item form.
    if cmds[cmd] or not na or NOW >= na or na - NOW > 60000 or bytes > limit or ARGS(b + 5) ~= ''
      or redis.call('HEXISTS', P .. 'rcpt:' .. cmd, 'cls') == 1 then
      return nil
    end
    cmds[cmd] = true
    local p = L.finish_plan(cjson.decode(body), tonumber(ARGS(b + 4)))
    if not p or jobs[p.j.id] then return nil end
    jobs[p.j.id] = true
    p.cmd, p.fp, p.na = cmd, fp, na
    plans[i] = p
  end
  return plans
end

-- The after-image of the planned items and their receipts (one key per call, rcpt:<call>:f, 22 §3.2); returns the reply items' texts.
function L.finish_items_write(plans)
  local items, retain = {}, 0
  for i, p in ipairs(plans) do
    local v = L.finish_write(p)
    local text = L.finish_text(v)
    L.hset('rcpt:' .. CMD .. ':f', p.cmd, '1|' .. p.fp .. '|' .. sformat('%d', p.na) .. '|' .. NOWS .. '|' .. L.finish_compact(v))
    if p.na > retain then retain = p.na end
    items[i] = '{"code":null,"commandId":' .. q(p.cmd) .. ',"decidedAt":' .. NOWS .. ',"effect":"Applied","replayed":false,"result":' .. text
      .. ',"status":"Applied"}'
  end
  L.zadd('rcpt:exp:durable', sformat('%d', retain + 86400000), CMD .. ':f')
  return items
end

-- ------------------------------------------------------------------ claim (U.reserve_and_begin with U.reserve_job and U.begin_job), in two halves

-- The claim at ARGS(1..10) (reads only): its plan, false for NoWork, or nil to hand over. Decided here: candidates with no
-- concurrency or rate scope, no cancel request and execution budget left (every item a plain Applied one).
function L.claim_plan()
  local leaseMs = tonumber(ARGS(4))
  if not leaseMs or leaseMs <= 0 then return nil end
  local queue, priority = ARGS(2), ARGS(3)
  local qrow = redis.call('HGET', P .. 'queues', queue)
  if not qrow or cjson.decode(qrow).paused then return nil end

  -- U.candidates: due entries of the lane with a supported contract, in (eligible_at, job_id) order after the cursor.
  local contracts = {}
  for _, c in ipairs(cjson.decode(ARGS(8))) do contracts[c[1] .. '\0' .. L.S(c[2]) .. '\0' .. c[3] .. '\0' .. L.S(c[4])] = true end
  local limit = tonumber(ARGS(9))
  local afterAt = ARGS(6) ~= '' and tonumber(ARGS(6)) or nil
  local afterJob = ARGS(7)
  local key = P .. 'ready:' .. queue .. ':' .. priority
  local cands, jobs, offset, examined = {}, {}, 0, 0
  local min = afterAt and L.S(afterAt) or '-inf'
  -- L3 contract index (U.candidates): one decoding tuple and a first visit read that tuple's own ready set, cut at the entry the paging
  -- loop below would stop at, so the same ids come back in the same order. The job is still read and checked before it is taken.
  local only = next(contracts)
  if only and not next(contracts, only) and not afterAt then
    local first = math.min(100, limit + 4)
    local visible = first + 100 * math.ceil((5000 - first) / 100)
    local fence = redis.call('ZRANGE', key, visible - 1, visible - 1, 'WITHSCORES')
    local page = redis.call('ZRANGE', P .. 'cand:' .. queue .. ':' .. priority .. ':' .. L.nul_tuple_key(only), '-inf', NOWS, 'BYSCORE', 'LIMIT', 0, limit, 'WITHSCORES')
    for i = 1, #page, 2 do
      local id, score = page[i], tonumber(page[i + 1])
      local past, orphan = false, false
      if fence[1] then
        local fs = tonumber(fence[2])
        if score > fs then
          past = true
        elseif score == fs then
          local rank = redis.call('ZRANK', key, id)
          if rank == false then orphan = true elseif rank >= visible then past = true end -- an entry missing from the lane cannot be claimed: skipped, not a script error
        end
      end
      if past then break end
      if not orphan then
        local j = L.job(id)
        if (j.state == 'pending' or j.state == 'retrying')
          and contracts[(j.name or '') .. '\0' .. (j.pver or '') .. '\0' .. (j.profile or '') .. '\0' .. (j.profver or '')] then
          cands[#cands + 1] = id
          jobs[#jobs + 1] = j
        end
      end
    end
    examined = 5000
  end
  while #cands < limit and examined < 5000 do
    local page = redis.call('ZRANGE', key, min, NOWS, 'BYSCORE', 'LIMIT', offset, offset == 0 and math.min(100, limit + 4) or 100, 'WITHSCORES')
    if #page == 0 then break end
    offset = offset + #page / 2
    for i = 1, #page, 2 do
      local id, score = page[i], tonumber(page[i + 1])
      examined = examined + 1
      if not (afterAt and score == afterAt and not L.blt(afterJob, id)) then
        -- The whole job is read here (U.candidates reads five fields, then U.reserve_job the job): most candidates are claimed.
        local j = L.job(id)
        if (j.state == 'pending' or j.state == 'retrying')
          and contracts[(j.name or '') .. '\0' .. (j.pver or '') .. '\0' .. (j.profile or '') .. '\0' .. (j.profver or '')] then
          cands[#cands + 1] = id
          jobs[#jobs + 1] = j
          if #cands >= limit then break end
        end
      end
    end
  end
  if #cands == 0 then return false end
  if #cands > 64 then return nil end

  local tokens, entropy = cjson.decode(ARGS(5)), cjson.decode(ARGS(10))
  local worker = ARGS(1)
  local lease = L.S(NOW + leaseMs)
  local vs, bs = {}, {}
  for i, id in ipairs(cands) do
    local j = jobs[i]
    local gen = j.gen
    local token, ent = tokens[i], entropy[i]
    local started, max = tonumber(j['g:' .. (gen or '') .. ':started']), tonumber(j['g:' .. (gen or '') .. ':max'])
    if not (j.state == 'pending' or j.state == 'retrying') or (j.scopes and j.scopes ~= '') or (j.rates and j.rates ~= '') or j.cancelat
      or not gen or not started or not max or started >= max or type(token) ~= 'string' or type(ent) ~= 'string'
      or not string.match(ent, '^%x%x%x%x') or not j.created
      or type(j.name) ~= 'string' or type(j.profile) ~= 'string' or type(j.queue) ~= 'string' or type(j.priority) ~= 'string' then
      return nil
    end
    -- U.uuid7: a UUIDv7 at the decision time from the client's entropy.
    local att = sformat('%012x', NOW) .. '7' .. ssub(ent, 1, 3) .. sformat('%x', (tonumber(ssub(ent, 4, 4), 16) % 4) + 8) .. ssub(ent, 5, 19)
    local number, rrev = L.inc(j.rcount), L.inc(j.rev)
    local brev, xnum, txnum = rrev and L.inc(rrev), L.inc(j['g:' .. gen .. ':started']), L.inc(j.xcount)
    if not (number and brev and xnum and txnum) or j['a:' .. att] or j.ares or j.aauth then return nil end
    vs[i] = { job = id, gen = gen, rrev = rrev, att = att, worker = worker, token = token, lease = lease, rnum = number, name = j.name,
      pver = j.pver, profile = j.profile, profver = j.profver, queue = j.queue, priority = j.priority, elig = j.eligible,
      timeout = j['g:' .. gen .. ':timeout'], maxun = j['g:' .. gen .. ':maxun'], max = j['g:' .. gen .. ':max'], retry = j['g:' .. gen .. ':retry'],
      uretry = j['g:' .. gen .. ':uretry'] }
    bs[i] = { brev = brev, xnum = xnum, txnum = txnum, auth = NOWS }
  end
  return { cands = cands, jobs = jobs, vs = vs, bs = bs, worker = worker, lease = lease }
end

-- The after-image of reserve then begin for each planned job (fields written once with their final values); returns the reply items'
-- texts, the compact receipt's list texts and the payload rows' known fields.
function L.claim_write(c)
  local items, packed, known = {}, {}, {}
  local vs, bs, worker, lease = c.vs, c.bs, c.worker, c.lease
  for i, j in ipairs(c.jobs) do
    local v, b, id, gen = vs[i], bs[i], j.id, j.gen
    local old = j.state
    L.hset('attempts', v.att, id)
    L.jw(j, 'ares', NOWS)
    L.jw(j, 'rcount', v.rnum)
    L.jw(j, 'rev', b.brev)
    L.jw(j, 'attempt', v.att)
    L.jw(j, 'worker', worker)
    L.jw(j, 'token', v.token)
    L.jw(j, 'lease', lease)
    L.jw(j, 'updated', NOWS)
    L.jw(j, 'state', 'running')
    L.jw(j, 'g:' .. gen .. ':started', b.xnum)
    L.jw(j, 'g:' .. gen .. ':unstarted', '0')
    L.jw(j, 'xcount', b.txnum)
    L.jw(j, 'aauth', NOWS)
    -- U.set_state(reserved) then U.set_state(running): the net index changes. The generic path also removes the job from
    -- idx:created:s:reserved and idx:terminal; a pending or retrying job is in neither (every state change goes through U.set_state),
    -- so those removals change nothing and are not sent.
    L.zrem('idx:created:s:' .. old, id)
    L.zadd('idx:created:s:running', j.created, id)
    L.zrem('ready:' .. j.queue .. ':' .. j.priority, id)
    L.zrem('cand:' .. j.queue .. ':' .. j.priority .. ':' .. L.tuple_key(j.name, j.pver, j.profile, j.profver), id)
    L.zadd('leases', lease, id)
    L.event_rs(id, v.att, sformat('%d', tonumber(gen)), v.rnum, sformat('%d', tonumber(b.xnum)))
    items[i] = L.claim_text(i - 1, v, b)
    local pv, pb = vs[i - 1], bs[i - 1]
    packed[i] = '[' .. (i - 1) .. ',' .. L.texts(v, L.RKEYS, pv) .. ',' .. L.texts(b, L.BKEYS, pb) .. ']'
    known[id] = { j.headers or false, j.created or false }
  end
  return items, packed, known
end
