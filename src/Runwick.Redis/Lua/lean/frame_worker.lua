-- The lean frame's helpers that only the worker paths (claim, finish, FinishMany, renew) use: appended after frame.lua in their
-- scripts and in the Functions library, never in the lean add's script. Same chunk as frame.lua, so its locals (q, rec, REC, JR,
-- EV, NOW, P, sformat, ...) are in scope here.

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

function L.hdel(k, f)
  local r = rec(k)
  local op = r.del
  if not op then
    op = { 'HD', k }
    r.del = op
  end
  op[#op + 1] = f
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
