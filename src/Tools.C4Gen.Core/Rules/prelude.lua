-- c4gen: API правил проекта (этап 2.1). Выполняется перед каждым файлом правил в его песочнице.
-- Со стороны C# — только сырые данные и функции без обратных вызовов в Lua (__facts, __elements, __units,
-- __relations, __users, __fact_kinds, __glob, __where, __emit): правило работает как сопрограмма с лимитом времени,
-- а вызов C# → Lua внутри неё прервать нельзя. Поэтому всё удобное (выборки, where, link) — здесь, на Lua.

local __facts, __elements, __units, __relations, __users, __fact_kinds, __glob, __where, __emit =
  __facts, __elements, __units, __relations, __users, __fact_kinds, __glob, __where, __emit
local __mode, __stop_marker, __switches, __files, __element_files, __read, __json, __grep, __host, __script =
  __mode, __stop_marker, __switches, __files, __element_files, __read, __json, __grep, __host, __script
-- служебное убираем из глобальных: правило видит только API
for _, name in ipairs({ "__facts", "__elements", "__units", "__relations", "__users", "__fact_kinds", "__glob", "__where", "__emit",
                        "__mode", "__stop_marker", "__switches", "__files", "__element_files", "__read", "__json", "__grep", "__host", "__script" }) do
  _G[name] = nil
end

-- declare — первый проход до построения модели: собираем override и classify_messages, первое обращение к данным
-- (или любой результат) останавливает файл. run — обычный прогон по снимку.
local MODE = __mode()
local STOP = __stop_marker()
local SWITCHES = __switches()
local touched = false

local function data()
  touched = true
  if MODE == "declare" then error(STOP, 0) end
end

local function fail(msg)
  error(__where() .. ": " .. msg, 0)
end

-- ================================================================== выборки

local Sel = {}
Sel.__index = Sel

local function sel(t)
  return setmetatable(t or {}, Sel)
end

local function list_sel(list)
  local out = sel()
  for i = 1, #list do out[i] = list[i] end
  return out
end

local function is_sel(x)
  return type(x) == "table" and getmetatable(x) == Sel
end

local Fact = {}
local Element = {}
local Project = {}

local function copy(item)
  local c = {}
  for k, v in pairs(item) do c[k] = v end
  return setmetatable(c, getmetatable(item))
end

-- тексты поля для сравнения с маской: owner — заголовок, id, fqn и ref элемента; project — имя (или имена) проектов
local function texts(item, key)
  local v
  if key == "owner" or key == "from" or key == "to" then
    local e = item[key]
    if key == "owner" and e == nil and item.__t == "element" then e = item end
    if type(e) ~= "table" then return {} end
    return { e.title, e.id, e.fqn, e.ref }
  elseif key == "project" then
    if item.projects then return item.projects end
    if item.project then return { item.project } end
    if item.__t == "project" then return { item.name } end
    return {}
  elseif key == "tag" or key == "tags" then
    return item.tags or {}
  elseif key == "kind" and item.__t == "element" then
    -- els{ kind = "gateway" }: вид элемента или его тег (gateway, frontend, webapi…)
    local list = { item.kind }
    for _, t in ipairs(item.tags or {}) do list[#list + 1] = t end
    return list
  end
  v = item[key]
  if v == nil then return {} end
  if type(v) == "table" then
    if v.title then return { v.title, v.id, v.fqn, v.ref } end
    return v
  end
  return { tostring(v) }
end

local function masks_of(m)
  if type(m) == "table" then return m end
  return { m }
end

local function matches(item, key, mask)
  if type(mask) == "boolean" or type(mask) == "number" then
    return item[key] == mask
  end
  local list = texts(item, key)
  for _, text in ipairs(list) do
    for _, m in ipairs(masks_of(mask)) do
      if text ~= nil and __glob(tostring(text), tostring(m)) then return true end
    end
  end
  return false
end

-- Значение пользовательской функции — ровно одно. В MoonSharp функция без return отдаёт Void, а не nil:
-- такое значение ломает type(x) («value expected»). Скобки (fn(x)) обрезают список до одного значения,
-- one() превращает оставшийся Void в настоящий nil (Void == nil в MoonSharp истинно).
local function one(v)
  if v == nil then return nil end
  return v
end

local function call1(fn, x)
  return one((fn(x)))
end

local function filter_fn(spec)
  if type(spec) == "function" then return function(item) return call1(spec, item) end end
  if type(spec) ~= "table" then fail("where: нужна таблица условий или функция") end
  return function(item)
    for key, mask in pairs(spec) do
      local base, negate = key, false
      if type(key) == "string" and key:sub(-4) == "_not" then
        base, negate = key:sub(1, -5), true
      end
      local ok = matches(item, base, mask)
      if negate then ok = not ok end
      if not ok then return false end
    end
    return true
  end
end

--- Фильтр: where{ value = "*Policy*", file_not = { "**/obj/**" } } или where(function(x) ... end).
function Sel:where(spec)
  local fn = filter_fn(spec)
  local out = sel()
  for _, item in ipairs(self) do
    if fn(item) then out[#out + 1] = item end
  end
  return out
end

--- Преобразовать элементы выборки (nil пропускается).
function Sel:map(fn)
  local out = sel()
  for _, item in ipairs(self) do
    local r = call1(fn, item)
    if r ~= nil then out[#out + 1] = r end
  end
  return out
end

local function field_fn(f, what)
  if type(f) == "function" then return function(x) return call1(f, x) end end
  if type(f) == "string" then return function(x) return x[f] end end
  if f == nil then return function(x) if x.key ~= nil then return x.key end return x.value end end
  fail(what .. ": нужно имя поля или функция")
end

--- Нормализованный ключ: :key(function(f) return f.value:gsub("Client$", "") end). Его берёт link по умолчанию.
function Sel:key(f)
  local fn = field_fn(f, "key")
  local out = sel()
  for _, item in ipairs(self) do
    local c = copy(item)
    local k = fn(item)                -- gsub возвращает два значения — берём первое
    c.key = k
    out[#out + 1] = c
  end
  return out
end

--- Таблица «ключ → выборка».
function Sel:group(f)
  local fn = field_fn(f, "group")
  local groups = setmetatable({}, { __c4gen_group = true })
  for _, item in ipairs(self) do
    local k = fn(item)
    if k ~= nil then
      k = tostring(k)
      groups[k] = groups[k] or sel()
      local g = groups[k]
      g[#g + 1] = item
    end
  end
  return groups
end

function Sel:first() return self[1] end
function Sel:count() return #self end

--- Различные значения поля (по порядку появления).
function Sel:unique(field)
  local fn = field_fn(field, "unique")
  local seen, out = {}, sel()
  for _, item in ipairs(self) do
    local v = fn(item)
    if v ~= nil and not seen[v] then
      seen[v] = true
      out[#out + 1] = v
    end
  end
  return out
end

-- ================================================================== данные

local E = nil          -- ref → элемент
local E_list = nil
local function elements_index()
  if E then return end
  E, E_list = {}, {}
  local raw = __elements()
  for i = 1, #raw do
    local e = setmetatable(raw[i], Element)
    e.__t = "element"
    E[e.ref] = e
    E_list[#E_list + 1] = e
  end
end

local function element_of(ref)
  if ref == nil then return nil end
  elements_index()
  return E[ref]
end

local users_cache = {}
local function users_of(unit)
  if unit == nil then return {} end
  local list = users_cache[unit]
  if list then return list end
  list = {}
  local refs = __users(unit)
  for i = 1, #refs do
    local e = element_of(refs[i])
    if e then list[#list + 1] = e end
  end
  users_cache[unit] = list
  return list
end

Fact.__index = {
  --- Контейнеры, которые подключают проект факта (включая транзитивно).
  users = function(self) return list_sel(users_of(self.unit)) end,
}

Element.__index = {
  --- Файлы проектов элемента по маске: gw:files("appsettings*.json").
  files = function(self, mask)
    data()
    return list_sel(__element_files(self.ref, mask or "**"))
  end,
  --- Факты проектов элемента: e:facts("grpc_client").
  facts = function(self, kind)
    local out = sel()
    local base = kind and facts[kind] or facts.all
    for _, f in ipairs(base) do
      if f.owner == self then out[#out + 1] = f end
    end
    return out
  end,
}

Project.__index = {
  users = function(self) return list_sel(users_of(self.id)) end,
}

--- :users() — факт библиотеки → по копии на каждого контейнера-пользователя (owner подменяется).
function Sel:users()
  local out = sel()
  for _, item in ipairs(self) do
    if item.__t == "fact" or item.__t == "project" then
      for _, u in ipairs(users_of(item.unit or item.id)) do
        local c = copy(item)
        c.owner = u
        out[#out + 1] = c
      end
    else
      fail(":users() — только для фактов и проектов")
    end
  end
  return out
end

local KNOWN = {
  ["message.publish"] = true, ["message.consume"] = true, ["message.request"] = true,
  ["http.client"] = true, ["http.frontend-call"] = true, ["grpc.server"] = true, ["grpc.client"] = true,
  ["interface"] = true, ["db.context"] = true, ["resource.type"] = true, ["config.section"] = true,
  ["config.url"] = true, ["auth.token-client"] = true, ["source.file"] = true, ["gateway.route"] = true,
  ["gateway.cluster"] = true, ["openapi.doc"] = true, ["openapi.endpoint"] = true, ["api.reference"] = true,
}

-- grpc_client → grpc.client; http_frontend_call → http.frontend-call; node.xxx — как есть
local function kind_of(name)
  if name == "all" or name:find(".", 1, true) then return name end
  local first = name:find("_", 1, true)
  if not first then return name end
  return name:sub(1, first - 1) .. "." .. name:sub(first + 1):gsub("_", "-")
end

local present = nil
local fact_cache = {}

local function load_facts(kind)
  local cached = fact_cache[kind]
  if cached then return cached end
  local raw = __facts(kind)
  for i = 1, #raw do
    local f = setmetatable(raw[i], Fact)
    f.__t = "fact"
    f.owner = element_of(f.owner_ref)
  end
  fact_cache[kind] = raw
  return raw
end

--- facts.grpc_client, facts["node.route"], facts.all — выборки фактов анализаторов.
facts = setmetatable({}, {
  __index = function(_, name)
    if type(name) ~= "string" then return nil end
    data()
    local kind = kind_of(name)
    if kind ~= "all" and not KNOWN[kind] then
      if not present then
        present = {}
        local list = __fact_kinds()
        for i = 1, #list do present[list[i]] = true end
      end
      if not present[kind] then
        local names = {}
        for k in pairs(present) do names[#names + 1] = k end
        table.sort(names)
        fail("нет фактов вида «" .. kind .. "» (facts." .. name .. "). Есть: " .. table.concat(names, ", "))
      end
    end
    local raw = load_facts(kind)
    local out = sel()
    for i = 1, #raw do out[i] = raw[i] end
    return out
  end,
  __newindex = function() fail("facts только для чтения") end,
})

local function element_filter(filter)
  if filter == nil then return function() return true end end
  if type(filter) == "string" then
    return function(e)
      return matches(e, "title", filter) or matches(e, "id", filter) or matches(e, "fqn", filter)
        or matches(e, "ref", filter) or matches(e, "project", filter)
    end
  end
  return filter_fn(filter)
end

--- Элементы модели: els("Service.*"), els{ kind = "gateway", system = "internal" }.
function els(filter)
  data()
  elements_index()
  local fn = element_filter(filter)
  local out = sel()
  for _, e in ipairs(E_list) do
    if fn(e) then out[#out + 1] = e end
  end
  return out
end

local function titles(list, limit)
  local names = {}
  for i, e in ipairs(list) do
    if i > (limit or 10) then names[#names + 1] = "…"; break end
    names[#names + 1] = (e.title or "?") .. " (" .. (e.ref or "?") .. ")"
  end
  return table.concat(names, ", ")
end

--- Ровно один элемент: иначе ошибка с кандидатами.
function el(filter)
  if type(filter) == "table" and filter.__t == "element" then return filter end
  local found = els(filter)
  if #found == 1 then return found[1] end
  local what = type(filter) == "string" and ("«" .. filter .. "»") or "по условию"
  if #found == 0 then
    local hint = {}
    if type(filter) == "string" then
      local part = filter:gsub("[%*%?~]", ""):lower()
      for _, e in ipairs(E_list) do
        if #part > 2 and (e.title:lower():find(part, 1, true) or e.ref:lower():find(part, 1, true)) then
          hint[#hint + 1] = e
        end
      end
    end
    fail("элемент " .. what .. " не найден" .. (#hint > 0 and ("; похожие: " .. titles(hint)) or ""))
  end
  fail("элемент " .. what .. " неоднозначен: " .. titles(found))
end

local P_list = nil
--- Единицы всех анализаторов: проекты .NET, npm-пакеты.
function projects(filter)
  data()
  if not P_list then
    P_list = {}
    local raw = __units()
    for i = 1, #raw do
      local p = setmetatable(raw[i], Project)
      p.__t = "project"
      p.owner = element_of(p.owner_ref)
      P_list[#P_list + 1] = p
    end
  end
  local fn
  if type(filter) == "string" then
    fn = function(p) return matches(p, "name", filter) or matches(p, "path", filter) end
  elseif filter == nil then
    fn = function() return true end
  else
    fn = filter_fn(filter)
  end
  local out = sel()
  for _, p in ipairs(P_list) do
    if fn(p) then out[#out + 1] = p end
  end
  return out
end

--- Операции спек OpenAPI: method, path, owner, operationId, tag.
function openapi(filter)
  local out = sel()
  for _, f in ipairs(facts.openapi_endpoint) do
    local a = f.attrs or {}
    out[#out + 1] = {
      __t = "openapi", method = a.method, path = a.path, value = f.value, owner = f.owner,
      operationId = a.operationId, tag = a.tag, file = f.file, line = f.line, project = f.project,
    }
  end
  if filter == nil then return out end
  if type(filter) == "string" then return out:where{ value = filter } end
  return out:where(filter)
end

--- Связи, построенные c4gen до правил: from, to (элементы), kind, title, inferred.
function relations(filter)
  data()
  local out = sel()
  local raw = __relations()
  for i = 1, #raw do
    local r = raw[i]
    r.__t = "relation"
    r.from = element_of(r.from_ref) or { ref = r.from_ref, id = r.from_ref, title = r.from_ref }
    r.to = element_of(r.to_ref) or { ref = r.to_ref, id = r.to_ref, title = r.to_ref }
    out[#out + 1] = r
  end
  if filter == nil then return out end
  return out:where(filter)
end

-- ================================================================== результат

local DEFAULT_TECH = { grpc = "gRPC", http = "HTTPS / JSON", async = "async" }

local function endpoint(x)
  if type(x) ~= "table" then return nil end
  if x.__t == "element" then return x end
  return x.owner
end

local function evidence_of(x)
  if type(x) ~= "table" or not x.file then return nil end
  local what = x.kind and x.value and (x.kind .. " " .. x.value) or x.value or x.match or x.text
  return { file = x.file, line = x.line or 0, what = what }
end

local function evidence_list(...)
  local out = {}
  for i = 1, select("#", ...) do
    local ev = evidence_of((select(i, ...)))
    if ev then out[#out + 1] = ev end
  end
  return out
end

local function resolve(x, role)
  if type(x) == "table" and x.__t == "element" then return x end
  if type(x) == "table" and (x.__t == "fact" or x.__t == "match" or x.__t == "project") then
    -- факт, совпадение grep или проект — их владелец
    if x.owner then return x.owner end
    fail(role .. ": у " .. (x.file and (x.file .. ":" .. (x.line or 0)) or (x.name or x.value or "?")) .. " нет владельца (файл вне контейнеров)")
  end
  if type(x) == "table" and x.ref then return x end
  if type(x) == "string" and (x:sub(1, 9) == "resource:" or x:sub(1, 7) == "system:") then
    return { ref = x, id = x, title = x }
  end
  if type(x) == "string" or type(x) == "table" then return el(x) end
  fail(role .. ": нужен элемент, маска или resource:<id>")
end

-- «{value} → {to}»: без gsub с функцией (вызов Lua из C# внутри сопрограммы не прерывается по лимиту)
local function template(text, vars)
  text = tostring(text)
  local out, pos = {}, 1
  while true do
    local s, e, name = text:find("{(%w+)}", pos)
    if not s then break end
    out[#out + 1] = text:sub(pos, s - 1)
    local v = vars[name]
    out[#out + 1] = v == nil and ("{" .. name .. "}") or tostring(v)
    pos = e + 1
  end
  out[#out + 1] = text:sub(pos)
  return table.concat(out)
end

--- Прямая связь: relate("Gateway.Web", "Service.Policy", { kind = "grpc", title = "…" }).
function relate(from, to, opts)
  data()
  local at = __where()
  local a, b = resolve(from, "relate: from"), resolve(to, "relate: to")
  if type(opts) == "string" then opts = { title = opts } end
  opts = opts or {}
  if a.ref == b.ref then fail("relate: связь элемента с самим собой (" .. (a.title or a.ref) .. ")") end
  local kind = opts.kind or "uses"
  __emit("relation", {
    from = a.ref, to = b.ref, kind = kind, title = opts.title, tech = opts.tech or DEFAULT_TECH[kind],
    desc = opts.desc, inferred = opts.inferred == true, at = at, evidence = evidence_list(from, to, opts.evidence),
  })
end

--- Соединение по ключу: владельцы фактов from и to с одинаковым ключом связываются.
function link(spec)
  data()
  local at = __where()
  if type(spec) ~= "table" or spec.from == nil or spec.to == nil then fail("link: нужны from и to") end
  if type(spec.from) ~= "table" or type(spec.to) ~= "table" then fail("link: from и to — выборки") end
  local kfrom = field_fn(spec.on_from or spec.on, "link.on")
  local kto = field_fn(spec.on_to or spec.on, "link.on")
  local kind = spec.kind or "uses"
  local tech = spec.tech or DEFAULT_TECH[kind]

  local index, order = {}, {}
  for _, t in ipairs(spec.to) do
    local k = kto(t)
    if k ~= nil then
      k = tostring(k)
      if not index[k] then index[k] = {}; order[#order + 1] = k end
      local list = index[k]
      list[#list + 1] = t
    end
  end

  local report = { linked = 0, unmatched_from = {}, unmatched_to = {}, no_owner = 0, self = 0 }
  local used, missing = {}, {}
  local pairs_out, pair_order = {}, {}
  for _, f in ipairs(spec.from) do
    local k = kfrom(f)
    if k ~= nil then
      k = tostring(k)
      local targets = index[k]
      if not targets then
        if not missing[k] then missing[k] = true; report.unmatched_from[#report.unmatched_from + 1] = k end
      else
        used[k] = true
        local a = endpoint(f)
        if not a then
          report.no_owner = report.no_owner + 1
        else
          for _, t in ipairs(targets) do
            local b = endpoint(t)
            if not b then
              report.no_owner = report.no_owner + 1
            elseif a.ref == b.ref then
              report.self = report.self + 1
            else
              local title = spec.title and template(spec.title, { value = f.value, key = k, from = a.title, to = b.title }) or k
              local id = a.ref .. "\0" .. b.ref .. "\0" .. title
              local p = pairs_out[id]
              if not p then
                p = { from = a.ref, to = b.ref, title = title, evidence = {}, seen = {} }
                pairs_out[id] = p
                pair_order[#pair_order + 1] = id
              end
              for _, x in ipairs({ f, t }) do
                local ev = evidence_of(x)
                if ev then
                  local key = ev.file .. ":" .. ev.line
                  if not p.seen[key] then p.seen[key] = true; p.evidence[#p.evidence + 1] = ev end
                end
              end
            end
          end
        end
      end
    end
  end
  for _, k in ipairs(order) do
    if not used[k] then report.unmatched_to[#report.unmatched_to + 1] = k end
  end

  local linked = {}
  for _, id in ipairs(pair_order) do
    local p = pairs_out[id]
    __emit("relation", {
      from = p.from, to = p.to, kind = kind, title = p.title, tech = tech, desc = spec.desc,
      inferred = spec.inferred == true, at = at, evidence = p.evidence,
    })
    linked[p.from .. "\0" .. p.to] = true
  end
  for _ in pairs(linked) do report.linked = report.linked + 1 end
  __emit("link", {
    at = at, linked = report.linked, unmatched_from = report.unmatched_from,
    unmatched_to = report.unmatched_to, no_owner = report.no_owner, self = report.self,
  })
  return report
end

-- ================================================================== контракты

local CONTRACT_RELATION = { ["http.route"] = "http", ["grpc.method"] = "grpc", ["message.topic"] = "async" }

local function contract(provide_, target, kind, key, opts)
  data()
  local at = __where()
  local role = provide_ and "provide" or "need"
  if type(kind) ~= "string" or kind == "" then fail(role .. ": нужен вид контракта (http.route, grpc.method, message.topic…)") end
  if key == nil or tostring(key) == "" then fail(role .. ": нужен ключ контракта") end
  opts = opts or {}
  local e = resolve(target, role)
  local attrs = {}
  for k, v in pairs(opts.attrs or {}) do attrs[tostring(k)] = tostring(v) end
  if opts.via then attrs.via = resolve(opts.via, role .. ".via").ref end
  if opts.weak then attrs.weak = "true" end
  __emit(provide_ and "provide" or "need", {
    element = e.ref, contract = kind, key = tostring(key), attrs = attrs, at = at,
    relation = opts.kind or CONTRACT_RELATION[kind] or "uses", title = opts.title, inferred = opts.inferred == true,
    evidence = evidence_list(target, opts.evidence),
  })
end

--- Элемент предоставляет контракт: provide(el, "http.route", "GET /api/x", { via = сервис }).
function provide(target, kind, key, opts) contract(true, target, kind, key, opts) end
--- Элементу нужен чужой контракт: need(el, "grpc.method", "PolicyService", { kind = "grpc" }).
function need(target, kind, key, opts) contract(false, target, kind, key, opts) end
function provide_http(target, route, opts) contract(true, target, "http.route", route, opts) end
function need_http(target, route, opts) contract(false, target, "http.route", route, opts) end
function provide_grpc(target, service, opts) contract(true, target, "grpc.method", service, opts) end
function need_grpc(target, service, opts) contract(false, target, "grpc.method", service, opts) end
function provide_topic(target, topic, opts) contract(true, target, "message.topic", topic, opts) end
function need_topic(target, topic, opts) contract(false, target, "message.topic", topic, opts) end

-- ================================================================== поправки и элементы

local function mask_or_ref(x, role)
  if x == nil then return nil end
  if type(x) == "table" then return resolve(x, role).ref end
  return tostring(x)
end

--- Убрать связи (после построения модели): unrelate{ from = "*Gateway*", to = "resource:postgres", kind = "uses" }.
function unrelate(spec)
  data()
  if type(spec) ~= "table" or (spec.from == nil and spec.to == nil) then fail("unrelate: нужны from и/или to") end
  __emit("unrelate", { from = mask_or_ref(spec.from, "unrelate.from"), to = mask_or_ref(spec.to, "unrelate.to"), kind = spec.kind, at = __where() })
end

local function targets(x, role)
  if type(x) == "string" then x = els(x) end
  if type(x) == "table" and (x.__t == "element" or x.ref) then return { x } end
  if type(x) ~= "table" or #x == 0 then fail(role .. ": ни одного элемента") end
  return x
end

--- Тег элементам (для стилей и фильтров во view): tag(els "Service.*.V1", "legacy").
function tag(list, name)
  data()
  if type(name) ~= "string" or name == "" then fail("tag: нужно имя тега") end
  local at = __where()
  for _, e in ipairs(targets(list, "tag")) do
    __emit("tag", { element = resolve(e, "tag").ref, text = name, at = at })
  end
end

--- Описание элемента.
function describe(target, text)
  data()
  __emit("describe", { element = resolve(target, "describe").ref, text = tostring(text or ""), at = __where() })
end

local C4_OF = { system = "system", container = "container", component = "component", external = "external",
                external_system = "external", person = "person", actor = "person" }

--- Элемент, которого нет в коде: element{ id = "legacy-crm", kind = "external", title = "CRM" };
--- container/component — с system = "<id системы>" или parent = элемент.
function element(spec)
  data()
  if type(spec) ~= "table" or type(spec.id) ~= "string" or spec.id == "" then fail("element: нужен id") end
  local c4 = C4_OF[spec.kind or "external"]
  if not c4 then fail("element: вид «" .. tostring(spec.kind) .. "» — нужен system, container, component, external или person") end
  local parent
  if spec.parent then
    parent = resolve(spec.parent, "element.parent")
  elseif spec.system then
    local found = els(function(e) return e.kind == "system" and (matches(e, "id", spec.system) or matches(e, "title", spec.system)) end)
    if #found ~= 1 then
      fail("element: система «" .. tostring(spec.system) .. "» " .. (#found == 0 and "не найдена" or ("неоднозначна: " .. titles(found))))
    end
    parent = found[1]
  end
  if (c4 == "container" or c4 == "component") and not parent then fail("element: для " .. c4 .. " нужен system или parent") end
  local tags = {}
  for _, t in ipairs(spec.tags or {}) do tags[#tags + 1] = tostring(t) end
  __emit("element", { id = spec.id, c4 = c4, title = spec.title or spec.id, parent = parent and parent.ref, tech = spec.tech,
                      desc = spec.desc, tags = tags, at = __where() })
  elements_index()
  local e = setmetatable({ __t = "element", ref = "rules:" .. spec.id, id = spec.id, fqn = "rules:" .. spec.id,
                           title = spec.title or spec.id, kind = c4 == "external" and "external_system" or (c4 == "person" and "actor" or c4),
                           analyzer = "rules", tags = tags, meta = {}, system = parent and (parent.system or parent.id), projects = {},
                           units = {}, hosts = {} }, Element)
  E[e.ref] = e
  E_list[#E_list + 1] = e
  return e
end

-- ================================================================== объявления (первый проход)

--- Метаданные скрипта: название, тип, запуск. c4gen читает их по тексту до запуска, при выполнении блок ничего не делает.
function script(spec)
  __script()
end

local function declare_check(what)
  if MODE == "run" and touched then
    fail(what .. " — после первой выборки или результата: объявления (override, classify_messages) пишутся в начале файла")
  end
end

--- Выключить встроенную связку: override "grpc" — остаются только связи правил.
function override(name)
  declare_check("override")
  local names = type(name) == "table" and name or { name }
  for _, n in ipairs(names) do
    if not SWITCHES[n] then
      local list = {}
      for k in pairs(SWITCHES) do list[#list + 1] = k end
      table.sort(list)
      fail("override: неизвестная связка «" .. tostring(n) .. "». Есть: " .. table.concat(list, ", "))
    end
    if MODE == "declare" then __emit("override", { name = n, at = __where() }) end
  end
end

--- Доменные сообщения не дают связей между контейнерами и не попадают в DIAG006:
--- classify_messages{ domain = { "*DomainEvent" }, integration = { "Order*DomainEvent" } }.
function classify_messages(spec)
  declare_check("classify_messages")
  if type(spec) ~= "table" or spec.domain == nil then fail("classify_messages: нужен domain = { маски }") end
  if MODE == "declare" then
    __emit("classify", { domain = masks_of(spec.domain), integration = masks_of(spec.integration or {}), at = __where() })
  end
end

-- ================================================================== файлы и текст

--- Файлы по маске от папки профиля (без bin, obj, node_modules, .git).
function files(mask)
  data()
  return list_sel(__files(mask or "**"))
end

--- Текст файла (путь от папки профиля).
function read(path)
  data()
  return __read(path)
end

--- JSON или JSONC (комментарии, висячие запятые) → таблица.
function json(path)
  data()
  return __json(path)
end

--- Совпадения регулярного выражения .NET по строкам файлов: file, line, text, owner, project, группы [1], [2]…
function grep(mask, pattern)
  data()
  local raw = __grep(mask, pattern)
  local out = sel()
  for i = 1, #raw do
    local m = raw[i]
    m.__t = "match"
    m.owner = element_of(m.owner_ref)
    out[#out + 1] = m
  end
  return out
end

--- Элемент по адресу или сетевому имени: host("http://policy-api:8080"). Не нашёл или неоднозначно — ошибка.
function host(value)
  data()
  local found = __host(tostring(value or ""))
  local list = {}
  for i = 1, #found do
    local e = element_of(found[i])
    if e then list[#list + 1] = e end
  end
  if #list == 1 then return list[1] end
  if #list == 0 then fail("host: «" .. tostring(value) .. "» — элемент не найден (elements.<проект>.hosts в c4gen.json подскажет)") end
  fail("host: «" .. tostring(value) .. "» неоднозначен: " .. titles(list))
end

--- Совпадение текста с маской (как во where).
function glob(text, mask) return __glob(tostring(text), tostring(mask)) end

--- «policy/list» → «/policy/list».
function ensure_slash(path)
  path = tostring(path or "")
  if path:sub(1, 1) == "/" then return path end
  return "/" .. path
end

function trim(text)
  return (tostring(text or ""):match("^%s*(.-)%s*$"))
end

--- split("a,b", ",") → { "a", "b" } (разделитель — обычный текст).
function split(text, sep)
  text, sep = tostring(text or ""), sep or ","
  local out, pos = {}, 1
  if sep == "" then return { text } end
  while true do
    local s, e = text:find(sep, pos, true)
    if not s then out[#out + 1] = text:sub(pos); break end
    out[#out + 1] = text:sub(pos, s - 1)
    pos = e + 1
  end
  return out
end

-- ================================================================== отладка

local function pad(text, width)
  text = tostring(text or "")
  if #text >= width then return text end
  return text .. string.rep(" ", width - #text)
end

local function cut(text, width)
  text = tostring(text or "")
  if #text <= width then return text end
  return text:sub(1, width - 1) .. "…"
end

local function where_of(x)
  if not x.file then return "" end
  return x.file .. ((x.line or 0) > 0 and (":" .. x.line) or "")
end

local function row_of(x)
  if type(x) ~= "table" then return { tostring(x) } end
  local t = x.__t
  if t == "fact" then
    return { x.key ~= nil and (tostring(x.key) .. " ← " .. x.value) or x.value, x.project or "", x.owner and x.owner.title or "—", where_of(x) }
  elseif t == "element" then
    return { x.title, x.kind, x.ref, x.system or "" }
  elseif t == "project" then
    return { x.name, x.kind, x.owner and x.owner.title or "—", x.path }
  elseif t == "relation" then
    return { (x.from.title or "?") .. " → " .. (x.to.title or "?"), x.kind or "", x.title or "" }
  elseif t == "match" then
    return { x[1] or x.match, x.owner and x.owner.title or "—", where_of(x) }
  elseif t == "openapi" then
    return { x.value, x.owner and x.owner.title or "—", x.operationId or "" }
  end
  local cells = {}
  for k, v in pairs(x) do
    if type(k) == "string" and type(v) ~= "table" and type(v) ~= "function" then cells[#cells + 1] = k .. "=" .. tostring(v) end
  end
  table.sort(cells)
  return { table.concat(cells, " ") }
end

local function format_rows(rows)
  local widths = {}
  for _, r in ipairs(rows) do
    for i, c in ipairs(r) do
      local w = math.min(#tostring(c), 60)
      if not widths[i] or w > widths[i] then widths[i] = w end
    end
  end
  local lines = {}
  for _, r in ipairs(rows) do
    local cells = {}
    for i, c in ipairs(r) do
      cells[#cells + 1] = i == #r and tostring(c) or pad(cut(c, 60), widths[i])
    end
    lines[#lines + 1] = "  " .. table.concat(cells, "  ")
  end
  return table.concat(lines, "\n")
end

--- Таблица в вывод rules test: show(facts.grpc_client, 20), show(facts.grpc_client:group("value")).
function show(x, limit)
  local at = __where()
  limit = limit or 50
  local rows, total = {}, 0
  if type(x) == "table" and not is_sel(x) and #x == 0 and next(x) ~= nil then
    -- группа: ключ → выборка (или любая таблица ключ → значение)
    local keys = {}
    for k in pairs(x) do keys[#keys + 1] = k end
    for i = 1, #keys do keys[i] = tostring(keys[i]) end
    table.sort(keys)
    total = #keys
    for i, k in ipairs(keys) do
      if i > limit then break end
      local v = x[k]
      rows[#rows + 1] = { tostring(k), type(v) == "table" and (tostring(#v) .. " шт.") or tostring(v) }
    end
  elseif type(x) == "table" then
    total = #x
    for i, item in ipairs(x) do
      if i > limit then break end
      rows[#rows + 1] = row_of(item)
    end
  else
    total = 1
    rows[1] = { tostring(x) }
  end
  local head = tostring(total) .. (total > limit and (" (показано " .. limit .. ")") or "")
  __emit("show", { at = at, text = head .. (#rows > 0 and ("\n" .. format_rows(rows)) or "") })
end

--- print — в вывод rules test с файл:строка.
function print(...)
  local parts = {}
  for i = 1, select("#", ...) do parts[#parts + 1] = tostring((select(i, ...))) end
  __emit("print", { at = __where(), text = table.concat(parts, "\t") })
end

--- Предупреждение в отчёт генерации (вкладка «Проблемы»).
function warn(msg)
  __emit("warn", { at = __where(), text = tostring(msg) })
end

--- Проверка: не выполнилась — ошибка правила (код выхода rules test не 0).
function expect(cond, msg)
  if not cond then fail(msg or "expect не выполнен") end
  return cond
end
