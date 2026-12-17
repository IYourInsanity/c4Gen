using System.Globalization;
using Tools.C4Gen.Model;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Orchestration;

/// <summary>
/// Проекты .NET ↔ единицы протокола. Всё, что нужно оркестратору для модели, едет в общих полях фрагмента:
/// единица (имя, вид, путь, группы-солюшены, ссылки и пакеты в dependsOn), свойства проекта — metadata,
/// наблюдения из кода и конфигов — facts (<see cref="FactKinds"/>). Своего формата у .NET во фрагменте больше нет:
/// он такой же анализатор, как остальные. Пути — относительно root фрагмента (вне его — абсолютные).
/// </summary>
public static class DotnetFacts
{
    // metadata единицы
    private const string ProjectKindKey = "dotnet.kind";
    private const string RelativePathKey = "dotnet.relativePath";
    private const string SolutionFolderKey = "dotnet.solutionFolder";
    private const string InSolutionKey = "dotnet.inSolution";
    private const string FrontendKey = "dotnet.frontend";
    private const string MsBuildKey = "dotnet.msbuild";
    private const string TargetFrameworkKey = "dotnet.targetFramework";
    private const string DescriptionKey = "description";
    private const string C4Prefix = "c4:";

    private static readonly (FactKind Kind, string Protocol)[] Kinds =
    [
        (FactKind.Consumes, FactKinds.MessageConsume),
        (FactKind.Publishes, FactKinds.MessagePublish),
        (FactKind.Requests, FactKinds.MessageRequest),
        (FactKind.DbContext, FactKinds.DbContext),
        (FactKind.HttpClient, FactKinds.HttpClient),
        (FactKind.GrpcServer, FactKinds.GrpcServer),
        (FactKind.GrpcClient, FactKinds.GrpcClient),
        (FactKind.Interface, FactKinds.Interface),
        (FactKind.TypeRef, FactKinds.ResourceType),
        (FactKind.Section, FactKinds.ConfigSection),
        (FactKind.Url, FactKinds.ConfigUrl),
        (FactKind.TokenClient, FactKinds.AuthTokenClient),
        (FactKind.FrontendCall, FactKinds.HttpFrontendCall),
        (FactKind.CodeMatch, FactKinds.CodeMatch),
        (FactKind.ConfigMatch, FactKinds.ConfigMatch),
        (FactKind.ConfigKey, FactKinds.ConfigKey),
    ];
    private static readonly Dictionary<FactKind, string> ToProtocol = Kinds.ToDictionary(k => k.Kind, k => k.Protocol);
    private static readonly Dictionary<string, FactKind> FromProtocol = Kinds.ToDictionary(k => k.Protocol, k => k.Kind, StringComparer.Ordinal);

    // ================================================================== проекты → единицы (сторона анализатора)

    /// <param name="projects">Проекты ДО построения модели (ModelBuilder уточняет виды) — в порядке сканирования.</param>
    /// <param name="unitIds">Полный путь проекта → id единицы.</param>
    public static List<FragmentUnit> ToUnits(IEnumerable<ProjectInfo> projects, IReadOnlyDictionary<string, string> unitIds, string rootDir)
    {
        string Rel(string path) => Relative(rootDir, path);
        var units = new List<FragmentUnit>();
        foreach (var p in projects)
        {
            var unit = new FragmentUnit
            {
                Id = unitIds[p.FullPath],
                Name = p.Name,
                Kind = UnitKind(p),
                Path = Rel(p.FullPath),
                Group = p.Solutions.FirstOrDefault(),
                Groups = p.Solutions.ToList(),
            };
            var m = unit.Metadata;
            m[ProjectKindKey] = p.Kind.ToString();
            if (p.RelativePath.Length > 0) m[RelativePathKey] = p.RelativePath;
            if (p.SolutionFolder.Length > 0) m[SolutionFolderKey] = p.SolutionFolder;
            if (p.InSolution) m[InSolutionKey] = "true";
            if (p.IsFrontend) m[FrontendKey] = "true";
            if (p.LoadedWithMsBuild) m[MsBuildKey] = "true";
            if (p.TargetFramework.Length > 0) m[TargetFrameworkKey] = p.TargetFramework;
            if (p.Description is not null) m[DescriptionKey] = p.Description;
            foreach (var (key, value) in p.C4Properties) m[C4Prefix + key] = value;

            foreach (var reference in p.ProjectReferences)
                unit.DependsOn.Add(new UnitDependency { Unit = unitIds.GetValueOrDefault(reference) ?? Rel(reference), Kind = DependencyKinds.Reference });
            foreach (var package in p.Packages)
                unit.DependsOn.Add(new UnitDependency { Unit = package, Kind = DependencyKinds.Package });

            var facts = unit.Facts;
            foreach (var f in p.Facts)
            {
                var fact = new UnitFact { Kind = ToProtocol[f.Kind], Value = f.Value, Evidence = new EvidenceRef(Rel(f.File), f.Line) };
                if (f.Detail is not null) fact.Attributes["detail"] = f.Detail;
                if (f.Extra is not null) fact.Attributes["extra"] = f.Extra;
                facts.Add(fact);
            }
            foreach (var file in p.SourceFiles)
                facts.Add(new UnitFact { Kind = FactKinds.SourceFile, Value = Rel(file) });
            foreach (var read in p.GatewayFiles)
            {
                var fact = new UnitFact { Kind = FactKinds.GatewayFile, Value = Rel(read.File) };
                fact.Attributes["routes"] = read.Routes.ToString(CultureInfo.InvariantCulture);
                fact.Attributes["clusters"] = read.Clusters.ToString(CultureInfo.InvariantCulture);
                if (read.Section is not null) fact.Attributes["section"] = read.Section;
                if (read.Note is not null) fact.Attributes["note"] = read.Note;
                facts.Add(fact);
            }
            foreach (var r in p.GatewayRoutes)
            {
                var fact = new UnitFact { Kind = FactKinds.GatewayRoute, Value = r.RouteId, Evidence = new EvidenceRef(Rel(r.File)) };
                fact.Attributes["source"] = r.Source;
                if (r.ClusterId is not null) fact.Attributes["cluster"] = r.ClusterId;
                if (r.Path is not null) fact.Attributes["path"] = r.Path;
                if (r.UpstreamPath is not null) fact.Attributes["upstream"] = r.UpstreamPath;
                facts.Add(fact);
            }
            foreach (var (cluster, addresses) in p.GatewayClusters)
            foreach (var address in addresses)
                facts.Add(new UnitFact { Kind = FactKinds.GatewayCluster, Value = cluster, Attributes = { ["address"] = address } });
            foreach (var doc in p.OpenApiDocs)
            {
                var docFile = Rel(doc.File);
                var fact = new UnitFact { Kind = FactKinds.OpenApiDoc, Value = docFile, Attributes = { ["title"] = doc.Title } };
                if (doc.Version is not null) fact.Attributes["version"] = doc.Version;
                facts.Add(fact);
                foreach (var e in doc.Endpoints)
                {
                    var endpoint = new UnitFact
                    {
                        Kind = FactKinds.OpenApiEndpoint,
                        Value = $"{e.Method} {e.Path}",
                        Attributes = { ["doc"] = docFile, ["method"] = e.Method, ["path"] = e.Path, ["hash"] = e.Hash },
                    };
                    if (e.OperationId is not null) endpoint.Attributes["operationId"] = e.OperationId;
                    if (e.Tag is not null) endpoint.Attributes["tag"] = e.Tag;
                    if (e.Summary is not null) endpoint.Attributes["summary"] = e.Summary;
                    facts.Add(endpoint);
                }
            }
            foreach (var reference in p.ApiReferences)
                facts.Add(new UnitFact
                {
                    Kind = FactKinds.ApiReference,
                    Value = reference.StartsWith(ProjectPrefix, StringComparison.Ordinal) ? ProjectPrefix + Rel(reference[ProjectPrefix.Length..]) : Rel(reference),
                });
            units.Add(unit);
        }
        return units;
    }

    /// <summary>Находки правил кода (NET…) — находки фрагмента; subject — id единицы, к которой они относятся.</summary>
    public static List<FragmentFinding> ToFindings(IEnumerable<ProjectInfo> projects, IReadOnlyDictionary<string, string> unitIds, string rootDir) =>
        projects.SelectMany(p => p.CodeIssues.Select(i => new FragmentFinding
            {
                RuleId = i.Rule,
                Severity = Quality.QualityRules.Find(i.Rule)?.DefaultSeverity.ToString() ?? "Warning",
                Message = i.Message,
                Subject = unitIds[p.FullPath],
                File = Relative(rootDir, i.File),
                Line = i.Line,
                Key = i.Key,
            }))
            .ToList();

    // ================================================================== единицы → проекты (сторона оркестратора)

    /// <summary>Проекты в порядке единиц фрагмента (порядок сканирования — от него зависит порядок в модели).</summary>
    public static Dictionary<string, ProjectInfo> ToProjects(Fragment fragment, string rootDir)
    {
        var root = fragment.Root is { Length: > 0 } r && Path.IsPathRooted(r) ? r : rootDir;
        string Full(string path) => path.Length == 0 ? "" : Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(root, path));
        var fullOf = fragment.Units.ToDictionary(u => u.Id, u => Full(u.Path), StringComparer.Ordinal);

        var projects = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase);
        foreach (var unit in fragment.Units)
        {
            var m = unit.Metadata;
            var p = new ProjectInfo
            {
                Name = unit.Name,
                FullPath = fullOf[unit.Id],
                RelativePath = m.GetValueOrDefault(RelativePathKey) ?? "",
                SolutionFolder = m.GetValueOrDefault(SolutionFolderKey) ?? "",
                InSolution = m.GetValueOrDefault(InSolutionKey) == "true",
                IsFrontend = m.GetValueOrDefault(FrontendKey) == "true",
                LoadedWithMsBuild = m.GetValueOrDefault(MsBuildKey) == "true",
                Kind = Enum.TryParse<ProjectKind>(m.GetValueOrDefault(ProjectKindKey), out var kind) ? kind : ProjectKind.Library,
                TargetFramework = m.GetValueOrDefault(TargetFrameworkKey) ?? "",
                Description = m.GetValueOrDefault(DescriptionKey),
            };
            if (unit.Groups.Count > 0) p.Solutions.AddRange(unit.Groups);
            else if (unit.Group is { } group) p.Solutions.Add(group);
            foreach (var (key, value) in m.Where(x => x.Key.StartsWith(C4Prefix, StringComparison.Ordinal)))
                p.C4Properties[key[C4Prefix.Length..]] = value;
            foreach (var d in unit.DependsOn)
            {
                if (d.Kind == DependencyKinds.Reference) p.ProjectReferences.Add(fullOf.GetValueOrDefault(d.Unit) ?? Full(d.Unit));
                else if (d.Kind == DependencyKinds.Package) p.Packages.Add(d.Unit);
            }

            var docs = new List<(string File, string Title, string? Version, List<ApiEndpoint> Endpoints)>();
            foreach (var f in unit.Facts)
            {
                var file = f.Evidence is { } e ? Full(e.File) : "";
                if (FromProtocol.TryGetValue(f.Kind, out var factKind))
                {
                    p.Facts.Add(new SourceFact(factKind, f.Value, file, f.Attribute("detail"), f.Attribute("extra"), f.Evidence?.Line ?? 0));
                    continue;
                }
                switch (f.Kind)
                {
                    case FactKinds.SourceFile:
                        p.SourceFiles.Add(Full(f.Value));
                        break;
                    case FactKinds.GatewayFile:
                        int.TryParse(f.Attribute("routes"), out var routeCount);
                        int.TryParse(f.Attribute("clusters"), out var clusterCount);
                        p.GatewayFiles.Add(new GatewayFile(Full(f.Value), f.Attribute("section"), routeCount, clusterCount, f.Attribute("note")));
                        break;
                    case FactKinds.GatewayRoute:
                        p.GatewayRoutes.Add(new GatewayRoute(f.Value, f.Attribute("cluster"), f.Attribute("path"), f.Attribute("upstream"), file, f.Attribute("source") ?? ""));
                        break;
                    case FactKinds.GatewayCluster when f.Attribute("address") is { } address:
                        p.AddClusterAddress(f.Value, address);
                        break;
                    case FactKinds.OpenApiDoc:
                        docs.Add((f.Value, f.Attribute("title") ?? "", f.Attribute("version"), new List<ApiEndpoint>()));
                        break;
                    case FactKinds.OpenApiEndpoint:
                        var owner = docs.FindLastIndex(d => d.File == f.Attribute("doc"));
                        if (owner >= 0)
                            docs[owner].Endpoints.Add(new ApiEndpoint(f.Attribute("method") ?? "", f.Attribute("path") ?? "", f.Attribute("operationId"),
                                f.Attribute("tag"), f.Attribute("summary"), f.Attribute("hash") ?? ""));
                        break;
                    case FactKinds.ApiReference:
                        p.ApiReferences.Add(f.Value.StartsWith(ProjectPrefix, StringComparison.Ordinal) ? ProjectPrefix + Full(f.Value[ProjectPrefix.Length..]) : Full(f.Value));
                        break;
                }
            }
            foreach (var doc in docs) p.OpenApiDocs.Add(new OpenApiDoc(Full(doc.File), doc.Title, doc.Version, doc.Endpoints));
            projects[p.FullPath] = p;
        }

        // находки правил кода возвращаются к своим проектам: отчёт качества строит их одинаково в любом режиме
        foreach (var f in fragment.Findings)
            if (fullOf.TryGetValue(f.Subject, out var owner) && projects.TryGetValue(owner, out var project))
                project.CodeIssues.Add(new CodeIssue(f.RuleId, Full(f.File ?? ""), f.Line, f.Message, f.Key));
        return projects;
    }

    private const string ProjectPrefix = "project:";

    /// <summary>Внутри корня — относительный путь через /, снаружи — как есть.</summary>
    internal static string Relative(string rootDir, string path)
    {
        if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path)) return path.Replace('\\', '/');
        var relative = Path.GetRelativePath(rootDir, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path.Replace('\\', '/') : relative.Replace('\\', '/');
    }

    internal static string UnitKind(ProjectInfo p) => p.IsFrontend
        ? "frontend"
        : p.Kind switch
        {
            ProjectKind.WebApi => "service",
            ProjectKind.Worker => "worker",
            ProjectKind.Spa => "frontend",
            ProjectKind.Module => "module",
            ProjectKind.Test => "test",
            ProjectKind.Console or ProjectKind.AppHost => "tool",
            _ => "library",
        };
}
