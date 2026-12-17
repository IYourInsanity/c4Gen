using Tools.C4Gen.Model;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Rules;

/// <summary>Элемент модели для правил. <see cref="Ref"/> — как на него ссылаться во фрагменте rules.</summary>
public sealed class RuleElement
{
    /// <summary>dotnet:&lt;fqn&gt; для элементов .NET, id фрагмента для элементов других анализаторов.</summary>
    public required string Ref { get; init; }
    public required string Id { get; init; }
    public required string Fqn { get; init; }
    public required string Title { get; init; }
    /// <summary>system | container | component | actor | external_system…</summary>
    public required string Kind { get; init; }
    public required string Analyzer { get; init; }
    public List<string> Tags { get; init; } = [];
    public Dictionary<string, string> Meta { get; init; } = [];
    public string? System { get; init; }
    /// <summary>Единицы, из которых собран элемент (id единиц).</summary>
    public List<string> Units { get; init; } = [];
    public List<string> Hosts { get; init; } = [];
}

/// <summary>Единица анализатора: проект .NET, npm-пакет, мод.</summary>
public sealed class RuleUnit
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public required string Kind { get; init; }
    public required string Analyzer { get; init; }
    /// <summary>Ref контейнера-владельца (для общей библиотеки — её «дом»), иначе null.</summary>
    public string? Owner { get; set; }
    public List<string> Refs { get; init; } = [];
    public List<string> Packages { get; init; } = [];
}

public sealed class RuleFact
{
    public required string Kind { get; init; }
    public required string Value { get; init; }
    public Dictionary<string, string> Attrs { get; init; } = [];
    public string? File { get; init; }
    public int Line { get; init; }
    public required string Unit { get; init; }
    public required string Analyzer { get; init; }
    public string? Owner { get; init; }
}

public sealed record RuleRelation(string From, string To, string? Kind, string? Title, bool Inferred);

/// <summary>
/// Снимок данных для правил: модель .NET (после ModelBuilder), единицы и факты всех фрагментов, элементы других анализаторов
/// (как их предложил фрагмент — до слияния). Один на прогон: все правила видят одно и то же, порядок файлов не важен.
/// </summary>
public sealed class RuleSnapshot
{
    public string RootDir { get; init; } = "";
    public List<RuleElement> Elements { get; } = [];
    public List<RuleUnit> Units { get; } = [];
    public List<RuleFact> Facts { get; } = [];
    public List<RuleRelation> Relations { get; } = [];

    /// <summary>Ключи имён контейнеров → ref (как ModelBuilder.autoTargets) — для host().</summary>
    public Dictionary<string, List<string>> HostKeys { get; } = new(StringComparer.Ordinal);
    /// <summary>Подсказки elements.hosts: маска → ref.</summary>
    public List<(string Pattern, string Ref)> HostHints { get; } = [];
    public HashSet<string> PrefixTokens { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Ref контейнера → id единиц, из которых он состоит (по ним считается <see cref="Users"/>).</summary>
    private readonly Dictionary<string, HashSet<string>> members = new(StringComparer.Ordinal);
    private Dictionary<string, List<string>>? dependents;
    private readonly Dictionary<string, List<string>> usersCache = new(StringComparer.Ordinal);

    /// <summary>
    /// Контейнеры, которые подключают единицу (сами или транзитивно через другие проекты), включая её «дом».
    /// Факт из SDK → каждый сервис, который этот SDK использует.
    /// </summary>
    public IReadOnlyList<string> Users(string unitId)
    {
        if (usersCache.TryGetValue(unitId, out var cached)) return cached;
        dependents ??= BuildDependents();
        var reached = new HashSet<string>(StringComparer.Ordinal) { unitId };
        var queue = new Queue<string>([unitId]);
        while (queue.Count > 0)
        foreach (var next in dependents.GetValueOrDefault(queue.Dequeue()) ?? [])
            if (reached.Add(next)) queue.Enqueue(next);

        var users = members
            .Where(m => m.Value.Overlaps(reached))
            .Select(m => m.Key)
            .Order(StringComparer.Ordinal)
            .ToList();
        usersCache[unitId] = users;
        return users;
    }

    private Dictionary<string, List<string>> BuildDependents()
    {
        var known = Units.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var result = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var unit in Units)
        foreach (var target in unit.Refs.Where(known.Contains))
        {
            if (!result.TryGetValue(target, out var list)) result[target] = list = [];
            list.Add(unit.Id);
        }
        return result;
    }

    // ================================================================== файлы и адреса

    /// <summary>
    /// Элемент по адресу или сетевому имени: hosts элементов других анализаторов → подсказки elements.hosts →
    /// точный ключ хоста (acme-history-api → history) → похожие ключи (догадка). Несколько — вернутся все (неоднозначно).
    /// </summary>
    public List<string> Host(string value, out bool inferred)
    {
        inferred = false;
        var raw = value.Trim();
        var hostName = Naming.HostName(raw);
        var label = Naming.HostLabel(raw);
        if (!raw.Contains("://", StringComparison.Ordinal) && !raw.Contains('/') && !raw.Contains(':'))
        {
            label ??= raw;
            hostName ??= raw.ToLowerInvariant();
        }
        bool Same(string a, string? b) => b is not null && (string.Equals(a, b, StringComparison.OrdinalIgnoreCase) || Glob.IsMatch(b, a));

        var byHosts = Elements.Where(e => e.Hosts.Any(h => Same(h, hostName) || Same(h, label))).Select(e => e.Ref).Distinct(StringComparer.Ordinal).ToList();
        if (byHosts.Count > 0) return byHosts;
        var hinted = HostHints.Where(h => Same(h.Pattern, label) || Same(h.Pattern, hostName)).Select(h => h.Ref).Distinct(StringComparer.Ordinal).ToList();
        if (hinted.Count > 0) return hinted;
        if (label is null) return [];

        List<string> Lookup(string key) => key.Length > 0 && HostKeys.TryGetValue(key, out var list) ? list : [];
        var exact = Lookup(Naming.HostKey(label, PrefixTokens));
        if (exact.Count > 0) return exact;
        inferred = true;
        foreach (var key in new[] { Naming.Key(label), Naming.TokenKey(label, PrefixTokens) })
        {
            var found = Lookup(key);
            if (found.Count > 0) return found;
        }
        return [];
    }

    private List<(string Dir, RuleUnit Unit)>? unitDirs;

    /// <summary>Папка единицы (от папки профиля, через /, без завершающего /); «» — корень.</summary>
    public static string DirOf(RuleUnit unit)
    {
        var slash = unit.Path.LastIndexOf('/');
        return slash < 0 ? "" : unit.Path[..slash];
    }

    /// <summary>Единица, в папке которой лежит файл (самая глубокая), — для grep: владелец совпадения.</summary>
    public RuleUnit? UnitOfFile(string relativeFile)
    {
        unitDirs ??= Units.Select(u => (Dir: DirOf(u), Unit: u)).OrderByDescending(x => x.Dir.Length).ToList();
        var file = relativeFile.Replace('\\', '/');
        foreach (var (dir, unit) in unitDirs)
            if (dir.Length == 0 || file.StartsWith(dir + "/", StringComparison.OrdinalIgnoreCase)) return unit;
        return null;
    }

    /// <summary>Абсолютный путь внутри папки профиля; вне её, в bin/obj/node_modules/.git — null.</summary>
    public string? Inside(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || RootDir.Length == 0) return null;
        var root = Path.GetFullPath(RootDir);
        var full = Path.GetFullPath(Path.Combine(root, relative.Replace('\\', '/')));
        var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
        if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)) return null;
        if (rel.Split('/').Any(x => x is "bin" or "obj" or "node_modules" or ".git")) return null;
        return full;
    }

    /// <summary>Файлы по маске от папки (от корня профиля — dir = «»): пути от папки профиля.</summary>
    public List<string> Files(string mask, string dir = "")
    {
        if (RootDir.Length == 0 || Path.IsPathRooted(mask) || mask.Replace('\\', '/').Split('/').Contains("..")) return [];
        var baseDir = Inside(dir.Length == 0 ? "." : dir);
        if (baseDir is null || !Directory.Exists(baseDir)) return [];
        var root = Path.GetFullPath(RootDir);
        return RuleGlob.Files(baseDir, mask)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Файлы элемента: по маске в папке каждого его проекта. Файл принадлежит элементу, только если его ближайший проект
    /// (<see cref="UnitOfFile"/>) входит в единицы элемента: «**/…» от папки верхнего проекта не захватывает вложенные чужие проекты.
    /// </summary>
    public List<string> ElementFiles(string elementRef, string mask)
    {
        var element = Elements.FirstOrDefault(e => e.Ref == elementRef);
        if (element is null) return [];
        var own = element.Units.ToHashSet(StringComparer.Ordinal);
        var byId = Units.GroupBy(u => u.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return element.Units.Select(u => byId.GetValueOrDefault(u)).OfType<RuleUnit>()
            .SelectMany(u => Files(mask, DirOf(u)))
            .Where(f => UnitOfFile(f) is { } owner && own.Contains(owner.Id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ================================================================== построение

    /// <param name="model">Модель после FragmentBridge.Import (элементы .NET) — или пустая, если dotnet не участвовал.</param>
    /// <param name="fragments">Все фрагменты: dotnet (мост) и остальные, уже с путями от папки профиля (Localize).</param>
    public static RuleSnapshot Build(C4Model model, IReadOnlyList<Fragment> fragments, string rootDir)
    {
        var snapshot = new RuleSnapshot { RootDir = rootDir };
        var dotnet = fragments.FirstOrDefault(f => IsDotnet(f.Analyzer.Id));

        // ---- .NET: элементы модели, проекты → контейнеры
        var unitOfPath = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (dotnet is not null)
        {
            var root = dotnet.Root is { Length: > 0 } r && Path.IsPathRooted(r) ? r : rootDir;
            foreach (var unit in dotnet.Units.Where(u => u.Path.Length > 0))
                unitOfPath.TryAdd(Path.GetFullPath(Path.IsPathRooted(unit.Path) ? unit.Path : Path.Combine(root, unit.Path)), unit.Id);
        }
        string? UnitOf(string path) => unitOfPath.GetValueOrDefault(path);
        static string DotnetRef(string fqn) => FragmentBridge.AnalyzerId + ":" + fqn;

        // дом проекта: контейнер, которому принадлежат его факты (FactProjectsOf), иначе первый владелец
        var homeOf = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (fqn, paths) in model.FactProjectsOf)
        foreach (var unit in paths.Select(UnitOf).OfType<string>())
            homeOf.TryAdd(unit, DotnetRef(fqn));
        foreach (var (path, container) in model.ContainerOfProject)
            if (UnitOf(path) is { } unit) homeOf.TryAdd(unit, DotnetRef(container.Fqn));

        foreach (var e in model.AllElements())
        {
            var systemRoot = e;
            while (systemRoot.Parent is not null) systemRoot = systemRoot.Parent;
            var element = new RuleElement
            {
                Ref = DotnetRef(e.Fqn),
                Id = e.Id,
                Fqn = e.Fqn,
                Title = e.Title,
                Kind = e.Kind,
                Analyzer = FragmentBridge.AnalyzerId,
                Tags = e.Tags.ToList(),
                Meta = new Dictionary<string, string>(e.Metadata, StringComparer.Ordinal),
                System = systemRoot != e && systemRoot.Kind == "system" ? systemRoot.Id : null,
            };
            if (e.Kind == "container")
            {
                var paths = (model.FactProjectsOf.GetValueOrDefault(e.Fqn) ?? [])
                    .Concat(model.ResourceProjectsOf.GetValueOrDefault(e.Fqn) ?? [])
                    .Concat(model.ContainerOfProject.Where(x => x.Value == e).Select(x => x.Key));
                var units = paths.Select(UnitOf).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
                element.Units.AddRange(units);
                if (units.Count > 0) snapshot.members[element.Ref] = units.ToHashSet(StringComparer.Ordinal);
            }
            snapshot.Elements.Add(element);
        }
        foreach (var r in model.Relations)
            snapshot.Relations.Add(new RuleRelation(DotnetRef(r.Source), DotnetRef(r.Target), r.Kind, r.Title, r.Inferred));
        foreach (var (key, fqns) in model.HostKeys) snapshot.HostKeys[key] = fqns.Select(DotnetRef).ToList();
        foreach (var (pattern, fqn) in model.HostHints) snapshot.HostHints.Add((pattern, DotnetRef(fqn)));
        snapshot.PrefixTokens.UnionWith(model.PrefixTokens);

        // ---- остальные анализаторы: элементы как во фрагменте (окончательные id и системы задаст слияние)
        var unitOwner = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fragment in fragments.Where(f => !IsDotnet(f.Analyzer.Id)))
        {
            foreach (var fe in fragment.Elements)
            {
                var tags = fe.Tags.ToList();
                if (fe.Kind is { Length: > 0 } kind && !tags.Contains(kind, StringComparer.OrdinalIgnoreCase)) tags.Add(kind);
                var element = new RuleElement
                {
                    Ref = fe.Id,
                    Id = fe.Id[(fe.Id.IndexOf(':') + 1)..],
                    Fqn = fe.Id,
                    Title = fe.Title,
                    Kind = KindOf(fe.C4),
                    Analyzer = fragment.Analyzer.Id,
                    Tags = tags,
                    Meta = new Dictionary<string, string>(fe.Metadata, StringComparer.Ordinal),
                    System = fe.Metadata.GetValueOrDefault("system"),
                    Units = fe.Units.ToList(),
                    Hosts = fe.Hosts.ToList(),
                };
                snapshot.Elements.Add(element);
                if (fe.C4 != C4Levels.Container || fe.Units.Count == 0) continue;
                snapshot.members[element.Ref] = fe.Units.ToHashSet(StringComparer.Ordinal);
                foreach (var unit in fe.Units) unitOwner.TryAdd(unit, element.Ref);
            }
            foreach (var r in fragment.Relations)
                snapshot.Relations.Add(new RuleRelation(r.From, r.To, r.Kind, r.Title, r.Inferred));
        }

        // ---- единицы и факты всех фрагментов
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var profile = Path.GetFullPath(rootDir);
        foreach (var fragment in fragments)
        {
            var analyzer = fragment.Analyzer.Id;
            var fragmentRoot = fragment.Root is { Length: > 0 } fr && Path.IsPathRooted(fr) ? fr : profile;
            string Rel(string path)
            {
                if (path.Length == 0) return "";
                var full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(fragmentRoot, path));
                var relative = Path.GetRelativePath(profile, full);
                return (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? full : relative).Replace('\\', '/');
            }
            var units = fragment.Units.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var u in fragment.Units)
            {
                if (!seen.Add(u.Id)) continue;
                var owner = IsDotnet(analyzer) ? homeOf.GetValueOrDefault(u.Id) : unitOwner.GetValueOrDefault(u.Id);
                snapshot.Units.Add(new RuleUnit
                {
                    Id = u.Id,
                    Name = u.Name,
                    Path = Rel(u.Path),
                    Kind = u.Kind,
                    Analyzer = analyzer,
                    Owner = owner,
                    Refs = u.DependsOn.Where(d => units.Contains(d.Unit)).Select(d => d.Unit).Distinct(StringComparer.Ordinal).ToList(),
                    Packages = u.DependsOn.Where(d => d.Kind == DependencyKinds.Package && !units.Contains(d.Unit)).Select(d => d.Unit).Distinct(StringComparer.Ordinal).ToList(),
                });
                foreach (var f in u.Facts)
                {
                    snapshot.Facts.Add(new RuleFact
                    {
                        Kind = f.Kind,
                        Value = f.Value,
                        Attrs = new Dictionary<string, string>(f.Attributes, StringComparer.Ordinal),
                        File = f.Evidence?.File.Replace('\\', '/') ?? (f.Kind == FactKinds.SourceFile ? f.Value : null),
                        Line = f.Evidence?.Line ?? 0,
                        Unit = u.Id,
                        Analyzer = analyzer,
                        Owner = owner,
                    });
                }
            }
        }
        return snapshot;
    }

    private static bool IsDotnet(string analyzer) => string.Equals(analyzer, FragmentBridge.AnalyzerId, StringComparison.OrdinalIgnoreCase);

    private static string KindOf(string c4) => c4 switch
    {
        C4Levels.System => "system",
        C4Levels.Container => "container",
        C4Levels.Component => "component",
        C4Levels.Person => "actor",
        _ => "external_system",
    };

    // ================================================================== для тестов и rules facts

    public void AddElement(RuleElement element, params string[] units)
    {
        Elements.Add(element);
        if (units.Length > 0) members[element.Ref] = units.ToHashSet(StringComparer.Ordinal);
        dependents = null;
        usersCache.Clear();
    }

    public void AddUnit(RuleUnit unit)
    {
        Units.Add(unit);
        dependents = null;
        unitDirs = null;
        usersCache.Clear();
    }
}
