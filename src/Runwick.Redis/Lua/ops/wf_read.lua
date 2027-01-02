-- WorkflowRead (24 §15, 22 §4.6) on the read path, no receipt. ARGS: 1 n, then n commands of 4 values (kind, key, a, b), keys
-- under the application's prefix and only wf:* or job:*:
--   H key       → HGETALL key
--   B key field → run header with CAS and owner, optionally input or result
--   M key       → management head; suppress subsequent record hashes except attributes if expired
--   D key       → HLEN key (pending signal count without payloads)
--   K key       → HKEYS key (continuation deduplication without consumed payloads)
--   V key address → open waits; a nonempty address adds at most one closed retirement witness
--   G key field → HGET key field (nil when absent)
--   J key after limit → ordered history field/value pairs after the exclusive cursor
--   T key after limit → ordered step documents, dependent step IDs and intervening wait documents
--   P wf:ix:c limit → first unfiltered page of ID/doc pairs; nil when the boundary splits a creation tick or a doc is absent
--   L key from limit → the members after from (exclusive, '' = first) of a lexical sorted set, ascending, at most limit
--   R key prefix limit → the members starting with prefix, descending, at most limit
--   S key cursor count → purge page: next cursor, alternating fields and byte lengths, truncated flag
--   Y key bounds limit → ZRANGE key min max BYLEX LIMIT 0 limit, ascending (BYLEX bounds: '-', '+', '[x', '(x'); bounds is
--     '<byte length of min>\n' .. min .. max, so either bound may hold any byte, a newline included
--   W key bounds limit → the same range descending (ZRANGE key max min BYLEX REV)
--   N key bounds → ZLEXCOUNT key min max
--   C key → ZCARD key
--   A key       → executing steps from the current, unexpired owner
--   O key attempt → 1 when the run hash key's owner is attempt and the owner's job runs that attempt under an unexpired lease, else 0
--                   (the ownership fence of replay reads, 24 §2.3)
--   E key → EXISTS key
-- Reply: OK now (server clock in microseconds) rev result... | CLOSED rev | NONE code | RECOVERING guard. One call is one consistent
-- revision.
local g, m = U.read_gate()
if g then return g end
if m.admission == 'maintenance' then return { 'NONE', 'application_maintenance' } end -- as mread: maintenance refuses workflow reads too
local out = { 'OK', t0[1] .. string.format('%06d', tonumber(t0[2])), m.rev or '0' }
local n = tonumber(ARGS(1))
local expired
local i = 1
while i <= n do
  local b = 2 + 4 * (i - 1)
  local kind, key, a, c = ARGS(b), ARGS(b + 1), ARGS(b + 2), ARGS(b + 3)
  if string.sub(key, 1, 3) ~= 'wf:' and string.sub(key, 1, 4) ~= 'job:' then return { 'NONE', 'invalid_key' } end
  local k = P .. key
  if kind == 'M' then
    local doc = redis.call('HGET', k, 'doc')
    -- Null properties are omitted. Only decode a possible expiry marker;
    -- user strings containing the property name do not count.
    expired = not doc or (string.find(doc, '"DetailExpiredAt"', 1, true) and U.nn(cjson.decode(doc).DetailExpiredAt))
    out[#out + 1] = doc
  elseif kind == 'B' then
    local field = a == 'input' or a == 'result'
    local head = field and redis.call('HMGET', k, 'doc', 'cas', 'owner', a) or redis.call('HMGET', k, 'doc', 'cas', 'owner')
    local row = head[1] and { 'doc', head[1], 'cas', head[2], 'owner', head[3] } or {}
    if head[1] and head[4] then row[7], row[8] = a, head[4] end
    out[#out + 1] = row
  elseif kind == 'H' then
    out[#out + 1] = expired and string.sub(k, -2) ~= ':a' and {} or redis.call('HGETALL', k)
  elseif kind == 'D' then
    out[#out + 1] = redis.call('HLEN', k)
  elseif kind == 'K' then
    out[#out + 1] = redis.call('HKEYS', k)
  elseif kind == 'G' then
    -- Replay requests up to 16 adjacent fields of the result hash. Keep the
    -- ownership check and all values in this script, preserving nil positions.
    local last = i
    while last < n and last - i < 15 and ARGS(2 + 4 * last) == 'G' and ARGS(3 + 4 * last) == key do
      last = last + 1
    end
    if last == i then
      out[#out + 1] = redis.call('HGET', k, a)
    else
      local fields = {}
      for j = i, last do fields[#fields + 1] = ARGS(4 * j) end
      local values = redis.call('HMGET', k, unpack(fields))
      for j = 1, #fields do out[#out + 1] = values[j] end
      i = last
    end
  elseif kind == 'V' then
    local ix, waits = k .. ':signal', {}
    local function add(id)
      waits[#waits + 1] = id
      waits[#waits + 1] = redis.call('HGET', k, id)
    end
    for _, field in ipairs(redis.call('ZRANGE', ix, '[o', '[o\255', 'BYLEX')) do
      add(string.sub(field, 2))
    end
    if a ~= '' then
      local retired = redis.call('ZRANGE', ix, '[r' .. a, '[r' .. a .. '\255', 'BYLEX', 'LIMIT', 0, 1)
      if retired[1] then add(string.sub(retired[1], #a + 2)) end
    end
    out[#out + 1] = waits
  elseif kind == 'T' then
    local limit = tonumber(c)
    if not limit or limit < 1 or limit > 201 then return { 'NONE', 'invalid_request' } end
    local page, steps, waits = {}, {}, {}
    if not expired then
      local fields = redis.call('ZRANGE', k .. ':ix', a == '' and '-' or '(' .. a, '+', 'BYLEX', 'LIMIT', 0, limit)
      local pending, seen, present = {}, {}, {}
      local function follow(doc)
        local edges = U.nn(cjson.decode(doc).DependsOn)
        if edges then
          for _, id in ipairs(edges) do
            if not seen[id] then
              seen[id] = true
              pending[#pending + 1] = id
            end
          end
        end
      end
      for _, field in ipairs(fields) do
        local id = string.sub(field, 12)
        local doc = redis.call('HGET', k, id)
        present[id] = true
        page[#page + 1] = doc
        follow(doc)
      end
      -- A step terminates a dependency path. Only visit waits reachable
      -- from the page, once per ID, without recursion on the Lua stack.
      local wk = string.sub(k, 1, -2) .. 'w'
      local j = 1
      while j <= #pending do
        local id = pending[j]
        if present[id] or redis.call('HEXISTS', k, id) == 1 then
          steps[#steps + 1] = id
        else
          local wait = redis.call('HGET', wk, id)
          if wait then
            waits[#waits + 1] = wait
            follow(wait)
          end
        end
        j = j + 1
      end
    end
    out[#out + 1] = { page, steps, waits }
  elseif kind == 'J' then
    local limit = tonumber(c)
    if not limit or limit < 1 or limit > 201 then return { 'NONE', 'invalid_request' } end
    local page = {}
    if not expired then
      local fields = redis.call('ZRANGE', k .. ':ix', a == '' and '-' or '(' .. a, '+', 'BYLEX', 'LIMIT', 0, limit)
      for _, field in ipairs(fields) do
        page[#page + 1] = field
        page[#page + 1] = redis.call('HGET', k, field)
      end
    end
    out[#out + 1] = page
  elseif kind == 'P' then
    local limit = tonumber(a)
    if key ~= 'wf:ix:c' or not limit or limit < 1 or limit > 200 then return { 'NONE', 'invalid_request' } end
    local members = redis.call('ZRANGE', k, 0, limit)
    local page = {}
    -- For equal timestamps the index yields ascending IDs, the API descending.
    -- Let the bounded merge scan the whole tick when a page would split it.
    if #members > limit and string.sub(members[limit], 1, 19) == string.sub(members[limit + 1], 1, 19) then
      page = false
    else
      for j = 1, math.min(limit, #members) do
        local id = string.sub(members[j], 21)
        local doc = redis.call('HGET', P .. 'wf:' .. id, 'doc')
        if not doc then page = false; break end
        page[#page + 1] = id
        page[#page + 1] = doc
      end
    end
    out[#out + 1] = page
  elseif kind == 'L' then
    out[#out + 1] = redis.call('ZRANGE', k, a == '' and '-' or '(' .. a, '+', 'BYLEX', 'LIMIT', 0, tonumber(c))
  elseif kind == 'R' then
    out[#out + 1] = redis.call('ZRANGE', k, '[' .. a .. '\255', '[' .. a, 'BYLEX', 'REV', 'LIMIT', 0, tonumber(c))
  elseif kind == 'Y' or kind == 'W' or kind == 'N' then
    local nl = string.find(a, '\n', 1, true)
    local len = tonumber(string.sub(a, 1, nl - 1))
    local lo, hi = string.sub(a, nl + 1, nl + len), string.sub(a, nl + len + 1)
    if kind == 'Y' then
      out[#out + 1] = redis.call('ZRANGE', k, lo, hi, 'BYLEX', 'LIMIT', 0, tonumber(c))
    elseif kind == 'W' then
      out[#out + 1] = redis.call('ZRANGE', k, hi, lo, 'BYLEX', 'REV', 'LIMIT', 0, tonumber(c))
    else
      out[#out + 1] = redis.call('ZLEXCOUNT', k, lo, hi)
    end
  elseif kind == 'C' then
    out[#out + 1] = redis.call('ZCARD', k)
  elseif kind == 'A' then
    local owner = redis.call('HMGET', k, 'ownerjob', 'owner')
    local sample = false
    if not expired and owner[1] and owner[2] then
      local job = redis.call('HMGET', P .. 'job:' .. owner[1], 'state', 'attempt', 'lease', 'wfsteps')
      if job[1] == 'running' and job[2] == owner[2] and tonumber(job[3] or '0') > NOW
          and job[4] and string.sub(job[4], 1, #owner[2]) == owner[2] then
        sample = string.sub(job[4], #owner[2] + 1)
      end
    end
    out[#out + 1] = sample
  elseif kind == 'O' then
    local jid = redis.call('HGET', k, 'ownerjob')
    local j = jid and U.job(jid)
    out[#out + 1] = (redis.call('HGET', k, 'owner') == a and j and j.state == 'running' and j.attempt == a and tonumber(j.lease or '0') > NOW) and 1 or 0
  elseif kind == 'E' then
    out[#out + 1] = redis.call('EXISTS', k)
  elseif kind == 'S' then
    -- COUNT is a hint, especially for listpacks. Read no payloads and
    -- return at most the requested number of fields. After deletion the
    -- caller repeats this cursor if the page did not fit.
    local limit = math.min(200, tonumber(c))
    local page = redis.call('HSCAN', k, a, 'COUNT', limit, 'NOVALUES')
    local sizes = {}
    for j = 1, math.min(limit, #page[2]) do
      local field = page[2][j]
      sizes[#sizes + 1] = field
      sizes[#sizes + 1] = redis.call('HSTRLEN', k, field)
    end
    out[#out + 1] = { page[1], sizes, #page[2] > limit and 1 or 0 }
  else
    return { 'NONE', 'invalid_request' }
  end
  i = i + 1
end
return out
