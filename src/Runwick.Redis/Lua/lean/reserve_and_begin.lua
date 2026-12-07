-- ReserveAndBegin/1, lean path: a claim whose candidates have no concurrency or rate scope, no cancel request and execution budget
-- left (U.reserve_and_begin with U.reserve_job and U.begin_job, every item a plain Applied one). NoWork is answered here too.
local m = L.frame()
if not m then return GENERIC() end
local c = L.claim_plan()
if c == nil then return GENERIC() end
if not c then return { 'R', 'NoWork', 'N', '0', 'no_work', '', NOWS, '', '', '', '', '' } end
if not L.can_commit(m) then return GENERIC() end
local items, packed, known = L.claim_write(c)
if FP ~= '' then L.receipt(CMD, CLS, OP, FP, NOT_AFTER, FLOOR, '{"~":1,"c":[' .. concat(packed, ',') .. ']}') end
local reply = L.reply('{"items":[' .. concat(items, ',') .. ']}')
L.commit(m, reply)
return L.with_payloads(reply, c.cands, known)
