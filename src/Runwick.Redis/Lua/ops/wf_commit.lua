-- WorkflowCommit (24 §15): one workflow transition as one script. The client decided it on what it read (wf_read.lua); the guards
-- prove nothing it read has changed since (each run's cas field, the owner field as the ownership fence, a binding), otherwise the
-- script answers workflow_conflict with no effect and the client reads and decides again. Then, all or nothing: the current
-- activation job's finish (its Finish/1 receipt included, so the worker observes it as a staged completion, 08 §8.2), the new jobs
-- (activations, timers, children) through the dispatch core, and the workflow after-images.
-- ARGS: 1 refusal ('' or JSON {status, code, detail}: answered after the guards, writing nothing), 2 result JSON, 3 finish body JSON
-- ('' = none), 4 retry draw, 5 finish command id, 6 finish fingerprint hex, 7 finish NotAfter ms, 8 finish retention class,
-- 9 finish retention floor ms, 10 guard count g, then g × (key, field, expected; '' = absent; a job:<id> key with field '@live' is
-- the lease fence: the job is running under attempt <expected> with an unexpired lease, 24 §2.3), then write count w, then w × (op, key,
-- a, b): H key field value | HD key field | Z key member (score 0, lexical index) | ZR key member | D key | A wf:audit action row-JSON
-- (a management audit row, U.audit); then item count n and
-- n × 16 dispatch item values as ops/dispatch.lua reads them (RedisStore.AddItemArgs).
local ITEM_ARGS = 16
local RECEIPT_FIELDS = { 'cls', 'code', 'decided', 'detail', 'fp', 'notafter', 'op', 'result', 'retain', 'status', 'ver' }
local M = {}
local function wf(k) return string.sub(k, 1, 3) == 'wf:' end
local function jobkey(k) return string.sub(k, 1, 4) == 'job:' end
local function dashed(h) return string.sub(h, 1, 8) .. '-' .. string.sub(h, 9, 12) .. '-' .. string.sub(h, 13, 16) .. '-' .. string.sub(h, 17, 20) .. '-' .. string.sub(h, 21) end
local function replace(text, from, to)
  local out, i = {}, 1
  while true do
    local a, b = string.find(text, from, i, true)
    if not a then break end
    out[#out + 1] = string.sub(text, i, a - 1)
    out[#out + 1] = to
    i = b + 1
  end
  out[#out + 1] = string.sub(text, i)
  return table.concat(out)
end
function M.decide()
  local at = 11
  for _ = 1, tonumber(ARGS(10)) do
    local k, f, v = ARGS(at), ARGS(at + 1), ARGS(at + 2)
    at = at + 3
    if jobkey(k) and f == '@live' then
      -- The activation's attempt still holds its job: an attempt whose lease expired neither claims nor writes (24 §2.3).
      local j = U.job(string.sub(k, 5))
      if not j or j.state ~= 'running' or j.attempt ~= v or not (tonumber(j.lease or '0') > NOW) then
        return U.noeffect('StaleLease', 'workflow_ownership_lost')
      end
    elseif not wf(k) and not jobkey(k) then return U.noeffect('InvalidRequest', 'invalid_key')
    elseif (U.hget(k, f) or '') ~= v then return U.noeffect('VersionConflict', 'workflow_conflict') end
  end
  if ARGS(1) ~= '' then
    local r = cjson.decode(ARGS(1))
    return U.noeffect(r.status, r.code, { detail = U.nn(r.detail) })
  end
  local writes = {}
  for i = 1, tonumber(ARGS(at)) do
    local b = at + 1 + 4 * (i - 1)
    writes[i] = { ARGS(b), ARGS(b + 1), ARGS(b + 2), ARGS(b + 3) }
    if not wf(writes[i][2]) then return U.noeffect('InvalidRequest', 'invalid_key') end
  end
  at = at + 1 + 4 * #writes
  local items = {}
  for i = 1, tonumber(ARGS(at)) do
    local b = at + ITEM_ARGS * (i - 1)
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

  -- The activation's own job first: a stale attempt (lease lost, job finished) refuses the whole transition before any write.
  local fin
  if ARGS(3) ~= '' then
    -- The staged Finish is a command of its own: past its deadline it is not applied, whatever the outer call's deadline (08 §8.1).
    if NOW >= tonumber(ARGS(7)) then return U.noeffect('CommandExpired', 'command_expired') end
    fin = U.finish_job(cjson.decode(ARGS(3)), tonumber(ARGS(4)))
    if fin.effect ~= 'A' then return fin end
  end
  if #items > 0 then
    local refused, results = U.dispatch_core(items, false, 'initial', nil)
    if refused then return refused end
    -- A child job that reused an existing job (a uniqueness selector, 24 §9) is linked under the job that exists: the client wrote
    -- the proposed ID into the link and the wait. One job answers one wait, so a job already linked to another wait is refused.
    for _, r in ipairs(results or {}) do
      local proposed = items[r.ordinal + 1] and items[r.ordinal + 1].jobId
      if r.jobId and proposed and r.jobId ~= proposed then
        for _, x in ipairs(writes) do
          if x[2] == 'wf:kids' and x[3] == proposed then
            if U.hget('wf:kids', r.jobId) then return U.noeffect('InvalidState', 'workflow_child_reused') end
            x[3] = r.jobId
          elseif string.sub(x[2], 1, 3) == 'wf:' and string.sub(x[2], -2) == ':w' then
            x[4] = replace(x[4], dashed(proposed), dashed(r.jobId))
          end
        end
      end
    end
  end
  for _, x in ipairs(writes) do
    local op, k = x[1], x[2]
    -- Index the actual job ID after uniqueness resolution, in the same commit
    -- as its parent link. Recovery pages this index in lexical order.
    if k == 'wf:kids' then
      if op == 'H' then U.zadd('wf:kids:ix', 0, x[3])
      elseif op == 'HD' then U.zrem('wf:kids:ix', x[3]) end
    elseif #k == 37 and string.sub(k, -2) == ':w' and (op == 'H' or op == 'HD') then
      -- Keep all open waits (including group heads and timers), but only
      -- index closed waits that can retire a signal address. Include the
      -- wait ID so deleting one generation does not remove another witness.
      local function member(raw)
        if not raw then return nil end
        local w = cjson.decode(raw)
        if w.State == 'open' then return 'o' .. x[3] end
        local corr = U.nn(w.CorrelationId)
        if w.Kind == 'member' or (corr and (w.Kind == 'event' or w.Kind == 'read')) then
          local name = U.nn(w.EventName)
          if not name then return nil end
          local value = corr and '1' .. corr or '0'
          return 'r' .. #name .. ':' .. name .. #value .. ':' .. value .. x[3]
        end
      end
      local prior = member(U.hget(k, x[3]))
      local nextMember = member(op == 'H' and x[4])
      if prior ~= nextMember then
        if prior then U.zrem(k .. ':signal', prior) end
        if nextMember then U.zadd(k .. ':signal', 0, nextMember) end
      end
    elseif #k == 37 and string.sub(k, -2) == ':s' and (op == 'H' or op == 'HD') then
      -- Current steps only. Remove the old ordinal on replacement, retirement,
      -- supersession and bounded purge, in the same recoverable write set.
      local old = U.hget(k, x[3])
      local prior = old and cjson.decode(old).Ordinal
      local ordinal = op == 'H' and cjson.decode(x[4]).Ordinal
      if prior ~= ordinal then
        -- Undo markers have ordinal -1. Shift by one so every prefix is
        -- ten digits, including the marker a cursor may resume after.
        if prior then U.zrem(k .. ':ix', string.format('%010d|', prior + 1) .. x[3]) end
        if ordinal then U.zadd(k .. ':ix', 0, string.format('%010d|', ordinal + 1) .. x[3]) end
      end
    end
    if op == 'H' then U.hset(k, x[3], x[4])
    elseif op == 'HD' then U.hset(k, x[3], nil)
    elseif op == 'Z' then U.zadd(k, 0, x[3])
    elseif op == 'ZR' then U.zrem(k, x[3])
    elseif op == 'I' then U.hset(k, x[3], tonumber(U.hget(k, x[3]) or '0') + tonumber(x[4]))
    elseif op == 'D' then U.del(k)
    elseif op == 'A' then
      -- A management audit row (24 §17.3): the actor apart, the fields as the row stores them; the command ID is this call's.
      local row = cjson.decode(x[4])
      local actor = row.actor
      row.actor = nil
      U.audit(x[3], actor, row)
    else return U.noeffect('InvalidRequest', 'invalid_request') end
  end
  if fin then
    -- The finish's own receipt, as Finish/1 stores it (compact result, 22 §3.2): ResolveCommand/1 finds it by its command id.
    local cmd, na, floor = ARGS(5), tonumber(ARGS(7)), tonumber(ARGS(9))
    U.hset_sorted('rcpt:' .. cmd, RECEIPT_FIELDS, { cls = ARGS(8), op = 'Finish', ver = '1', fp = ARGS(6), notafter = U.S(na), retain = U.S(na + floor),
      status = fin.status, code = fin.code, detail = fin.detail, decided = NOWS, result = U.cenc(fin) or fin.rtext }, true)
    U.zadd('rcpt:exp:' .. ARGS(8), na + floor, cmd)
  end
  return U.applied(U.raw(ARGS(2)))
end
return U.run(M)
