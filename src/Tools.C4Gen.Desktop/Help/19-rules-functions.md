# Правила: функции с примерами

Каждая функция и метод API правил — с примером. Имена элементов — из демо-проекта Acme (Payments, History, InternalGateway, acme-portal): подставьте свои. Примеры — рабочие: тест прогоняет каждый из них, поэтому справка не расходится с c4gen.

Как пробовать: вкладка «Правила» → «Новое правило» (пустое) → вставить пример → Ctrl+Enter. Результат и вывод `print`/`show` — под редактором; без Desktop — `c4gen rules test --only <имя>`.

Обозначения: `el` — элемент, «выборка» — результат `facts.*`, `els`, `projects`, `grep`… — массив с методами (`:where`, `:count`…).

## Данные

### `els(filter)`

Элементы модели. Строка — маска по заголовку, id, fqn, ref или имени проекта; таблица — kind (вид или тег), tag, system, title, project, analyzer.

```lua
-- все шлюзы: вид или тег gateway
show(els { kind = "gateway" })
-- по маске заголовка, id или имени проекта
show(els "Pay*")
-- контейнеры одной системы
show(els { kind = "container", system = "internal" })
```

### `el(filter)`

Ровно один элемент; ноль или несколько — ошибка с кандидатами.

```lua
-- ровно один элемент; нет или несколько — ошибка с кандидатами
local history = el "History"
print(history.ref, history.kind, history.system)
```

### `projects(filter)`

Единицы всех анализаторов: проекты .NET, npm-пакеты.

```lua
-- общие библиотеки и сколько сервисов их подключает
for _, p in ipairs(projects "*.Sdk") do
  print(p.name, p:users():count(), "пользователей")
end
```

### `openapi(filter)`

Операции спек OpenAPI.

```lua
-- операции спек сервиса History
show(openapi():where { owner = "History" })
-- операция по маске «МЕТОД /путь»
show(openapi "GET /api/history/*")
```

### `relations(filter)`

Связи, построенные c4gen до правил.

```lua
-- что c4gen уже построил от шлюза
show(relations { from = "InternalGateway" })
-- только HTTP-связи
show(relations { kind = "http" })
```

## Выборки

### `:where(spec)` — у выборки

Фильтр: ключи — поля (value, file, project, owner, kind, detail…) и их *_not; значение — маска или список масок; ~ в начале — регулярное выражение.

```lua
-- маска, список масок, *_not и регулярное выражение (~ в начале)
local clients = facts.grpc_client:where {
  file_not = { "**/obj/**", "**/*.Dto/**" },
  value    = "~^(History|Audit)",
}
show(clients)
-- или функция-условие
show(facts.grpc_client:where(function(f) return f.line > 5 end))
```

### `:map(fn)` — у выборки

Преобразовать элементы (nil пропускается).

```lua
-- значения фактов списком (nil пропускается)
local names = facts.grpc_server:map(function(f) return f.value end)
print(table.concat(names, ", "))
```

### `:key(fn)` — у выборки

Нормализованный ключ — его берёт link по умолчанию.

```lua
-- клиент «HistoryServiceClient» ↔ сервер «HistoryService»: обрезаем суффикс
local clients = facts.grpc_client:key(function(f) return (f.value:gsub("Client$", "")) end)
show(clients)   -- в таблице: ключ ← значение
link { from = clients, to = facts.grpc_server, kind = "grpc" }
```

### `:group(fn)` — у выборки

Таблица «ключ → выборка».

```lua
-- сколько клиентов у каждого сервиса
local by = facts.grpc_client:group("value")
show(by)
for service, list in pairs(by) do
  print(service, list:count())
end
```

### `:users()` — у выборки

Факт или проект библиотеки → по копии на каждый контейнер, который её подключает (owner подменяется).

```lua
-- клиент объявлен в SDK: по копии факта на каждый сервис, который SDK подключил
local clients = facts.grpc_client:where { project = "*.Sdk" }:users()
show(clients)   -- owner у каждой копии — сервис-пользователь
```

### `:first()` — у выборки

Первый элемент или nil.

```lua
local f = facts.grpc_server:first()
if f then print(f.value, f.file, f.line) end
```

### `:count()` — у выборки

Число элементов.

```lua
local n = facts.grpc_client:where { file_not = "**/obj/**" }:count()
print("gRPC-клиентов вне obj:", n)
```

### `:unique(field)` — у выборки

Различные значения поля.

```lua
-- различные сервисы, к которым ходят клиенты
print(table.concat(facts.grpc_client:unique("value"), ", "))
```

### `:facts(kind)` — у элемента

Факты проектов элемента.

```lua
-- факты одного сервиса
local payments = el "Payments"
show(payments:facts("message_publish"))
show(payments:facts())   -- все виды
```

### `:files(mask)` — у элемента

Файлы проектов элемента по маске (gw:files "appsettings*.json"); файлы вложенных проектов других элементов не входят.

```lua
-- конфиги проектов шлюза (маска — от папки проекта)
for _, file in ipairs(el("InternalGateway"):files "appsettings*.json") do
  print(file)
end
```

### `:users()` — у факта

Контейнеры, которые подключают проект факта.

```lua
local f = facts.grpc_client:where { project = "*.Sdk" }:first()
if f then
  for _, user in ipairs(f:users()) do
    print(f.value, "используется в", user.title)
  end
end
```

### `:users()` — у проекта

Контейнеры, которые подключают проект.

```lua
for _, p in ipairs(projects "*.Sdk") do
  local titles = p:users():map(function(e) return e.title end)
  print(p.name, "→", table.concat(titles, ", "))
end
```

## Результат

### `link(spec)`

Соединяет владельцев пар с одинаковым ключом; связь контейнера с самим собой пропускается.

```lua
-- gRPC: клиенты и серверы по имени сервиса
local r = link {
  from  = facts.grpc_client:where { file_not = "**/obj/**" },
  to    = facts.grpc_server,
  on    = "value",
  kind  = "grpc",
  title = "{value}",
}
print("связано пар:", r.linked)
print("клиенты без сервера:", table.concat(r.unmatched_from, ", "))
```

### `relate(from, to, opts)`

Прямая связь. from/to — элемент, факт или совпадение (их владелец), маска для el(), resource:<id> или system:<id>.

```lua
relate("InternalGateway", "History", { kind = "grpc", title = "старая архитектура" })
relate(el "Payments", "resource:postgres", "хранит платежи")
-- факт как сторона: берётся его владелец, сам факт — доказательство
local call = facts.http_client:where { value = "History" }:first()
if call then relate(call, "History", { kind = "http", title = call.extra }) end
```

### `provide(target, kind, key, opts)`

Элемент предоставляет контракт (http.route, grpc.method, message.topic или свой вид).

```lua
-- сервис отдаёт маршрут, которого нет в спеке (сервис на контроллерах)
provide(el "History", "http.route", "GET /api/history/{id}")
```

### `need(target, kind, key, opts)`

Элементу нужен чужой контракт; пару найдёт обычное сопоставление контрактов.

```lua
-- сервису нужен чужой контракт: пару найдёт сопоставление контрактов
need(el "Payments", "grpc.method", "HistoryService", { kind = "grpc", title = "история" })
```

### `provide_http(target, route, opts)`

provide(target, "http.route", "GET /api/x", opts).

```lua
-- шлюз пропускает /api/history/** к сервису History (как маршрут YARP)
provide_http(el "InternalGateway", "/api/history/**", { via = el "History" })
```

### `need_http(target, route, opts)`

need(target, "http.route", route, opts); weak = true — как строка фронта.

```lua
-- фронт вызывает операцию
need_http(el "acme-portal", "GET /api/history/{id}")
-- строка из кода: weak — без «/» в начале, с baseURL, незначимые сегменты
need_http(el "acme-portal", "* " .. ensure_slash("history/{id}"), { weak = true })
```

### `provide_grpc(target, service, opts)`

provide(target, "grpc.method", service, opts).

```lua
provide_grpc(el "History", "HistoryService")
```

### `need_grpc(target, service, opts)`

need(target, "grpc.method", service, opts).

```lua
-- клиент сгенерирован в общем проекте — объявляем вызов вручную
need_grpc(el "Payments", "HistoryService")
```

### `provide_topic(target, topic, opts)`

Публикует сообщение (message.topic).

```lua
-- публикация через обёртку шины, которую сканер не знает
provide_topic(el "Payments", "PaymentCreated")
```

### `need_topic(target, topic, opts)`

Обрабатывает сообщение (message.topic).

```lua
need_topic(el "History", "PaymentCreated")
```

## Поправки

### `unrelate(spec)`

Убрать связи после построения модели: from/to — маски (заголовок, id, fqn), resource:<id> или элемент; kind — маска вида.

```lua
unrelate { from = "*Gateway*", to = "resource:postgres" }   -- ложная связь шлюза с БД
unrelate { from = "Payments", to = "History", kind = "grpc" }
```

### `tag(list, name)`

Тег элементам (для стилей и фильтров во view).

```lua
tag(els "Pay*", "legacy")               -- маска
tag(el "History", "critical")           -- один элемент
tag(els { kind = "gateway" }, "edge")   -- выборка
```

### `describe(target, text)`

Описание элемента.

```lua
describe("History", "История изменений сущностей: аудит и откат")
```

### `element(spec)`

Элемент, которого нет в коде: внешняя система, легаси. Доступен в этом файле сразу (el, relate).

```lua
-- внешняя система
local crm = element { id = "partner-crm", kind = "external", title = "CRM партнёра", tech = "SOAP" }
relate("Payments", crm, { kind = "http", title = "клиенты" })
-- контейнер в системе модели (легаси, которого нет в коде)
local billing = element { id = "billing-v1", kind = "container", title = "Billing v1", system = "internal", tags = { "legacy" } }
relate(billing, "Payments", "сверка")
```

## Объявления

### `script(spec)`

Метаданные скрипта: название, тип, запуск, метки. Первый оператор файла; только значения, без вычислений — c4gen читает блок, не выполняя скрипт.

```lua
script {
  title = "События платежей",
  type = "model",                 -- model, check, template, library
  enabled = true,                 -- false: только проверка вручную
  run = { "generate" },           -- когда запускать
  tags = { "события", "wolverine" },
}
show(facts.message_publish)
```

### `override(name)`

Выключить встроенную связку: grpc, yarp, gateway-spec, http-config, http-code, frontend-literals, messaging. Только в начале файла.

```lua
-- в начале файла: встроенный разбор маршрутов шлюзов выключен — шлюзы связывает это правило
override "yarp"
override { "grpc", "http-config" }   -- несколько сразу
```

### `classify_messages(spec)`

Доменные сообщения (маски по имени) не дают связей между контейнерами и не попадают в DIAG006; integration — исключения. Только в начале файла.

```lua
-- в начале файла: доменные события — внутри сервиса
classify_messages {
  domain      = { "*DomainEvent", "*.Domain.*" },
  integration = { "Order*DomainEvent" },   -- исключения: всё же интеграционные
}
```

## Файлы

### `files(mask)`

Файлы по маске от папки профиля (без bin, obj, node_modules, .git).

```lua
for _, path in ipairs(files "src/**/appsettings*.json") do
  print(path)
end
```

### `read(path)`

Текст файла (путь от папки профиля, до 5 МБ).

```lua
local text = read "frontend/acme-portal/src/api/api-routes.ts"
print(#text, "символов")
if text:find("history", 1, true) then print("есть пути history") end
```

### `json(path)`

JSON или JSONC (комментарии, висячие запятые) → таблица.

```lua
-- комментарии и висячие запятые допускаются
local cfg = json "src/Gateways/Acme.InternalGateway/appsettings.json"
local proxy = cfg.ReverseProxyConfiguration or {}
for name, cluster in pairs(proxy.Clusters or {}) do
  for _, dest in pairs(cluster.Destinations or {}) do
    print(name, dest.Address)
  end
end
```

### `grep(mask, pattern)`

Совпадения регулярного выражения .NET по строкам файлов (до 10 000).

```lua
-- строки вида  history: 'api/history/{id}'
for _, m in ipairs(grep("**/api-routes.ts", [=[(\w+):\s*'([^']+)']=])) do
  print(m.file .. ":" .. m.line, m[1], m[2], m.owner and m.owner.title)
end
-- именованные группы; совпадение как сторона — его владелец и доказательство
for _, m in ipairs(grep("**/api-routes.ts", [=[(?<name>\w+):\s*'(?<path>[^']+)']=])) do
  need_http(m, "* " .. ensure_slash(m.path), { weak = true })
end
```

### `host(value)`

Элемент по адресу или сетевому имени; не найден или неоднозначен — ошибка с кандидатами.

```lua
print(host("http://acme-history-api:8080").title)   -- по адресу
print(host("acme-payments-api").title)               -- по сетевому имени
local ok, err = pcall(host, "http://unknown:80")     -- не нашёл — ошибка с подсказкой
print(ok, err)
```

### `glob(text, mask)`

Совпадение текста с маской (как во where).

```lua
print(glob("src/Payments/obj/Gen.cs", "**/obj/**"))   -- true
print(glob("PolicyService", "~^Policy"))               -- true: регулярное выражение
```

### `ensure_slash(path)`

«policy/list» → «/policy/list».

```lua
print(ensure_slash "policy/list")    -- /policy/list
print(ensure_slash "/policy/list")   -- без изменений
```

### `trim(text)`

Без пробелов по краям.

```lua
print("[" .. trim("  History  ") .. "]")   -- [History]
```

### `split(text, sep)`

Разбить по разделителю (обычный текст).

```lua
for _, part in ipairs(split("Payments,History, Audit", ",")) do
  print(trim(part))
end
```

## Отладка

### `show(x, limit)`

Таблица в вывод rules test: выборка или группа «ключ → сколько».

```lua
show(facts.grpc_client, 20)              -- значение, проект, владелец, файл:строка
show(facts.grpc_client:group("value"))   -- ключ → сколько
show(els { kind = "gateway" })
```

### `print(...)`

Строка в вывод rules test с файл:строка.

```lua
print("клиентов gRPC:", facts.grpc_client:count())
```

### `warn(msg)`

Предупреждение во вкладку «Проблемы».

```lua
if facts.grpc_server:count() == 0 then
  warn("gRPC-серверов не нашлось — проверьте grpc.lua")
end
warn("yarp.lua — временное правило, до перехода на Routes")
```

### `expect(cond, msg)`

Проверка: не выполнилась — ошибка правила (rules test вернёт код 1).

```lua
local r = link { from = facts.grpc_client, to = facts.grpc_server, kind = "grpc" }
expect(r.linked > 0, "gRPC ничего не связал")
```

## Функции проверок кода

Фрагменты для скриптов проверок. Используйте `report` в отдельном скрипте `check`, а `file`, `template` и `language` в шаблоне. Для `use` создайте библиотеку common.lua.

### `file`

```lua
local structure = file "handler.cs.tpl"
```

### `template`

```lua
template { text = file "handler.cs.tpl", rules = { { id = "no-save", forbid = "SaveChangesAsync(", in_part = "body" } } }
```

### `language`

```lua
language { id = "python", extensions = { "py" }, comment = "#", strings = { '"', "'" }, indent = true }
```

### `use`

```lua
use "common"
```

### `report`

```lua
report({ file = "src/Order.cs", line = 5 }, "Проверьте обработчик")
```
