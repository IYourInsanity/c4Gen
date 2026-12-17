namespace Tools.C4Gen.Model;

public sealed record GatewayFile(string File, string? Section, int Routes, int Clusters, string? Note);
public sealed record GatewayRouteRun(string Route, string Prefix, string? Target, string How, string? Address)
{
    // Подробности исходного маршрута для отчёта. В журнале достаточно компактного представления.
    internal GatewayRouteRow? Detail { get; init; }
}
public sealed record GatewayRun(string Gateway, List<GatewayFile> Files, int CodeRoutes, List<GatewayRouteRun> Routes);

public sealed record HttpIssue(string Container, string Client, string Origin, string Project);
public sealed record HttpAutoMatch(string Container, string Client, string Target);
public sealed record GatewayRouteRow(string Gateway, string Route, string? Path, string? Cluster, string Source, string? Target, string Method);
/// <summary>Адресат найден догадкой (Auto — внешняя система создана автоматически). Из этого scaffold делает подсказки в конфиг.</summary>
public sealed record InferredMatch(string Container, string Client, string? Host, string Target, bool Auto);
public enum LibraryHomeReason { None, Owner, Single, Name, Folder }

/// <summary>Факты до сопоставления адресатов. Несколько фактов могут дать одну связь или ни одной.</summary>
public sealed record LibraryFacts(int GrpcClients = 0, int HttpClients = 0, int Messages = 0, int DbContexts = 0)
{
    public int Total => GrpcClients + HttpClients + Messages + DbContexts;
}

/// <summary>Выбор хозяина библиотеки и фактическое включение в FactProjects.</summary>
public sealed record LibraryHome(string Library, string? Home, string UsedBy)
{
    public LibraryHomeReason Reason { get; init; }
    public LibraryFacts Facts { get; init; } = new();
    public string? FactRecipient { get; init; }
}
/// <summary>Событие публикуется только в общей библиотеке без хозяина — издатель неизвестен.</summary>
public sealed record SharedPublisher(string Message, string Library, string Evidence, string Candidates);
public sealed record AmbiguousTarget(string Container, string Reference, string Candidates);
public sealed record ContainerRow(string Project, string Kind, string System, string Solution, string Element);

/// <summary>Всё, что генератор не смог вывести сам: попадает в c4gen-report.md.</summary>
public sealed class Diagnostics
{
    // Итоги вычисляются после импорта, не дублируются в dotnet.run.
    [System.Text.Json.Serialization.JsonIgnore]
    public List<Orchestration.SourceRun> SourceRuns { get; } = [];
    [System.Text.Json.Serialization.JsonIgnore]
    public List<GatewayRun> GatewayRuns { get; } = [];
    internal List<(string Label, string Method, string[] Places)> FindReport { get; } = [];
    internal Dictionary<Config.ResourceFind, SortedSet<string>> FindPlaces { get; } = new();
    internal Dictionary<string, string> ExcludedPaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal Dictionary<string, List<string>> InputProjects { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal void Match(Config.ResourceFind find, string place)
    {
        if (!FindPlaces.TryGetValue(find, out var places))
            FindPlaces[find] = places = new SortedSet<string>(StringComparer.Ordinal);
        places.Add(place);
    }

    public List<string> Warnings { get; } = [];
    public HashSet<InferredMatch> InferredMatches { get; } = [];
    public List<LibraryHome> LibraryHomes { get; } = [];
    public List<SharedPublisher> SharedPublishers { get; } = [];
    /// <summary>Срезанные префиксы имён (заданные или найденные автоматически).</summary>
    public List<string> Prefixes { get; } = [];
    /// <summary>Переименованные элементы (старый fqn → новый) и ручные файлы, где ссылки исправлены.</summary>
    public List<(string Old, string New)> RenamedElements { get; } = [];
    public List<string> RewrittenManualFiles { get; } = [];
    /// <summary>Каждый маршрут каждого шлюза и как он сопоставлен.</summary>
    public List<GatewayRouteRow> GatewayRoutes { get; } = [];
    /// <summary>Все контейнеры: откуда взялись и куда попали.</summary>
    public List<ContainerRow> Containers { get; } = [];
    /// <summary>Исключённые запускаемые проекты и причина (тесты не перечисляются).</summary>
    public SortedDictionary<string, string> Excluded { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Изменения эндпоинтов с прошлого запуска: сервис → строки «+ GET /x», «- POST /y», «~ PUT /z».</summary>
    public SortedDictionary<string, SortedSet<string>> ApiChanges { get; } = new(StringComparer.Ordinal);
    public HashSet<HttpIssue> UnresolvedHttp { get; } = [];
    public HashSet<HttpAutoMatch> AutoResolvedHttp { get; } = [];
    /// <summary>Внешние системы, созданные из неразмеченных HTTP-клиентов.</summary>
    public HashSet<HttpAutoMatch> AutoExternalSystems { get; } = [];
    public SortedDictionary<string, SortedSet<string>> UnconsumedMessages { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, SortedSet<string>> UnpublishedMessages { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, SortedSet<string>> UnmatchedGrpcClients { get; } = new(StringComparer.Ordinal);
    public SortedSet<string> Orphans { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Вызов подходит нескольким сервисам — не угадываем.</summary>
    public HashSet<AmbiguousTarget> Ambiguous { get; } = [];
    /// <summary>Фронт → пути из каталога endpoints, не сопоставленные ни с маршрутом шлюза, ни со спекой.</summary>
    public SortedDictionary<string, SortedSet<string>> UnmatchedFrontendCalls { get; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Элемент (фронт) → слабые строки, похожие на путь API, которые не стали связью: «/api/x/{} — нет операции (файл:строка)».
    /// Не ошибка (строка может быть не вызовом) — только для diagnose (DIAG013), в c4gen-report.md не выводится.
    /// </summary>
    public SortedDictionary<string, SortedSet<string>> WeakFrontendStrings { get; } = new(StringComparer.Ordinal);
    /// <summary>Какие источники что-то дали (для отчёта).</summary>
    public SortedDictionary<string, int> SourcesUsed { get; } = new(StringComparer.Ordinal);
    public SortedSet<string> DeployableReferences { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static void AddTo(SortedDictionary<string, SortedSet<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out var set)) map[key] = set = new SortedSet<string>(StringComparer.Ordinal);
        set.Add(value);
    }
}
