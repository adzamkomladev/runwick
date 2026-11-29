-- The job stats row of an ended job (16 §2.4), stored in the job hash as 'es' when the job ends: the generic U.set_state and the
-- lean finish both call this, so their after-images are the same text, and the stats read returns it as it is. Holds the terminal
-- time, id, queue, name, state, created, executions, the current generation's first start (earliest authorization, else earliest
-- reservation), the workers that ran an attempt and, sorted, every attempt error code with its finish time and worker. Defined
-- ahead of both frames, so it reads only its arguments and the standard libraries; blt is the frame's bytewise a < b (U.blt, L.blt),
-- since Lua '<' on strings follows the server locale.
local function ENDED_ROW(j, blt)
  local auth, res, errs, ran = nil, nil, {}, {}
  local function text(v)
    if v == nil or v == cjson.null then return nil end
    if type(v) == 'number' then return string.format('%d', v) end
    return tostring(v)
  end
  local function att(id, gen, worker, reserved, authorized, fin)
    if gen == j.gen then
      local x, r = tonumber(authorized), tonumber(reserved)
      if x and (not auth or x < auth) then auth = x end
      if r and (not res or r < res) then res = r end
    end
    if worker then ran[worker] = true end
    local e, at = j['a:' .. id .. ':error'], tonumber(fin)
    if e and at then
      local ok, d = pcall(cjson.decode, e)
      if ok and type(d) == 'table' and type(d.code) == 'string' then errs[#errs + 1] = { at, d.code, worker or '' } end
    end
  end
  for f, val in pairs(j) do
    local a = string.match(f, '^a:(%x+)$')
    if a then
      -- The attempt record: gen, res, exec, worker, reserved, auth, fin, ... (U.ATT_KEYS order).
      local ok, l = pcall(cjson.decode, val)
      if ok and type(l) == 'table' then att(a, text(l[1]), text(l[4]), text(l[5]), text(l[6]), text(l[7])) else att(a) end
    end
  end
  local a = j.attempt
  if a and j.ares and not j['a:' .. a] then att(a, j.gen, j.worker, j.ares, j.aauth, nil) end
  table.sort(errs, function(x, y)
    if x[1] ~= y[1] then return x[1] < y[1] end
    if x[2] ~= y[2] then return blt(x[2], y[2]) end
    return blt(x[3], y[3])
  end)
  local ef, w = {}, {}
  for i, e in ipairs(errs) do ef[i] = '[' .. string.format('%d', e[1]) .. ',' .. cjson.encode(e[2]) .. ',' .. cjson.encode(e[3]) .. ']' end
  for k in pairs(ran) do w[#w + 1] = k end
  table.sort(w, blt)
  for i, k in ipairs(w) do w[i] = cjson.encode(k) end
  local st = auth or res
  return '{"t":' .. j.terminalat .. ',"id":' .. cjson.encode(j.id) .. ',"q":' .. cjson.encode(j.queue) .. ',"n":' .. cjson.encode(j.name)
    .. ',"s":' .. cjson.encode(j.state) .. ',"c":' .. (j.created or 'null') .. ',"x":' .. (j.xcount or 'null') .. ',"st":'
    .. (st and string.format('%d', st) or 'null') .. ',"w":[' .. table.concat(w, ',') .. '],"ef":[' .. table.concat(ef, ',') .. ']}'
end
