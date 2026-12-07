-- Dispatch/1 and DispatchMany/1, lean path: every item creates a new job in a registered queue with no active or window key and no
-- concurrency or rate scope, and no actor (U.dispatch_core with only its job writes; ManagementDispatch stays generic). The keys are
-- touched in the order U.dispatch_core, U.run and U.flush_events touch them (jobs in ascending id: job, payload, the created indexes,
-- job types, ready and typed sets; then the receipt; then the event pack), so the op list and its write positions are the generic
-- ones. A call the generic commit would not publish in one direct projection goes to GENERIC(), as does every other shape.
-- ARGS: 1 continueOnConflict, 2 many, 3 created reason, 4 actor JSON ('' = none), 5 n, then per item: item JSON, payload bytes.
local c = AC('chunk', C0)
local m = L.frame()
c = AC('frame', c)
if not m then return GENERIC() end
local many, n = ARGS(2) == '1', tonumber(ARGS(5))
if (OP ~= 'Dispatch' and OP ~= 'DispatchMany') or ARGS(4) ~= '' or not n or n < 1 or (not many and n ~= 1) then return GENERIC() end
local null = cjson.null
c = AC('head', c)
local items, seen, queues, types = {}, {}, {}, {}
for i = 1, n do
  c = OC()
  local it = cjson.decode(ARGS(4 + 2 * i))
  c = AC('decode', c)
  local id, p, nb, timeout, queue, name = it.jobId, it.policy, it.notBefore, nil, it.queue, it.name
  if type(p) == 'table' then timeout = p.timeout end
  if type(id) ~= 'string' or id == '' or sfind(id, '[|\n]') or seen[id] or (it.akey ~= nil and it.akey ~= null)
    or (it.wkey ~= nil and it.wkey ~= null) or type(it.scopes) ~= 'table' or #it.scopes > 0 or type(it.rates) ~= 'table' or #it.rates > 0
    or type(p) ~= 'table' or type(name) ~= 'string' or type(it.profile) ~= 'string' or type(queue) ~= 'string'
    or type(it.priority) ~= 'string' or type(it.headers) ~= 'string' or type(it.pver) ~= 'number' or type(it.profver) ~= 'number'
    or type(p.maxExec) ~= 'number' or type(p.maxUn) ~= 'number' or type(p.retry) ~= 'string' or type(p.uretry) ~= 'string'
    or (timeout ~= nil and timeout ~= null and type(timeout) ~= 'number') or (nb ~= nil and nb ~= null and type(nb) ~= 'number') then
    return GENERIC()
  end
  c = AC('validate', c)
  local registered = queues[queue]
  if registered == nil then
    registered = redis.call('HEXISTS', P .. 'queues', queue) == 1
    queues[queue] = registered
  end
  -- An unregistered queue or a stored job under this id: the generic refusal (queue_not_registered, id_collision).
  c = AC('hexists', c)
  if not registered or redis.call('EXISTS', P .. 'job:' .. id) == 1 then return GENERIC() end
  c = AC('exists', c)
  seen[id] = true
  local f = queue .. '\0' .. name
  local t = types[f]
  if not t then
    local stored = tonumber(redis.call('HGET', P .. 'jobtypes', f) or '0')
    if not stored or stored < 0 then return GENERIC() end
    t = { stored }
    types[f] = t
  end
  c = AC('hget', c)
  t[1] = t[1] + 1
  it.f = f
  it.timeout = timeout ~= null and timeout or nil
  it.e = sformat('%d', (nb ~= nil and nb ~= null and nb > NOW) and nb or NOW)
  it.payload = ARGS(5 + 2 * i)
  items[i] = it
  c = AC('item_rest', c)
end
c = OC()

-- The result, the events (items in order) and the job writes (ascending job id), each item decoded once above.
local results = {}
for i, it in ipairs(items) do
  local id, qid = it.jobId, q(it.jobId)
  results[i] = many and ('{"disposition":"Created","jobId":' .. qid .. ',"match":"None","ordinal":' .. (i - 1) .. ',"policyDrift":false}')
    or ('{"disposition":"Created","jobId":' .. qid .. ',"match":"None","policyDrift":false}')
  L.event('dispatched', id, '', '{"generation":1,"ordinal":' .. (i - 1) .. ',"priority":' .. q(it.priority) .. ',"queue":' .. q(it.queue) .. '}')
end
c = AC('results_events', c)
if not L.can_commit(m) then return GENERIC() end
local byJob = items
if n > 1 then
  byJob = {}
  local hex = true
  for i = 1, n do
    local id = items[i].jobId
    byJob[i] = items[i]
    if hex and (#id ~= 32 or sfind(id, '[^0-9a-f]')) then hex = false end
  end
  if hex then
    -- Every id is 32 lowercase hex digits (the client's form): four 8-digit numbers per id, compared in turn, give the byte order
    -- (U.blt) without a Lua loop over the bytes of each pair; 8 digits fit any unsigned long, so tonumber is exact.
    for i = 1, n do
      local it = items[i]
      local id = it.jobId
      it.k1, it.k2, it.k3, it.k4 = tonumber(ssub(id, 1, 8), 16), tonumber(ssub(id, 9, 16), 16), tonumber(ssub(id, 17, 24), 16),
        tonumber(ssub(id, 25, 32), 16)
    end
    table.sort(byJob, function(a, b)
      if a.k1 ~= b.k1 then return a.k1 < b.k1 end
      if a.k2 ~= b.k2 then return a.k2 < b.k2 end
      if a.k3 ~= b.k3 then return a.k3 < b.k3 end
      return a.k4 < b.k4
    end)
  else
    local blt = L.blt
    table.sort(byJob, function(a, b) return blt(a.jobId, b.jobId) end)
  end
end
c = AC('sort', c)
local reason = ARGS(3)
for _, it in ipairs(byJob) do
  local id, p, e, queue, priority, name, profile = it.jobId, it.policy, it.e, it.queue, it.priority, it.name, it.profile
  local pver, profver = sformat('%d', it.pver), sformat('%d', it.profver)
  local k = 'job:' .. id
  -- U.JOB_FIELDS with this shape's values (no akey); g:1:timeout last, as field order in one HSET changes nothing stored.
  local job = { 'H', k, 'created', NOWS, 'eligible', e, 'g:1:created', NOWS, 'g:1:max', sformat('%d', p.maxExec), 'g:1:maxun',
    sformat('%d', p.maxUn), 'g:1:reason', reason, 'g:1:retry', p.retry, 'g:1:started', '0', 'g:1:unstarted', '0', 'g:1:uretry', p.uretry,
    'gen', '1', 'headers', it.headers, 'name', name, 'penc', '1', 'priority', priority, 'profile', profile, 'profver', profver, 'pver', pver,
    'queue', queue, 'rates', '', 'rcount', '0', 'rev', '1', 'scopes', '', 'state', 'pending', 'updated', NOWS, 'xcount', '0' }
  if it.timeout then
    job[#job + 1] = 'g:1:timeout'
    job[#job + 1] = sformat('%d', it.timeout)
  end
  c = AC('jobtable', c)
  L.put(k, job)
  L.put('pay:' .. id, { 'S', 'pay:' .. id, it.payload })
  L.zadd('idx:created', NOWS, id)
  L.zadd('idx:created:q:' .. queue, NOWS, id)
  L.zadd('idx:created:s:pending', NOWS, id)
  local t = types[it.f]
  if t then
    L.hset('jobtypes', it.f, sformat('%d', t[1])) -- the count after every job of this command (U.jobtype once per job)
    types[it.f] = nil
  end
  c = AC('put_zadd', c)
  L.zadd('ready:' .. queue .. ':' .. priority, e, id)
  L.zadd('cand:' .. queue .. ':' .. priority .. ':' .. L.tuple_key(name, pver, profile, profver), e, id)
  c = AC('ready_cand', c)
end
local text = many and '{"items":[' .. concat(results, ',') .. ']}' or results[1]
if FP ~= '' then
  local k, retain = 'rcpt:' .. CMD, sformat('%d', NOT_AFTER + FLOOR)
  L.put(k, { 'H', k, 'cls', CLS, 'code', '', 'decided', NOWS, 'detail', '', 'fp', FP, 'notafter', sformat('%d', NOT_AFTER), 'op', OP,
    'result', text, 'retain', retain, 'status', 'Applied', 'ver', '1' })
  L.zadd('rcpt:exp:' .. CLS, retain, CMD)
end
c = AC('receipt_text', c)
local reply = L.reply(text)
local ops = L.seal(m)
c = AC('seal', c)

-- The generic commit's limits (prelude.lua commit, inline_budget, packed_bound with build_ops' byte sums): published here only when
-- it would publish the same ops in one direct projection.
local rev = L.inc(m.rev or '0')
local keys, args, bytes = 0, 0, 128 + 5 + #CMD + #OP + #rev + #NOWS + 36 + 5
for i = 1, #reply do bytes = bytes + #reply[i] + 9 end
for _, op in ipairs(ops) do
  local s = op[2]
  if s ~= 'meta' and ssub(s, 1, 5) ~= 'cand:' then keys = keys + 1 end
  bytes = bytes + (#op[1] == 2 and 16 or 15) + #s + 9
  for i = 3, #op do bytes = bytes + #op[i] + 9 end
  args = args + #op - 2
end
if bytes > 4194304 or (#ops > 100 and (OP ~= 'DispatchMany' or #ops > 256 or keys > 230 or bytes > 524288 or args > 8192)) then
  return GENERIC()
end
c = AC('limits', c)
L.commit(m, reply, ops)
c = AC('commit', c)
local R = L.with_payloads(reply, nil, nil)
c = AC('with_payloads', c)
return FIN(R)
