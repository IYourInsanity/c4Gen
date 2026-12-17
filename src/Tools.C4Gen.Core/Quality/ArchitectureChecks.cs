using System.Text.RegularExpressions;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Quality;

/// <summary>
/// Архитектурные правила поверх уже построенной модели и фактов: без компиляции, за доли секунды.
/// Всё, что модель знает (связи, дома библиотек, DbContext, события), становится проверками.
/// </summary>
internal sealed partial class ArchitectureChecks
{
    private readonly EngineResult r;
    private readonly Config.QualityConfig q;
    private readonly Dictionary<string, C4Element> elements;
    private readonly Dictionary<string, C4Element> containersByTitle;
    private readonly List<Finding> findings = [];

    private ArchitectureChecks(EngineResult result)
    {
        r = result;
        q = result.Config.Quality;
        elements = result.Model.AllElements().GroupBy(e => e.Fqn, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        containersByTitle = elements.Values.Where(e => e.Kind == "container")
            .GroupBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    public static List<Finding> Run(EngineResult result, CancellationToken ct)
    {
        var checks = new ArchitectureChecks(result);
        checks.SyncGraph();
        ct.ThrowIfCancellationRequested();
        checks.ForeignInternals();
        checks.DeployableReferences();
        checks.Layers();
        checks.TransitiveInfrastructure();
        ct.ThrowIfCancellationRequested();
        checks.SharedDbContexts();
        checks.Outbox(ct);
        checks.Messages();
        checks.FrontendCalls();
        checks.GatewayBypass();
        checks.CodeIssues();
        return checks.findings;
    }

    // ================================================================== общие помощники

    private C4Element? ContainerOf(string fqn)
    {
        if (!elements.TryGetValue(fqn, out var element)) return null;
        for (var e = element; e is not null; e = e.Parent)
        {
            if (e.Kind == "container") return e;
        }
        return null;
    }

    private static bool IsFrontend(C4Element e) => e.Tags.Contains("frontend");
    private static bool IsGateway(C4Element e) => e.Tags.Contains("gateway");

    private string Relative(string path)
    {
        if (!Path.IsPathRooted(path)) return path.Replace('\\', '/');
        var relative = Path.GetRelativePath(r.RootDir, path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? Path.GetFileName(path) : relative.Replace('\\', '/');
    }

    private void Add(QualityRule rule, string message, string subject, string key, C4Element? element = null,
        string? file = null, int line = 0, IEnumerable<string>? evidence = null)
    {
        findings.Add(new Finding
        {
            RuleId = rule.Id,
            Category = rule.Category,
            Title = rule.Title,
            Severity = rule.DefaultSeverity,
            Message = message,
            Subject = subject,
            Element = element?.Fqn,
            File = file is null ? null : Relative(file),
            Line = line,
            Evidence = evidence?.Distinct(StringComparer.Ordinal).Take(20).ToList() ?? [],
            Fix = rule.Fix,
            Key = key,
        });
    }

    private IEnumerable<ProjectInfo> ProjectsOf(Dictionary<string, List<string>> map, string fqn) =>
        map.TryGetValue(fqn, out var paths)
            ? paths.Select(p => r.Projects.GetValueOrDefault(p)).OfType<ProjectInfo>()
            : [];

    /// <summary>Номер строки в файле, где встречается текст (для ссылки «открыть на строке»).</summary>
    private static int LineOf(string file, string text)
    {
        try
        {
            if (!File.Exists(file)) return 0;
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                if (lines[i].Contains(text, StringComparison.OrdinalIgnoreCase)) return i + 1;
            }
        }
        catch (IOException)
        {
        }
        return 0;
    }

    // ================================================================== синхронные вызовы

    /// <summary>Граф HTTP/gRPC между бэкенд-сервисами (фронты и шлюзы — не участники: через шлюз ходят все).</summary>
    private void SyncGraph()
    {
        var graph = new Dictionary<C4Element, Dictionary<C4Element, C4Relation>>();
        foreach (var relation in r.Model.Relations.Where(x => x.Kind is "http" or "grpc"))
        {
            var from = ContainerOf(relation.Source);
            var to = ContainerOf(relation.Target);
            if (from is null || to is null || from == to || IsFrontend(from) || IsGateway(from) || IsFrontend(to) || IsGateway(to)) continue;
            if (!graph.TryGetValue(from, out var targets)) graph[from] = targets = [];
            targets.TryAdd(to, relation);
            graph.TryAdd(to, []);
        }
        if (graph.Count == 0) return;

        // ---- циклы (Тарьян): каждая компонента сильной связности из 2+ сервисов — один цикл
        var inCycle = new HashSet<C4Element>();
        foreach (var scc in StronglyConnected(graph).Where(c => c.Count > 1))
        {
            inCycle.UnionWith(scc);
            var path = CyclePath(graph, scc);
            var names = path.Select(e => e.Title).ToList();
            var evidence = new List<string>();
            for (var i = 0; i + 1 < path.Count; i++)
            {
                var rel = graph[path[i]][path[i + 1]];
                evidence.Add($"{path[i].Title} → {path[i + 1].Title}: {rel.Title}" + (rel.Inferred ? " (догадка)" : "")
                             + (rel.Evidence is { Count: > 0 } ev ? $" — {ev[0]}" : ""));
            }
            Add(QualityRules.SyncCycle, $"Цикл синхронных вызовов: {string.Join(" → ", names)}.",
                string.Join(", ", scc.Select(e => e.Title).Order(StringComparer.Ordinal)),
                string.Join("|", scc.Select(e => e.Fqn).Order(StringComparer.Ordinal)), path[0], evidence: evidence);
        }

        // ---- длинные цепочки (без участников циклов: там длина бесконечна, и это уже ARCH001)
        var memo = new Dictionary<C4Element, List<C4Element>>();
        List<C4Element> Longest(C4Element node)
        {
            if (memo.TryGetValue(node, out var known)) return known;
            memo[node] = [node]; // защита от повторного входа
            var best = new List<C4Element> { node };
            foreach (var next in graph[node].Keys.Where(n => !inCycle.Contains(n)))
            {
                var tail = Longest(next);
                if (tail.Count + 1 > best.Count) best = [node, .. tail];
            }
            return memo[node] = best;
        }
        var hasIncoming = graph.Values.SelectMany(t => t.Keys).ToHashSet();
        foreach (var start in graph.Keys.Where(n => !hasIncoming.Contains(n) && !inCycle.Contains(n)).OrderBy(n => n.Title, StringComparer.Ordinal))
        {
            var chain = Longest(start);
            var hops = chain.Count - 1;
            if (hops <= q.MaxSyncChain) continue;
            Add(QualityRules.LongChain, $"Цепочка из {hops} синхронных вызовов: {string.Join(" → ", chain.Select(e => e.Title))} (порог {q.MaxSyncChain}).",
                start.Title, string.Join("|", chain.Select(e => e.Fqn)), start);
        }

        // ---- веер зависимостей
        foreach (var (node, targets) in graph.Where(g => g.Value.Count > q.MaxFanOut).OrderBy(g => g.Key.Title, StringComparer.Ordinal))
        {
            Add(QualityRules.FanOut, $"{node.Title} синхронно вызывает {targets.Count} сервисов (порог {q.MaxFanOut}).",
                node.Title, node.Fqn, node, evidence: targets.Keys.Select(t => t.Title).Order(StringComparer.Ordinal));
        }
    }

    private static List<List<C4Element>> StronglyConnected(Dictionary<C4Element, Dictionary<C4Element, C4Relation>> graph)
    {
        var index = 0;
        var indices = new Dictionary<C4Element, int>();
        var low = new Dictionary<C4Element, int>();
        var stack = new Stack<C4Element>();
        var onStack = new HashSet<C4Element>();
        var result = new List<List<C4Element>>();

        void Visit(C4Element v)
        {
            indices[v] = low[v] = index++;
            stack.Push(v);
            onStack.Add(v);
            foreach (var w in graph[v].Keys)
            {
                if (!indices.ContainsKey(w))
                {
                    Visit(w);
                    low[v] = Math.Min(low[v], low[w]);
                }
                else if (onStack.Contains(w))
                {
                    low[v] = Math.Min(low[v], indices[w]);
                }
            }
            if (low[v] != indices[v]) return;
            var component = new List<C4Element>();
            C4Element x;
            do
            {
                x = stack.Pop();
                onStack.Remove(x);
                component.Add(x);
            }
            while (x != v);
            result.Add(component);
        }

        foreach (var v in graph.Keys.OrderBy(e => e.Fqn, StringComparer.Ordinal))
        {
            if (!indices.ContainsKey(v)) Visit(v);
        }
        return result;
    }

    /// <summary>Конкретный круг внутри компоненты: от первого по алфавиту сервиса обратно к нему (BFS по кратчайшему пути).</summary>
    private static List<C4Element> CyclePath(Dictionary<C4Element, Dictionary<C4Element, C4Relation>> graph, List<C4Element> scc)
    {
        var members = scc.ToHashSet();
        var start = scc.OrderBy(e => e.Title, StringComparer.Ordinal).First();
        var previous = new Dictionary<C4Element, C4Element>();
        var queue = new Queue<C4Element>();
        queue.Enqueue(start);
        while (queue.Count > 0)
        {
            var v = queue.Dequeue();
            foreach (var w in graph[v].Keys.Where(members.Contains).OrderBy(e => e.Title, StringComparer.Ordinal))
            {
                if (w == start)
                {
                    var path = new List<C4Element> { start };
                    for (var x = v; x != start; x = previous[x]) path.Insert(1, x);
                    path.Add(start);
                    return path;
                }
                if (previous.ContainsKey(w)) continue;
                previous[w] = v;
                queue.Enqueue(w);
            }
        }
        return [start, start];
    }

    // ================================================================== зависимости кода

    private void ForeignInternals()
    {
        var byName = r.Projects.Values.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var home in r.Diagnostics.LibraryHomes.Where(h => h.Home is not null))
        {
            if (Glob.Any(home.Library, q.PublicLibraries)) continue;
            var users = home.UsedBy.Split(", ", StringSplitOptions.RemoveEmptyEntries)
                .Where(u => !string.Equals(u, home.Home, StringComparison.OrdinalIgnoreCase))
                .ToList();
            byName.TryGetValue(home.Library, out var library);
            foreach (var user in users)
            {
                var userElement = containersByTitle.GetValueOrDefault(user);
                // где именно подключена: проект пользователя, который ссылается на библиотеку напрямую
                var referencing = library is null || userElement is null
                    ? null
                    : ProjectsOf(r.Model.ResourceProjectsOf, userElement.Fqn)
                        .Concat(r.Projects.Values.Where(p => r.Model.ContainerOfProject.GetValueOrDefault(p.FullPath) == userElement))
                        .FirstOrDefault(p => p.ProjectReferences.Contains(library.FullPath, StringComparer.OrdinalIgnoreCase));
                var file = referencing?.FullPath;
                var line = file is null || library is null ? 0 : LineOf(file, Path.GetFileName(library.FullPath));
                Add(QualityRules.ForeignInternals,
                    $"{user} зависит от {home.Library} — внутренней библиотеки сервиса {home.Home}.",
                    user, $"{user}|{home.Library}", userElement, file, line,
                    [$"хозяин библиотеки: {home.Home}", $"подключают: {home.UsedBy}"]);
            }
        }
    }

    private static readonly HashSet<string> InfrastructureKinds = new(StringComparer.Ordinal) { "database", "cache", "queue", "storage", "search" };

    /// <summary>
    /// ARCH008: связь контейнера с хранилищем/кэшем/брокером, все основания которой — в библиотеках, где контейнер не хозяин
    /// (то же, что DIAG001 диагностики, но как находка архитектуры): цепочка ссылок от контейнера до библиотеки — в доказательствах.
    /// </summary>
    private void TransitiveInfrastructure()
    {
        var locator = new Diagnose.DiagnosticChecks.ProjectLocator(r);
        var byPath = r.Projects.Values.Where(p => !string.IsNullOrEmpty(p.FullPath))
            .GroupBy(p => p.FullPath, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var relation in r.Model.Relations.Where(x => x.Kind == "uses"))
        {
            if (!elements.TryGetValue(relation.Source, out var source) || source.Kind != "container") continue;
            if (!elements.TryGetValue(relation.Target, out var target) || !InfrastructureKinds.Contains(target.Kind)) continue;
            var evidence = relation.Evidence ?? Array.Empty<string>();
            if (evidence.Count == 0 || evidence.Contains("c4gen.json")) continue;
            var own = ProjectsOf(r.Model.FactProjectsOf, source.Fqn).ToList();
            var owners = evidence.Select(locator.ProjectOf).ToList();
            if (owners.Any(p => p is null) || owners.Any(p => own.Any(o => string.Equals(o.FullPath, p!.FullPath, StringComparison.OrdinalIgnoreCase)))) continue;

            var libraries = owners.OfType<ProjectInfo>().DistinctBy(p => p.FullPath).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
            var chains = libraries.Select(l => Chain(own, l, byPath)).OfType<string>().Take(3).ToList();
            var technology = target.Technology ?? target.Title;
            Add(QualityRules.TransitiveInfrastructure,
                $"{source.Title} получает {technology} только транзитивно — через {string.Join(", ", libraries.Select(l => l.Name))}.",
                source.Title, $"{source.Title}|{target.Fqn}", source,
                own.FirstOrDefault()?.FullPath, 0,
                chains.Select(c => "цепочка: " + c).Concat(evidence.Take(3)).ToList());
        }
    }

    /// <summary>Кратчайшая цепочка ссылок «A → B → C» от своих проектов контейнера до библиотеки.</summary>
    private static string? Chain(IReadOnlyList<ProjectInfo> from, ProjectInfo to, IReadOnlyDictionary<string, ProjectInfo> byPath)
    {
        var previous = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<string>();
        foreach (var start in from)
            if (previous.TryAdd(start.FullPath, null)) queue.Enqueue(start.FullPath);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (string.Equals(current, to.FullPath, StringComparison.OrdinalIgnoreCase))
            {
                var names = new List<string>();
                for (string? x = current; x is not null; x = previous[x])
                    names.Add(byPath.TryGetValue(x, out var p) ? p.Name : Path.GetFileNameWithoutExtension(x));
                names.Reverse();
                return string.Join(" → ", names);
            }
            if (!byPath.TryGetValue(current, out var project)) continue;
            foreach (var next in project.ProjectReferences)
                if (previous.TryAdd(next, current)) queue.Enqueue(next);
        }
        return null;
    }

    private void DeployableReferences()
    {
        var byName = r.Projects.Values.GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var reference in r.Diagnostics.DeployableReferences)
        {
            var parts = reference.Split(" → ");
            if (parts.Length != 2) continue;
            byName.TryGetValue(parts[0], out var from);
            byName.TryGetValue(parts[1], out var to);
            var file = from?.FullPath;
            var line = file is null || to is null ? 0 : LineOf(file, Path.GetFileName(to.FullPath));
            Add(QualityRules.DeployableReference, $"{parts[0]} ссылается на запускаемый проект {parts[1]}.", parts[0], reference,
                from is null ? null : r.Model.ContainerOfProject.GetValueOrDefault(from.FullPath), file, line);
        }
    }

    private int LayerOf(ProjectInfo p)
    {
        for (var i = 0; i < q.Layers.Count; i++)
        {
            if (Glob.Any(p.Name, q.Layers[i].Projects)) return i;
        }
        return -1;
    }

    private void Layers()
    {
        if (q.Layers.Count == 0) return;
        var code = r.Projects.Values
            .Where(p => !p.IsFrontend && p.Kind is not (ProjectKind.Test or ProjectKind.AppHost))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        foreach (var project in code)
        {
            var layer = LayerOf(project);
            if (layer < 0) continue;
            var container = r.Model.ContainerOfProject.GetValueOrDefault(project.FullPath);

            foreach (var path in project.ProjectReferences)
            {
                if (!r.Projects.TryGetValue(path, out var target)) continue;
                var targetLayer = LayerOf(target);
                if (targetLayer <= layer) continue;
                Add(QualityRules.LayerViolation,
                    $"{project.Name} ({q.Layers[layer].Name}) ссылается на {target.Name} ({q.Layers[targetLayer].Name}) — слой выше.",
                    project.Name, $"{project.Name}|{target.Name}", container, project.FullPath, LineOf(project.FullPath, Path.GetFileName(target.FullPath)));
            }

            if (layer != 0) continue;
            foreach (var package in project.Packages.Where(pkg => Glob.Any(pkg, q.DomainForbiddenPackages)).Order(StringComparer.OrdinalIgnoreCase))
            {
                Add(QualityRules.DomainInfrastructure,
                    $"{project.Name} ({q.Layers[0].Name}) подключает {package}.",
                    project.Name, $"{project.Name}|{package}", container, project.FullPath, LineOf(project.FullPath, $"\"{package}\""));
            }
        }
    }

    // ================================================================== данные и события

    private IEnumerable<(C4Element Container, ProjectInfo Project, SourceFact Fact)> ContainerFacts(FactKind kind) =>
        from pair in r.Model.FactProjectsOf
        let container = elements.GetValueOrDefault(pair.Key)
        where container is not null
        from project in ProjectsOf(r.Model.FactProjectsOf, pair.Key)
        from fact in project.Facts
        where fact.Kind == kind
        select (container, project, fact);

    private void SharedDbContexts()
    {
        foreach (var group in ContainerFacts(FactKind.DbContext).GroupBy(x => x.Fact.Value, StringComparer.Ordinal))
        {
            var containers = group.Select(x => x.Container).Distinct().OrderBy(c => c.Title, StringComparer.Ordinal).ToList();
            if (containers.Count < 2) continue;
            var first = group.First();
            Add(QualityRules.SharedDbContext,
                $"DbContext {group.Key} используют {containers.Count} сервиса: {string.Join(", ", containers.Select(c => c.Title))}.",
                group.Key, group.Key, containers[0], first.Fact.File, first.Fact.Line,
                group.Select(x => $"{x.Container.Title}: {Relative(x.Fact.File)}" + (x.Fact.Line > 0 ? $":{x.Fact.Line}" : "")));
        }
    }

    private void Outbox(CancellationToken ct)
    {
        if (q.OutboxMarkers.Count == 0) return;
        var withDb = ContainerFacts(FactKind.DbContext).Select(x => x.Container).ToHashSet();
        var strongPublishes = ContainerFacts(FactKind.Publishes)
            .Where(x => x.Fact.Extra is null && withDb.Contains(x.Container))
            .GroupBy(x => x.Container);

        foreach (var group in strongPublishes.OrderBy(g => g.Key.Title, StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            var container = group.Key;
            var projects = ProjectsOf(r.Model.ResourceProjectsOf, container.Fqn).ToList();
            if (projects.Any(p => p.Packages.Any(pkg => Glob.Any(pkg, ["*Outbox*"])))) continue;
            if (projects.Any(p => p.SourceFiles.Any(f => ContainsMarker(f, q.OutboxMarkers)))) continue;

            var first = group.OrderBy(x => x.Fact.File, StringComparer.Ordinal).ThenBy(x => x.Fact.Line).First();
            Add(QualityRules.NoOutbox,
                $"{container.Title} пишет в БД и публикует {group.Select(x => x.Fact.Value).Distinct().Count()} событий, но Outbox в коде не найден.",
                container.Title, container.Fqn, container, first.Fact.File, first.Fact.Line,
                group.Select(x => $"{x.Fact.Value}: {Relative(x.Fact.File)}" + (x.Fact.Line > 0 ? $":{x.Fact.Line}" : "")).Order(StringComparer.Ordinal));
        }
    }

    /// <summary>Находки правил кода (NET…), собранные анализатором .NET по синтаксису, — в общий отчёт с привязкой к контейнеру.</summary>
    private void CodeIssues()
    {
        var containerOf = new Dictionary<string, C4Element>(StringComparer.OrdinalIgnoreCase);
        foreach (var (fqn, paths) in r.Model.FactProjectsOf)
            if (elements.TryGetValue(fqn, out var element) && element.Kind == "container")
                foreach (var path in paths) containerOf.TryAdd(path, element);

        foreach (var project in r.Projects.Values.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase))
        foreach (var issue in project.CodeIssues)
        {
            if (QualityRules.Find(issue.Rule) is not { } rule) continue;
            var container = containerOf.GetValueOrDefault(project.FullPath);
            Add(rule, issue.Message, container?.Title ?? project.Name, issue.Key, container, issue.File, issue.Line,
                [$"{project.Name}: {Relative(issue.File)}" + (issue.Line > 0 ? $":{issue.Line}" : "")]);
        }
    }

    private static bool ContainsMarker(string file, IReadOnlyList<string> markers)
    {
        try
        {
            var info = new FileInfo(file);
            if (!info.Exists || info.Length > 2_000_000) return false;
            var text = File.ReadAllText(file);
            return markers.Any(m => !string.IsNullOrWhiteSpace(m) && text.Contains(m, StringComparison.Ordinal));
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void Messages()
    {
        foreach (var (message, publishers) in r.Diagnostics.UnconsumedMessages)
        {
            Add(QualityRules.Unconsumed, $"Событие {message} публикует {string.Join(", ", publishers)}, но никто не обрабатывает.",
                message, message, containersByTitle.GetValueOrDefault(publishers.First()), evidence: publishers.Select(p => "публикует: " + p));
        }
        foreach (var (message, consumers) in r.Diagnostics.UnpublishedMessages)
        {
            Add(QualityRules.Unpublished, $"Событие {message} обрабатывает {string.Join(", ", consumers)}, но никто не публикует.",
                message, message, containersByTitle.GetValueOrDefault(consumers.First()), evidence: consumers.Select(c => "обрабатывает: " + c));
        }
    }

    // ================================================================== фронты

    private void FrontendCalls()
    {
        foreach (var (front, paths) in r.Diagnostics.UnmatchedFrontendCalls)
        foreach (var path in paths)
        {
            Add(QualityRules.UnknownEndpoint, $"{front} вызывает {path}, но такого метода нет ни в шлюзах, ни в спеках.",
                front, $"{front}|{NormalizePath(path)}", containersByTitle.GetValueOrDefault(front));
        }
    }

    /// <summary>/api/users/{id} и /api/users/${userId} — один и тот же путь для отпечатка.</summary>
    private static string NormalizePath(string path) => PathParameter().Replace(path.Trim().TrimEnd('/'), "{}").ToLowerInvariant();

    [GeneratedRegex(@"\$?\{[^}]*\}|:[A-Za-z_]\w*")]
    private static partial Regex PathParameter();

    private void GatewayBypass()
    {
        var proxied = new Dictionary<C4Element, C4Element>();
        foreach (var relation in r.Model.Relations.Where(x => x.Kind == "proxy"))
        {
            var gateway = ContainerOf(relation.Source);
            var target = ContainerOf(relation.Target);
            if (gateway is not null && target is not null && IsGateway(gateway)) proxied.TryAdd(target, gateway);
        }
        foreach (var relation in r.Model.Relations.Where(x => x.Kind == "http"))
        {
            var front = ContainerOf(relation.Source);
            var target = ContainerOf(relation.Target);
            if (front is null || target is null || !IsFrontend(front) || IsGateway(target)) continue;
            if (!proxied.TryGetValue(target, out var gateway)) continue;
            Add(QualityRules.GatewayBypass,
                $"{front.Title} вызывает {target.Title} напрямую, хотя сервис опубликован через {gateway.Title}.",
                front.Title, $"{front.Fqn}|{target.Fqn}", front, evidence: relation.Evidence);
        }
    }
}
