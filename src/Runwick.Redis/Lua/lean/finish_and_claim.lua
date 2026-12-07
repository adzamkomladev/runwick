-- FinishAndClaim, lean path (opt-in, 05 §12.7): FinishMany/1's lean items, then ReserveAndBegin/1's lean claim, decided together as
-- the generic body does (U.finish_items, then U.reserve_and_begin, one intent). The claim reads the store as it was before the finishes,
-- as U.candidates does: a finished job was running, so it is in no ready set and cannot be a candidate. At most 32 finishes, 32 claimed
-- jobs and 64 KiB of finish bodies (the store sends at most 32 of each), so the generic path would project the call directly as well.
-- ARGS: 1 to 11 as ReserveAndBegin/1, 12 n, then per item as FinishMany/1.
local m = L.frame()
if not m then return GENERIC() end
local limit = tonumber(ARGS(9))
if not limit or limit > 32 then return GENERIC() end
local plans = L.finish_items_plan(12, 32, 65536)
if not plans then return GENERIC() end
local c = L.claim_plan()
if c == nil then return GENERIC() end
local finished = L.finish_items_write(plans)
if c then
  local items, packed, known = L.claim_write(c)
  if not L.can_commit(m) then return GENERIC() end
  -- The claim's receipt holds only the claim, so a plain ReserveAndBegin resend of the command replays it.
  if FP ~= '' then L.receipt(CMD, CLS, OP, FP, NOT_AFTER, FLOOR, '{"~":1,"c":[' .. concat(packed, ',') .. ']}') end
  local reply = L.reply('{"finished":[' .. concat(finished, ',') .. '],"items":[' .. concat(items, ',') .. ']}')
  L.commit(m, reply)
  return L.with_payloads(reply, c.cands, known)
end
-- NoWork: the finishes are still applied and the claim's status travels in the reply (no claim receipt).
if not L.can_commit(m) then return GENERIC() end
local reply = L.reply('{"claim":{"blocked":null,"code":"no_work","resumeAt":null,"resumeJob":null,"status":"NoWork"},"finished":['
  .. concat(finished, ',') .. ']}')
L.commit(m, reply)
return L.with_payloads(reply, nil, nil)
