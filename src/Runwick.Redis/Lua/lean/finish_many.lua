-- FinishMany/1, lean path: every item a first send (no receipt yet, deadline not passed and within a minute) and a finish by the
-- lease's owner of a job with no concurrency scope (U.finish_items with U.finish_job). The items' receipts are one key per call,
-- rcpt:<call>:f (22 §3.2). ARGS: 1 n, then per item: command id, fingerprint, NotAfter ms, body JSON, retry draw, hint.
local m = L.frame()
if not m then return GENERIC() end
local plans = L.finish_items_plan(1, 64, 262144)
if not plans then return GENERIC() end
local items = L.finish_items_write(plans)
if not L.can_commit(m) then return GENERIC() end
local reply = L.reply('{"items":[' .. concat(items, ',') .. ']}')
L.commit(m, reply)
return L.with_payloads(reply, nil, nil)
