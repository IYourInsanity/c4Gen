namespace Tools.C4Gen.Protocol;

/// <summary>
/// Фрагмент v1 — результат одного анализатора (docs/protocol/schema/fragment.v1.schema.json).
/// Перечислимые значения — строки с константами (<see cref="C4Levels"/>, <see cref="DependencyKinds"/>…):
/// незнакомое значение из более новой версии анализатора не роняет разбор, а попадает в проверку.
/// </summary>
public sealed class Fragment
{
    public const string CurrentProtocol = "1";

    public string Protocol { get; set; } = CurrentProtocol;
    public AnalyzerRef Analyzer { get; set; } = new();
    /// <summary>Корень анализа; пути во фрагменте — относительно него, через /.</summary>
    public string? Root { get; set; }
    /// <summary>Отпечаток входа: совпал — оркестратор берёт фрагмент из кэша.</summary>
    public string? Fingerprint { get; set; }
    public List<FragmentUnit> Units { get; set; } = [];
    public List<FragmentElement> Elements { get; set; } = [];
    public List<FragmentRelation> Relations { get; set; } = [];
    public List<ContractProvide> Provides { get; set; } = [];
    public List<ContractRequire> Requires { get; set; } = [];
    public List<ResourceUse> Resources { get; set; } = [];
    public List<FragmentFinding> Findings { get; set; } = [];
    public List<FragmentDiagnostic> Diagnostics { get; set; } = [];

    /// <summary>
    /// Данные для потребителей, которые знают этот анализатор (ключ — «&lt;id анализатора&gt;.&lt;что&gt;»).
    /// Оркестратор не обязан их понимать. Переходный мост c4gen v2 → v3 передаёт здесь диагностику и детали модели.
    /// </summary>
    public Dictionary<string, System.Text.Json.JsonElement> Extensions { get; set; } = [];
}

public sealed class AnalyzerRef
{
    public string Id { get; set; } = "";
    public string Version { get; set; } = "";
}

/// <summary>Доказательство: файл (относительно root), строка, что найдено.</summary>
public sealed record EvidenceRef(string File, int Line = 0, string? What = null)
{
    public override string ToString() => Line > 0 ? $"{File}:{Line}" + (What is null ? "" : $" — {What}") : File + (What is null ? "" : $" — {What}");
}

/// <summary>Единица экосистемы: проект .NET, npm-пакет, мод Factorio.</summary>
public sealed class FragmentUnit
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>service | library | frontend | gateway | module | test | tool | mod — или свой вид из манифеста.</summary>
    public string Kind { get; set; } = "";
    /// <summary>Манифест единицы: csproj, package.json, info.json.</summary>
    public string Path { get; set; } = "";
    public string? Version { get; set; }
    /// <summary>Солюшен, workspace, сборка модов — для размещения по системам.</summary>
    public string? Group { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<UnitDependency> DependsOn { get; set; } = [];
    public Dictionary<string, string> Metadata { get; set; } = [];
    /// <summary>Все группы единицы, если их несколько (проект в нескольких солюшенах); <see cref="Group"/> — основная.</summary>
    public List<string> Groups { get; set; } = [];
    /// <summary>
    /// Сырые наблюдения анализатора по единице: что публикует, какие типы и секции конфига использует, маршруты шлюза…
    /// Модель по ним строит оркестратор (политикой своей экосистемы); виды — <see cref="FactKinds"/> или свои «&lt;анализатор&gt;.&lt;что&gt;».
    /// </summary>
    public List<UnitFact> Facts { get; set; } = [];
}

/// <summary>Факт единицы: вид, значение, уточнения и где найдено.</summary>
public sealed class UnitFact
{
    public string Kind { get; set; } = "";
    public string Value { get; set; } = "";
    public Dictionary<string, string> Attributes { get; set; } = [];
    public EvidenceRef? Evidence { get; set; }

    public string? Attribute(string name) => Attributes.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// Известные виды фактов. Общие — для любой экосистемы (события, HTTP, конфиг); с префиксом анализатора — его собственные.
/// </summary>
public static class FactKinds
{
    public const string MessagePublish = "message.publish";
    public const string MessageConsume = "message.consume";
    public const string MessageRequest = "message.request";
    public const string HttpClient = "http.client";
    public const string HttpFrontendCall = "http.frontend-call";
    public const string GrpcServer = "grpc.server";
    public const string GrpcClient = "grpc.client";
    public const string Interface = "interface";
    public const string DbContext = "db.context";
    public const string ResourceType = "resource.type";
    public const string ConfigSection = "config.section";
    public const string ConfigUrl = "config.url";
    /// <summary>Совпал фрагмент кода способа поиска реестра (value — ключ способа).</summary>
    public const string CodeMatch = "code.match";
    /// <summary>Совпала секция конфига способа поиска реестра (value — ключ способа; detail — путь, extra — значение).</summary>
    public const string ConfigMatch = "config.match";
    /// <summary>Ключ конфига для подсказок путей (value — путь с «*» вместо индексов массивов; значений нет).</summary>
    public const string ConfigKey = "config.key";
    public const string AuthTokenClient = "auth.token-client";
    public const string SourceFile = "source.file";
    public const string GatewayFile = "gateway.file";
    public const string GatewayRoute = "gateway.route";
    public const string GatewayCluster = "gateway.cluster";
    public const string OpenApiDoc = "openapi.doc";
    public const string OpenApiEndpoint = "openapi.endpoint";
    public const string ApiReference = "api.reference";
}

public sealed class UnitDependency
{
    /// <summary>id единицы этого фрагмента или внешнее имя (base, NuGet-пакет).</summary>
    public string Unit { get; set; } = "";
    /// <summary><see cref="DependencyKinds"/>.</summary>
    public string Kind { get; set; } = DependencyKinds.Reference;
    public string? Version { get; set; }
    public EvidenceRef? Evidence { get; set; }
}

public static class DependencyKinds
{
    public const string Reference = "reference";
    public const string Package = "package";
    public const string Required = "required";
    public const string Optional = "optional";
    public const string Incompatible = "incompatible";
    public const string Dev = "dev";
    public static readonly IReadOnlySet<string> All = new HashSet<string>([Reference, Package, Required, Optional, Incompatible, Dev], StringComparer.Ordinal);
}

/// <summary>Предлагаемый элемент C4. Окончательные id, системы и названия задаёт оркестратор (systems/elements конфига).</summary>
public sealed class FragmentElement
{
    public string Id { get; set; } = "";
    /// <summary><see cref="C4Levels"/>.</summary>
    public string C4 { get; set; } = C4Levels.Container;
    /// <summary>Вид из манифеста: webapi, gateway, spa, mod, stage…</summary>
    public string? Kind { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string? Technology { get; set; }
    /// <summary>id родителя в этом фрагменте (компонент → контейнер, контейнер → предложенная система).</summary>
    public string? Parent { get; set; }
    public List<string> Units { get; set; } = [];
    public List<string> Tags { get; set; } = [];
    /// <summary>Сетевые имена элемента — для сопоставления адресов (http://acme-history-api:8080).</summary>
    public List<string> Hosts { get; set; } = [];
    public Dictionary<string, string> Metadata { get; set; } = [];
}

public static class C4Levels
{
    public const string System = "system";
    public const string Container = "container";
    public const string Component = "component";
    public const string Person = "person";
    public const string External = "external";
    public static readonly IReadOnlySet<string> All = new HashSet<string>([System, Container, Component, Person, External], StringComparer.Ordinal);
}

/// <summary>Связь, в которой анализатор уверен сам: обе стороны в его экосистеме или ресурс (resource:…).</summary>
public sealed class FragmentRelation
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    /// <summary>Вид из манифеста (relationKinds) — несёт смысл: sync, async, data…</summary>
    public string Kind { get; set; } = "";
    public string? Title { get; set; }
    public string? Technology { get; set; }
    public string? Description { get; set; }
    public List<string> Tags { get; set; } = [];
    public bool Inferred { get; set; }
    public List<EvidenceRef> Evidence { get; set; } = [];
    public Dictionary<string, string> Metadata { get; set; } = [];
}

/// <summary>Контракт: вид и нормализованный ключ (см. <see cref="ContractKeys"/>).</summary>
public sealed record Contract(string Kind, string Key)
{
    public Dictionary<string, string> Attributes { get; init; } = [];

    public string? Attribute(string name) => Attributes.GetValueOrDefault(name);
    public override string ToString() => $"{Kind} {Key}";
}

/// <summary>Элемент предоставляет контракт: маршрут, топик, remote-интерфейс, прототип.</summary>
public sealed class ContractProvide
{
    public string Element { get; set; } = "";
    public Contract Contract { get; set; } = new("", "");
    public List<EvidenceRef> Evidence { get; set; } = [];
}

/// <summary>Элементу нужен чужой контракт; найдётся предоставляющий — оркестратор создаст связь <see cref="Relation"/>.</summary>
public sealed class ContractRequire
{
    public string Element { get; set; } = "";
    public Contract Contract { get; set; } = new("", "");
    /// <summary>Вид создаваемой связи.</summary>
    public string Relation { get; set; } = "";
    public string? Title { get; set; }
    public bool Inferred { get; set; }
    public List<EvidenceRef> Evidence { get; set; } = [];
}

/// <summary>Признак ресурса (БД, брокер, IdP, внешний адрес) — оркестратор сопоставит с каталогом resources.</summary>
public sealed class ResourceUse
{
    public string Element { get; set; } = "";
    public ResourceSignal Signal { get; set; } = new("", "");
    public string Relation { get; set; } = "uses";
    public string? Title { get; set; }
    public List<EvidenceRef> Evidence { get; set; } = [];
}

public sealed record ResourceSignal(string Kind, string Value)
{
    public const string Package = "package";
    public const string Type = "type";
    public const string Section = "section";
    public const string Url = "url";
    public const string Host = "host";
    public const string ConnectionString = "connectionString";
    /// <summary>Имя маршрута/клиента (кластер YARP, именованный HttpClient) — для resources[].match.routes.</summary>
    public const string Route = "route";
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>([Package, Type, Section, Url, Host, ConnectionString, Route], StringComparer.Ordinal);
}

/// <summary>Находка правила анализатора — тот же формат, что у правил оркестратора.</summary>
public sealed class FragmentFinding
{
    public string RuleId { get; set; } = "";
    /// <summary>Info | Warning | Error.</summary>
    public string Severity { get; set; } = "Warning";
    public string Message { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Element { get; set; }
    public string? File { get; set; }
    public int Line { get; set; }
    public List<string> Evidence { get; set; } = [];
    public string? HelpUrl { get; set; }
    /// <summary>Стабильная часть отпечатка, без номеров строк.</summary>
    public string Key { get; set; } = "";

    public static readonly IReadOnlySet<string> Severities = new HashSet<string>(["Info", "Warning", "Error"], StringComparer.Ordinal);
}

/// <summary>Что анализатор не понял или не смог — во вкладку «Проблемы».</summary>
public sealed class FragmentDiagnostic
{
    /// <summary>info | warning | error.</summary>
    public string Level { get; set; } = "warning";
    public string? Category { get; set; }
    public string Message { get; set; } = "";
    public string? File { get; set; }
    public int Line { get; set; }
    public List<string> Candidates { get; set; } = [];

    public static readonly IReadOnlySet<string> Levels = new HashSet<string>(["info", "warning", "error"], StringComparer.Ordinal);
}
