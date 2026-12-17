using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Orchestration;

/// <summary>
/// Фрагмент анализатора dotnet — такой же, как у остальных анализаторов.
/// <para>
/// Факты — в общих полях протокола (<see cref="DotnetFacts"/>): единицы-проекты с пакетами и ссылками (dependsOn),
/// свойствами (metadata) и наблюдениями из кода и конфигов (facts: события, HTTP-клиенты, ресурсы, маршруты шлюзов, OpenAPI…).
/// Предложенные элементы (контейнеры, компоненты) и контракты (события, HTTP-маршруты, gRPC) — тоже в полях протокола:
/// по ним другие анализаторы находят .NET-сервисы. Расширение «dotnet.run» — только отчёт о прогоне (ландшафт, солюшены,
/// диагностика загрузки, кэш); без него модель строится так же.
/// </para>
/// <para>
/// Модель строит оркестратор: ModelBuilder — его политика для .NET (системы, «дома» библиотек, ресурсы, события, HTTP,
/// gRPC, шлюзы, фронты) по своему c4gen.json; правила качества считает он же. Вывод совпадает с движком v2 по построению.
/// </para>
/// </summary>
public static partial class FragmentBridge
{
    public const string AnalyzerId = "dotnet";
    /// <summary>Метаданные прогона: ландшафт, солюшены, диагностика до модели, кэш.</summary>
    public const string RunExtension = "dotnet.run";
    private const string Prefix = AnalyzerId + ":";
    private const string LocalId = "c4gen:id";
    private const string FqnKey = "c4gen:fqn";

    private static readonly JsonSerializerOptions StateJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        IncludeFields = true,
        PreferredObjectCreationHandling = JsonObjectCreationHandling.Populate,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed class RunState
    {
        public string LandscapeName { get; set; } = "";
        public List<string> Solutions { get; set; } = [];
        public Dictionary<string, List<string>> InputProjects { get; set; } = new();
        public JsonElement? Diagnostics { get; set; }
        public int CacheHits { get; set; }
        public int CacheMisses { get; set; }
    }

    // ================================================================== экспорт (сторона анализатора)

    /// <summary>Снимок фактов ДО построения модели: ModelBuilder дописывает диагностику и уточняет виды проектов.</summary>
    public sealed record Facts(List<FragmentUnit> Units, List<FragmentFinding> Findings, Dictionary<string, string> UnitIds, JsonElement Run);

    public static Facts Capture(ScanResult scan)
    {
        // id единиц — по отсортированным путям (стабильны между прогонами), порядок единиц — порядок сканирования
        var unitIds = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in scan.Projects.Values.OrderBy(p => p.FullPath, StringComparer.OrdinalIgnoreCase))
            unitIds[p.FullPath] = Ids.Unique(Prefix + Whitespace().Replace(p.Name, "_"), used);
        return new Facts(
            DotnetFacts.ToUnits(scan.Projects.Values, unitIds, scan.RootDir),
            DotnetFacts.ToFindings(scan.Projects.Values, unitIds, scan.RootDir),
            unitIds,
            JsonSerializer.SerializeToElement(new RunState
            {
                LandscapeName = scan.LandscapeName,
                Solutions = scan.Solutions.ToList(),
                InputProjects = scan.Diagnostics.InputProjects,
                Diagnostics = JsonSerializer.SerializeToElement(scan.Diagnostics, StateJson),
                CacheHits = scan.CacheHits,
                CacheMisses = scan.CacheMisses,
            }, StateJson));
    }

    /// <param name="facts">Снимок <see cref="Capture"/> до модели.</param>
    /// <param name="a">Модель анализатора — только для предложенных элементов и якорей контрактов.</param>
    public static Fragment Export(Facts facts, AnalysisResult a, string version)
    {
        string Rel(string path)
        {
            if (!Path.IsPathRooted(path)) return path.Replace('\\', '/');
            var relative = Path.GetRelativePath(a.RootDir, path);
            return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path.Replace('\\', '/') : relative.Replace('\\', '/');
        }

        var fragment = new Fragment
        {
            Analyzer = new AnalyzerRef { Id = AnalyzerId, Version = version },
            Root = a.RootDir.Replace('\\', '/'),
        };

        // ---- единицы: проекты и фронты со всеми фактами; вид — уже уточнённый моделью (для показа), исходный — в metadata
        var unitIds = facts.UnitIds;
        foreach (var unit in facts.Units)
        {
            var project = a.Projects.Values.FirstOrDefault(p => unitIds.GetValueOrDefault(p.FullPath) == unit.Id);
            if (project is not null) unit.Kind = DotnetFacts.UnitKind(project);
            fragment.Units.Add(unit);
        }

        // ---- предложенные элементы: контейнеры и их содержимое (системы и ресурсы каталога — решение оркестратора)
        var ids = new Dictionary<C4Element, string>();
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        static bool IsSystem(C4Element e) => e.Parent is null && e.Kind == "system";
        bool Skipped(C4Element e) => IsSystem(e) || e.Parent is null && a.Model.ResourceIds.ContainsKey(e.Fqn);
        foreach (var e in a.Model.AllElements().Where(e => !Skipped(e)))
        {
            ids[e] = e.Parent is null ? Ids.Unique(Prefix + e.Fqn, usedIds)
                : IsSystem(e.Parent) ? Ids.Unique(Prefix + e.Id, usedIds)
                : ids[e.Parent] + "." + e.Id;
            usedIds.Add(ids[e]);

            var element = new FragmentElement
            {
                Id = ids[e],
                C4 = C4Of(e.Kind),
                Kind = e.Kind,
                Title = e.Title,
                Description = e.Description,
                Technology = e.Technology,
                Parent = e.Parent is null || IsSystem(e.Parent) ? null : ids[e.Parent],
                Tags = e.Tags.ToList(),
            };
            foreach (var (key, value) in e.Metadata) element.Metadata[key] = value;
            element.Metadata[LocalId] = e.Id;
            if (e.Parent is null || IsSystem(e.Parent)) element.Metadata[FqnKey] = e.Fqn;
            fragment.Elements.Add(element);
        }

        // ---- контракты: по ним другие анализаторы (node, …) находят .NET-сервисы.
        // Связи между самими .NET-сервисами строит ModelBuilder у оркестратора, контракты dotnet ↔ dotnet не сопоставляются.
        foreach (var (element, id) in ids.Where(x => x.Key.Kind == "container"))
        {
            var projects = (a.Model.FactProjectsOf.GetValueOrDefault(element.Fqn) ?? [])
                .Select(path => a.Projects.GetValueOrDefault(path)).OfType<ProjectInfo>().ToList();
            var provided = new HashSet<(string, string)>();
            var required = new HashSet<(string, string)>();

            void Provide(string kind, string key, EvidenceRef evidence)
            {
                if (provided.Add((kind, key)))
                    fragment.Provides.Add(new ContractProvide { Element = id, Contract = new Contract(kind, key), Evidence = [evidence] });
            }
            void Require(string kind, string key, string relation, string? title, EvidenceRef evidence)
            {
                if (required.Add((kind, key)))
                    fragment.Requires.Add(new ContractRequire { Element = id, Contract = new Contract(kind, key), Relation = relation, Title = title, Evidence = [evidence] });
            }

            foreach (var p in projects)
            {
                foreach (var f in p.Facts)
                {
                    var evidence = new EvidenceRef(Rel(f.File), f.Line, f.Kind.ToString());
                    switch (f.Kind)
                    {
                        case FactKind.Publishes:
                            Provide(WellKnownContracts.MessageTopic, f.Value, evidence);
                            break;
                        case FactKind.Consumes:
                            Require(WellKnownContracts.MessageTopic, f.Value, "async", f.Value, evidence);
                            break;
                        case FactKind.GrpcServer:
                            Provide(WellKnownContracts.GrpcMethod, f.Value, evidence);
                            break;
                        case FactKind.GrpcClient:
                            Require(WellKnownContracts.GrpcMethod, f.Value, "grpc", f.Value, evidence);
                            break;
                        case FactKind.FrontendCall when !f.Value.Contains("://", StringComparison.Ordinal):
                            Require(WellKnownContracts.HttpRoute, ContractKeys.HttpRoute(f.Detail, f.Value), "http", f.Value, evidence);
                            break;
                    }
                }
                foreach (var doc in p.OpenApiDocs)
                foreach (var endpoint in doc.Endpoints)
                {
                    var key = ContractKeys.HttpRoute(endpoint.Method, endpoint.Path);
                    var evidence = new EvidenceRef(Rel(doc.File), 0, endpoint.OperationId ?? $"{endpoint.Method} {endpoint.Path}");
                    // спека шлюза: операция под маршрутом шлюза — via сервис за ним (фронт пойдёт в шлюз с подписью сервиса)
                    var route = a.Model.GatewayRoutes
                        .Where(r => r.Gateway == element.Fqn && Under(endpoint.Path, r.Prefix))
                        .OrderByDescending(r => r.Prefix.Length)
                        .FirstOrDefault();
                    if (route is null)
                    {
                        Provide(WellKnownContracts.HttpRoute, key, evidence);
                        continue;
                    }
                    if (!provided.Add((WellKnownContracts.HttpRoute, key))) continue;
                    var contract = new Contract(WellKnownContracts.HttpRoute, key);
                    if (a.Model.Find(route.Target) is { } behind && ids.TryGetValue(behind, out var via)) contract.Attributes["via"] = via;
                    fragment.Provides.Add(new ContractProvide { Element = id, Contract = contract, Evidence = [evidence] });
                }
            }

            // шлюз: всё под префиксом маршрута, via — сервис за ним (фронт другой экосистемы идёт к шлюзу, подпись — сервис)
            foreach (var route in a.Model.GatewayRoutes.Where(r => r.Gateway == element.Fqn))
            {
                var key = ContractKeys.HttpRoute(null, route.Prefix + "/" + ContractKeys.Rest);
                var target = a.Model.Find(route.Target);
                if (!provided.Add((WellKnownContracts.HttpRoute, key))) continue;
                var contract = new Contract(WellKnownContracts.HttpRoute, key);
                if (target is not null && ids.TryGetValue(target, out var via)) contract.Attributes["via"] = via;
                else if (a.Model.ResourceIds.TryGetValue(route.Target, out var resource)) contract.Attributes["via"] = "resource:" + resource;
                if (route.Inferred) contract.Attributes["inferred"] = "true";
                fragment.Provides.Add(new ContractProvide
                {
                    Element = id,
                    Contract = contract,
                    Evidence = [new EvidenceRef(Rel(route.File), 0, $"маршрут {route.Prefix}/** → {target?.Title ?? route.Target}")],
                });
            }
        }

        fragment.Findings.AddRange(facts.Findings);
        fragment.Extensions[RunExtension] = facts.Run;
        return fragment;
    }

    private static string C4Of(string kind) => kind switch
    {
        "system" or "libraries" => C4Levels.System,
        "container" => C4Levels.Container,
        "component" or "library" => C4Levels.Component,
        "actor" or "person" => C4Levels.Person,
        _ => C4Levels.External,
    };

    /// <summary>«путь:строка — что» → EvidenceRef; обратно — <see cref="FormatEvidence"/> (без потерь).</summary>
    internal static EvidenceRef ParseEvidence(string text)
    {
        var dash = text.IndexOf(" — ", StringComparison.Ordinal);
        if (dash < 0) return new EvidenceRef(text);
        var location = text[..dash];
        var what = text[(dash + 3)..];
        var match = LineSuffix().Match(location);
        return match.Success && int.TryParse(match.Groups[1].Value, out var line) && line > 0
            ? new EvidenceRef(location[..match.Index], line, what)
            : new EvidenceRef(location, 0, what);
    }

    internal static string FormatEvidence(EvidenceRef e) =>
        e.What is null ? e.File : e.Line > 0 ? $"{e.File}:{e.Line} — {e.What}" : $"{e.File} — {e.What}";

    // ================================================================== импорт (сторона оркестратора)

    /// <summary>Проекты с фактами из фрагмента → модель по конфигу оркестратора (тот же ModelBuilder, что у v2).</summary>
    public static AnalysisResult Import(Fragment fragment, C4GenConfig config, string? configPath, string rootDir, string outDir,
        IProgress<EngineProgress>? progress = null)
    {
        if (!string.Equals(fragment.Analyzer.Id, AnalyzerId, StringComparison.OrdinalIgnoreCase))
            throw new C4GenException($"Фрагмент {fragment.Analyzer.Id} — не анализатора {AnalyzerId}.");

        // отчёт о прогоне необязателен: без него — имя ландшафта по конфигу, солюшены — группы единиц
        var run = fragment.Extensions.TryGetValue(RunExtension, out var rawRun) ? rawRun.Deserialize<RunState>(StateJson) ?? new RunState() : null;
        var projects = DotnetFacts.ToProjects(fragment, rootDir);
        run ??= new RunState
        {
            LandscapeName = C4GenEngine.LandscapeName(config, rootDir),
            Solutions = fragment.Units.SelectMany(u => u.Groups).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        };

        var diag = run.Diagnostics is { } d ? d.Deserialize<Diagnostics>(StateJson) ?? new Diagnostics() : new Diagnostics();
        foreach (var (file, paths) in run.InputProjects) diag.InputProjects[file] = paths;
        OrdinalNestedSets(diag);

        // предупреждения каталога анализатор уже записал в диагностику (тот же c4gen.json)
        var scan = new ScanResult
        {
            RootDir = rootDir,
            OutputDir = outDir,
            ConfigPath = configPath,
            Config = config,
            LandscapeName = run.LandscapeName,
            Resources = ResourceCatalog.Build(config.ResourceConfigs(), [], config.ResourceKinds),
            Diagnostics = diag,
            Projects = projects,
            Solutions = run.Solutions,
            CacheHits = run.CacheHits,
            CacheMisses = run.CacheMisses,
        };
        return C4GenEngine.BuildModel(scan, progress);
    }

    /// <summary>id элементов фрагмента dotnet → fqn в модели (для связей и контрактов других анализаторов).</summary>
    public static Dictionary<string, string> FqnsOf(Fragment fragment)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fe in fragment.Elements)
        {
            var localId = fe.Metadata.GetValueOrDefault(LocalId) ?? fe.Id[(fe.Id.LastIndexOf('.') + 1)..];
            var fqn = fe.Metadata.GetValueOrDefault(FqnKey)
                      ?? (fe.Parent is not null && result.TryGetValue(fe.Parent, out var parent) ? parent + "." + localId : null);
            if (fqn is not null) result[fe.Id] = fqn;
        }
        return result;
    }

    /// <summary>
    /// Вложенные SortedSet в словарях диагностики при чтении JSON получают сравнение по умолчанию (зависит от культуры);
    /// в v2 они Ordinal (Diagnostics.AddTo) — иначе порядок строк в отчёте мог бы отличаться.
    /// </summary>
    private static void OrdinalNestedSets(Diagnostics diag)
    {
        foreach (var property in typeof(Diagnostics).GetProperties())
        {
            if (property.GetValue(diag) is not SortedDictionary<string, SortedSet<string>> map) continue;
            foreach (var key in map.Keys.ToList()) map[key] = new SortedSet<string>(map[key], StringComparer.Ordinal);
        }
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@":(\d+)$")]
    private static partial Regex LineSuffix();

    /// <summary>Путь спеки под префиксом маршрута: /api/x/{id} под /api/x.</summary>
    private static bool Under(string path, string prefix) =>
        path.Equals(prefix, StringComparison.OrdinalIgnoreCase) || path.StartsWith(prefix.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase);
}
