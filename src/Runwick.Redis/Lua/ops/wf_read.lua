-- WorkflowRead (24 §15, 22 §4.6) on the read path, no receipt. ARGS: 1 n, then n commands of 4 values (kind, key, a, b), keys
-- under the application's prefix and only wf:* or job:*:
--   H key       → HGETALL key
--   G key field → HGET key field (nil when absent)
--   L key from limit → the members after from (exclusive, '' = first) of a lexical sorted set, ascending, at most limit
--   R key prefix limit → the members starting with prefix, descending, at most limit
--   S key cursor count → HSCAN key cursor COUNT count
-- Reply: OK now (server clock in microseconds) rev result... | CLOSED rev | NONE code | RECOVERING guard. One call is one consistent
-- revision.
local g, m = U.read_gate()
if g then return g end
local out = { 'OK', t0[1] .. string.format('%06d', tonumber(t0[2])), m.rev or '0' }
local n = tonumber(ARGS(1))
for i = 1, n do
  local b = 2 + 4 * (i - 1)
  local kind, key, a, c = ARGS(b), ARGS(b + 1), ARGS(b + 2), ARGS(b + 3)
  if string.sub(key, 1, 3) ~= 'wf:' and string.sub(key, 1, 4) ~= 'job:' then return { 'NONE', 'invalid_key' } end
  local k = P .. key
  if kind == 'H' then
    out[#out + 1] = redis.call('HGETALL', k)
  elseif kind == 'G' then
    out[#out + 1] = redis.call('HGET', k, a)
  elseif kind == 'L' then
    out[#out + 1] = redis.call('ZRANGE', k, a == '' and '-' or '(' .. a, '+', 'BYLEX', 'LIMIT', 0, tonumber(c))
  elseif kind == 'R' then
    out[#out + 1] = redis.call('ZRANGE', k, '[' .. a .. '\255', '[' .. a, 'BYLEX', 'REV', 'LIMIT', 0, tonumber(c))
  elseif kind == 'S' then
    out[#out + 1] = redis.call('HSCAN', k, a, 'COUNT', tonumber(c))
  else
    return { 'NONE', 'invalid_request' }
  end
end
return out
