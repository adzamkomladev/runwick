-- Dispatch/1, DispatchMany/1, ManagementDispatch/1 (04 §7.2, 19 §6.2). ARGS: 1 continueOnConflict, 2 many, 3 created reason,
-- 4 actor JSON ('' = none), 5 n, then ITEM_ARGS (16) values per item, as RedisStore.AddItemArgs sends them: 1 job id, 2 name,
-- 3 payload version, 4 serializer profile, 5 profile version, 6 queue, 7 priority, 8 not-before ('' = none), 9 headers, 10 max executions,
-- 11 max unstarted abandonments, 12 timeout ('' = none), 13 retry, 14 unstarted retry, 15 extra ('' = no uniqueness key, scope or rate;
-- else JSON {akey, wkey, wms, biz, pol, scopes, rates}), 16 payload bytes. Integers are decimal text, stored as sent.
local ITEM_ARGS = 16
local M = {}
function M.decide()
  local n = tonumber(ARGS(5))
  local items = {}
  for i = 1, n do
    local b = 5 + ITEM_ARGS * (i - 1)
    local timeout, extra = ARGS(b + 12), ARGS(b + 15)
    local it = { jobId = ARGS(b + 1), name = ARGS(b + 2), pver = ARGS(b + 3), profile = ARGS(b + 4), profver = ARGS(b + 5), queue = ARGS(b + 6),
      priority = ARGS(b + 7), notBefore = tonumber(ARGS(b + 8)), headers = ARGS(b + 9),
      policy = { maxExec = ARGS(b + 10), maxUn = ARGS(b + 11), timeout = timeout ~= '' and timeout or nil, retry = ARGS(b + 13), uretry = ARGS(b + 14) },
      scopes = {}, rates = {}, payload = ARGS(b + 16) }
    if extra ~= '' then
      local e = cjson.decode(extra)
      it.akey, it.wkey, it.wms, it.biz, it.pol, it.scopes, it.rates = e.akey, e.wkey, e.wms, e.biz, e.pol, e.scopes, e.rates
    end
    items[i] = it
  end
  local actor = ARGS(4) ~= '' and cjson.decode(ARGS(4)) or nil
  local refused, results = U.dispatch_core(items, ARGS(1) == '1', ARGS(3), actor and actor.subject or nil)
  if refused then return refused end
  if ARGS(2) == '1' then return U.applied({ items = results }) end
  local r = results[1]
  r.ordinal = nil
  if actor then
    local j = U.job(r.jobId)
    U.audit('Dispatch', actor, { targetKind = 'job', targetId = U.uuid_text(r.jobId), resultingRevision = U.raw(j.rev),
      details = { jobName = j.name, queue = j.queue, disposition = string.lower(r.disposition) } })
    return U.applied({ dispatch = r, generation = U.raw(j.gen), revision = U.raw(j.rev), queue = j.queue })
  end
  return U.applied(r)
end
return U.run(M)
