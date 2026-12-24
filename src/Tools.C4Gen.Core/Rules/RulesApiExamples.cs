namespace Tools.C4Gen.Rules;

// Файл генерируется вместе с docs/rules/functions.md из одного списка примеров; тест прогоняет каждый пример на фикстуре.
public static partial class RulesApi
{
    /// <summary>Пример на каждую функцию и метод (ключ — как в <see cref="Names"/>: link, Selection:where). Имена — из фикстуры Acme.</summary>
    public static readonly IReadOnlyDictionary<string, string> Examples = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["els"] = """
            -- все шлюзы: вид или тег gateway
            show(els { kind = "gateway" })
            -- по маске заголовка, id или имени проекта
            show(els "Pay*")
            -- контейнеры одной системы
            show(els { kind = "container", system = "internal" })
            """,
        ["el"] = """
            -- ровно один элемент; нет или несколько — ошибка с кандидатами
            local history = el "History"
            print(history.ref, history.kind, history.system)
            """,
        ["projects"] = """
            -- общие библиотеки и сколько сервисов их подключает
            for _, p in ipairs(projects "*.Sdk") do
              print(p.name, p:users():count(), "пользователей")
            end
            """,
        ["openapi"] = """
            -- операции спек сервиса History
            show(openapi():where { owner = "History" })
            -- операция по маске «МЕТОД /путь»
            show(openapi "GET /api/history/*")
            """,
        ["relations"] = """
            -- что c4gen уже построил от шлюза
            show(relations { from = "InternalGateway" })
            -- только HTTP-связи
            show(relations { kind = "http" })
            """,
        ["Selection:where"] = """
            -- маска, список масок, *_not и регулярное выражение (~ в начале)
            local clients = facts.grpc_client:where {
              file_not = { "**/obj/**", "**/*.Dto/**" },
              value    = "~^(History|Audit)",
            }
            show(clients)
            -- или функция-условие
            show(facts.grpc_client:where(function(f) return f.line > 5 end))
            """,
        ["Selection:map"] = """
            -- значения фактов списком (nil пропускается)
            local names = facts.grpc_server:map(function(f) return f.value end)
            print(table.concat(names, ", "))
            """,
        ["Selection:key"] = """
            -- клиент «HistoryServiceClient» ↔ сервер «HistoryService»: обрезаем суффикс
            local clients = facts.grpc_client:key(function(f) return (f.value:gsub("Client$", "")) end)
            show(clients)   -- в таблице: ключ ← значение
            link { from = clients, to = facts.grpc_server, kind = "grpc" }
            """,
        ["Selection:group"] = """
            -- сколько клиентов у каждого сервиса
            local by = facts.grpc_client:group("value")
            show(by)
            for service, list in pairs(by) do
              print(service, list:count())
            end
            """,
        ["Selection:users"] = """
            -- клиент объявлен в SDK: по копии факта на каждый сервис, который SDK подключил
            local clients = facts.grpc_client:where { project = "*.Sdk" }:users()
            show(clients)   -- owner у каждой копии — сервис-пользователь
            """,
        ["Selection:first"] = """
            local f = facts.grpc_server:first()
            if f then print(f.value, f.file, f.line) end
            """,
        ["Selection:count"] = """
            local n = facts.grpc_client:where { file_not = "**/obj/**" }:count()
            print("gRPC-клиентов вне obj:", n)
            """,
        ["Selection:unique"] = """
            -- различные сервисы, к которым ходят клиенты
            print(table.concat(facts.grpc_client:unique("value"), ", "))
            """,
        ["Element:facts"] = """
            -- факты одного сервиса
            local payments = el "Payments"
            show(payments:facts("message_publish"))
            show(payments:facts())   -- все виды
            """,
        ["Element:files"] = """
            -- конфиги проектов шлюза (маска — от папки проекта)
            for _, file in ipairs(el("InternalGateway"):files "appsettings*.json") do
              print(file)
            end
            """,
        ["Fact:users"] = """
            local f = facts.grpc_client:where { project = "*.Sdk" }:first()
            if f then
              for _, user in ipairs(f:users()) do
                print(f.value, "используется в", user.title)
              end
            end
            """,
        ["Project:users"] = """
            for _, p in ipairs(projects "*.Sdk") do
              local titles = p:users():map(function(e) return e.title end)
              print(p.name, "→", table.concat(titles, ", "))
            end
            """,
        ["link"] = """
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
            """,
        ["relate"] = """
            relate("InternalGateway", "History", { kind = "grpc", title = "старая архитектура" })
            relate(el "Payments", "resource:postgres", "хранит платежи")
            -- факт как сторона: берётся его владелец, сам факт — доказательство
            local call = facts.http_client:where { value = "History" }:first()
            if call then relate(call, "History", { kind = "http", title = call.extra }) end
            """,
        ["provide"] = """
            -- сервис отдаёт маршрут, которого нет в спеке (сервис на контроллерах)
            provide(el "History", "http.route", "GET /api/history/{id}")
            """,
        ["need"] = """
            -- сервису нужен чужой контракт: пару найдёт сопоставление контрактов
            need(el "Payments", "grpc.method", "HistoryService", { kind = "grpc", title = "история" })
            """,
        ["provide_http"] = """
            -- шлюз пропускает /api/history/** к сервису History (как маршрут YARP)
            provide_http(el "InternalGateway", "/api/history/**", { via = el "History" })
            """,
        ["need_http"] = """
            -- фронт вызывает операцию
            need_http(el "acme-portal", "GET /api/history/{id}")
            -- строка из кода: weak — без «/» в начале, с baseURL, незначимые сегменты
            need_http(el "acme-portal", "* " .. ensure_slash("history/{id}"), { weak = true })
            """,
        ["provide_grpc"] = """
            provide_grpc(el "History", "HistoryService")
            """,
        ["need_grpc"] = """
            -- клиент сгенерирован в общем проекте — объявляем вызов вручную
            need_grpc(el "Payments", "HistoryService")
            """,
        ["provide_topic"] = """
            -- публикация через обёртку шины, которую сканер не знает
            provide_topic(el "Payments", "PaymentCreated")
            """,
        ["need_topic"] = """
            need_topic(el "History", "PaymentCreated")
            """,
        ["unrelate"] = """
            unrelate { from = "*Gateway*", to = "resource:postgres" }   -- ложная связь шлюза с БД
            unrelate { from = "Payments", to = "History", kind = "grpc" }
            """,
        ["tag"] = """
            tag(els "Pay*", "legacy")               -- маска
            tag(el "History", "critical")           -- один элемент
            tag(els { kind = "gateway" }, "edge")   -- выборка
            """,
        ["describe"] = """
            describe("History", "История изменений сущностей: аудит и откат")
            """,
        ["element"] = """
            -- внешняя система
            local crm = element { id = "partner-crm", kind = "external", title = "CRM партнёра", tech = "SOAP" }
            relate("Payments", crm, { kind = "http", title = "клиенты" })
            -- контейнер в системе модели (легаси, которого нет в коде)
            local billing = element { id = "billing-v1", kind = "container", title = "Billing v1", system = "internal", tags = { "legacy" } }
            relate(billing, "Payments", "сверка")
            """,
        ["file"] = """
            local structure = file "handler.cs.tpl"
            """,
        ["template"] = """
            template { text = file "handler.cs.tpl", rules = { { id = "no-save", forbid = "SaveChangesAsync(", in_part = "body" } } }
            """,
        ["language"] = """
            language { id = "python", extensions = { "py" }, comment = "#", strings = { '"', "'" }, indent = true }
            """,
        ["use"] = """
            use "common"
            """,
        ["report"] = """
            report({ file = "src/Order.cs", line = 5 }, "Проверьте обработчик")
            """,
        ["script"] = """
            script {
              title = "События платежей",
              type = "model",                 -- model, check, template, library
              enabled = true,                 -- false: только проверка вручную
              run = { "generate" },           -- когда запускать
              tags = { "события", "wolverine" },
            }
            show(facts.message_publish)
            """,
        ["override"] = """
            -- в начале файла: встроенный разбор маршрутов шлюзов выключен — шлюзы связывает это правило
            override "yarp"
            override { "grpc", "http-config" }   -- несколько сразу
            """,
        ["classify_messages"] = """
            -- в начале файла: доменные события — внутри сервиса
            classify_messages {
              domain      = { "*DomainEvent", "*.Domain.*" },
              integration = { "Order*DomainEvent" },   -- исключения: всё же интеграционные
            }
            """,
        ["files"] = """
            for _, path in ipairs(files "src/**/appsettings*.json") do
              print(path)
            end
            """,
        ["read"] = """
            local text = read "frontend/acme-portal/src/api/api-routes.ts"
            print(#text, "символов")
            if text:find("history", 1, true) then print("есть пути history") end
            """,
        ["json"] = """
            -- комментарии и висячие запятые допускаются
            local cfg = json "src/Gateways/Acme.InternalGateway/appsettings.json"
            local proxy = cfg.ReverseProxyConfiguration or {}
            for name, cluster in pairs(proxy.Clusters or {}) do
              for _, dest in pairs(cluster.Destinations or {}) do
                print(name, dest.Address)
              end
            end
            """,
        ["grep"] = """
            -- строки вида  history: 'api/history/{id}'
            for _, m in ipairs(grep("**/api-routes.ts", [=[(\w+):\s*'([^']+)']=])) do
              print(m.file .. ":" .. m.line, m[1], m[2], m.owner and m.owner.title)
            end
            -- именованные группы; совпадение как сторона — его владелец и доказательство
            for _, m in ipairs(grep("**/api-routes.ts", [=[(?<name>\w+):\s*'(?<path>[^']+)']=])) do
              need_http(m, "* " .. ensure_slash(m.path), { weak = true })
            end
            """,
        ["host"] = """
            print(host("http://acme-history-api:8080").title)   -- по адресу
            print(host("acme-payments-api").title)               -- по сетевому имени
            local ok, err = pcall(host, "http://unknown:80")     -- не нашёл — ошибка с подсказкой
            print(ok, err)
            """,
        ["glob"] = """
            print(glob("src/Payments/obj/Gen.cs", "**/obj/**"))   -- true
            print(glob("PolicyService", "~^Policy"))               -- true: регулярное выражение
            """,
        ["ensure_slash"] = """
            print(ensure_slash "policy/list")    -- /policy/list
            print(ensure_slash "/policy/list")   -- без изменений
            """,
        ["trim"] = """
            print("[" .. trim("  History  ") .. "]")   -- [History]
            """,
        ["split"] = """
            for _, part in ipairs(split("Payments,History, Audit", ",")) do
              print(trim(part))
            end
            """,
        ["show"] = """
            show(facts.grpc_client, 20)              -- значение, проект, владелец, файл:строка
            show(facts.grpc_client:group("value"))   -- ключ → сколько
            show(els { kind = "gateway" })
            """,
        ["print"] = """
            print("клиентов gRPC:", facts.grpc_client:count())
            """,
        ["warn"] = """
            if facts.grpc_server:count() == 0 then
              warn("gRPC-серверов не нашлось — проверьте grpc.lua")
            end
            warn("yarp.lua — временное правило, до перехода на Routes")
            """,
        ["expect"] = """
            local r = link { from = facts.grpc_client, to = facts.grpc_server, kind = "grpc" }
            expect(r.linked > 0, "gRPC ничего не связал")
            """,
    };
}
