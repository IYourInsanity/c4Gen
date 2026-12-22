using Tools.C4Gen.Analysis;
using Tools.C4Gen.Config;
using Tools.C4Gen.Loading;
using Tools.C4Gen.Model;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Building;

/// <summary>
/// Факты → C4-модель.
///
///  • Контейнер — разворачиваемый проект (Web/Worker/Exe/.esproj), модуль (elements.kind=module) или фронт.
///  • Библиотека одного контейнера — его компонент; нескольких — shared_libs (без хозяина факты связей не передаются).
///  • Папки Features/* — слайсы (уровень 3).
///  • Уровень 2: связи между сервисами по виду — proxy (маршрут шлюза), http, grpc, async (события),
///    uses (ресурсы: БД, кэш, IdP, внешние системы), hosts (модуль в хосте). По умолчанию — от контейнера.
///  • Ресурсы — встроенный каталог + resources из c4gen.json; узнаются по match (пакеты, типы, секции, адреса, маршруты).
///  • Каждая связь несёт доказательства; связи по догадке (похожее имя/хост) помечаются #inferred.
/// </summary>
internal sealed class ModelBuilder(C4GenConfig config, IReadOnlyList<Resource> resources, Diagnostics diag)
{
    private readonly C4Model model = new();
    private readonly RelationAccumulator relations = new();
    private readonly AliasIndex aliases = new();
    private readonly Dictionary<string, ProjectInfo> included = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ContainerContext> containers = [];
    private readonly Dictionary<string, Placement> placements = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, C4Element> systems = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, C4Element> resourceElements = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, C4Element> autoExternals = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ContainerContext, C4Element> databases = new();
    private List<string> prefixes = [];
    private HashSet<string> prefixTokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<C4Element>> autoTargets = new(StringComparer.Ordinal);
    /// <summary>
    /// Адреса сервисов — способы section записей реестра (путь и маска значения) и C4Hosts: значение в чужом конфиге,
    /// адрес кластера шлюза или URL совпал — это вызов этого сервиса.
    /// </summary>
    private readonly List<(ResourceFind Hint, ContainerContext Ctx)> hostHints = [];
    /// <summary>Поправки из реестра элементов по ключам: имя проекта, путь и папка фронта, id или fqn.</summary>
    private readonly Dictionary<string, ElementConfig> overrides = config.ElementOverrides();

    private bool ContainerLevel => config.Advanced.CrossServiceDetail != "component";

    private sealed class ContainerContext(ProjectInfo project, C4Element system, C4Element element, string baseName, bool isGateway)
    {
        public ProjectInfo Project { get; } = project;
        public C4Element System { get; } = system;
        public C4Element Element { get; } = element;
        /// <summary>Имя проекта без суффикса (.Api и т.п.) — от него считаются имена компонентов.</summary>
        public string BaseName { get; } = baseName;
        public bool IsGateway { get; } = isGateway;
        public HashSet<string> Closure { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Сам контейнер + все библиотеки, которые в него попадают.</summary>
        public List<ProjectInfo> Projects { get; } = [];
        /// <summary>Проекты, чьи факты (события, HTTP, gRPC, DbContext) принадлежат этому контейнеру: он сам + библиотеки, где он хозяин.</summary>
        public List<ProjectInfo> FactProjects { get; } = [];
        /// <summary>Для ресурсов (пакеты, типы, адреса): всё, кроме библиотек, чей дом — другой сервис.</summary>
        public List<ProjectInfo> ResourceProjects { get; } = [];
        public HashSet<string> HostedModules { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Resource? Broker { get; set; }
        public string? MessagingFramework { get; set; }
        public bool HasMessaging { get; set; }
        public bool HasAsyncRelations { get; set; }
    }

    private sealed class Placement
    {
        public required ProjectInfo Project { get; init; }
        /// <summary>Компонент, контейнер (если компонента нет) или элемент общей библиотеки.</summary>
        public C4Element? Element { get; set; }
        public List<ContainerContext> Owners { get; } = [];
        public LibraryHomeReason Reason { get; set; }
        public bool Shared => Owners.Count > 1;
        /// <summary>По-настоящему общая (несколько потребителей, хозяина нет) — живёт в shared_libs.</summary>
        public bool Common => Shared && Home is null;
        /// <summary>Контейнер, внутри которого библиотека показана компонентом: единственный потребитель или хозяин.</summary>
        public ContainerContext? Container => Owners.Count == 1 ? Owners[0] : Home;
        /// <summary>
        /// Сервис-хозяин библиотеки: только ему приписываются её события, HTTP, gRPC, DbContext.
        /// Остальные подключившие — просто зависят от неё (L3). null — по-настоящему общая библиотека.
        /// </summary>
        public ContainerContext? Home { get; set; }
        public List<(string Dir, C4Element Element)> Features { get; } = [];
    }

    // ================================================================== сборка

    public C4Model Build(IReadOnlyDictionary<string, ProjectInfo> projects, string landscapeName)
    {
        model.Title = string.IsNullOrWhiteSpace(config.Name) ? landscapeName : config.Name;

        SelectProjects(projects);
        var deployables = included.Values
            .Where(p => p.IsDeployable)
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (deployables.Count == 0)
            diag.Warnings.Add("Не найдено ни одного запускаемого проекта (Web/Worker/Exe/фронт) — контейнеров в модели не будет.");

        CreateContainers(deployables, landscapeName);
        PlaceLibraries();
        AddContainerTargets();
        CreateDeclaredResources();

        AddProjectDependencies();
        AddHostedModules();
        AddResources();
        AddMessaging();
        AddGrpc();
        AddHttp();
        AddServiceHints();
        AddOpenApi();
        AddFrontends();
        AddResourceUses();
        ApplyElementOverrides();

        model.Relations.AddRange(relations.Build(string.IsNullOrEmpty(config.BaseDirectory) ? null : config.BaseDirectory));
        AddElementCalls();
        FillSolutions();
        foreach (var placement in placements.Values.Where(p => p.Owners.Count > 0))
            model.ContainerOfProject[placement.Project.FullPath] = placement.Owners[0].Element;
        // поиск элемента по адресу для правил (host()): те же ключи и подсказки, что у ResolveTarget
        foreach (var (key, list) in autoTargets) model.HostKeys[key] = list.Select(e => e.Fqn).Distinct(StringComparer.Ordinal).ToList();
        foreach (var (hint, ctx) in hostHints.Where(h => h.Hint.Value.Length > 0)) model.HostHints.Add((hint.Value, ctx.Element.Fqn));
        model.PrefixTokens.UnionWith(prefixTokens);
        foreach (var ctx in containers)
        {
            model.FactProjectsOf[ctx.Element.Fqn] = ctx.FactProjects.Select(p => p.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            model.ResourceProjectsOf[ctx.Element.Fqn] = ctx.ResourceProjects.Select(p => p.FullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        return model;
    }

    // ================================================================== проекты и контейнеры

    private ElementConfig? ElementFor(ProjectInfo p) =>
        overrides.TryGetValue(p.Name, out var byName) ? byName
        : p.IsFrontend && (overrides.TryGetValue(p.RelativePath, out var byPath)
                           || overrides.TryGetValue(p.RelativePath.Replace('\\', '/'), out byPath)
                           || overrides.TryGetValue(FolderOf(p), out byPath)) ? byPath
        : null;

    private static string FolderOf(ProjectInfo p) => Path.GetFileName(Path.TrimEndingDirectorySeparator(p.ProjectDir));

    /// <summary>Тип записи реестра расходится с найденным — предупреждение, тип берётся из анализа.</summary>
    private void CheckType(ProjectInfo p, ElementConfig? element)
    {
        if (element?.Type is not (ElementEntry.Service or ElementEntry.Frontend or ElementEntry.Library) || p.Kind is ProjectKind.Test) return;
        var actual = p.IsFrontend ? ElementEntry.Frontend : p.IsDeployable ? ElementEntry.Service : ElementEntry.Library;
        if (!string.Equals(element.Type, actual, StringComparison.Ordinal))
            diag.Warnings.Add($"elements[{element.Key}]: в реестре {element.Type}, найден {actual} ({p.Name}) — тип взят из анализа.");
    }

    /// <summary>Технология из реестра главнее найденной.</summary>
    private void PinTechnology(C4Element element, ProjectInfo project)
    {
        if (ElementFor(project)?.Technology is { Length: > 0 } technology) element.Technology = technology;
    }

    private void SelectProjects(IReadOnlyDictionary<string, ProjectInfo> projects)
    {
        foreach (var p in projects.Values)
        {
            if (p.Kind is ProjectKind.Test)
            {
                diag.ExcludedPaths[p.FullPath] = "тестовый проект";
                continue;
            }
            var element = ElementFor(p);
            var kindOverride = element?.Kind?.Trim().ToLowerInvariant();

            string? reason = p.Kind == ProjectKind.AppHost ? "Aspire AppHost"
                : p.IsFrontend && (p.Packages.Contains("npm:keycloakify") || Glob.IsMatch(p.Name, "*keycloak*theme*")) ? "тема Keycloak (часть IdP, не приложение)"
                : kindOverride == "ignore" ? "выключен в реестре элементов"
                : ProjectClassifier.IsTrue(p.C4("C4Ignore")) ? "C4Ignore = true"
                : Glob.Any(p.Name, config.ExcludedProjects()) ? "исключения источников"
                : null;
            if (reason is not null)
            {
                diag.ExcludedPaths[p.FullPath] = reason;
                if (p.IsDeployable || p.Kind == ProjectKind.AppHost) diag.Excluded[p.Name] = reason;
                continue;
            }

            if (p.Kind == ProjectKind.Library && (kindOverride == "module" || string.Equals(p.C4("C4Kind"), "Module", StringComparison.OrdinalIgnoreCase)))
                p.Kind = ProjectKind.Module;
            CheckType(p, element);
            included[p.FullPath] = p;
        }
    }

    private bool IsGateway(ProjectInfo p) =>
        !p.IsFrontend && p.IsDeployable
        && (string.Equals(ElementFor(p)?.Kind, "gateway", StringComparison.OrdinalIgnoreCase)
            || Glob.IsMatch(p.Name, config.Advanced.GatewayPattern));

    private void CreateContainers(List<ProjectInfo> deployables, string landscapeName)
    {
        if (config.Naming.StripPrefixes.Count > 0)
        {
            prefixes = config.Naming.StripPrefixes.OrderByDescending(p => p.Length).ToList();
        }
        else
        {
            var common = Naming.AutoPrefix(deployables.Where(d => !d.IsFrontend).Select(d => d.Name));
            prefixes = common.Length > 0 ? new List<string> { common } : new List<string>();
        }
        diag.Prefixes.AddRange(prefixes);
        prefixTokens = prefixes
            .SelectMany(p => p.Split(new[] { '.', '-', '_' }, StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var group in deployables.GroupBy(d => ResolveSystem(d, landscapeName)))
        {
            var system = group.Key;
            var named = group
                .Select(d =>
                {
                    var explicitTitle = ElementFor(d)?.Title ?? d.C4("C4Title") ?? d.C4("C4Name");
                    var full = explicitTitle ?? Naming.StripPrefixes(d.Name, prefixes);
                    var shortName = explicitTitle ?? Naming.StripSuffixes(full, config.Naming.StripSuffixes);
                    return (Project: d, Full: full, Short: shortName);
                })
                .ToList();

            // X.Api и X.Worker не должны слипнуться в одно имя.
            var clashing = named
                .GroupBy(n => Ids.ToId(n.Short))
                .Where(g => g.Count() > 1)
                .SelectMany(g => g.Select(n => n.Project))
                .ToHashSet();

            foreach (var (project, full, shortName) in named)
            {
                var title = clashing.Contains(project) ? full : shortName;
                var elementConfig = ElementFor(project);
                var element = system.AddChild(elementConfig?.Id ?? project.C4("C4Id") ?? Ids.ToId(title), "container", title);
                var gateway = IsGateway(project);
                Decorate(element, project, ContainerTechnology(project));
                element.Tags.Add(project.IsFrontend ? "frontend" : project.Kind.ToString().ToLowerInvariant());
                if (gateway)
                {
                    element.Tags.Add("gateway");
                    element.Technology = "API Gateway · " + element.Technology;
                }
                PinTechnology(element, project);
                element.Solution = project.Solutions.FirstOrDefault() ?? (project.IsFrontend ? "_frontends" : "_other");
                element.AllSolutions.UnionWith(project.Solutions);
                if (project.Solutions.Count > 1) element.Metadata["solutions"] = string.Join(", ", project.Solutions);

                var ctx = new ContainerContext(project, system, element,
                    Naming.StripSuffixes(project.Name, config.Naming.StripSuffixes), gateway);
                containers.Add(ctx);

                var placement = new Placement { Project = project, Element = element };
                placement.Owners.Add(ctx);
                placements[project.FullPath] = placement;

                aliases.Add(project.Name, element);
                if (project.IsFrontend) aliases.Add(project.RelativePath, element);
                aliases.Add(element.Id, element);
                aliases.Add(title, element);

                foreach (var hint in elementConfig?.Hints ?? []) hostHints.Add((hint, ctx));
                foreach (var host in Split(project.C4("C4Hosts")))
                    hostHints.Add((new ResourceFind { By = ResourceFind.Section, Path = "**", Value = host }, ctx));

                diag.Containers.Add(new ContainerRow(project.Name, gateway ? "Gateway" : project.IsFrontend ? "Frontend" : project.Kind.ToString(),
                    system.Title, element.Solution ?? "", element.Fqn));
            }
        }

        // Фронт без солюшена — в солюшены бэка своей системы (иначе отдельная папка «_frontends»).
        var allSolutions = containers.SelectMany(c => c.Element.AllSolutions).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var front in containers.Where(c => c.Project.IsFrontend && c.Element.AllSolutions.Count == 0))
        {
            var own = containers.Where(c => c.System == front.System && !c.Project.IsFrontend)
                .SelectMany(c => c.Element.AllSolutions).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
            if (own.Count == 0 && allSolutions.Count == 1) own = allSolutions;
            if (own.Count == 0) continue;
            front.Element.AllSolutions.UnionWith(own);
            front.Element.Solution = own[0];
            var row = diag.Containers.FindIndex(r => r.Element == front.Element.Fqn);
            if (row >= 0) diag.Containers[row] = diag.Containers[row] with { Solution = own[0] };
        }

        foreach (var ctx in containers)
        {
            ctx.Closure.UnionWith(Closure(ctx.Project, ctx.HostedModules));
            ctx.Projects.Add(ctx.Project);
            ctx.Projects.AddRange(ctx.Closure.Select(path => included[path]).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase));
        }
    }

    /// <summary>
    /// Система: elements[проект].system → C4System → systems[].projects → systems[].frontends / systems[].solutions → одна по умолчанию.
    /// </summary>
    private C4Element ResolveSystem(ProjectInfo project, string landscapeName)
    {
        // политика общая с оркестратором (элементы других анализаторов размещаются по тем же правилам)
        var rule = SystemPlacement.Rule(config, new PlacementSubject(
            project.Name,
            project.Solutions,
            project.IsFrontend,
            project.RelativePath,
            ElementFor(project)?.System ?? project.C4("C4System")));

        var id = Ids.ToId(rule?.Id ?? landscapeName);
        if (systems.TryGetValue(id, out var element)) return element;

        element = model.AddRoot(id, "system", rule?.Title ?? rule?.Id ?? landscapeName);
        element.Description = rule?.Description;
        foreach (var tag in rule?.Tags ?? []) element.Tags.Add(Ids.ToId(tag));
        systems[id] = element;
        aliases.Add(rule?.Id ?? landscapeName, element);
        aliases.Add(element.Id, element);
        return element;
    }

    private HashSet<string> Closure(ProjectInfo root, HashSet<string> hostedModules)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>(root.ProjectReferences);
        while (stack.Count > 0)
        {
            var path = stack.Pop();
            if (result.Contains(path) || !included.TryGetValue(path, out var project)) continue;
            if (project.IsDeployable)
            {
                if (project.Kind == ProjectKind.Module) hostedModules.Add(path);
                else diag.DeployableReferences.Add($"{root.Name} → {project.Name}");
                continue;
            }
            result.Add(path);
            foreach (var reference in project.ProjectReferences) stack.Push(reference);
        }
        return result;
    }

    private void PlaceLibraries()
    {
        var owners = new Dictionary<string, List<ContainerContext>>(StringComparer.OrdinalIgnoreCase);
        foreach (var ctx in containers)
        foreach (var path in ctx.Closure)
        {
            if (!owners.TryGetValue(path, out var list)) owners[path] = list = [];
            list.Add(ctx);
        }

        foreach (var library in included.Values.Where(p => !p.IsDeployable).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (!owners.TryGetValue(library.FullPath, out var libraryOwners))
            {
                diag.Orphans.Add(library.Name);
                continue;
            }
            var placement = new Placement { Project = library };
            placement.Owners.AddRange(libraryOwners);
            (placement.Home, placement.Reason) = HomeOf(library, libraryOwners);
            placements[library.FullPath] = placement;
        }

        foreach (var ctx in containers)
        {
            ctx.FactProjects.Add(ctx.Project);
            ctx.FactProjects.AddRange(ctx.Projects.Where(p => p != ctx.Project
                && placements.TryGetValue(p.FullPath, out var pl) && pl.Home == ctx));
            ctx.ResourceProjects.AddRange(ctx.Projects.Where(p => p == ctx.Project
                || !placements.TryGetValue(p.FullPath, out var pl) || pl.Home is null || pl.Home == ctx));
        }

        var assigned = containers.SelectMany(c => c.FactProjects).ToHashSet();
        foreach (var placement in placements.Values.Where(p => !p.Project.IsDeployable && p.Owners.Count > 0))
        {
            var facts = CountLibraryFacts(placement.Project);
            if (!placement.Shared && facts.Total == 0) continue;
            var home = placement.Home;
            diag.LibraryHomes.Add(new LibraryHome(placement.Project.Name, home?.Element.Title,
                string.Join(", ", placement.Owners.Select(o => o.Element.Title).Order(StringComparer.Ordinal)))
            {
                Reason = placement.Reason,
                Facts = facts,
                FactRecipient = assigned.Contains(placement.Project) ? home?.Element.Title : null,
            });
        }

        foreach (var ctx in containers)
        {
            var self = placements[ctx.Project.FullPath];
            var owned = placements.Values
                .Where(pl => pl.Project != ctx.Project && pl.Container == ctx)
                .OrderBy(pl => pl.Project.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (owned.Count > 0)
            {
                // Сам хост-проект тоже компонент (Api → Application → Domain).
                var layer = ctx.Project.Name.Length > ctx.BaseName.Length
                    ? ctx.Project.Name[ctx.BaseName.Length..].TrimStart('.')
                    : "Host";
                var hostComponent = ctx.Element.AddChild(Ids.ToId(layer), "component", layer);
                Decorate(hostComponent, ctx.Project, "Entry point");
                hostComponent.Tags.Add("entrypoint");
                self.Element = hostComponent;

                foreach (var placement in owned)
                {
                    var title = ElementFor(placement.Project)?.Title ?? placement.Project.C4("C4Title") ?? placement.Project.C4("C4Name")
                                ?? Naming.Relative(placement.Project.Name, ctx.BaseName, prefixes);
                    var component = ctx.Element.AddChild(ElementFor(placement.Project)?.Id ?? placement.Project.C4("C4Id") ?? Ids.ToId(title), "component", title);
                    var layerName = Naming.LayerOf(placement.Project.Name);
                    Decorate(component, placement.Project, layerName is null ? ".NET library" : $"{layerName} layer");
                    PinTechnology(component, placement.Project);
                    if (layerName is not null) component.Tags.Add(Ids.ToId(layerName));
                    placement.Element = component;
                    aliases.Add(placement.Project.Name, component);
                }
            }

            AddFeatures(self);
            foreach (var placement in owned) AddFeatures(placement);
        }

        C4Element? root = null;
        foreach (var placement in placements.Values.Where(pl => pl.Common).OrderBy(pl => pl.Project.Name, StringComparer.OrdinalIgnoreCase))
        {
            root ??= model.AddRoot("shared_libs", "libraries", "Shared libraries");
            var title = ElementFor(placement.Project)?.Title ?? Naming.StripPrefixes(placement.Project.Name, prefixes);
            var element = root.AddChild(ElementFor(placement.Project)?.Id ?? placement.Project.C4("C4Id") ?? Ids.ToId(title), "library", title);
            var layerName = Naming.LayerOf(placement.Project.Name);
            Decorate(element, placement.Project, layerName is null ? ".NET library" : $"{layerName} library");
            PinTechnology(element, placement.Project);
            element.Metadata["usedBy"] = string.Join(", ", placement.Owners.Select(o => o.Element.Title).Order(StringComparer.Ordinal));
            if (placement.Home is not null) element.Metadata["home"] = placement.Home.Element.Title;
            placement.Element = element;
            aliases.Add(placement.Project.Name, element);
        }
    }

    private static bool IsGrpcAddress(string? origin) =>
        origin?.StartsWith(AppSettingsScanner.GrpcOrigin + ":", StringComparison.Ordinal) == true;

    private LibraryFacts CountLibraryFacts(ProjectInfo project)
    {
        int grpc = 0, http = 0, messages = 0, db = 0;
        foreach (var fact in Facts(project))
        {
            switch (fact.Kind)
            {
                case FactKind.GrpcClient: grpc++; break;
                case FactKind.HttpClient:
                    if (IsGrpcAddress(fact.Detail)) grpc++;
                    else http++;
                    break;
                case FactKind.Publishes or FactKind.Requests or FactKind.Consumes:
                    if (!config.Directives.IsDomain(fact.Value)) messages++;
                    break;
                case FactKind.DbContext: db++; break;
            }
        }
        return new LibraryFacts(grpc, http, messages, db);
    }

    /// <summary>
    /// Дом библиотеки среди подключивших её сервисов:
    /// elements.&lt;библиотека&gt;.owner → единственный потребитель → имя (Acme.Payments.Domain → Acme.Payments.Api:
    /// базовое имя сервиса — префикс имени библиотеки, самый длинный) → папка (библиотека лежит в папке сервиса).
    /// Не нашёлся — библиотека общая, её факты никому не приписываются.
    /// </summary>
    private (ContainerContext? Home, LibraryHomeReason Reason) HomeOf(ProjectInfo library, List<ContainerContext> owners)
    {
        var forced = ElementFor(library)?.Owner ?? library.C4("C4Owner");
        if (!string.IsNullOrWhiteSpace(forced))
        {
            var home = owners.FirstOrDefault(o => o.Project.Name.Equals(forced, StringComparison.OrdinalIgnoreCase)
                                                  || o.Element.Id.Equals(forced, StringComparison.OrdinalIgnoreCase)
                                                  || o.Element.Title.Equals(forced, StringComparison.OrdinalIgnoreCase))
                       ?? containers.FirstOrDefault(o => o.Project.Name.Equals(forced, StringComparison.OrdinalIgnoreCase)
                                                         || o.Element.Id.Equals(forced, StringComparison.OrdinalIgnoreCase));
            if (home is null) diag.Warnings.Add($"elements[{library.Name}].owner: сервис '{forced}' не найден.");
            else return (home, LibraryHomeReason.Owner);
        }
        if (owners.Count == 1) return (owners[0], LibraryHomeReason.Single);

        // по имени: Acme.Payments.Domain ← Acme.Payments(.Api)
        var byName = owners
            .Select(o => (Owner: o, Prefix: o.BaseName))
            .Where(x => library.Name.StartsWith(x.Prefix + ".", StringComparison.OrdinalIgnoreCase)
                        || library.Name.Equals(x.Prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(x => x.Prefix.Length)
            .ToList();
        if (byName.Count == 1 || (byName.Count > 1 && byName[0].Prefix.Length > byName[1].Prefix.Length)) return (byName[0].Owner, LibraryHomeReason.Name);

        // по папке: src/Services/Payments/{Acme.Payments.Api, Acme.Payments.Domain}
        var libDir = Paths.WithTrailingSeparator(library.ProjectDir);
        var byFolder = owners
            .Select(o => (Owner: o, Dir: Paths.WithTrailingSeparator(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(o.Project.ProjectDir)) ?? "")))
            .Where(x => x.Dir.Length > 3 && libDir.StartsWith(x.Dir, StringComparison.OrdinalIgnoreCase))
            // папка не должна быть общей для нескольких сервисов (src/, src/Services/)
            .Where(x => owners.Count(o => Paths.WithTrailingSeparator(o.Project.ProjectDir).StartsWith(x.Dir, StringComparison.OrdinalIgnoreCase)) == 1)
            .OrderByDescending(x => x.Dir.Length)
            .ToList();
        return byFolder.Count >= 1 ? (byFolder[0].Owner, LibraryHomeReason.Folder) : (null, LibraryHomeReason.None);
    }

    private void AddFeatures(Placement placement)
    {
        if (placement.Element is null || placement.Common || placement.Project.IsFrontend) return;

        foreach (var folder in config.Advanced.FeatureFolders)
        {
            var dir = Path.Combine(placement.Project.ProjectDir, folder);
            if (!Directory.Exists(dir)) continue;

            foreach (var sub in Directory.GetDirectories(dir).Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (name.StartsWith('.') || name is "bin" or "obj") continue;
                if (!Directory.EnumerateFiles(sub, "*.cs", SearchOption.AllDirectories).Any()) continue;

                var feature = placement.Element.AddChild(Ids.ToId(name), "component", name);
                feature.Technology = "Vertical slice";
                feature.Tags.Add("slice");
                feature.Metadata["path"] = Path.GetRelativePath(placement.Project.ProjectDir, sub).Replace('\\', '/');
                placement.Features.Add((Paths.WithTrailingSeparator(sub), feature));
            }
        }
    }

    // ================================================================== ресурсы

    /// <summary>Внешние системы и акторы из c4gen.json объявлены явно — создаются всегда; встроенные — при первом совпадении.</summary>
    private void CreateDeclaredResources()
    {
        foreach (var resource in ResourceElements.Declared(resources)) ResourceElement(resource);
    }

    private C4Element ResourceElement(Resource resource)
    {
        if (resourceElements.TryGetValue(resource.Id, out var existing)) return existing;
        var element = ResourceElements.Create(model, resource); // вид элемента — общий с оркестратором
        resourceElements[resource.Id] = element;
        aliases.Add(resource.Id, element);
        aliases.Add(resource.Title, element);
        foreach (var key in KeysFor(resource)) AddAutoTarget(key, element);
        return element;
    }

    /// <summary>Ресурс по признаку: пакет, тип, секция, адрес, хост, имя маршрута (сопоставление общее с оркестратором).</summary>
    private IEnumerable<(Resource Resource, string How)> MatchResources(string? package = null, string? type = null, string? section = null,
        string? url = null, string? route = null) =>
        ResourceElements.Match(resources, package, type, section, url, route: route);

    /// <summary>Все признаки ресурсов по каждому контейнеру → связи uses; БД — своя у сервиса (scope perService).</summary>
    private void AddResources()
    {
        foreach (var ctx in containers)
        {
            // признаки — факты анализатора; сопоставление с каталогом — ResourceLinker (общий с оркестратором)
            var input = new ContainerResourceInput { Element = ctx.Element.Fqn, IsFrontend = ctx.Project.IsFrontend };
            foreach (var project in ctx.ResourceProjects)
            {
                foreach (var package in project.Packages)
                    input.Signals.Add(new SignalFact(ContainerResourceInput.Package, package, project.FullPath, 0));
                foreach (var fact in Facts(project))
                {
                    var kind = fact.Kind switch
                    {
                        FactKind.TypeRef => ContainerResourceInput.Type,
                        FactKind.Section => ContainerResourceInput.Section,
                        FactKind.Url => ContainerResourceInput.Url,
                        _ => null,
                    };
                    if (kind is not null) input.Signals.Add(new SignalFact(kind, fact.Value, fact.File, fact.Line));
                }
            }
            AddRegistryHits(ctx, input);
            foreach (var project in ctx.FactProjects)
            foreach (var fact in Facts(project))
            {
                if (fact.Kind == FactKind.DbContext) input.DbContexts.Add(new ValueFact(fact.Value, fact.Detail, fact.File, fact.Line));
                else if (fact.Kind == FactKind.TokenClient) input.TokenClients.Add(new ValueFact(fact.Value, fact.Detail, fact.File, fact.Line));
            }

            var found = ResourceLinker.Link(ctx.Element, input, resources, ResourceElement, (r, dbContexts) => Database(ctx, r, dbContexts), relations);

            ctx.MessagingFramework = ctx.ResourceProjects.Any(p => p.Packages.Any(x => x.StartsWith("WolverineFx", StringComparison.OrdinalIgnoreCase))) ? "Wolverine"
                : ctx.ResourceProjects.Any(p => p.Packages.Any(x => x.StartsWith("MassTransit", StringComparison.OrdinalIgnoreCase))) ? "MassTransit"
                : null;
            ctx.Broker = found.FirstOrDefault(r => r.Kind == ResourceKind.Queue);
            ctx.HasMessaging = ctx.MessagingFramework is not null || ctx.Broker is not null;
        }
    }

    /// <summary>
    /// Способы поиска записей реестра (ресурсы и внешние системы) по контейнеру: пакет и фрагмент кода — в проекте сервиса,
    /// с deep — во всех подключённых проектах (транзитивно, и в общих библиотеках); секция — по фактам разбора конфигов
    /// проекта сервиса и его библиотек.
    /// </summary>
    private void AddRegistryHits(ContainerContext ctx, ContainerResourceInput input)
    {
        foreach (var resource in resources.Where(r => r.Finds.Count > 0))
        foreach (var find in resource.Finds)
        {
            IEnumerable<ProjectInfo> scope;
            if (find.By == ResourceFind.Section) scope = ctx.ResourceProjects;
            else if (find.Deep) scope = ctx.Projects;
            else scope = new[] { ctx.Project };
            RegistryHit? hit = null;
            foreach (var project in scope)
            {
                if (find.By == ResourceFind.Package)
                {
                    foreach (var package in project.Packages.Where(x => ResourceCatalog.PackageMatches(x, find.Value)))
                    {
                        diag.Match(find, $"{DisplayFile(project.FullPath)} · {package}");
                        hit ??= new RegistryHit(resource.Id, project.FullPath, 0, $"пакет {package}" + (project == ctx.Project ? "" : $" в {project.Name}"));
                    }
                    continue;
                }
                if (find.By is not (ResourceFind.Code or ResourceFind.Section)) continue;
                var kind = find.By == ResourceFind.Code ? FactKind.CodeMatch : FactKind.ConfigMatch;
                foreach (var fact in Facts(project).Where(f => f.Kind == kind && f.Value == find.Key))
                {
                    diag.Match(find, Place(fact));
                    hit ??= kind == FactKind.CodeMatch
                        ? new RegistryHit(resource.Id, fact.File, fact.Line, $"код «{find.Value}»" + (project == ctx.Project ? "" : $" в {project.Name}"))
                        : new RegistryHit(resource.Id, fact.File, 0, $"секция {fact.Detail}" + (fact.Extra is null ? "" : $" = {SecretPaths.Display(fact.Detail, fact.Extra)}"));
                }
            }
            if (hit is not null) input.RegistryHits.Add(hit);
        }
    }

    /// <summary>
    /// Способ section у сервиса: чей конфиг содержит совпавшее значение — тот вызывает сервис (шлюз — маршрут).
    /// Вызовы, уже найденные по адресу (AddHttp, маршруты шлюзов), сливаются с этими по паре элементов и виду связи.
    /// </summary>
    private void AddServiceHints()
    {
        foreach (var ctx in containers)
        foreach (var (hint, target) in hostHints)
        {
            if (target == ctx || target.Element == ctx.Element) continue;
            SourceFact? fact = null;
            foreach (var match in ctx.ResourceProjects.SelectMany(Facts).Where(f => f.Kind == FactKind.ConfigMatch && f.Value == hint.Key))
            {
                diag.Match(hint, Place(match));
                fact ??= match;
            }
            if (fact is null) continue;
            var category = ctx.IsGateway ? Category.Proxy : Category.Http;
            relations.Add(ctx.Element, target.Element, category, target.Element.Title, "HTTP",
                evidence: new Evidence(fact.File, 0, $"секция {fact.Detail}" + (fact.Extra is null ? "" : $" = {SecretPaths.Display(fact.Detail, fact.Extra)}")));
        }
    }

    private C4Element Database(ContainerContext ctx, Resource? resource, List<string> dbContexts)
    {
        if (resource is not null && !resource.PerService) return ResourceElement(resource);
        if (databases.TryGetValue(ctx, out var existing)) return existing;

        var db = ResourceLinker.CreateDatabase(ctx.Element, resource, dbContexts);
        if (resource is not null)
        {
            model.PerServiceResources.Add(resource.Id);
            model.DatabaseResources[db.Fqn] = resource.Id;
        }
        aliases.Add(db.Id, db);
        databases[ctx] = db;
        return db;
    }

    /// <summary>calls ресурсов и внешних систем: проводятся после сборки связей, как calls сервисов (<see cref="AddElementCalls"/>).</summary>
    private readonly List<(C4Element From, C4Element To, ElementLink Link)> resourceCalls = [];

    /// <summary>uses акторов и calls ресурсов и внешних систем из реестра: актор → фронт, внешняя система → наш сервис (callback).</summary>
    private void AddResourceUses()
    {
        foreach (var resource in resources.Where(r => r.Uses.Count > 0))
        {
            // БД perService — копия у каждого сервиса (payments_db…): связь от каждой копии, общей БД не создаём (решение 22.12).
            // Копий нет — и связи нет: рисовать её не от чего.
            var sources = resource.PerService && resource.Kind != ResourceKind.Actor
                ? databases.Values.Where(db => model.DatabaseResources.TryGetValue(db.Fqn, out var id)
                                               && string.Equals(id, resource.Id, StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<C4Element> { ResourceElement(resource) };
            foreach (var reference in resource.Uses)
            {
                var to = aliases.Resolve(reference, model);
                if (to is null)
                {
                    diag.Warnings.Add($"{resource.ConfigLabel}.uses: '{reference}' не найден.");
                    continue;
                }
                foreach (var from in sources)
                {
                    if (!RelationAccumulator.IsValid(from, to)) continue;
                    if (resource.Kind == ResourceKind.Actor)
                        relations.AddExplicit(new C4Relation(from.Fqn, to.Fqn, resource.UseTitle(reference)));
                    else
                        // calls ресурса и внешней системы — как calls сервиса (v74): по готовым связям, без второй стрелки
                        resourceCalls.Add((from, to, new ElementLink { To = reference, Title = resource.UseTitles.GetValueOrDefault(reference) }));
                }
            }
        }
    }

    /// <summary>
    /// calls сервисов и фронтов из реестра (v74) — по готовым связям: найденная связь получает подпись записи, иначе новая.
    /// Запись, которой нет среди элементов .NET, пропускается молча (её элемент — у другого анализатора, см. NativeImporter).
    /// </summary>
    private void AddElementCalls()
    {
        foreach (var (from, to, link) in resourceCalls) ConfiguredCalls.Apply(model.Relations, from, to, link);

        foreach (var element in overrides.Values.Distinct().Where(e => e.Calls.Count > 0 && e.Kind != "ignore"))
        {
            var keys = overrides.Where(kv => ReferenceEquals(kv.Value, element)).Select(kv => kv.Key).ToList();
            var from = keys.Select(k => aliases.Resolve(k, model)).FirstOrDefault(t => t is not null);
            if (from is null) continue;
            foreach (var link in element.Calls)
            {
                var to = OwnDatabase(from, link.To.Trim()) ?? aliases.Resolve(link.To, model);
                if (to is null)
                {
                    var warning = ConfiguredCalls.NotFound(element, link.To.Trim());
                    diag.Warnings.Add(warning);
                    model.PendingCalls.Add((from.Fqn, link.To.Trim(), link.Title, warning));
                    continue;
                }
                ConfiguredCalls.Apply(model.Relations, from, to, link);
            }
        }
    }

    /// <summary>
    /// Ссылка на ресурс БД со scope perService (postgres) из calls сервиса — его собственная БД (payments_db), а не общий элемент:
    /// найденная связь uses с ней получает подпись записи, лишней общей БД не появляется.
    /// </summary>
    private C4Element? OwnDatabase(C4Element service, string reference)
    {
        var ctx = containers.FirstOrDefault(c => c.Element == service);
        return ctx is not null && databases.TryGetValue(ctx, out var db)
               && model.DatabaseResources.TryGetValue(db.Fqn, out var resourceId)
               && string.Equals(resourceId, reference, StringComparison.OrdinalIgnoreCase)
            ? db
            : null;
    }

    // ================================================================== связи между сервисами

    /// <summary>Источник межсервисной связи: контейнер (по умолчанию) или компонент/слайс.</summary>
    private IEnumerable<C4Element> CrossSources(ContainerContext ctx, ProjectInfo project, string? file) =>
        ContainerLevel ? new[] { ctx.Element } : SourceElements(project, file, ctx);

    private void AddProjectDependencies()
    {
        foreach (var placement in placements.Values.Where(p => p.Element is not null))
        foreach (var reference in placement.Project.ProjectReferences)
        {
            if (!placements.TryGetValue(reference, out var target) || target.Element is null || target.Project.IsDeployable) continue;
            if (placement.Common && !target.Common) continue;
            // код одного сервиса подключает библиотеку другого (шлюз → домен сервиса): на схеме это не связь сервисов,
            // а пометка у компонента — иначе на уровне 2 появилась бы стрелка, которой в работе системы нет
            if (!placement.Common && !target.Common && placement.Container is not null && target.Container is not null && placement.Container != target.Container)
            {
                var user = placement.Container.Element.Title;
                target.Element.Metadata["alsoUsedBy"] = target.Element.Metadata.TryGetValue("alsoUsedBy", out var was) && !was.Split(", ").Contains(user)
                    ? was + ", " + user
                    : was ?? user;
                continue;
            }
            relations.Add(placement.Element!, target.Element, Category.Depends, target.Project.Name,
                evidence: new Evidence(placement.Project.FullPath, 0, $"ProjectReference {target.Project.Name}"));
        }
    }

    private void AddHostedModules()
    {
        foreach (var host in containers)
        foreach (var modulePath in host.HostedModules)
        {
            var module = containers.FirstOrDefault(c => c.Project.FullPath.Equals(modulePath, StringComparison.OrdinalIgnoreCase));
            if (module is null || module == host) continue;
            relations.Add(host.Element, module.Element, Category.Hosts, module.Element.Title, "in-process",
                evidence: new Evidence(host.Project.FullPath, 0, $"ProjectReference {module.Project.Name}"));
            module.Element.Metadata["hostedBy"] = module.Element.Metadata.TryGetValue("hostedBy", out var existing)
                ? existing + ", " + host.Element.Title
                : host.Element.Title;
        }
    }

    /// <summary>
    /// События: анализатор собирает точки публикации/обработки (<see cref="MessagingInput"/>), сопоставляет их
    /// <see cref="MessagingLinker"/> — тот же код, что у оркестратора.
    /// </summary>
    private void AddMessaging()
    {
        if (config.Directives.Off(RuleDirectives.Messaging)) return;
        var input = new MessagingInput();
        foreach (var ctx in containers)
            input.Containers.Add(new MessagingContainer(ctx.Element.Fqn, ctx.Project.Name, ctx.Project.FullPath, ctx.MessagingFramework));

        foreach (var ctx in containers)
        foreach (var project in ctx.FactProjects)
        foreach (var fact in Facts(project))
        {
            if (fact.Kind is not (FactKind.Publishes or FactKind.Requests or FactKind.Consumes)) continue;
            if (config.Directives.IsDomain(fact.Value)) continue; // classify_messages: доменное — внутри сервиса
            if (fact.Detail is { Length: > 0 } topic)
            {
                if (!input.Topics.TryGetValue(fact.Value, out var list)) input.Topics[fact.Value] = list = [];
                if (!list.Contains(topic, StringComparer.Ordinal)) list.Add(topic);
            }
            var kind = fact.Kind switch
            {
                FactKind.Consumes => MessagingEndpoint.Consume,
                FactKind.Requests => MessagingEndpoint.Request,
                _ => MessagingEndpoint.Publish,
            };
            foreach (var element in CrossSources(ctx, project, fact.File))
                input.Endpoints.Add(new MessagingEndpoint(ctx.Element.Fqn, element.Fqn, fact.Value, kind, fact.File, fact.Line, fact.Extra));
        }

        var byFqn = model.AllElements().ToDictionary(e => e.Fqn, StringComparer.Ordinal);
        var services = containers.Select(c => new MessagingService(c.Element, c.Project.Name, c.Project.FullPath, c.MessagingFramework, c.Broker)).ToList();

        var known = MessagingLinker.Link(input, services, fqn => byFqn.GetValueOrDefault(fqn), config, ResourceElement, relations, diag, diag.Warnings.Add);

        // Событие создаётся только в общей библиотеке без хозяина — издателя не угадываем, спрашиваем.
        foreach (var placement in placements.Values.Where(pl => pl.Shared && pl.Home is null))
        foreach (var fact in Facts(placement.Project).Where(f => f.Kind == FactKind.Publishes && !known.Contains(f.Value) && !config.Directives.IsDomain(f.Value))
                     .GroupBy(f => f.Value).Select(g => g.First()))
        {
            diag.SharedPublishers.Add(new SharedPublisher(fact.Value, placement.Project.Name,
                $"{Path.GetFileName(fact.File)}:{fact.Line}",
                string.Join(", ", placement.Owners.Select(o => o.Project.Name).Order(StringComparer.Ordinal))));
        }
    }

    private void AddGrpc()
    {
        if (config.Directives.Off(RuleDirectives.Grpc)) return;
        var servers = new List<(ContainerContext Ctx, C4Element Element, SourceFact Fact)>();
        var clients = new List<(ContainerContext Ctx, C4Element Element, SourceFact Fact)>();

        foreach (var ctx in containers)
        foreach (var project in ctx.FactProjects)
        foreach (var fact in Facts(project).Where(f => f.Kind is FactKind.GrpcServer or FactKind.GrpcClient))
        foreach (var element in CrossSources(ctx, project, fact.File))
            (fact.Kind == FactKind.GrpcServer ? servers : clients).Add((ctx, element, fact));

        var serversByService = servers.GroupBy(s => s.Fact.Value).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var client in clients)
        {
            if (!serversByService.TryGetValue(client.Fact.Value, out var targets))
            {
                Diagnostics.AddTo(diag.UnmatchedGrpcClients, client.Fact.Value, client.Ctx.Element.Title);
                continue;
            }
            foreach (var server in targets.Where(s => s.Ctx != client.Ctx))
                relations.Add(client.Element, server.Element, Category.Grpc, client.Fact.Value, "gRPC",
                    evidence: new Evidence(client.Fact.File, client.Fact.Line, $"клиент {client.Fact.Value}"));
        }
    }

    /// <summary>Исходящие HTTP: клиенты в коде, шаблоны конфигов, адреса в конфигах.</summary>
    private void AddHttp()
    {
        foreach (var ctx in containers)
        foreach (var project in ctx.FactProjects)
        foreach (var fact in Facts(project).Where(f => f.Kind == FactKind.HttpClient))
        {
            var origin = fact.Detail ?? "code";
            if (Overridden(origin)) continue;
            var evidence = new Evidence(fact.File, fact.Line, origin.Contains(':') ? $"{origin[(origin.IndexOf(':') + 1)..]} = {fact.Extra}" : $"HTTP-клиент {fact.Value}");
            // адрес из секции gRPC (Grpc:*:Address) — тот же поиск адресата, но связь gRPC
            var grpc = IsGrpcAddress(origin);
            var technology = grpc ? "gRPC" : origin == "refit" ? "HTTP (Refit)" : "HTTP";
            // путь в конфиге (config:Services:Payments:Url, template:Http:Routes:x:Address) — для способов section
            var configPath = origin.Contains(':') ? origin[(origin.IndexOf(':') + 1)..] : null;
            ConnectHttp(ctx, project, fact.File, fact.Value, fact.Extra, technology, evidence, allowAutoExternal: true,
                category: grpc ? Category.Grpc : Category.Http, configPath: configPath);
        }
    }

    /// <summary>override в правилах: grpc — адреса Grpc:*; http-config — адреса из конфигов; http-code — клиенты из кода.</summary>
    private bool Overridden(string origin)
    {
        var d = config.Directives;
        if (d.Overrides.Count == 0) return false;
        if (IsGrpcAddress(origin)) return d.Off(RuleDirectives.Grpc);
        if (origin.StartsWith("config:", StringComparison.Ordinal) || origin.StartsWith("template:", StringComparison.Ordinal)) return d.Off(RuleDirectives.HttpConfig);
        return d.Off(RuleDirectives.HttpCode);
    }

    /// <summary>Один исходящий вызов: имя (клиент/маршрут) и/или адрес → ресурс или сервис.</summary>
    private void ConnectHttp(ContainerContext ctx, ProjectInfo project, string? file, string name, string? url, string technology, Evidence evidence, bool allowAutoExternal,
        string category = Category.Http, string? configPath = null)
    {
        // что не показывать — выключенные записи реестра (ResourceFilter убирает их вместе со связями)
        var host = Naming.HostLabel(url);
        var target = ResolveTarget(ctx, name, url, out var inferred, out var candidates, configPath);
        if (target is null && candidates.Count > 1)
        {
            diag.Ambiguous.Add(new AmbiguousTarget(ctx.Element.Title, host ?? name, string.Join(", ", candidates.Select(c => c.Fqn).Order(StringComparer.Ordinal))));
            return;
        }

        if (target is null)
        {
            // localhost/IP без совпадения по имени — не выдумываем внешнюю систему.
            if (!allowAutoExternal || (url is not null && host is null && Naming.HostName(url) is not null))
            {
                diag.UnresolvedHttp.Add(new HttpIssue(ctx.Element.Title, name, url ?? evidence.What, project.Name));
                return;
            }
            target = AutoExternal(name, host);
            inferred = true;
            diag.AutoExternalSystems.Add(new HttpAutoMatch(ctx.Element.Title, host ?? name, target.Fqn));
            diag.InferredMatches.Add(new InferredMatch(ctx.Element.Title, name, host, target.Fqn, Auto: true));
        }
        else if (inferred)
        {
            diag.InferredMatches.Add(new InferredMatch(ctx.Element.Title, name, host, target.Fqn, Auto: false));
        }

        // Инфраструктура (БД, кэш, IdP…) — uses и всегда от контейнера; внешние системы и сервисы — http.
        var isInfra = target.Parent is null && target.Kind is "database" or "cache" or "queue" or "storage" or "identity";
        var isExternal = target.Parent is null && target.Kind is "external_system";
        var sources = isInfra || isExternal ? new[] { ctx.Element } : CrossSources(ctx, project, file);
        var label = isInfra ? target.Title : ctx.IsGateway && host is not null ? host : name;
        foreach (var source in sources)
            relations.Add(source, target, isInfra ? Category.Uses : category, label, technology, evidence: evidence, inferred: inferred);
    }

    /// <summary>
    /// Адресат вызова. Порядок: ресурсы по match → подсказки hosts у сервисов → точный хост = имя сервиса
    /// (подтверждено) → совпадение по словам хоста/имени (догадка). Неоднозначность не угадываем.
    /// </summary>
    private C4Element? ResolveTarget(ContainerContext ctx, string name, string? url, out bool inferred, out List<C4Element> candidates,
        string? configPath = null)
    {
        inferred = false;
        candidates = [];
        var hostName = url is null ? null : Naming.HostName(url);
        var host = Naming.HostLabel(url);

        // записи реестра (способы section и code) главнее встроенных признаков
        var resource = RegistryResource(name, url, host, hostName, configPath)
                       ?? MatchResources(url: url, route: name).Select(m => m.Resource).FirstOrDefault();
        if (resource is not null) return ResourceElement(resource);

        foreach (var (hint, hinted) in hostHints)
            if (hinted != ctx && SectionMatches(hint, url, host, hostName, configPath))
                return hinted.Element;

        // Точный хост: «payments» / «acme-payments-api» → контейнер Payments.
        if (host is not null)
        {
            var exact = Lookup(ctx, Naming.HostKey(host, prefixTokens));
            if (exact.Count == 1) return exact[0];
            if (exact.Count > 1) candidates = exact;
        }

        inferred = true;
        var keys = new List<string>();
        if (host is not null)
        {
            keys.Add(Naming.Key(host));
            keys.Add(Naming.TokenKey(host, prefixTokens));
        }
        keys.Add(Naming.NormalizeClientName(name));
        keys.Add(Naming.TokenKey(Naming.ClientBaseName(name), prefixTokens));

        foreach (var key in keys.Where(k => k.Length > 0).Distinct())
        {
            var found = Lookup(ctx, key);
            if (found.Count == 1) return found[0];
            if (found.Count > 1 && candidates.Count == 0) candidates = found;
        }
        return null;
    }

    /// <summary>
    /// Вызов (имя клиента, адрес, путь в конфиге) → запись реестра: section — путь и маска значения против пути и адреса
    /// (путь неизвестен — адрес кластера шлюза, URL из кода — сверяется только значение); code — имя клиента входит во фрагмент
    /// или фрагмент в имя (IScoringClient ↔ ScoringClient).
    /// </summary>
    private Resource? RegistryResource(string name, string? url, string? host, string? hostName, string? configPath)
    {
        foreach (var resource in resources.Where(r => r.Finds.Count > 0))
        foreach (var find in resource.Finds)
        {
            if (find.By == ResourceFind.Section && SectionMatches(find, url, host, hostName, configPath)) return resource;
            if (find.By == ResourceFind.Code && NameMatchesSnippet(name, find.Value)) return resource;
        }
        return null;
    }

    /// <summary>Способ section против вызова: с маской значения — адрес (целиком, хост, имя хоста) и путь, если известен; без — только путь.</summary>
    private static bool SectionMatches(ResourceFind find, string? url, string? host, string? hostName, string? configPath)
    {
        if (find.Value.Length == 0)
            return configPath is not null && find.Path is not (null or "**") && ConfigPath.MatchesNodeOrParent(find.Path, configPath);
        if (configPath is not null && !ConfigPath.Matches(find.Path, configPath)) return false;
        return (url is not null && Glob.IsMatch(url, find.Value))
               || (host is not null && Glob.IsMatch(host, find.Value))
               || (hostName is not null && Glob.IsMatch(hostName, find.Value));
    }

    private static bool NameMatchesSnippet(string name, string snippet)
    {
        var core = snippet.Trim().Trim('*');
        if (core.Length < 3 || name.Length < 3) return false;
        if (core.Contains('*') || core.Contains('?')) return Glob.IsMatch(name, snippet) || Glob.IsMatch(name, "*" + core + "*");
        var bare = name.StartsWith('I') && name.Length > 1 && char.IsUpper(name[1]) ? name[1..] : name;
        return core.Contains(name, StringComparison.OrdinalIgnoreCase) || core.Contains(bare, StringComparison.OrdinalIgnoreCase)
               || name.Contains(core, StringComparison.OrdinalIgnoreCase);
    }

    private List<C4Element> Lookup(ContainerContext ctx, string key) =>
        key.Length > 0 && autoTargets.TryGetValue(key, out var list)
            ? list.Where(e => e != ctx.Element).Distinct().ToList()
            : [];

    private C4Element AutoExternal(string name, string? host)
    {
        var fromName = Naming.ClientBaseName(name);
        var title = Naming.IsMeaningfulName(fromName) ? fromName : host ?? fromName;
        if (title.Length == 0) title = name;
        var key = Naming.Key(title);
        if (autoExternals.TryGetValue(key, out var existing)) return existing;

        var element = model.AddRoot(Ids.ToId(title), "external_system", title);
        element.Tags.Add("auto");
        element.Description = "Создано автоматически — опишите в реестре элементов (type: external, способы поиска section — адрес, code — имя клиента).";
        autoExternals[key] = element;
        aliases.Add(element.Id, element);
        AddAutoTarget(key, element);
        return element;
    }

    // ================================================================== OpenAPI и шлюзы

    private readonly Dictionary<ContainerContext, List<(ContainerContext Target, Evidence Evidence)>> frontendApis = new();

    private void AddOpenApi()
    {
        var specs = new Dictionary<string, (ContainerContext Ctx, OpenApiDoc Doc)>(StringComparer.OrdinalIgnoreCase);
        foreach (var ctx in containers)
        foreach (var project in ctx.Projects.Where(p => p.OpenApiDocs.Count > 0))
        {
            if (placements.TryGetValue(project.FullPath, out var pl) && pl.Container != ctx) continue; // спека чужой/общей либы — не API сервиса
            foreach (var doc in project.OpenApiDocs) specs.TryAdd(doc.File, (ctx, doc));
        }
        allSpecs = specs.Values.ToList();

        foreach (var group in specs.Values.GroupBy(s => s.Ctx))
        {
            var docs = group.Select(g => g.Doc).ToList();
            var element = group.Key.Element;
            element.Metadata["openapi"] = string.Join(", ", docs.Select(d => Path.GetRelativePath(group.Key.Project.ProjectDir, d.File).Replace('\\', '/')));
            element.Metadata["endpoints"] = docs.Sum(d => d.Endpoints.Count).ToString();
            var versions = docs.Where(d => !string.IsNullOrWhiteSpace(d.Version)).Select(d => d.Version!).Distinct().ToList();
            if (versions.Count > 0) element.Metadata["apiVersion"] = string.Join(", ", versions);
        }

        var byFileName = specs.Values.GroupBy(s => Path.GetFileName(s.Doc.File), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(x => x.Ctx).Distinct().ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var ctx in containers)
        foreach (var project in ctx.FactProjects)
        foreach (var reference in project.ApiReferences)
        {
            var target = ResolveSpecOwner(reference, ctx, specs, byFileName);
            if (target is null)
            {
                diag.Warnings.Add($"{ctx.Element.Title}: ссылка на OpenAPI '{reference}' не сопоставлена ни с одним сервисом.");
                continue;
            }
            if (target == ctx) continue;
            var evidence = new Evidence(project.FullPath, 0, $"клиент по спеке {Path.GetFileName(reference)}");

            if (project.IsFrontend)
            {
                if (!frontendApis.TryGetValue(ctx, out var list)) frontendApis[ctx] = list = [];
                list.Add((target, evidence));
                continue;
            }
            foreach (var source in CrossSources(ctx, project, null))
                relations.Add(source, target.Element, Category.Http, target.Element.Title, "HTTP (OpenAPI client)", evidence: evidence);
        }

        foreach (var gateway in containers.Where(c => c.IsGateway || c.Project.GatewayRoutes.Count > 0))
        {
            var files = gateway.Projects.SelectMany(p => p.GatewayFiles)
                .Select(f => f with { File = DisplayFile(f.File) }).Distinct().OrderBy(f => f.File, StringComparer.Ordinal).ToList();
            var code = gateway.Projects.Sum(p => p.GatewayRoutes.Count(r => r.Source == "YARP (code)"));
            diag.GatewayRuns.Add(new GatewayRun(gateway.Element.Fqn, files, code, []));
        }
        if (!config.Directives.Off(RuleDirectives.Yarp)) AddGatewayRoutes();
        if (!config.Directives.Off(RuleDirectives.GatewaySpec)) AddGatewayRoutesBySpec();
    }

    /// <summary>
    /// Шлюз → сервис по OpenAPI: операции спеки шлюза, совпавшие с операциями спек сервисов (тот же метод и путь;
    /// у шлюза перед путём может быть префикс до двух сегментов). Работает и без разобранного конфига прокси.
    /// Операция, подходящая нескольким сервисам, не учитывается. Найденные префиксы — маршруты шлюза (для фронтов).
    /// </summary>
    private void AddGatewayRoutesBySpec()
    {
        var services = allSpecs.Where(s => !s.Ctx.IsGateway && !s.Ctx.Project.IsFrontend).ToList();
        if (services.Count == 0) return;
        var index = new Dictionary<string, HashSet<ContainerContext>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (ctx, doc) in services)
        foreach (var endpoint in doc.Endpoints)
        {
            var key = SpecOperationKey(endpoint.Method, endpoint.Path);
            if (key is null) continue;
            if (!index.TryGetValue(key, out var owners)) index[key] = owners = [];
            owners.Add(ctx);
        }

        foreach (var gateway in containers.Where(c => c.IsGateway))
        {
            var docs = allSpecs.Where(s => s.Ctx == gateway).ToList();
            if (docs.Count == 0) continue;
            var hits = new Dictionary<ContainerContext, List<string>>();
            var prefixes = new Dictionary<string, HashSet<ContainerContext>>(StringComparer.OrdinalIgnoreCase);
            var ambiguous = 0;
            foreach (var (_, doc) in docs)
            foreach (var endpoint in doc.Endpoints)
            {
                var segments = SpecSegments(endpoint.Path);
                for (var skip = 0; skip <= 2 && segments.Count - skip >= 2; skip++)
                {
                    var key = endpoint.Method.ToUpperInvariant() + " /" + string.Join('/', segments.Skip(skip));
                    if (!index.TryGetValue(key, out var owners)) continue;
                    var targets = owners.Where(o => o != gateway).ToList();
                    if (targets.Count != 1)
                    {
                        ambiguous++;
                        break;
                    }
                    if (!hits.TryGetValue(targets[0], out var list)) hits[targets[0]] = list = [];
                    list.Add($"{endpoint.Method.ToUpperInvariant()} {endpoint.Path}");
                    var prefix = SpecPrefix(endpoint.Path);
                    if (prefix is not null)
                    {
                        if (!prefixes.TryGetValue(prefix, out var set)) prefixes[prefix] = set = [];
                        set.Add(targets[0]);
                    }
                    break;
                }
            }

            foreach (var (service, operations) in hits)
            {
                var total = allSpecs.Where(s => s.Ctx == service).Sum(s => s.Doc.Endpoints.Count);
                if (operations.Count < 2 && total > 2) continue; // одно случайное совпадение у большого сервиса — не связь
                var file = docs[0].Doc.File;
                relations.Add(gateway.Element, service.Element, Category.Proxy, $"OpenAPI: {operations.Count} операций", "HTTP",
                    detail: string.Join(", ", operations.Take(3)),
                    evidence: new Evidence(file, 0, $"операции спеки шлюза совпали со спекой {service.Element.Title}: {operations.Count} из {total}"));
            }

            // префиксы с одним сервисом — маршруты шлюза (если их не дал конфиг прокси)
            var known = new HashSet<string>(model.GatewayRoutes.Where(r => r.Gateway == gateway.Element.Fqn).Select(r => r.Prefix), StringComparer.OrdinalIgnoreCase);
            foreach (var (prefix, owners) in prefixes.Where(x => x.Value.Count == 1).OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                var service = owners.First();
                if (!hits.TryGetValue(service, out var ops) || (ops.Count < 2 && allSpecs.Where(s => s.Ctx == service).Sum(s => s.Doc.Endpoints.Count) > 2)) continue;
                if (known.Add(prefix))
                {
                    model.GatewayRoutes.Add(new GatewayRouteTarget(gateway.Element.Fqn, prefix, service.Element.Fqn, docs[0].Doc.File, Inferred: false));
                    GatewayOf(gateway).Routes.Add(new GatewayRouteRun("OpenAPI", prefix, service.Element.Fqn, "spec", null));
                }
            }
            if (ambiguous > 0)
                diag.Warnings.Add($"Шлюз {gateway.Element.Title}: {ambiguous} операций спеки подходят нескольким сервисам — по ним связь не построена.");
        }
    }

    /// <summary>Сегменты пути спеки: параметры → {}, без пустых.</summary>
    private static List<string> SpecSegments(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Contains('{') ? "{}" : s.ToLowerInvariant()).ToList();

    /// <summary>«GET /api/x/{}» — ключ операции; путь короче двух сегментов (/health) не сопоставляем.</summary>
    private static string? SpecOperationKey(string method, string path)
    {
        var segments = SpecSegments(path);
        return segments.Count < 2 ? null : method.ToUpperInvariant() + " /" + string.Join('/', segments);
    }

    /// <summary>Префикс маршрута по пути спеки: до двух первых литеральных сегментов (/api/policy); короче — null.</summary>
    private static string? SpecPrefix(string path)
    {
        var literal = path.Split('/', StringSplitOptions.RemoveEmptyEntries).TakeWhile(s => !s.Contains('{')).Take(2).ToList();
        return literal.Count < 2 ? null : "/" + string.Join('/', literal);
    }

    private List<(ContainerContext Ctx, OpenApiDoc Doc)> allSpecs = [];

    private ContainerContext? ResolveSpecOwner(string reference, ContainerContext ctx,
        Dictionary<string, (ContainerContext Ctx, OpenApiDoc Doc)> specs, Dictionary<string, List<ContainerContext>> byFileName)
    {
        if (reference.StartsWith("project:", StringComparison.Ordinal))
        {
            var csproj = reference[8..];
            return containers.FirstOrDefault(c => c.Project.FullPath.Equals(csproj, StringComparison.OrdinalIgnoreCase))
                   ?? (placements.TryGetValue(csproj, out var pl) ? pl.Container : null);
        }
        if (specs.TryGetValue(reference, out var exact)) return exact.Ctx;

        // Копия спеки рядом с клиентом (фронт: src/clients/web/openapi.json) — владелец по info.title или по папке.
        if (!reference.StartsWith("http", StringComparison.OrdinalIgnoreCase) && File.Exists(reference)
            && OpenApiScanner.Parse(reference) is { } local)
        {
            var owner = SpecOwnerByTitle(local.Title, ctx)
                        ?? ContainerByKeyCtx(ctx, Path.GetFileName(Path.GetDirectoryName(reference)) ?? "");
            if (owner is not null)
            {
                // Пути копии помогают сопоставить каталог endpoints фронта.
                allSpecs.Add((owner, local));
                return owner;
            }
            diag.Warnings.Add($"{ctx.Element.Title}: спека '{Path.GetFileName(reference)}' (title «{local.Title}») — владелец не найден; " +
                              $"подскажите адресом сервиса в реестре элементов: \"{local.Title}\".");
            return null;
        }

        if (byFileName.TryGetValue(Path.GetFileName(reference), out var sameName) && sameName.Count == 1) return sameName[0];

        var element = ResolveTarget(ctx, Naming.HostLabel(reference) ?? reference, reference, out _, out _);
        return containers.FirstOrDefault(c => c.Element == element);
    }

    /// <summary>Маршрут шлюза → (сервис, как найден, догадка ли).</summary>
    private readonly Dictionary<(ContainerContext Gateway, GatewayRoute Route), (C4Element Target, bool Inferred)> resolvedRoutes = new();

    private GatewayRun GatewayOf(ContainerContext ctx) => diag.GatewayRuns.First(g => g.Gateway == ctx.Element.Fqn);

    private string Place(SourceFact fact) => DisplayFile(fact.File)
        + (fact.Line > 0 ? $":{fact.Line}" : fact.Detail is null ? "" : $" · {fact.Detail}");

    private string DisplayFile(string file) =>
        (Path.IsPathRooted(file) && Path.IsPathRooted(config.BaseDirectory)
            ? Path.GetRelativePath(config.BaseDirectory, file) : file).Replace('\\', '/');

    // Не переносим логин, пароль, параметры и фрагмент URL в журнал.
    private static string DisplayAddress(string address)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
            return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);
        var plain = address.Split('?', '#')[0];
        return plain.Contains('@') ? "***" : plain;
    }

    private void AddGatewayRoutes()
    {
        foreach (var gateway in containers.Where(c => c.IsGateway || c.Project.GatewayRoutes.Count > 0))
        {
            var routes = gateway.Projects.SelectMany(p => p.GatewayRoutes.Select(r => (Project: p, Route: r))).ToList();
            routes = PreferEnvironment(routes, r => r.Route.File, r => r.Route.RouteId);
            if (routes.Count == 0)
            {
                if (gateway.IsGateway) diag.Warnings.Add($"Шлюз {gateway.Element.Title}: маршруты не найдены (configFiles в настройках .NET и new RouteConfig в коде).");
                continue;
            }

            foreach (var (project, route) in routes)
            {
                var addresses = route.ClusterId is not null && project.GatewayClusters.TryGetValue(route.ClusterId, out var set)
                    ? set.ToList()
                    : new List<string>();
                var (target, method, inferred, how) = ResolveRoute(gateway, route, addresses);

                if (target is null && addresses.Select(a => Naming.HostLabel(a)).OfType<string>().FirstOrDefault() is { } externalHost)
                {
                    target = MatchResources(url: addresses[0], route: route.ClusterId).Select(m => ResourceElement(m.Resource)).FirstOrDefault()
                             ?? AutoExternal(route.ClusterId ?? externalHost, externalHost);
                    method = "внешний адрес";
                    how = "external";
                    inferred = target.Tags.Contains("auto");
                }

                var detail = new GatewayRouteRow(gateway.Element.Title, route.RouteId, route.UpstreamPath ?? route.Path, route.ClusterId,
                    $"{route.Source}: {Path.GetFileName(route.File)}", target?.Fqn, method);
                diag.GatewayRoutes.Add(detail);
                GatewayOf(gateway).Routes.Add(new GatewayRouteRun(route.RouteId, PathPrefix(route.UpstreamPath ?? route.Path),
                    target?.Fqn, how, addresses.Count == 0 ? null : string.Join(", ", addresses.Select(DisplayAddress).Order(StringComparer.Ordinal)))
                    { Detail = detail });
                if (target is null) continue;
                resolvedRoutes[(gateway, route)] = (target, inferred);
                if (inferred)
                    diag.InferredMatches.Add(new InferredMatch(gateway.Element.Title, route.ClusterId ?? route.RouteId,
                        addresses.Select(a => Naming.HostLabel(a)).OfType<string>().FirstOrDefault(), target.Fqn, target.Tags.Contains("auto")));

                var prefix = PathPrefix(route.UpstreamPath ?? route.Path);
                if (prefix.Length > 1) model.GatewayRoutes.Add(new GatewayRouteTarget(gateway.Element.Fqn, prefix, target.Fqn, route.File, inferred));
                var label = prefix.Length > 1 ? prefix + "/**" : route.ClusterId ?? route.RouteId;
                relations.Add(gateway.Element, target, Category.Proxy, label, route.Source.Split(' ')[0],
                    detail: $"{route.RouteId}: {route.UpstreamPath ?? route.Path}",
                    evidence: new Evidence(route.File, 0, $"маршрут {route.RouteId} ({method})"),
                    inferred: inferred);
            }
        }
    }

    private (C4Element? Target, string Method, bool Inferred, string How) ResolveRoute(ContainerContext gateway, GatewayRoute route, List<string> addresses)
    {
        // 1) адрес назначения (хост, подсказки hosts, ресурсы)
        foreach (var address in addresses)
        {
            var byAddress = ResolveTarget(gateway, route.ClusterId ?? route.RouteId, address, out var inferred, out _);
            if (byAddress is not null && byAddress.Kind == "container") return (byAddress, $"хост {Naming.HostName(address)}", inferred,
                hostHints.Any(h => h.Ctx.Element == byAddress && SectionMatches(h.Hint, address, Naming.HostLabel(address), Naming.HostName(address), null))
                    ? "registry" : "host");
        }

        // подсказки — адреса сервисов из реестра элементов (find by: section, маска значения) по имени кластера/маршрута
        foreach (var (hint, hinted) in hostHints)
            if (hinted != gateway && hint.Value.Length > 0
                && ((route.ClusterId is not null && Glob.IsMatch(route.ClusterId, hint.Value)) || Glob.IsMatch(route.RouteId, hint.Value)))
                return (hinted.Element, $"адрес в реестре {hint.Value}", false, "registry");

        // 2) ServiceName / кластер, 3) id маршрута
        foreach (var (raw, method, how) in new[] { (route.ClusterId, "кластер", "cluster"), (route.RouteId, "id маршрута", "route-id") })
        {
            if (raw is null || raw.Contains('#')) continue;
            var cleaned = string.Join("-", raw.Split(new[] { '-', '_', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries)
                .Where(t => !t.Equals("cluster", StringComparison.OrdinalIgnoreCase) && !t.Equals("route", StringComparison.OrdinalIgnoreCase)));
            var byName = ContainerByKey(gateway, cleaned);
            if (byName is not null) return (byName, $"{method} {raw}", how == "route-id", how);
        }

        var prefix = PathPrefix(route.Path);
        if (prefix.Length > 1)
        {
            // 4) пути из openapi-спек
            var byPaths = SpecOwnersByPrefix(prefix, gateway);
            if (byPaths is not null) return (byPaths.Element, "пути openapi", false, "spec");

            // 5) имя сервиса в сегментах пути (/api/history/... → History)
            foreach (var segment in Enumerable.Reverse(prefix.Split('/', StringSplitOptions.RemoveEmptyEntries)))
                if (ContainerByKey(gateway, segment) is { } bySegment) return (bySegment, $"сегмент пути {segment}", true, "path-guess");
        }

        return (null, addresses.Count > 0 ? $"адреса не сопоставлены: {string.Join(", ", addresses.Select(DisplayAddress))}" : "нет адреса; кластер и путь не сопоставлены", false, "none");
    }

    /// <summary>Сервис по info.title спеки: «LeaseCore.Api | v1» → проект LeaseCore.Api; иначе по ключам имени и подсказкам hosts.</summary>
    private ContainerContext? SpecOwnerByTitle(string title, ContainerContext self)
    {
        var name = title.Split('|')[0].Trim();
        if (name.Length == 0) return null;
        var byProject = containers.FirstOrDefault(c => c != self && !c.Project.IsFrontend
            && (c.Project.Name.Equals(name, StringComparison.OrdinalIgnoreCase) || c.Element.Title.Equals(name, StringComparison.OrdinalIgnoreCase)));
        if (byProject is not null) return byProject;
        foreach (var (hint, hinted) in hostHints)
            if (hinted != self && hint.Value.Length > 0 && Glob.IsMatch(name, hint.Value)) return hinted;
        return ContainerByKeyCtx(self, Naming.StripSuffixes(Naming.StripPrefixes(name, prefixes), config.Naming.StripSuffixes));
    }

    private ContainerContext? ContainerByKeyCtx(ContainerContext self, string raw)
    {
        if (raw.Length == 0) return null;
        var element = ContainerByKey(self, raw);
        return containers.FirstOrDefault(c => c.Element == element && !c.Project.IsFrontend);
    }

    private C4Element? ContainerByKey(ContainerContext self, string raw)
    {
        foreach (var key in new[] { Naming.HostKey(raw, prefixTokens), Naming.Key(raw), Naming.TokenKey(raw, prefixTokens) }.Where(k => k.Length > 0).Distinct())
        {
            var found = Lookup(self, key).Where(c => c.Kind == "container").ToList();
            if (found.Count == 1) return found[0];
        }
        return null;
    }

    /// <summary>Сервис, в чьей спеке больше всего путей с этим префиксом (однозначно).</summary>
    private ContainerContext? SpecOwnersByPrefix(string prefix, ContainerContext? except)
    {
        var byPaths = allSpecs
            .Where(s => s.Ctx != except)
            .GroupBy(s => s.Ctx)
            .Select(g => (Ctx: g.Key, Hits: g.Sum(s => s.Doc.Endpoints.Count(e => e.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))))
            .Where(x => x.Hits > 0)
            .OrderByDescending(x => x.Hits)
            .ToList();
        return byPaths.Count == 1 || (byPaths.Count > 1 && byPaths[0].Hits > byPaths[1].Hits) ? byPaths[0].Ctx : null;
    }

    // ================================================================== фронтенды

    /// <summary>
    /// Фронт → шлюз/сервис по каталогу endpoints: путь сопоставляется с маршрутами шлюзов (UpstreamPath),
    /// затем с путями openapi-спек. Без каталога — по ссылкам на спеки или в шлюз своей системы (догадка).
    /// </summary>
    private void AddFrontends()
    {
        var gateways = containers.Where(c => c.IsGateway).ToList();
        foreach (var front in containers.Where(c => c.Project.IsFrontend))
        {
            var ownGateways = gateways.Where(g => g.System == front.System).ToList();
            var candidates = ownGateways.Count > 0 ? ownGateways : gateways;
            // override frontend-literals: вызовы фронта дают правила, «API к своему шлюзу» по умолчанию тоже не рисуем
            var literalsOff = config.Directives.Off(RuleDirectives.FrontendLiterals);
            var calls = literalsOff ? new List<SourceFact>() : Facts(front.Project).Where(f => f.Kind == FactKind.FrontendCall).ToList();
            var connected = literalsOff;

            foreach (var call in calls)
            {
                var evidence = new Evidence(call.File, call.Line, call.Value);
                if (call.Value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                {
                    ConnectHttp(front, front.Project, call.File, Naming.HostLabel(call.Value) ?? call.Value, call.Value, "HTTPS / JSON", evidence, allowAutoExternal: true);
                    connected = true;
                    continue;
                }

                var viaGateway = candidates
                    .SelectMany(g => resolvedRoutes.Where(r => r.Key.Gateway == g).Select(r => (Gateway: g, r.Key.Route, r.Value.Target)))
                    .Select(x => (x.Gateway, x.Route, x.Target, Prefix: PathPrefix(x.Route.UpstreamPath ?? x.Route.Path)))
                    .Where(x => x.Prefix.Length > 1 && call.Value.StartsWith(x.Prefix, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(x => x.Prefix.Length)
                    .FirstOrDefault();

                if (viaGateway.Gateway is not null)
                {
                    relations.Add(front.Element, viaGateway.Gateway.Element, Category.Http, viaGateway.Target.Title, "HTTPS / JSON",
                        detail: $"{call.Value} → {viaGateway.Target.Title}", evidence: evidence);
                    connected = true;
                    continue;
                }

                var owner = SpecOwnersByPrefix(PathPrefix(call.Value), front);
                if (owner is not null)
                {
                    var via = GatewayTo(candidates, owner.Element);
                    if (via is not null)
                        relations.Add(front.Element, via.Element, Category.Http, owner.Element.Title, "HTTPS / JSON", detail: $"{call.Value} → {owner.Element.Title}", evidence: evidence);
                    else
                        relations.Add(front.Element, owner.Element, Category.Http, owner.Element.Title, "HTTPS / JSON", evidence: evidence);
                    connected = true;
                    continue;
                }

                Diagnostics.AddTo(diag.UnmatchedFrontendCalls, front.Element.Title, call.Value);
            }

            if (frontendApis.TryGetValue(front, out var apis))
            {
                foreach (var (target, evidence) in apis)
                {
                    var via = GatewayTo(candidates, target.Element);
                    relations.Add(front.Element, via?.Element ?? target.Element, Category.Http, target.Element.Title, "HTTPS / JSON", evidence: evidence);
                }
                connected = true;
            }

            if (!connected)
            {
                if (candidates.Count == 0)
                {
                    diag.Warnings.Add(calls.Count == 0
                        ? $"Фронт {front.Element.Title}: каталог endpoints не найден и шлюза нет — укажите endpointFiles в настройках анализатора фронтов."
                        : $"Фронт {front.Element.Title}: пути из каталога endpoints ({calls.Count}) не сопоставлены, шлюза нет — нужна openapi-спека сервиса (openApi в настройках .NET) или копия спеки у фронта.");
                    continue;
                }
                foreach (var g in candidates.Where(g => g.System == front.System || ownGateways.Count == 0))
                    relations.Add(front.Element, g.Element, Category.Http, "API", "HTTPS / JSON",
                        evidence: new Evidence(front.Project.FullPath, 0, "шлюз своей системы"), inferred: true);
            }
        }
    }

    /// <summary>Шлюз из кандидатов, у которого есть маршрут к сервису; нет такого — вызов напрямую.</summary>
    private ContainerContext? GatewayTo(List<ContainerContext> gateways, C4Element target) =>
        gateways.FirstOrDefault(g => resolvedRoutes.Any(r => r.Key.Gateway == g && r.Value.Target == target));

    // ================================================================== правки и описания

    private void ApplyElementOverrides()
    {
        foreach (var ctx in containers)
        {
            var facts = ctx.FactProjects.SelectMany(p => Facts(p)).ToList();
            var interfaces = facts.Where(f => f.Kind == FactKind.Interface).Select(f => f.Value).ToHashSet(StringComparer.Ordinal);
            if (facts.Any(f => f.Kind == FactKind.Consumes)) interfaces.Add("Message consumer");
            if (interfaces.Count == 0) continue;
            var list = string.Join(", ", interfaces.Order(StringComparer.Ordinal));
            ctx.Element.Metadata["interfaces"] = list;
            if (string.IsNullOrWhiteSpace(ctx.Element.Description)) ctx.Element.Description = list;
        }

        // записи реестра по id/fqn/имени ресурса (проекты уже применены при создании).
        foreach (var element in overrides.Values.Distinct())
        {
            var keys = overrides.Where(kv => ReferenceEquals(kv.Value, element)).Select(kv => kv.Key).ToList();
            var target = keys.Select(k => aliases.Resolve(k, model)).FirstOrDefault(t => t is not null);
            if (target is null)
            {
                if (!included.Values.Any(p => keys.Any(k => p.Name.Equals(k, StringComparison.OrdinalIgnoreCase)
                                                            || p.IsFrontend && (p.RelativePath.Replace('\\', '/').Equals(k.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase)
                                                                                || FolderOf(p).Equals(k, StringComparison.OrdinalIgnoreCase)))))
                    diag.Warnings.Add($"elements: '{element.Key}' не найден.");
                continue;
            }
            if (!string.IsNullOrWhiteSpace(element.Title)) target.Title = element.Title;
            if (!string.IsNullOrWhiteSpace(element.Description)) target.Description = element.Description;
            foreach (var tag in element.Tags) target.Tags.Add(Ids.ToId(tag));
        }
    }

    private void FillSolutions() => SystemPlacement.FillSolutions(model);

    // ================================================================== хелперы

    /// <summary>
    /// Факты проекта с учётом основного окружения: если у одного и того же ключа конфига есть значение
    /// из файла основного окружения — берётся только оно.
    /// </summary>
    private IEnumerable<SourceFact> Facts(ProjectInfo project)
    {
        var env = config.Scan.Environment;
        if (string.IsNullOrWhiteSpace(env)) return project.Facts;
        return PreferEnvironment(project.Facts.ToList(), f => f.File,
            f => f.Kind is FactKind.HttpClient or FactKind.Url or FactKind.TokenClient ? $"{f.Kind}|{f.Value}|{f.Detail}" : null);
    }

    private List<T> PreferEnvironment<T>(List<T> items, Func<T, string> file, Func<T, string?> key)
    {
        var env = config.Scan.Environment;
        if (string.IsNullOrWhiteSpace(env)) return items;
        bool IsEnv(T item) => AppSettingsScanner.EnvironmentOf(file(item)).Contains(env, StringComparison.OrdinalIgnoreCase);

        var preferredKeys = items.Where(IsEnv).Select(key).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        return items.Where(i => key(i) is not { } k || IsEnv(i) || !preferredKeys.Contains(k)).ToList();
    }

    private IEnumerable<C4Element> SourceElements(ProjectInfo project, string? file, ContainerContext ctx)
    {
        if (!placements.TryGetValue(project.FullPath, out var placement)) return Array.Empty<C4Element>();
        if (placement.Common) return placement.Owners.Contains(ctx) ? new[] { ctx.Element } : Array.Empty<C4Element>();
        if (placement.Container != ctx) return Array.Empty<C4Element>();

        if (file is not null)
        {
            foreach (var (dir, feature) in placement.Features)
                if (file.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) return new[] { feature };
        }
        return placement.Element is null ? Array.Empty<C4Element>() : new[] { placement.Element };
    }

    /// <summary>Ключи для сопоставления по имени: id, заголовок, базовое имя, имя проекта (слова без учёта порядка).</summary>
    private void AddContainerTargets()
    {
        foreach (var ctx in containers)
        {
            AddAutoTarget(ctx.Element.Id, ctx.Element);
            AddAutoTarget(ctx.Element.Title, ctx.Element);
            AddAutoTarget(Naming.LastSegment(ctx.BaseName), ctx.Element);
            AddAutoTarget(Naming.StripPrefixes(ctx.BaseName, prefixes), ctx.Element);
            AddAutoTarget(ctx.Project.Name, ctx.Element);
        }
    }

    private void AddAutoTarget(string? raw, C4Element element)
    {
        if (string.IsNullOrWhiteSpace(raw)) return;
        foreach (var key in new[] { Naming.Key(raw), Naming.TokenKey(raw, prefixTokens) })
        {
            if (key.Length == 0) continue;
            if (!autoTargets.TryGetValue(key, out var list)) autoTargets[key] = list = [];
            if (!list.Contains(element)) list.Add(element);
        }
    }

    private static IEnumerable<string> KeysFor(Resource resource) =>
        new[] { resource.Id, resource.Title }.Concat(resource.Match.Routes.Where(r => !r.Contains('*') && !r.Contains('?')));

    private static string PathPrefix(string? template)
    {
        if (string.IsNullOrWhiteSpace(template)) return "";
        var brace = template.IndexOf('{');
        return (brace >= 0 ? template[..brace] : template).TrimEnd('/', '*');
    }

    private static IEnumerable<string> Split(string? value) =>
        (value ?? "").Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private void Decorate(C4Element element, ProjectInfo project, string? technology)
    {
        var overrides = ElementFor(project);
        element.Technology = technology;
        element.Description = overrides?.Description ?? project.C4("C4Description") ?? project.Description;
        element.Metadata["project"] = project.Name;
        element.Metadata["path"] = project.RelativePath;
        if (project.TargetFramework.Length > 0) element.Metadata["framework"] = project.TargetFramework;
        if (project.SolutionFolder.Length > 0) element.Metadata["folder"] = project.SolutionFolder;
        foreach (var tag in Split(project.C4("C4Tags")).Concat(overrides?.Tags ?? [])) element.Tags.Add(Ids.ToId(tag));
    }

    private static string ContainerTechnology(ProjectInfo project)
    {
        var tech = project.Kind switch
        {
            ProjectKind.WebApi => "ASP.NET Core",
            ProjectKind.Worker => ".NET Worker Service",
            ProjectKind.Console => ".NET Console",
            ProjectKind.Module => ".NET module",
            ProjectKind.Spa when project.Packages.Contains("npm:next") => "Next.js",
            ProjectKind.Spa when project.Packages.Contains("npm:react") => project.Packages.Contains("npm:typescript") ? "React + TypeScript" : "React",
            ProjectKind.Spa => "SPA",
            _ => ".NET",
        };
        return project.TargetFramework.Length > 0 && project.Kind != ProjectKind.Spa ? $"{tech} ({project.TargetFramework})" : tech;
    }
}
