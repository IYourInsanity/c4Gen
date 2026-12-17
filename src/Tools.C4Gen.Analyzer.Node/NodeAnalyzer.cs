using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Analyzer.Node;

/// <summary>
/// Анализатор Node.js: package.json → единицы (приложения, сервисы, библиотеки рабочей области), приложения и сервисы → контейнеры.
/// <list type="bullet">
/// <item>фронты (React, Vue, Angular, Svelte, Next.js, Nuxt, React Native…) — контейнеры с тегом frontend; их вызовы бэкенда —
/// требования http.route (каталог endpoints, fetch/axios/HttpClient в коде, клиенты по OpenAPI-спекам). Оркестратор найдёт
/// шлюз или сервис .NET по маршрутам шлюзов и спекам — так же, как для фронтов, которые раньше находил анализатор dotnet;</item>
/// <item>Node-сервисы (Express, Fastify, NestJS, Koa, Hono) — контейнеры, их маршруты — provides http.route;</item>
/// <item>ресурсы — по пакетам (pg, ioredis, kafkajs, keycloak-js…) и адресам в коде; каталог ресурсов — у оркестратора;</item>
/// <item>правила NODE001–NODE005: зашитые адреса, lock-файлы, секреты в публичных переменных, разные версии в рабочей области.</item>
/// </list>
/// Размещение по системам — systems[].frontends (папка фронта), systems[].solutions (солюшен с .esproj или рабочая область),
/// systems[].elements («node:*»). Берёт на себя фронты у анализатора dotnet (manifest.replaces: dotnet:frontend).
/// </summary>
public sealed partial class NodeAnalyzer : IAnalyzer
{
    public const string Id = "node";
    private const string Prefix = Id + ":";

    private static readonly string[] CodeExtensions = [".ts", ".tsx", ".js", ".jsx", ".mjs", ".cjs", ".mts", ".cts", ".vue", ".svelte", ".astro"];
    internal static readonly string[] LockFiles = ["package-lock.json", "npm-shrinkwrap.json", "yarn.lock", "pnpm-lock.yaml", "bun.lockb", "bun.lock"];
    /// <summary>Тесты, моки, сторибук, e2e — не вызовы приложения.</summary>
    private static readonly HashSet<string> TestDirs = new(StringComparer.OrdinalIgnoreCase)
        { "__tests__", "__mocks__", "__snapshots__", "__fixtures__", "cypress", "e2e", "playwright", "test", "tests", "mocks", ".storybook", "stories" };
    private const long MaxFileSize = 1_500_000;
    private const int MaxFiles = 20_000;

    private AnalyzerContext? context;

    public AnalyzerRef Info { get; } = new()
    {
        Id = Id,
        Version = typeof(NodeAnalyzer).Assembly.GetName().Version?.ToString(3) ?? "0.0.0",
    };

    public Task InitializeAsync(AnalyzerContext context, CancellationToken ct)
    {
        this.context = context;
        return Task.CompletedTask;
    }

    /// <summary>Отпечаток: версия анализатора, настройки, имена, размеры и даты package.json, lock-файлов, .env, спек и исходников.</summary>
    /// <summary>Ревизия логики анализа: меняется — кэш фрагментов недействителен (версия сборки может не меняться).</summary>
    internal const string Revision = "4"; // 4: исключённые пакеты в отчёте источников; 2: строки фронта, похожие на путь API (слабые требования); 3: каталог без ведущего «/»

    public Task<string?> FingerprintAsync(CancellationToken ct)
    {
        var ctx = context ?? throw new InvalidOperationException("fingerprint до initialize");
        return Task.FromResult<string?>(Fingerprint(ctx.Root, NodeSettings.From(ctx.Config), ctx.Config.ToJsonString(), Info.Version + "+" + Revision, ct));
    }

    public async Task<Fragment> AnalyzeAsync(AnalyzeOptions options, IProgress<AnalyzerProgress> progress, CancellationToken ct)
    {
        var ctx = context ?? throw new InvalidOperationException("analyze до initialize");
        var settings = NodeSettings.From(ctx.Config);
        var fragment = await Task.Run(() => Analyze(ctx.Root, settings, Info.Version, progress, ct), ct);
        fragment.Fingerprint = await FingerprintAsync(ct);
        return fragment;
    }

    // ================================================================== анализ

    public static Fragment Analyze(string root, string version = "test") => Analyze(root, new NodeSettings(), version, null, CancellationToken.None);

    internal static Fragment Analyze(string root, NodeSettings settings, string version, IProgress<AnalyzerProgress>? progress, CancellationToken ct)
    {
        root = Path.GetFullPath(root);
        var warnings = new List<string>();
        var fragment = new Fragment
        {
            Analyzer = new AnalyzerRef { Id = Id, Version = version },
            Root = root.Replace('\\', '/'),
        };

        progress?.Report(new AnalyzerProgress("discover", root));
        var excluded = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var packages = PackageScanner.Discover(root, SearchRoots(root, settings, warnings), settings.Exclude, warnings, ct,
            (path, name) => excluded[path] = name);
        if (excluded.Count > 0)
            fragment.Extensions[Id + ".excluded"] = System.Text.Json.JsonSerializer.SerializeToElement(excluded);
        if (!settings.Services)
            foreach (var service in packages.Where(p => p.Kind == PackageKinds.Service)) service.Kind = PackageKinds.Tool;

        var ids = UnitIds(packages);
        var byName = packages.GroupBy(p => p.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var package in packages) fragment.Units.Add(Unit(package, ids, byName));

        var apps = packages.Where(p => PackageKinds.IsApp(p.Kind)).ToList();
        var clients = settings.Clients;
        bool IsClient(string name) => clients.Any(pattern => PathGlob.IsMatch(name, pattern));
        for (var i = 0; i < apps.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new AnalyzerProgress("analyze", apps[i].Name, i + 1, apps.Count));
            AnalyzeApp(apps[i], ids[apps[i]], root, settings, IsClient, byName, fragment, ct);
        }

        foreach (var theme in packages.Where(p => p.Kind == PackageKinds.KeycloakTheme))
            fragment.Diagnostics.Add(new FragmentDiagnostic
            {
                Level = "info",
                Category = "node",
                Message = $"{theme.Folder}: тема Keycloak (keycloakify) — часть IdP, не приложение",
                File = theme.ManifestPath,
            });
        if (apps.Count == 0)
            fragment.Diagnostics.Add(new FragmentDiagnostic
            {
                Level = "info",
                Category = "node",
                Message = $"Приложений и сервисов не найдено (package.json: {packages.Count}) — только библиотеки и инструменты.",
            });

        LockRules(packages, apps, root, ids, fragment);
        VersionRule(apps, ids, fragment);
        foreach (var warning in warnings)
            fragment.Diagnostics.Add(new FragmentDiagnostic { Level = "warning", Category = "node", Message = warning });
        return fragment;
    }

    /// <summary>Корни поиска: настройка paths (маски от корня профиля или абсолютные пути), иначе весь профиль.</summary>
    private static List<string> SearchRoots(string root, NodeSettings settings, List<string> warnings)
    {
        if (settings.Paths.Count == 0) return [root];
        var result = new List<string>();
        foreach (var raw in settings.Paths)
        {
            var pattern = Environment.ExpandEnvironmentVariables(raw).Replace('\\', '/');
            var found = ExpandDirectories(root, pattern);
            if (found.Count == 0) warnings.Add($"paths: по маске «{raw}» папок не найдено");
            result.AddRange(found.Where(d => !result.Contains(d, StringComparer.OrdinalIgnoreCase)));
        }
        return result;
    }

    /// <summary>«frontend/*», «../web/apps/*», «C:/repo/web» → существующие папки.</summary>
    private static List<string> ExpandDirectories(string root, string pattern)
    {
        var segments = pattern.Split('/');
        var firstWild = Array.FindIndex(segments, s => s.Contains('*') || s.Contains('?'));
        var fixedPart = string.Join('/', firstWild < 0 ? segments : segments[..firstWild]);
        var baseDir = Path.GetFullPath(Path.IsPathRooted(fixedPart) || fixedPart.StartsWith('/') ? fixedPart
            : Path.Combine(root, fixedPart.Length == 0 ? "." : fixedPart));
        var result = new List<string>();
        if (firstWild < 0)
        {
            if (Directory.Exists(baseDir)) result.Add(baseDir);
            return result;
        }
        if (!Directory.Exists(baseDir)) return result;

        var rest = string.Join('/', segments[firstWild..]);
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((baseDir, 0));
        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            string[] subdirs;
            try
            {
                subdirs = Directory.GetDirectories(dir);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var sub in subdirs.Order(StringComparer.OrdinalIgnoreCase))
            {
                var name = Path.GetFileName(sub);
                if (PackageScanner.SkipDirs.Contains(name) || name.StartsWith('.')) continue;
                if (PathGlob.IsMatch(PackageScanner.Relative(baseDir, sub), rest)) result.Add(sub);
                if (depth < 6) stack.Push((sub, depth + 1));
            }
        }
        result.Sort(StringComparer.OrdinalIgnoreCase);
        return result;
    }

    /// <summary>id единиц: папка, затем имя пакета, затем путь — первый свободный; приложения выбирают раньше библиотек.</summary>
    private static Dictionary<NodePackage, string> UnitIds(List<NodePackage> packages)
    {
        var ids = new Dictionary<NodePackage, string>();
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in packages.OrderBy(p => PackageKinds.IsApp(p.Kind) ? 0 : 1).ThenBy(p => p.RelativeDir.Length).ThenBy(p => p.RelativeDir, StringComparer.Ordinal))
        {
            var candidates = new[] { Slug(p.Folder), Slug(p.Name), Slug(p.RelativeDir) };
            var id = candidates.FirstOrDefault(c => c.Length > 0 && !used.Contains(c));
            if (id is null)
            {
                var stem = Slug(p.RelativeDir).Length > 0 ? Slug(p.RelativeDir) : "package";
                var n = 2;
                while (used.Contains($"{stem}-{n}")) n++;
                id = $"{stem}-{n}";
            }
            used.Add(id);
            ids[p] = Prefix + id;
        }
        return ids;
    }

    /// <summary>«@acme/web» → acme-web, «apps/web» → apps-web.</summary>
    internal static string Slug(string value) => NotSlug().Replace(value, "-").Trim('-', '.');

    private static FragmentUnit Unit(NodePackage p, Dictionary<NodePackage, string> ids, Dictionary<string, NodePackage> byName)
    {
        var unit = new FragmentUnit
        {
            Id = ids[p],
            Name = p.Name,
            Kind = PackageKinds.IsFrontend(p.Kind) ? "frontend"
                : p.Kind == PackageKinds.Service ? "service"
                : p.Kind is PackageKinds.Library or PackageKinds.Workspace ? p.Kind
                : "tool",
            Path = p.ManifestPath,
            Version = p.Version,
            Group = p.Group,
            Groups = p.Groups(),
        };
        unit.Metadata["node.kind"] = p.Kind;
        unit.Metadata["path"] = p.RelativeDir;
        if (p.Technologies.Count > 0) unit.Metadata["node.technology"] = string.Join(", ", p.Technologies.Distinct(StringComparer.Ordinal));
        if (p.WorkspaceRoot is not null) unit.Metadata["node.workspace"] = p.WorkspaceRoot.RelativeDir;

        void Add(string name, string version, bool dev)
        {
            var workspace = byName.TryGetValue(name, out var other) && other != p;
            unit.DependsOn.Add(new UnitDependency
            {
                Unit = workspace ? ids[other!] : name,
                Kind = workspace ? DependencyKinds.Reference : dev ? DependencyKinds.Dev : DependencyKinds.Package,
                Version = version,
                Evidence = new EvidenceRef(p.ManifestPath, p.LineOf(name)),
            });
        }
        foreach (var (name, version) in p.Dependencies) Add(name, version, false);
        foreach (var (name, version) in p.DevDependencies) Add(name, version, true);
        return unit;
    }

    private static void AnalyzeApp(NodePackage app, string id, string root, NodeSettings settings, Func<string, bool> isClient,
        Dictionary<string, NodePackage> byName, Fragment fragment, CancellationToken ct)
    {
        var frontend = PackageKinds.IsFrontend(app.Kind);
        var element = new FragmentElement
        {
            Id = id,
            C4 = C4Levels.Container,
            Kind = app.Kind,
            Title = app.Folder,
            Description = string.IsNullOrWhiteSpace(app.Description) ? null : app.Description,
            Technology = app.Technologies.Count == 0 ? null : string.Join(", ", app.Technologies.Distinct(StringComparer.Ordinal)),
            Units = [id],
        };
        if (frontend) element.Tags.Add("frontend");
        element.Metadata["path"] = app.RelativeDir;
        element.Metadata["folder"] = app.Folder;
        if (!string.Equals(app.Name, app.Folder, StringComparison.Ordinal)) element.Metadata["package"] = app.Name;
        if (app.Version is { Length: > 0 } version) element.Metadata["version"] = version;
        fragment.Elements.Add(element);

        // ---- исходники приложения (без вложенных пакетов, тестов и сборки)
        var sources = new List<SourceText>();
        foreach (var file in CodeFiles(app.Dir, ct))
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (IOException)
            {
                continue;
            }
            sources.Add(new SourceText(PackageScanner.Relative(root, file), file, JsText.Load(file, text)));
        }

        // ---- вызовы: каталог endpoints, затем код
        var calls = new List<HttpCall>();
        foreach (var source in sources.Where(s => PathGlob.Any(PackageScanner.Relative(app.Dir, s.FullPath), settings.EndpointFiles)))
            calls.AddRange(CallScanner.Catalog(source.Js, source.File));
        var catalogFound = calls.Count > 0;
        // пути каталога без базового: и обращения к ним из кода (endpoints.policyList) — слабые
        var relativeTargets = calls.Where(c => c.Weak).Select(c => c.Target).ToHashSet(StringComparer.Ordinal);
        var catalog = calls
            .Where(c => c.Title != c.Target)
            .GroupBy(c => c.Title, StringComparer.Ordinal)
            .Where(g => g.Select(c => c.Target).Distinct(StringComparer.Ordinal).Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().Target, StringComparer.Ordinal);
        if (settings.ScanCode)
            foreach (var source in sources)
            {
                IReadOnlySet<string> routers = app.Kind == PackageKinds.Service ? RouteScanner.Routers(source.Js.Text) : new HashSet<string>();
                calls.AddRange(CallScanner.Calls(source.Js, source.File, isClient, routers, catalog));
            }

        var requires = new Dictionary<string, ContractRequire>(StringComparer.Ordinal);
        var absolute = new List<HttpCall>();
        foreach (var call in calls)
        {
            if (ApiPath.IsAbsolute(call.Target))
            {
                absolute.Add(call);
                continue;
            }
            Require(requires, id, call.Method, call.Target, call.Title, new EvidenceRef(call.File, call.Line, $"{call.Source}: {call.Title}"),
                weak: call.Weak || relativeTargets.Contains(call.Target));
        }

        // ---- клиенты по OpenAPI-спекам: каждый метод спеки — вызов
        foreach (var reference in SpecClients.References(app, root, settings.ApiClientConfigs))
        {
            if (reference.FullPath is null)
            {
                fragment.Diagnostics.Add(new FragmentDiagnostic
                {
                    Level = "info",
                    Category = "openapi",
                    Message = reference.Spec.Contains("://", StringComparison.Ordinal)
                        ? $"{app.Folder}: клиент {reference.Generator} по спеке {reference.Spec} — адрес не скачивается, связи найдутся по вызовам в коде"
                        : $"{app.Folder}: спека {reference.Spec} из {reference.File} не найдена",
                    File = reference.File,
                    Line = reference.Line,
                });
                continue;
            }
            var spec = SpecClients.Load(reference.FullPath);
            var specFile = PackageScanner.Relative(root, reference.FullPath);
            if (spec is null || spec.Endpoints.Count == 0)
            {
                fragment.Diagnostics.Add(new FragmentDiagnostic
                {
                    Level = "warning",
                    Category = "openapi",
                    Message = $"{app.Folder}: в спеке {specFile} не найдено ни одного метода (paths)",
                    File = specFile,
                });
                continue;
            }
            var title = SpecTitle(spec.Title) ?? Path.GetFileNameWithoutExtension(reference.FullPath);
            foreach (var endpoint in spec.Endpoints)
                Require(requires, id, endpoint.Method, endpoint.Path, title,
                    new EvidenceRef(reference.File, reference.Line, $"{reference.Generator}: {specFile} — {endpoint.Method} {endpoint.Path}"), specFile);
        }
        DropWildcardDuplicates(requires);

        // ---- строки фронта, похожие на путь API: слабые требования — сопоставятся только с OpenAPI и маршрутами сервисов
        if (frontend && settings.ScanCode)
        {
            var known = requires.Keys.Select(k => string.Join('/', ContractKeys.ParseHttp(k).Segments)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            // файлы каталога читаются как каталог; если каталог ничего не дал — его строки идут слабыми, как весь код
            foreach (var source in sources.Where(s => !catalogFound || !PathGlob.Any(PackageScanner.Relative(app.Dir, s.FullPath), settings.EndpointFiles)))
            foreach (var literal in CallScanner.Literals(source.Js, source.File))
            {
                var key = ContractKeys.HttpRoute("*", literal.Target);
                if (known.Contains(string.Join('/', ContractKeys.ParseHttp(key).Segments))) continue;
                Require(requires, id, "*", literal.Target, literal.Title,
                    new EvidenceRef(literal.File, literal.Line, $"строка пути: {literal.Target}"), weak: true);
            }
        }
        fragment.Requires.AddRange(requires.Values);
        var strong = requires.Values.Count(r => r.Contract.Attribute(ContractAttributes.Weak) != "true");
        if (strong > 0) element.Metadata["apiCalls"] = strong.ToString();

        // ---- маршруты сервиса
        if (app.Kind == PackageKinds.Service)
        {
            var provided = new Dictionary<string, ContractProvide>(StringComparer.Ordinal);
            foreach (var route in RouteScanner.Scan(sources))
            {
                var key = ContractKeys.HttpRoute(route.Method, route.Path);
                if (!provided.TryGetValue(key, out var provide))
                    provided[key] = provide = new ContractProvide { Element = id, Contract = new Contract(WellKnownContracts.HttpRoute, key) };
                var evidence = new EvidenceRef(route.File, route.Line, route.What);
                if (provide.Evidence.Count < 5 && !provide.Evidence.Contains(evidence)) provide.Evidence.Add(evidence);
            }
            fragment.Provides.AddRange(provided.Values);
            if (provided.Count > 0) element.Metadata["endpoints"] = provided.Count.ToString();
        }

        // ---- ресурсы: пакеты (свои и библиотек рабочей области) и адреса
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (owner, name) in RuntimeDependencies(app, byName))
            if (seen.Add(name))
                fragment.Resources.Add(new ResourceUse
                {
                    Element = id,
                    Signal = new ResourceSignal(ResourceSignal.Package, "npm:" + name),
                    Evidence = [new EvidenceRef(owner.ManifestPath, owner.LineOf(name), name)],
                });
        var hosts = absolute.GroupBy(c => ApiPath.Host(c.Target) ?? "", StringComparer.OrdinalIgnoreCase).Where(g => g.Key.Length > 0).ToList();
        foreach (var host in hosts.Where(h => !IsLocal(h.Key)))
            fragment.Resources.Add(new ResourceUse
            {
                Element = id,
                Signal = new ResourceSignal(ResourceSignal.Url, host.First().Target),
                Relation = "http",
                Evidence = host.Take(5).Select(c => new EvidenceRef(c.File, c.Line, $"{c.Source}: {c.Target}")).ToList(),
            });

        // ---- правила приложения
        if (frontend)
        {
            foreach (var host in hosts)
            {
                var first = host.First();
                fragment.Findings.Add(Finding("NODE001", "Warning", app, id,
                    $"{app.Folder} обращается к {first.Target} по адресу, записанному в коде: в другом окружении (стенд, прод) он не поменяется.",
                    first.File, first.Line, $"{app.Name}|{host.Key}", host.Skip(1).Take(5).Select(c => $"{c.File}:{c.Line}").ToList()));
            }
            EnvSecrets(app, id, root, fragment);
        }
    }

    private static bool IsLocal(string host) => host is "localhost" or "127.0.0.1" or "0.0.0.0" or "[::1]";

    /// <summary>«Acme.History.Api | v1» → Acme.History.Api.</summary>
    private static string? SpecTitle(string? title) =>
        string.IsNullOrWhiteSpace(title) ? null : title.Split('|')[0].Trim() is { Length: > 0 } name ? name : null;

    private static void Require(Dictionary<string, ContractRequire> requires, string element, string method, string path, string title,
        EvidenceRef evidence, string? spec = null, bool weak = false)
    {
        var key = ContractKeys.HttpRoute(method, path);
        if (!requires.TryGetValue(key, out var require))
        {
            var contract = new Contract(WellKnownContracts.HttpRoute, key);
            if (spec is not null) contract.Attributes["spec"] = spec;
            if (weak) contract.Attributes[ContractAttributes.Weak] = "true";
            requires[key] = require = new ContractRequire { Element = element, Contract = contract, Relation = "http", Title = title };
        }
        // тот же путь найден явно — требование сильное
        else if (!weak && require.Contract.Attribute(ContractAttributes.Weak) == "true")
        {
            require.Contract.Attributes.Remove(ContractAttributes.Weak);
            if (require.Title is null || require.Title.StartsWith('/')) require.Title = title;
        }
        // имя из каталога (createPayment) понятнее голого пути
        else if ((require.Title is null || require.Title.StartsWith('/')) && !title.StartsWith('/')) require.Title = title;
        if (require.Evidence.Count < 10 && !require.Evidence.Contains(evidence)) require.Evidence.Add(evidence);
    }

    /// <summary>«* /api/x» из каталога endpoints, если в коде нашёлся тот же путь с методом: остаётся вызов с методом, имя — из каталога.</summary>
    private static void DropWildcardDuplicates(Dictionary<string, ContractRequire> requires)
    {
        static string PathKey(string key) => string.Join('/', ContractKeys.ParseHttp(key).Segments);
        var specific = requires.Keys
            .Where(k => ContractKeys.ParseHttp(k).Method != "*")
            .GroupBy(k => PathKey(k), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var key in requires.Keys.ToList())
        {
            if (ContractKeys.ParseHttp(key).Method != "*" || !specific.TryGetValue(PathKey(key), out var target)) continue;
            var wildcard = requires[key];
            requires.Remove(key);
            var kept = requires[target];
            foreach (var evidence in wildcard.Evidence.Where(e => !kept.Evidence.Contains(e))) kept.Evidence.Add(evidence);
            if (kept.Title is null || kept.Title.StartsWith('/')) kept.Title = wildcard.Title;
        }
    }

    /// <summary>Зависимости приложения для ресурсов: свои dependencies и dependencies библиотек рабочей области, которые оно подключает.</summary>
    private static IEnumerable<(NodePackage Owner, string Name)> RuntimeDependencies(NodePackage app, Dictionary<string, NodePackage> byName)
    {
        var visited = new HashSet<NodePackage> { app };
        var queue = new Queue<NodePackage>();
        queue.Enqueue(app);
        while (queue.Count > 0)
        {
            var package = queue.Dequeue();
            foreach (var name in package.Dependencies.Keys.Order(StringComparer.Ordinal))
            {
                if (byName.TryGetValue(name, out var local) && local != package)
                {
                    if (visited.Add(local)) queue.Enqueue(local);
                    continue;
                }
                yield return (package, name);
            }
        }
    }

    // ================================================================== файлы

    private static List<string> CodeFiles(string dir, CancellationToken ct)
    {
        var result = new List<string>();
        var stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0 && result.Count < MaxFiles)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();
            string[] files;
            string[] subdirs;
            try
            {
                files = Directory.GetFiles(current);
                subdirs = Directory.GetDirectories(current);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            result.AddRange(files.Where(f => IsCode(f)));
            foreach (var sub in subdirs)
            {
                var name = Path.GetFileName(sub);
                if (PackageScanner.SkipDirs.Contains(name) || TestDirs.Contains(name) || name.StartsWith('.')) continue;
                if (File.Exists(Path.Combine(sub, "package.json"))) continue; // вложенный пакет — свой анализ
                stack.Push(sub);
            }
        }
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    private static bool IsCode(string file)
    {
        var name = Path.GetFileName(file);
        if (!CodeExtensions.Contains(Path.GetExtension(name).ToLowerInvariant())) return false;
        if (name.EndsWith(".d.ts", StringComparison.OrdinalIgnoreCase) || name.Contains(".min.", StringComparison.OrdinalIgnoreCase)) return false;
        if (TestFile().IsMatch(name)) return false;
        try
        {
            return new FileInfo(file).Length <= MaxFileSize;
        }
        catch (IOException)
        {
            return false;
        }
    }

    internal static string Fingerprint(string root, NodeSettings settings, string config, string version, CancellationToken ct)
    {
        root = Path.GetFullPath(root);
        var sb = new StringBuilder().Append(version).Append('|').Append(config).Append('\n');
        foreach (var dir in SearchRoots(root, settings, []))
        {
            var stack = new Stack<string>();
            stack.Push(dir);
            var files = new List<string>();
            while (stack.Count > 0)
            {
                ct.ThrowIfCancellationRequested();
                var current = stack.Pop();
                try
                {
                    files.AddRange(Directory.GetFiles(current).Where(f => Relevant(f)));
                    foreach (var sub in Directory.GetDirectories(current))
                    {
                        var name = Path.GetFileName(sub);
                        if (!PackageScanner.SkipDirs.Contains(name) && !name.StartsWith('.')) stack.Push(sub);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
            }
            foreach (var file in files.Order(StringComparer.Ordinal))
            {
                var info = new FileInfo(file);
                sb.Append(file).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append('\n');
            }
        }
        return "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant();
    }

    private static bool Relevant(string file)
    {
        var name = Path.GetFileName(file);
        var extension = Path.GetExtension(name).ToLowerInvariant();
        return CodeExtensions.Contains(extension) || extension is ".json" or ".yaml" or ".yml" or ".sln" or ".slnx" or ".esproj" or ".nswag"
               || name.StartsWith(".env", StringComparison.OrdinalIgnoreCase) || LockFiles.Contains(name) || name == "index.html";
    }

    // ================================================================== правила

    private static FragmentFinding Finding(string rule, string severity, NodePackage package, string? element, string message, string? file, int line,
        string key, List<string>? evidence = null) => new()
    {
        RuleId = rule,
        Severity = severity,
        Subject = package.Folder,
        Element = element,
        Message = message,
        File = file,
        Line = line,
        Key = key,
        Evidence = evidence ?? [],
    };

    /// <summary>NODE004: секрет в переменной, которая попадает в бандл фронта (VITE_, REACT_APP_, NEXT_PUBLIC_…).</summary>
    private static void EnvSecrets(NodePackage app, string id, string root, Fragment fragment)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.GetFiles(app.Dir, ".env*").Order(StringComparer.Ordinal).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            if (name.Contains("example", StringComparison.OrdinalIgnoreCase) || name.Contains("sample", StringComparison.OrdinalIgnoreCase)
                || name.Contains("template", StringComparison.OrdinalIgnoreCase)) continue;
            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (IOException)
            {
                continue;
            }
            for (var i = 0; i < lines.Length; i++)
            {
                var m = PublicSecret().Match(lines[i]);
                if (!m.Success) continue;
                var value = m.Groups["value"].Value.Trim().Trim('"', '\'');
                if (value.Length == 0) continue;
                var variable = m.Groups["name"].Value;
                fragment.Findings.Add(Finding("NODE004", "Warning", app, id,
                    $"{app.Folder}: {variable} в {name} попадёт в код страницы — его увидит любой пользователь браузера.",
                    PackageScanner.Relative(root, file), i + 1, $"{app.Name}|{variable}"));
            }
        }
    }

    /// <summary>NODE002 — приложение без lock-файла; NODE003 — lock-файлы разных менеджеров в одной папке.</summary>
    private static void LockRules(List<NodePackage> packages, List<NodePackage> apps, string root, Dictionary<NodePackage, string> ids, Fragment fragment)
    {
        foreach (var p in packages)
        {
            var locks = LockFiles.Where(l => File.Exists(Path.Combine(p.Dir, l))).ToList();
            var managers = locks.Select(l => ManagerOf(l)).Distinct(StringComparer.Ordinal).ToList();
            if (managers.Count < 2) continue;
            fragment.Findings.Add(Finding("NODE003", "Warning", p, PackageKinds.IsApp(p.Kind) ? ids[p] : null,
                $"{(p.RelativeDir == "." ? "В корне" : "В " + p.RelativeDir)} lock-файлы разных менеджеров ({string.Join(", ", locks)}): " +
                "версии зависимостей зависят от того, чем запустили установку.",
                p.RelativeDir == "." ? locks[0] : $"{p.RelativeDir}/{locks[0]}", 0, $"locks|{p.RelativeDir}"));
        }
        foreach (var app in apps.Where(a => !HasLock(a.Dir, root)))
            fragment.Findings.Add(Finding("NODE002", "Info", app, ids[app],
                $"{app.Folder}: нет lock-файла (package-lock.json, yarn.lock, pnpm-lock.yaml) — сборки ставят разные версии зависимостей.",
                app.ManifestPath, 0, $"lock|{app.Name}"));
    }

    private static string ManagerOf(string lockFile) => lockFile switch
    {
        "yarn.lock" => "yarn",
        "pnpm-lock.yaml" => "pnpm",
        "bun.lockb" or "bun.lock" => "bun",
        _ => "npm",
    };

    /// <summary>Lock-файл в папке приложения или выше (корень рабочей области), но не выше корня профиля.</summary>
    private static bool HasLock(string dir, string root)
    {
        var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        for (string? current = Path.GetFullPath(dir); current is not null; current = Path.GetDirectoryName(current))
        {
            if (LockFiles.Any(l => File.Exists(Path.Combine(current, l)))) return true;
            if (string.Equals(Path.TrimEndingDirectorySeparator(current), rootFull, StringComparison.OrdinalIgnoreCase)) break;
            if (!current.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase)) break;
        }
        return false;
    }

    /// <summary>NODE005: в одной рабочей области приложения тянут разные мажорные версии одного пакета.</summary>
    private static void VersionRule(List<NodePackage> apps, Dictionary<NodePackage, string> ids, Fragment fragment)
    {
        foreach (var workspace in apps.Where(a => a.WorkspaceRoot is not null).GroupBy(a => a.WorkspaceRoot!))
        {
            var usages = workspace
                .SelectMany(a => a.Dependencies.Select(d => (App: a, Package: d.Key, Raw: d.Value, Major: Major(d.Value))))
                .Where(x => x.Major is not null)
                .ToList();
            foreach (var package in usages.GroupBy(x => x.Package, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                if (package.Select(x => x.Major).Distinct().Count() < 2) continue;
                var first = package.First();
                var finding = Finding("NODE005", "Info", first.App, ids[first.App],
                    $"{package.Key}: разные мажорные версии в рабочей области {workspace.Key.Name} — " +
                    string.Join(", ", package.Select(x => $"{x.App.Folder} {x.Raw}")) + ".",
                    first.App.ManifestPath, first.App.LineOf(package.Key), $"{workspace.Key.Name}|{package.Key}");
                finding.Subject = package.Key;
                fragment.Findings.Add(finding);
            }
        }
    }

    /// <summary>«^19.0.0» → 19, «~18.2» → 18; диапазоны с «||», workspace:, file:, git, latest — null.</summary>
    internal static int? Major(string version)
    {
        if (version.Contains("||", StringComparison.Ordinal) || version.Contains(':') || version.Contains('/')) return null;
        var m = MajorVersion().Match(version);
        return m.Success && int.TryParse(m.Groups["major"].Value, out var major) ? major : null;
    }

    [GeneratedRegex(@"[^A-Za-z0-9._-]+")]
    private static partial Regex NotSlug();

    [GeneratedRegex(@"\.(test|spec|stories|story|cy|e2e)\.[cm]?[jt]sx?$", RegexOptions.IgnoreCase)]
    private static partial Regex TestFile();

    [GeneratedRegex(@"^\s*(?:export\s+)?(?<name>(?:VITE_|REACT_APP_|NEXT_PUBLIC_|NUXT_PUBLIC_|PUBLIC_|EXPO_PUBLIC_|NG_APP_|VUE_APP_)\w*?(?:SECRET|PASSWORD|PASSWD|PRIVATE_KEY|CLIENT_SECRET|TOKEN|API_KEY|ACCESS_KEY)\w*)\s*=\s*(?<value>.*)$")]
    private static partial Regex PublicSecret();

    [GeneratedRegex(@"^\s*(?:\^|~|>=|>|=|v)?\s*(?<major>\d+)")]
    private static partial Regex MajorVersion();
}
