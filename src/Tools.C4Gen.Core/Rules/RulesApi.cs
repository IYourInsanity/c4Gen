using System.Text;

namespace Tools.C4Gen.Rules;

public sealed record ApiParam(string Name, string Type, string Doc);

/// <param name="Owner">null — глобальная функция; иначе класс метода (Selection, Element, Fact, Project).</param>
public sealed record ApiFunction(string Name, string Group, string Doc, ApiParam[] Params, string? Returns, string? Owner = null);

public sealed record ApiField(string Name, string Type, string Doc);

public sealed record ApiClass(string Name, string Doc, ApiField[] Fields, string? Parent = null);

/// <summary>
/// Описание API правил — один источник для аннотаций LuaLS (c4gen.d.lua, <see cref="LuaDefinitions"/>) и справки
/// (<see cref="Markdown"/>). Тест сверяет его с prelude.lua: функция без описания или описание без функции — красный тест.
/// </summary>
public static partial class RulesApi
{
    private const string Sel = "c4gen.Selection";
    private const string Filter = "string|table|fun(item: any): boolean";

    /// <summary>Виды фактов протокола → поле facts.&lt;имя&gt;.</summary>
    public static readonly (string Field, string Kind, string Doc)[] FactKinds =
    [
        ("grpc_client", "grpc.client", "gRPC-клиент: значение — имя сервиса (PolicyService)"),
        ("grpc_server", "grpc.server", "gRPC-сервер: значение — имя сервиса"),
        ("message_publish", "message.publish", "публикация сообщения"),
        ("message_consume", "message.consume", "обработка сообщения"),
        ("message_request", "message.request", "запрос через шину"),
        ("http_client", "http.client", "HTTP-клиент: значение — имя, detail — происхождение (config:…, template:…, httpclient, refit), extra — адрес"),
        ("http_frontend_call", "http.frontend-call", "вызов фронта (каталог endpoints, строка кода)"),
        ("config_section", "config.section", "секция конфига, которую читает код"),
        ("config_url", "config.url", "адрес в конфиге"),
        ("code_match", "code.match", "совпал фрагмент кода способа поиска реестра: значение — ключ способа"),
        ("config_match", "config.match", "совпала секция способа поиска реестра: detail — путь, extra — значение"),
        ("resource_type", "resource.type", "тип ресурса в коде (DbContext, IConnectionMultiplexer…)"),
        ("db_context", "db.context", "DbContext"),
        ("interface", "interface", "интерфейс сервиса (grpc, signalr, background…)"),
        ("auth_token_client", "auth.token-client", "клиент токенов"),
        ("gateway_route", "gateway.route", "маршрут шлюза: attrs.cluster, attrs.path, attrs.upstream"),
        ("gateway_cluster", "gateway.cluster", "кластер шлюза: attrs.address"),
        ("openapi_doc", "openapi.doc", "спека OpenAPI"),
        ("openapi_endpoint", "openapi.endpoint", "операция спеки: attrs.method, attrs.path, attrs.operationId"),
        ("api_reference", "api.reference", "ссылка клиента на спеку"),
        ("source_file", "source.file", "исходный файл проекта"),
    ];

    public static readonly ApiClass[] Classes =
    [
        new("c4gen.Selection", "Выборка: массив Lua с методами; методы возвращают новую выборку.", [new("[integer]", "any", "элементы выборки")]),
        new("c4gen.Fact", "Факт анализатора.",
        [
            new("kind", "string", "вид факта (grpc.client…)"), new("value", "string", "значение"), new("detail", "string?", "уточнение"),
            new("extra", "string?", "дополнительное значение"), new("attrs", "table<string, string>", "атрибуты протокола"),
            new("file", "string?", "файл от папки профиля"), new("line", "integer", "строка"), new("project", "string", "имя проекта"),
            new("analyzer", "string", "анализатор"), new("owner", "c4gen.Element?", "контейнер-«дом» проекта; nil у библиотеки без дома"),
            new("key", "any", "ключ после :key()"),
        ]),
        new("c4gen.Element", "Элемент модели.",
        [
            new("ref", "string", "ссылка для результатов: dotnet:<fqn>, id фрагмента, rules:<id>"), new("id", "string", "id"),
            new("fqn", "string", "полное имя"), new("title", "string", "заголовок"), new("kind", "string", "system, container, component, actor, external_system…"),
            new("tags", "string[]", "теги (gateway, frontend, webapi…)"), new("meta", "table<string, string>", "метаданные"),
            new("system", "string?", "id системы"), new("projects", "string[]", "имена проектов"), new("hosts", "string[]", "сетевые имена"),
            new("analyzer", "string", "анализатор"),
        ]),
        new("c4gen.Project", "Единица анализатора: проект .NET, npm-пакет.",
        [
            new("name", "string", "имя"), new("path", "string", "манифест от папки профиля"), new("kind", "string", "service, library, frontend…"),
            new("analyzer", "string", "анализатор"), new("owner", "c4gen.Element?", "контейнер-«дом»"), new("refs", "string[]", "проекты, на которые ссылается"),
            new("packages", "string[]", "пакеты"),
        ]),
        new("c4gen.Relation", "Связь, построенная c4gen до правил.",
        [
            new("from", "c4gen.Element", "откуда"), new("to", "c4gen.Element", "куда"), new("kind", "string?", "вид"),
            new("title", "string?", "подпись"), new("inferred", "boolean", "догадка"),
        ]),
        new("c4gen.Match", "Совпадение grep.",
        [
            new("file", "string", "файл от папки профиля"), new("line", "integer", "строка"), new("text", "string", "строка целиком"),
            new("match", "string", "совпадение"), new("owner", "c4gen.Element?", "контейнер проекта, в папке которого файл"),
            new("project", "string?", "проект"), new("[integer]", "string", "группы регулярного выражения"),
        ]),
        new("c4gen.Operation", "Операция спеки OpenAPI.",
        [
            new("method", "string", "метод"), new("path", "string", "путь"), new("value", "string", "«GET /api/x»"),
            new("owner", "c4gen.Element?", "сервис"), new("operationId", "string?", "operationId"), new("tag", "string?", "тег"),
        ]),
        new("c4gen.LinkSpec", "Параметры link.",
        [
            new("from", Sel, "выборка (факты, элементы)"), new("to", Sel, "выборка"),
            new("on", "string|fun(item: any): any", "поле или функция ключа для обеих сторон; по умолчанию key, иначе value"),
            new("on_from", "string|fun(item: any): any", "ключ стороны from"), new("on_to", "string|fun(item: any): any", "ключ стороны to"),
            new("kind", "string?", "вид связи: http, grpc, async, proxy, uses (по умолчанию) или свой"),
            new("title", "string?", "шаблон подписи: {value}, {key}, {from}, {to}"), new("tech", "string?", "технология"),
            new("desc", "string?", "описание"), new("inferred", "boolean?", "догадка (пунктир)"),
        ]),
        new("c4gen.LinkReport", "Итог link.",
        [
            new("linked", "integer", "связано пар"), new("unmatched_from", "string[]", "ключи from без пары"),
            new("unmatched_to", "string[]", "ключи to без пары"), new("no_owner", "integer", "факты без владельца"),
            new("self", "integer", "пары внутри одного контейнера"),
        ]),
        new("c4gen.RelationOptions", "Параметры relate.",
        [
            new("kind", "string?", "вид связи"), new("title", "string?", "подпись"), new("tech", "string?", "технология"),
            new("desc", "string?", "описание"), new("inferred", "boolean?", "догадка"), new("evidence", "table?", "факт или совпадение — доказательство"),
        ]),
        new("c4gen.ContractOptions", "Параметры provide/need.",
        [
            new("via", "c4gen.Element|string?", "provide: шлюз пропускает к этому сервису"), new("weak", "boolean?", "need: слабое требование (строка, похожая на путь)"),
            new("kind", "string?", "need: вид связи"), new("title", "string?", "need: подпись"), new("inferred", "boolean?", "need: догадка"),
            new("attrs", "table<string, string>?", "атрибуты контракта"), new("evidence", "table?", "факт или совпадение — доказательство"),
        ]),
        new("c4gen.ElementSpec", "Параметры element.",
        [
            new("id", "string", "id (ref будет rules:<id>)"), new("kind", "string?", "external (по умолчанию), system, container, component, person"),
            new("title", "string?", "заголовок"), new("system", "string?", "система для container"), new("parent", "c4gen.Element|string?", "родитель"),
            new("tech", "string?", "технология"), new("desc", "string?", "описание"), new("tags", "string[]?", "теги"),
        ]),
        new("c4gen.ScriptSpec", "Метаданные скрипта",
        [
            new("title", "string?", "название в списке; без него — первый комментарий"),
            new("type", "\"model\"|\"check\"|\"template\"|\"library\"|nil", "тип, по умолчанию model"),
            new("enabled", "boolean?", "false — только проверка вручную"),
            new("run", "string|string[]|nil", "когда запускать: generate, analyze"),
            new("applies", "{ files: string|string[], except: string|string[]|nil }?", "к каким файлам применять (check, template)"),
            new("tags", "string|string[]|nil", "метки для поиска и группировки"),
        ]),
    ];

    public static readonly ApiFunction[] Functions =
    [
        new("file", "Проверки", "Прочитать соседний файл структуры.", [new("name", "string", "имя файла .tpl")], "string"),
        new("template", "Проверки", "Задать структуру и правила файла.", [new("spec", "{ text: string, rules: table[]? }", "структура и проверки")], null),
        new("language", "Проверки", "Добавить язык для текущего шаблона.", [new("spec", "{ id: string, comment: string, strings: string[], indent: boolean?, extensions: string[]? }", "лексика")], null),
        new("use", "Проверки", "Подключить библиотеку один раз.", [new("name", "string", "имя без .lua")], null),
        new("report", "Проверки", "Сообщить о нарушении из скрипта check.", [new("at", "c4gen.Fact|{file: string, line: integer}", "факт или место"), new("message", "string", "сообщение")], null),
        // ---- данные
        new("els", "Данные", "Элементы модели. Строка — маска по заголовку, id, fqn, ref или имени проекта; таблица — kind (вид или тег), tag, system, title, project, analyzer.",
            [new("filter", Filter + "?", "условие")], Sel),
        new("el", "Данные", "Ровно один элемент; ноль или несколько — ошибка с кандидатами.", [new("filter", Filter, "условие")], "c4gen.Element"),
        new("projects", "Данные", "Единицы всех анализаторов: проекты .NET, npm-пакеты.", [new("filter", Filter + "?", "маска имени/пути или условие")], Sel),
        new("openapi", "Данные", "Операции спек OpenAPI.", [new("filter", Filter + "?", "маска «GET /api/x» или условие")], Sel),
        new("relations", "Данные", "Связи, построенные c4gen до правил.", [new("filter", "table|fun(item: any): boolean?", "условие (from, to, kind, title)")], Sel),

        // ---- выборки
        new("where", "Выборки", "Фильтр: ключи — поля (value, file, project, owner, kind, detail…) и их *_not; значение — маска или список масок; ~ в начале — регулярное выражение.",
            [new("spec", "table|fun(item: any): boolean", "условия")], Sel, "Selection"),
        new("map", "Выборки", "Преобразовать элементы (nil пропускается).", [new("fn", "fun(item: any): any", "функция")], Sel, "Selection"),
        new("key", "Выборки", "Нормализованный ключ — его берёт link по умолчанию.", [new("fn", "string|fun(item: any): any", "поле или функция")], Sel, "Selection"),
        new("group", "Выборки", "Таблица «ключ → выборка».", [new("fn", "string|fun(item: any): any", "поле или функция")], "table<string, c4gen.Selection>", "Selection"),
        new("users", "Выборки", "Факт или проект библиотеки → по копии на каждый контейнер, который её подключает (owner подменяется).", [], Sel, "Selection"),
        new("first", "Выборки", "Первый элемент или nil.", [], "any", "Selection"),
        new("count", "Выборки", "Число элементов.", [], "integer", "Selection"),
        new("unique", "Выборки", "Различные значения поля.", [new("field", "string|fun(item: any): any", "поле или функция")], Sel, "Selection"),
        new("facts", "Выборки", "Факты проектов элемента.", [new("kind", "string?", "вид: grpc_client…; без него — все")], Sel, "Element"),
        new("files", "Выборки", "Файлы проектов элемента по маске (gw:files \"appsettings*.json\"); файлы вложенных проектов других элементов не входят.", [new("mask", "string?", "маска от папки проекта")], Sel, "Element"),
        new("users", "Выборки", "Контейнеры, которые подключают проект факта.", [], Sel, "Fact"),
        new("users", "Выборки", "Контейнеры, которые подключают проект.", [], Sel, "Project"),

        // ---- результат
        new("link", "Результат", "Соединяет владельцев пар с одинаковым ключом; связь контейнера с самим собой пропускается.",
            [new("spec", "c4gen.LinkSpec", "параметры")], "c4gen.LinkReport"),
        new("relate", "Результат", "Прямая связь. from/to — элемент, факт или совпадение (их владелец), маска для el(), resource:<id> или system:<id>.",
            [new("from", "any", "откуда"), new("to", "any", "куда"), new("opts", "string|c4gen.RelationOptions?", "подпись или параметры")], null),
        new("provide", "Результат", "Элемент предоставляет контракт (http.route, grpc.method, message.topic или свой вид).",
            [new("target", "any", "элемент, факт или совпадение"), new("kind", "string", "вид контракта"), new("key", "string", "ключ"), new("opts", "c4gen.ContractOptions?", "параметры")], null),
        new("need", "Результат", "Элементу нужен чужой контракт; пару найдёт обычное сопоставление контрактов.",
            [new("target", "any", "элемент, факт или совпадение"), new("kind", "string", "вид контракта"), new("key", "string", "ключ"), new("opts", "c4gen.ContractOptions?", "параметры")], null),
        new("provide_http", "Результат", "provide(target, \"http.route\", \"GET /api/x\", opts).", [new("target", "any", "элемент"), new("route", "string", "«МЕТОД /путь» или «/путь»"), new("opts", "c4gen.ContractOptions?", "параметры")], null),
        new("need_http", "Результат", "need(target, \"http.route\", route, opts); weak = true — как строка фронта.", [new("target", "any", "элемент"), new("route", "string", "«МЕТОД /путь»"), new("opts", "c4gen.ContractOptions?", "параметры")], null),
        new("provide_grpc", "Результат", "provide(target, \"grpc.method\", service, opts).", [new("target", "any", "элемент"), new("service", "string", "имя сервиса"), new("opts", "c4gen.ContractOptions?", "параметры")], null),
        new("need_grpc", "Результат", "need(target, \"grpc.method\", service, opts).", [new("target", "any", "элемент"), new("service", "string", "имя сервиса"), new("opts", "c4gen.ContractOptions?", "параметры")], null),
        new("provide_topic", "Результат", "Публикует сообщение (message.topic).", [new("target", "any", "элемент"), new("topic", "string", "сообщение или топик"), new("opts", "c4gen.ContractOptions?", "параметры")], null),
        new("need_topic", "Результат", "Обрабатывает сообщение (message.topic).", [new("target", "any", "элемент"), new("topic", "string", "сообщение или топик"), new("opts", "c4gen.ContractOptions?", "параметры")], null),
        new("unrelate", "Поправки", "Убрать связи после построения модели: from/to — маски (заголовок, id, fqn), resource:<id> или элемент; kind — маска вида.",
            [new("spec", "{ from: any, to: any, kind: string? }", "что убрать")], null),
        new("tag", "Поправки", "Тег элементам (для стилей и фильтров во view).", [new("list", "any", "элемент, выборка или маска"), new("name", "string", "тег")], null),
        new("describe", "Поправки", "Описание элемента.", [new("target", "any", "элемент или маска"), new("text", "string", "описание")], null),
        new("element", "Поправки", "Элемент, которого нет в коде: внешняя система, легаси. Доступен в этом файле сразу (el, relate).",
            [new("spec", "c4gen.ElementSpec", "параметры")], "c4gen.Element"),
        new("script", "Объявления", "Метаданные скрипта: название, тип, запуск, метки. Первый оператор файла; только значения, без вычислений — c4gen читает блок, не выполняя скрипт.",
            [new("spec", "c4gen.ScriptSpec", "метаданные")], null),
        new("override", "Объявления", "Выключить встроенную связку: grpc, yarp, gateway-spec, http-config, http-code, frontend-literals, messaging. Только в начале файла.",
            [new("name", "string|string[]", "связка")], null),
        new("classify_messages", "Объявления", "Доменные сообщения (маски по имени) не дают связей между контейнерами и не попадают в DIAG006; integration — исключения. Только в начале файла.",
            [new("spec", "{ domain: string|string[], integration: (string|string[])? }", "маски")], null),

        // ---- файлы и текст
        new("files", "Файлы", "Файлы по маске от папки профиля (без bin, obj, node_modules, .git).", [new("mask", "string?", "маска")], Sel),
        new("read", "Файлы", "Текст файла (путь от папки профиля, до 5 МБ).", [new("path", "string", "путь")], "string"),
        new("json", "Файлы", "JSON или JSONC (комментарии, висячие запятые) → таблица.", [new("path", "string", "путь")], "table"),
        new("grep", "Файлы", "Совпадения регулярного выражения .NET по строкам файлов (до 10 000).", [new("mask", "string", "маска файлов"), new("pattern", "string", "регулярное выражение")], Sel),
        new("host", "Файлы", "Элемент по адресу или сетевому имени; не найден или неоднозначен — ошибка с кандидатами.", [new("value", "string", "адрес или имя")], "c4gen.Element"),
        new("glob", "Файлы", "Совпадение текста с маской (как во where).", [new("text", "string", "текст"), new("mask", "string", "маска")], "boolean"),
        new("ensure_slash", "Файлы", "«policy/list» → «/policy/list».", [new("path", "string", "путь")], "string"),
        new("trim", "Файлы", "Без пробелов по краям.", [new("text", "string", "текст")], "string"),
        new("split", "Файлы", "Разбить по разделителю (обычный текст).", [new("text", "string", "текст"), new("sep", "string?", "разделитель, по умолчанию «,»")], "string[]"),

        // ---- отладка
        new("show", "Отладка", "Таблица в вывод rules test: выборка или группа «ключ → сколько».", [new("x", "any", "что показать"), new("limit", "integer?", "строк, по умолчанию 50")], null),
        new("print", "Отладка", "Строка в вывод rules test с файл:строка.", [new("...", "any", "значения")], null),
        new("warn", "Отладка", "Предупреждение во вкладку «Проблемы».", [new("msg", "string", "текст")], null),
        new("expect", "Отладка", "Проверка: не выполнилась — ошибка правила (rules test вернёт код 1).", [new("cond", "any", "условие"), new("msg", "string?", "текст ошибки")], "any"),
    ];

    /// <summary>Имена глобальных функций и методов (Класс:метод) — для сверки с prelude.lua.</summary>
    public static IEnumerable<string> Names => Functions.Select(KeyOf);

    public static string KeyOf(ApiFunction f) => f.Owner is null ? f.Name : $"{f.Owner}:{f.Name}";

    /// <summary>Пример функции из <see cref="Examples"/> или null.</summary>
    public static string? ExampleOf(ApiFunction f) => Examples.GetValueOrDefault(KeyOf(f));

    // ================================================================== c4gen.d.lua

    /// <summary>Аннотации Lua Language Server: автодополнение и подсказки в VS Code (расширение Lua, sumneko).</summary>
    public static string LuaDefinitions()
    {
        var sb = new StringBuilder();
        sb.Append("---@meta c4gen\n");
        sb.Append("-- API правил c4gen для Lua Language Server. Файл создаёт `c4gen rules init`; не правьте — перезапишется.\n");
        sb.Append("-- Это не правило: c4gen не выполняет *.d.lua.\n\n");

        foreach (var c in Classes)
        {
            sb.Append($"---{c.Doc}\n");
            sb.Append($"---@class {c.Name}{(c.Parent is null ? "" : ": " + c.Parent)}\n");
            foreach (var f in c.Fields) sb.Append($"---@field {f.Name} {f.Type} {f.Doc}\n");
            foreach (var m in Functions.Where(m => m.Owner is not null && "c4gen." + m.Owner == c.Name))
                sb.Append($"---@field {m.Name} fun(self: {c.Name}{string.Concat(m.Params.Select(p => $", {LuaParam(p)}: {p.Type}"))}){(m.Returns is null ? "" : ": " + m.Returns)} {m.Doc}\n");
            sb.Append('\n');
        }

        sb.Append("---Факты анализаторов по видам; свои виды анализаторов — facts[\"node.xxx\"], все — facts.all.\n");
        sb.Append("---@class c4gen.Facts\n");
        sb.Append($"---@field all {Sel} все факты\n");
        foreach (var (field, kind, doc) in FactKinds) sb.Append($"---@field {field} {Sel} {kind}: {doc}\n");
        sb.Append("---@field [string] c4gen.Selection\n");
        sb.Append("---@type c4gen.Facts\n");
        sb.Append("facts = {}\n\n");

        foreach (var f in Functions.Where(f => f.Owner is null))
        {
            sb.Append($"---{f.Doc}\n");
            if (ExampleOf(f) is { } example)
            {
                sb.Append("---\n---Пример:\n---```lua\n");
                foreach (var line in example.Split('\n')) sb.Append("---").Append(line).Append('\n');
                sb.Append("---```\n");
            }
            foreach (var p in f.Params) sb.Append(p.Name == "..." ? $"---@param ... {p.Type}\n" : $"---@param {p.Name} {p.Type} {p.Doc}\n");
            if (f.Returns is not null) sb.Append($"---@return {f.Returns}\n");
            sb.Append($"function {f.Name}({string.Join(", ", f.Params.Select(p => p.Name))}) end\n\n");
        }
        return sb.ToString();
    }

    private static string LuaParam(ApiParam p) => p.Name == "..." ? "..." : p.Name;

    // ================================================================== справка

    /// <summary>Справочник «функция — описание — пример» (c4gen rules api --examples; docs/rules/functions.md).</summary>
    public static string Reference()
    {
        var sb = new StringBuilder();
        foreach (var group in Functions.GroupBy(f => f.Group))
        {
            sb.Append($"## {group.Key}\n\n");
            foreach (var f in group)
            {
                sb.Append($"### {(f.Owner is null ? "" : f.Owner + ":")}{f.Name}({string.Join(", ", f.Params.Select(p => p.Name))})\n\n{f.Doc}\n\n");
                if (ExampleOf(f) is { } example) sb.Append("```lua\n").Append(example).Append("\n```\n\n");
            }
        }
        return sb.ToString();
    }

    /// <summary>Таблицы API по группам — для справки и `c4gen rules api`.</summary>
    public static string Markdown()
    {
        var sb = new StringBuilder();
        foreach (var group in Functions.GroupBy(f => f.Group))
        {
            sb.Append($"### {group.Key}\n\n| Функция | Что делает |\n|---|---|\n");
            foreach (var f in group)
            {
                var signature = (f.Owner is null ? "" : ":") + $"{f.Name}({string.Join(", ", f.Params.Select(p => p.Name))})";
                var whose = f.Owner switch
                {
                    null => null,
                    "Selection" => "выборки",
                    "Element" => "элемента",
                    "Fact" => "факта",
                    _ => "проекта",
                };
                var owner = whose is null ? "" : " — у " + whose;
                sb.Append($"| `{signature}`{owner} | {f.Doc.Replace("|", "\\|")} |\n");
            }
            sb.Append('\n');
        }
        sb.Append("### Виды фактов\n\n| facts.… | Вид протокола | Что это |\n|---|---|---|\n");
        foreach (var (field, kind, doc) in FactKinds) sb.Append($"| `{field}` | `{kind}` | {doc} |\n");
        return sb.ToString();
    }
}
