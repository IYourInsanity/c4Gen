namespace Tools.C4Gen.Protocol;

/// <summary>
/// c4gen-analyzer.json рядом с исполняемым файлом анализатора (docs/protocol/schema/analyzer-manifest.v1.schema.json):
/// кто он, как запускать, что умеет и что означают его виды элементов, связей и контрактов.
/// </summary>
public sealed class AnalyzerManifest
{
    public const string FileName = "c4gen-analyzer.json";

    /// <summary>Он же имя раздела конфига analyzers.&lt;id&gt; и префикс id во фрагменте.</summary>
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Что анализатор разбирает и что даёт — показывается в c4gen (вкладка «Анализаторы», подсказки), ядро своих описаний экосистем не держит.</summary>
    public string? Description { get; set; }
    public string Version { get; set; } = "";
    /// <summary>Поддерживаемые версии протокола: «1» или «1-2».</summary>
    public string Protocol { get; set; } = Fragment.CurrentProtocol;
    /// <summary>Запуск в режиме stdio; первый элемент — путь относительно манифеста.</summary>
    public List<string> Command { get; set; } = [];
    public DetectRule? Detect { get; set; }
    public ConfigInfo? Config { get; set; }
    public List<ElementKind> ElementKinds { get; set; } = [];
    public List<RelationKind> RelationKinds { get; set; } = [];
    public List<ContractKind> ContractKinds { get; set; } = [];
    public List<RuleInfo> Rules { get; set; } = [];
    public List<string> Help { get; set; } = [];
    /// <summary>
    /// Источники других анализаторов, которые этот берёт на себя: «dotnet:frontend» — фронты (package.json) больше не ищет dotnet.
    /// Действует, пока анализатор включён и ему доверяют; так одна экосистема не попадает в модель дважды.
    /// </summary>
    public List<string> Replaces { get; set; } = [];

    /// <summary>
    /// Виды источников, которые анализатор умеет разбирать (солюшен, пакет npm, папка модов): заготовки для реестра sources[]
    /// в c4gen.json. По ним Desktop предлагает найденные в папке файлы, а оркестратор передаёт пути источников анализатору.
    /// </summary>
    public List<SourcePreset> Sources { get; set; } = [];

    /// <summary>Заготовка источника по виду (kind) или первая, если вид не указан.</summary>
    public SourcePreset? PresetFor(string? kind) =>
        Sources.FirstOrDefault(p => string.Equals(p.Id, kind, StringComparison.OrdinalIgnoreCase))
        ?? (string.IsNullOrWhiteSpace(kind) ? Sources.FirstOrDefault() : null);

    /// <summary>Источники анализатора <paramref name="analyzerId"/>, которые этот заменяет («dotnet:frontend» → frontend).</summary>
    public IEnumerable<string> ReplacedSources(string analyzerId) => Replaces
        .Where(r => r.StartsWith(analyzerId + ":", StringComparison.OrdinalIgnoreCase))
        .Select(r => r[(analyzerId.Length + 1)..].Trim())
        .Where(r => r.Length > 0);

    /// <summary>Папка, из которой прочитан манифест (не сериализуется) — от неё считается путь команды.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Directory { get; set; }

    /// <summary>Поддерживает ли анализатор версию протокола оркестратора.</summary>
    public bool Supports(string protocol)
    {
        if (!int.TryParse(protocol, out var wanted)) return false;
        var parts = Protocol.Split('-', 2, StringSplitOptions.TrimEntries);
        if (!int.TryParse(parts[0], out var from)) return false;
        var to = parts.Length == 2 && int.TryParse(parts[1], out var upper) ? upper : from;
        return wanted >= from && wanted <= to;
    }
}

/// <summary>Вид источника анализатора — заготовка записи sources[] в c4gen.json.</summary>
public sealed class SourcePreset
{
    /// <summary>Вид источника (sources[].kind): solution, project, package, mods…</summary>
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    /// <summary>Маски файлов от папки профиля, по которым находятся кандидаты («**/*.slnx», «**/package.json»).</summary>
    public List<string> Find { get; set; } = [];
    /// <summary>Что записывается в path источника: file — найденный файл, folder — его папка.</summary>
    public string Target { get; set; } = "file";
    /// <summary>
    /// Ключ настроек анализатора, в который передаются пути источников этого вида (абсолютные). Пусто — анализатор
    /// встроен и читает реестр сам (dotnet).
    /// </summary>
    public string? Setting { get; set; }
    /// <summary>Настройка — список путей (true) или один путь (false: берётся первый источник).</summary>
    public bool Multiple { get; set; } = true;
    /// <summary>Исключения по умолчанию для нового источника (маски имён проектов, пакетов).</summary>
    public List<string> Exclude { get; set; } = [];
}

public sealed class DetectRule
{
    public List<string> Files { get; set; } = [];
    public List<string> Exclude { get; set; } = [];
}

public sealed class ConfigInfo
{
    /// <summary>JSON Schema раздела analyzers.&lt;id&gt; (относительно манифеста): по ней Desktop строит форму.</summary>
    public string? Schema { get; set; }
    public string? Category { get; set; }
}

public sealed class ElementKind
{
    public string Id { get; set; } = "";
    public string C4 { get; set; } = C4Levels.Container;
    public string? Title { get; set; }
    public string? Shape { get; set; }
    public string? Color { get; set; }
    public string? Icon { get; set; }
}

public sealed class RelationKind
{
    public string Id { get; set; } = "";
    public string? Title { get; set; }
    /// <summary><see cref="Semantics"/> — по смыслу работают общие правила (циклы, общие данные…).</summary>
    public string Semantics { get; set; } = "uses";
    public string? Line { get; set; }
    public string? Color { get; set; }
    public string? Head { get; set; }
}

/// <summary>Смысл вида связи для общих правил оркестратора.</summary>
public static class Semantics
{
    /// <summary>Синхронный вызов: HTTP, gRPC, remote.call — циклы, цепочки, веер.</summary>
    public const string Sync = "sync";
    /// <summary>Событие, сообщение — без подписчиков / без издателя.</summary>
    public const string Async = "async";
    /// <summary>Общие данные: БД, прототипы Factorio.</summary>
    public const string Data = "data";
    public const string Dependency = "dependency";
    public const string Conflict = "conflict";
    /// <summary>Шлюз → сервис.</summary>
    public const string Proxy = "proxy";
    public const string Hosts = "hosts";
    public const string Uses = "uses";
    public static readonly IReadOnlySet<string> All = new HashSet<string>([Sync, Async, Data, Dependency, Conflict, Proxy, Hosts, Uses], StringComparer.Ordinal);
}

public sealed class ContractKind
{
    public string Id { get; set; } = "";
    /// <summary><see cref="MatchModes"/>.</summary>
    public string Match { get; set; } = MatchModes.Exact;
    /// <summary><see cref="Directions"/>.</summary>
    public string Direction { get; set; } = Directions.RequirerToProvider;
    /// <summary><see cref="AmbiguityModes"/>.</summary>
    public string Ambiguity { get; set; } = AmbiguityModes.Inferred;
}

public static class MatchModes
{
    public const string Exact = "exact";
    public const string PathTemplate = "path-template";
    public const string Glob = "glob";
    public const string CaseInsensitive = "case-insensitive";
    public static readonly IReadOnlySet<string> All = new HashSet<string>([Exact, PathTemplate, Glob, CaseInsensitive], StringComparer.Ordinal);
}

public static class Directions
{
    /// <summary>Вызывающий → сервису (HTTP, remote.call, правка прототипа).</summary>
    public const string RequirerToProvider = "requirer-to-provider";
    /// <summary>Издатель → подписчику (события).</summary>
    public const string ProviderToRequirer = "provider-to-requirer";
    public static readonly IReadOnlySet<string> All = new HashSet<string>([RequirerToProvider, ProviderToRequirer], StringComparer.Ordinal);
}

public static class AmbiguityModes
{
    /// <summary>Связь со всеми подходящими (подписчики события).</summary>
    public const string All = "all";
    /// <summary>Связи со всеми кандидатами, помеченные догадкой.</summary>
    public const string Inferred = "inferred";
    /// <summary>Не связывать; кандидаты — в диагностику.</summary>
    public const string Skip = "skip";
    public static readonly IReadOnlySet<string> Values = new HashSet<string>([All, Inferred, Skip], StringComparer.Ordinal);
}

public sealed class RuleInfo
{
    public string Id { get; set; } = "";
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string DefaultSeverity { get; set; } = "Warning";
    public string? Description { get; set; }
    public string? Fix { get; set; }
}

/// <summary>
/// Виды контрактов, общие для всех анализаторов: им не нужно объявлять их заново.
/// Анализатор может переопределить (свой манифест главнее).
/// </summary>
/// <summary>Общие атрибуты контрактов (contract.attributes).</summary>
public static class ContractAttributes
{
    /// <summary>Предоставляющий — шлюз, за ним этот элемент.</summary>
    public const string Via = "via";
    /// <summary>
    /// «true» у требования http.route — слабое: строка кода, похожая на путь, а не найденный вызов. Сопоставляется только
    /// с конкретными операциями (не с маршрутами **), по двум и более литеральным сегментам; без пары отбрасывается молча.
    /// </summary>
    public const string Weak = "weak";
}

public static class WellKnownContracts
{
    public const string HttpRoute = "http.route";
    public const string GrpcMethod = "grpc.method";
    public const string MessageTopic = "message.topic";
    public const string UnitPath = "unit.path";

    public static readonly IReadOnlyList<ContractKind> All =
    [
        new() { Id = HttpRoute, Match = MatchModes.PathTemplate, Direction = Directions.RequirerToProvider, Ambiguity = AmbiguityModes.Inferred },
        new() { Id = GrpcMethod, Match = MatchModes.Exact, Direction = Directions.RequirerToProvider, Ambiguity = AmbiguityModes.Inferred },
        new() { Id = MessageTopic, Match = MatchModes.Exact, Direction = Directions.ProviderToRequirer, Ambiguity = AmbiguityModes.All },
        new() { Id = UnitPath, Match = MatchModes.CaseInsensitive, Direction = Directions.RequirerToProvider, Ambiguity = AmbiguityModes.Inferred },
    ];
}
