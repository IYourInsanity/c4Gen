namespace Tools.C4Gen.Model;

public enum ProjectKind
{
    Library,
    WebApi,
    Worker,
    Console,
    Spa,
    /// <summary>Сервис без своего запускаемого проекта (модуль, который поднимает общий хост).</summary>
    Module,
    Test,
    AppHost,
}

public enum FactKind
{
    /// <summary>IConsumer&lt;T&gt;, TopicEndpoint&lt;T&gt;, Handle(T) для событий.</summary>
    Consumes,
    /// <summary>Publish/Send/Produce, ITopicProducer&lt;T&gt;, создание события.</summary>
    Publishes,
    /// <summary>IRequestClient&lt;T&gt;.</summary>
    Requests,
    DbContext,
    /// <summary>Исходящий HTTP: клиент в коде, шаблон конфига или адрес в конфиге. Extra — URL.</summary>
    HttpClient,
    GrpcServer,
    GrpcClient,
    /// <summary>Что контейнер предоставляет наружу (REST, gRPC, SignalR...).</summary>
    Interface,
    /// <summary>Использование типа/метода из match.types ресурса (NpgsqlDataSource, UseNpgsql).</summary>
    TypeRef,
    /// <summary>Корневая секция конфига (для match.sections).</summary>
    Section,
    /// <summary>Абсолютный адрес в конфиге (для match.urls / match.hosts).</summary>
    Url,
    /// <summary>Адрес IdP, у которого сервис получает токены (client credentials). Value — URL.</summary>
    TokenClient,
    /// <summary>Вызов из каталога endpoints фронта. Value — путь или URL.</summary>
    FrontendCall,
    /// <summary>Совпал фрагмент кода способа поиска code. Value — ключ способа (<c>ResourceFind.Key</c>), строка — где.</summary>
    CodeMatch,
    /// <summary>
    /// Совпала секция конфига способа поиска section. Value — ключ способа, Detail — путь в конфиге, Extra — значение (только если
    /// у способа есть маска значения: в факты попадает лишь то, что архитектор сам попросил искать).
    /// </summary>
    ConfigMatch,
    /// <summary>
    /// Ключ конфига (0.7.30): путь через «:», индексы массивов свёрнуты в «*» (<c>Configuration:Routes:*:Host</c>); значений нет.
    /// Из них генерация собирает подсказки путей карточки «Найти по» (<c>.c4gen/config-keys.json</c>).
    /// </summary>
    ConfigKey,
}

/// <summary>
/// Один факт, найденный в коде/конфиге проекта. File и Line — доказательство (куда смотреть).
/// Extra — доп. значение (например, URL из конфига, по хосту которого ищется адресат).
/// </summary>
public sealed record SourceFact(FactKind Kind, string Value, string File, string? Detail = null, string? Extra = null, int Line = 0);

/// <summary>
/// Маршрут шлюза. UpstreamPath — что вызывает клиент (YARP Match.Path, Ocelot UpstreamPathTemplate);
/// Path — путь на стороне сервиса (Ocelot DownstreamPathTemplate; у YARP совпадает с UpstreamPath).
/// </summary>
public sealed record GatewayRoute(string RouteId, string? ClusterId, string? Path, string? UpstreamPath, string File, string Source);

/// <summary>Находка правила кода (NET001…): файл — полный путь, ключ — стабильный, без номера строки.</summary>
public sealed record CodeIssue(string Rule, string File, int Line, string Message, string Key);

public sealed record ApiEndpoint(string Method, string Path, string? OperationId, string? Tag, string? Summary, string Hash);

public sealed record OpenApiDoc(string File, string Title, string? Version, IReadOnlyList<ApiEndpoint> Endpoints);

public sealed class ProjectInfo
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public string ProjectDir => Path.GetDirectoryName(FullPath)!;

    public string RelativePath { get; set; } = "";
    public string SolutionFolder { get; set; } = "";
    public bool InSolution { get; set; }
    /// <summary>Имена солюшенов, в которые входит проект (проект может быть в нескольких).</summary>
    public List<string> Solutions { get; } = [];
    /// <summary>React-приложение, найденное по package.json.</summary>
    public bool IsFrontend { get; set; }
    public bool LoadedWithMsBuild { get; set; }

    public ProjectKind Kind { get; set; }
    public string TargetFramework { get; set; } = "";
    public string? Description { get; set; }

    /// <summary>Свойства C4System, C4Name, C4Id, C4Description, C4Tags, C4Kind, C4Ignore из csproj / Directory.Build.props.</summary>
    public Dictionary<string, string> C4Properties { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Полные пути к csproj.</summary>
    public List<string> ProjectReferences { get; } = [];
    public List<string> Packages { get; } = [];
    public List<string> SourceFiles { get; } = [];
    public List<SourceFact> Facts { get; } = [];

    /// <summary>Маршруты шлюза (YARP/Ocelot из конфигов и YARP RouteConfig из кода).</summary>
    public List<GatewayFile> GatewayFiles { get; } = [];
    public List<GatewayRoute> GatewayRoutes { get; } = [];

    /// <summary>Кластер YARP / ServiceName Ocelot → адреса назначения.</summary>
    public Dictionary<string, HashSet<string>> GatewayClusters { get; } = new(StringComparer.OrdinalIgnoreCase);

    public void AddClusterAddress(string clusterId, string address)
    {
        if (!GatewayClusters.TryGetValue(clusterId, out var set)) GatewayClusters[clusterId] = set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        set.Add(address);
    }

    /// <summary>OpenAPI-спеки, которые проект предоставляет (openapi/*.json).</summary>
    public List<OpenApiDoc> OpenApiDocs { get; } = [];

    /// <summary>
    /// На какие спеки ссылается проект как клиент: полные пути к .json/.yaml
    /// (OpenApiReference, .nswag, orval/openapi-typescript у фронтов) или «project:&lt;путь к csproj&gt;» (OpenApiProjectReference).
    /// </summary>
    public List<string> ApiReferences { get; } = [];

    /// <summary>Тип → его базовые типы/интерфейсы (по короткому имени). Нужно, чтобы найти наследников IntegrationEvent во всём решении.</summary>
    public Dictionary<string, HashSet<string>> TypeBases { get; } = new(StringComparer.Ordinal);

    /// <summary>Где создаются экземпляры типов (new X(), X x = new(), X.Create()). Фильтруется по типам событий.</summary>
    public HashSet<(string Type, string File, int Line)> CreatedTypes { get; } = [];

    /// <summary>Типы первого параметра методов-обработчиков (Handle/Consume...). Фильтруется по типам событий.</summary>
    public HashSet<(string Type, string File, int Line)> HandledTypes { get; } = [];

    /// <summary>Находки правил кода (Analysis/CodeRules): async void, двойная запись без Outbox, связность срезов…</summary>
    public List<CodeIssue> CodeIssues { get; } = [];

    public bool IsDeployable => Kind is ProjectKind.WebApi or ProjectKind.Worker or ProjectKind.Console or ProjectKind.Spa or ProjectKind.Module;

    public string? C4(string key) =>
        C4Properties.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
