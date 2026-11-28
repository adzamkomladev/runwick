-- The job stats row of an ended job (16 §2.4). Stored in the job hash as 'es' when the job ends (the generic U.set_state and the
-- lean finish both call this, so their after-images are the same text) and rebuilt from the hash by the stats read when 'es' is
-- missing or stale (written before this binary, or by one that does not keep it). The terminal time comes first: the read's
-- staleness check. Then id, queue, name, state, created, executions, the current generation's first start (earliest authorization,
-- else earliest reservation) and, sorted, every attempt error code with its finish time. Defined ahead of both frames, so it reads
-- only its argument and the standard libraries.
local function ENDED_ROW(j)
  local auth, res, errs = nil, nil, {}
  local function att(id, gen, reserved, authorized, fin)
    if gen == j.gen then
      local x, r = tonumber(authorized), tonumber(reserved)
      if x and (not auth or x < auth) then auth = x end
      if r and (not res or r < res) then res = r end
    end
    local e, at = j['a:' .. id .. ':error'], tonumber(fin)
    if e and at then
      local ok, d = pcall(cjson.decode, e)
      if ok and type(d) == 'table' and type(d.code) == 'string' then errs[#errs + 1] = { at, d.code } end
    end
  end
  local function text(v)
    if v == nil or v == cjson.null then return nil end
    if type(v) == 'number' then return string.format('%d', v) end
    return tostring(v)
  end
  for f, val in pairs(j) do
    local a = string.match(f, '^a:(%x+)$')
    if a then
      -- The compact attempt record: gen, res, exec, worker, reserved, auth, fin, ... (U.ATT_KEYS order).
      local ok, l = pcall(cjson.decode, val)
      if ok and type(l) == 'table' then att(a, text(l[1]), text(l[5]), text(l[6]), text(l[7])) else att(a) end
    else
      a = string.match(f, '^a:(%x+):res$')
      if a then
        local p = 'a:' .. a .. ':'
        att(a, j[p .. 'gen'], j[p .. 'reserved'], j[p .. 'auth'], j[p .. 'fin'])
      end
    end
  end
  local a = j.attempt
  if a and j.ares and not j['a:' .. a] and not j['a:' .. a .. ':res'] then att(a, j.gen, j.ares, j.aauth, nil) end
  table.sort(errs, function(x, y) if x[1] ~= y[1] then return x[1] < y[1] end return x[2] < y[2] end)
  local ef = {}
  for i, e in ipairs(errs) do ef[i] = '[' .. string.format('%d', e[1]) .. ',' .. cjson.encode(e[2]) .. ']' end
  local st = auth or res
  return '{"t":' .. j.terminalat .. ',"id":' .. cjson.encode(j.id) .. ',"q":' .. cjson.encode(j.queue) .. ',"n":' .. cjson.encode(j.name)
    .. ',"s":' .. cjson.encode(j.state) .. ',"c":' .. (j.created or 'null') .. ',"x":' .. (j.xcount or 'null') .. ',"st":'
    .. (st and string.format('%d', st) or 'null') .. ',"ef":[' .. table.concat(ef, ',') .. ']}'
end
