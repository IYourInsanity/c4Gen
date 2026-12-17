using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Diagnose;

/// <summary>Насколько вероятно, что c4gen ошибся.</summary>
public enum SuspectLevel { Low, Medium, High }

/// <summary>
/// Подозрительное место модели — кандидат на ошибку генератора (а не архитектуры). Subject и Details — исходные имена;
/// в отчёт они попадают только через <see cref="Anonymizer"/>.
/// </summary>
public sealed record Suspect(string Code, SuspectLevel Level, string Title, string Subject, IReadOnlyList<string> Details);

/// <summary>
/// Эвристики «здесь c4gen, возможно, построил не то»: по готовой модели, диагностике сборки и конфигу.
/// Каждая — гипотеза для разбора, а не вердикт: подтверждает или снимает её человек (и следующий этап — пометки в Desktop).
/// </summary>
public static class DiagnosticChecks
{
    public static readonly IReadOnlyDictionary<string, string> Titles = new Dictionary<string, string>
    {
        ["DIAG001"] = "Ресурс только из чужой библиотеки",
        ["DIAG002"] = "Шлюз работает с хранилищем",
        ["DIAG003"] = "Общая библиотека без хозяина",
        ["DIAG004"] = "Связь по догадке",
        ["DIAG005"] = "Вызов без адресата",
        ["DIAG006"] = "Сообщение без пары",
        ["DIAG007"] = "Контейнер без связей",
        ["DIAG008"] = "Маршрут шлюза не сопоставлен",
        ["DIAG009"] = "Цикл синхронных вызовов",
        ["DIAG010"] = "Правило конфига ничего не нашло",
        ["DIAG011"] = "Предупреждение сборки модели",
        ["DIAG012"] = "Создано автоматически",
        ["DIAG013"] = "Строки фронта, похожие на путь API, без пары",
        ["DIAG014"] = "Правило проекта ничего не дало",
    };

    private static readonly HashSet<string> StorageKinds = new(StringComparer.Ordinal) { "database", "cache", "queue", "storage" };
    private static readonly HashSet<string> SyncKinds = new(StringComparer.Ordinal) { "http", "grpc", "proxy" };

    public static List<Suspect> Run(EngineResult r)
    {
        var list = new List<Suspect>();
        var model = r.Model;
        var diag = r.Diagnostics;
        var elements = model.AllElements().ToDictionary(e => e.Fqn, StringComparer.Ordinal);
        var locator = new ProjectLocator(r);
        var gateways = new HashSet<string>(diag.Containers.Where(c => c.Kind == "Gateway").Select(c => c.Element), StringComparer.Ordinal);
        foreach (var e in elements.Values.Where(e => e.Tags.Contains("gateway"))) gateways.Add(e.Fqn);

        foreach (var relation in model.Relations)
        {
            if (!elements.TryGetValue(relation.Source, out var source) || !elements.TryGetValue(relation.Target, out var target)) continue;
            var evidence = relation.Evidence ?? Array.Empty<string>();

            // DIAG001: связь с ресурсом держится только на проектах, где этот контейнер не хозяин
            if (relation.Kind == "uses" && source.Kind == "container" && (StorageKinds.Contains(target.Kind) || target.Kind == "identity")
                && evidence.Count > 0 && !evidence.Contains("c4gen.json"))
            {
                var own = new HashSet<string>(model.FactProjectsOf.GetValueOrDefault(source.Fqn) ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
                var owners = evidence.Select(locator.ProjectOf).ToList();
                if (owners.All(p => p is not null) && owners.All(p => !own.Contains(p!.FullPath)))
                {
                    var libraries = owners.Select(p => p!.Name).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
                    list.Add(new Suspect("DIAG001", StorageKinds.Contains(target.Kind) ? SuspectLevel.High : SuspectLevel.Medium, Titles["DIAG001"],
                        $"{source.Fqn} → {target.Fqn}",
                        [$"признаки только в: {string.Join(", ", libraries)} — сам контейнер ресурс не подтверждает",
                         "если библиотеки тянут реализацию через контракты — это архитектура (ARCH008), а не ошибка c4gen", .. evidence.Take(5)]));
                }
            }

            // DIAG002: шлюз ходит в хранилище — обычно признак протёкшей зависимости
            if (gateways.Contains(source.Fqn) && StorageKinds.Contains(target.Kind))
                list.Add(new Suspect("DIAG002", target.Kind == "database" ? SuspectLevel.High : SuspectLevel.Medium, Titles["DIAG002"],
                    $"{source.Fqn} → {target.Fqn} ({target.Kind})", evidence.Take(5).ToList()));

            // DIAG004: догадка по имени или хосту
            if (relation.Inferred)
                list.Add(new Suspect("DIAG004", SuspectLevel.Medium, Titles["DIAG004"], $"{source.Fqn} → {target.Fqn} ({relation.Kind ?? "—"})",
                    evidence.Take(5).ToList()));
        }

        // DIAG003: факты связей без хозяина не входят в FactProjects потребителей.
        foreach (var home in diag.LibraryHomes.Where(h => h.Home is null))
            list.Add(new Suspect("DIAG003", SuspectLevel.Low, Titles["DIAG003"], home.Library,
                [$"подключают: {home.UsedBy}", $"фактов связей без хозяина: {home.Facts.Total}"]));

        // DIAG005: вызовы, которым не нашёлся адресат или нашлось несколько
        foreach (var issue in diag.UnresolvedHttp)
            list.Add(new Suspect("DIAG005", SuspectLevel.Medium, Titles["DIAG005"], $"{issue.Container}: {issue.Client}",
                [$"HTTP-клиент, откуда адрес: {issue.Origin}", $"проект: {issue.Project}"]));
        foreach (var ambiguous in diag.Ambiguous)
            list.Add(new Suspect("DIAG005", SuspectLevel.Medium, Titles["DIAG005"], $"{ambiguous.Container}: {ambiguous.Reference}",
                [$"подходит нескольким: {ambiguous.Candidates}"]));
        foreach (var (container, clients) in diag.UnmatchedGrpcClients)
            list.Add(new Suspect("DIAG005", SuspectLevel.Medium, Titles["DIAG005"], container, clients.Select(c => "gRPC-клиент: " + c).ToList()));
        foreach (var (frontend, calls) in diag.UnmatchedFrontendCalls)
            list.Add(new Suspect("DIAG005", SuspectLevel.Low, Titles["DIAG005"], frontend,
                [$"вызовов фронта без маршрута: {calls.Count}", .. calls.Take(8)]));

        // DIAG006: сообщения без пары и издатели в общей библиотеке
        foreach (var (key, messages) in diag.UnconsumedMessages)
            list.Add(new Suspect("DIAG006", SuspectLevel.Low, Titles["DIAG006"], key, messages.Select(m => "никто не обрабатывает: " + m).Take(10).ToList()));
        foreach (var (key, messages) in diag.UnpublishedMessages)
            list.Add(new Suspect("DIAG006", SuspectLevel.Low, Titles["DIAG006"], key, messages.Select(m => "никто не публикует: " + m).Take(10).ToList()));
        foreach (var publisher in diag.SharedPublishers)
            list.Add(new Suspect("DIAG006", SuspectLevel.Medium, Titles["DIAG006"], publisher.Message,
                [$"публикуется только в общей библиотеке {publisher.Library}", publisher.Evidence, $"кандидаты: {publisher.Candidates}"]));

        // DIAG007: контейнер, которого не касается ни одна связь
        var touched = new HashSet<string>(StringComparer.Ordinal);
        foreach (var relation in model.Relations)
        {
            touched.Add(ContainerOf(elements, relation.Source) ?? relation.Source);
            touched.Add(ContainerOf(elements, relation.Target) ?? relation.Target);
        }
        foreach (var container in elements.Values.Where(e => e.Kind == "container" && !touched.Contains(e.Fqn)))
            list.Add(new Suspect("DIAG007", SuspectLevel.Medium, Titles["DIAG007"], container.Fqn,
                [$"технология: {container.Technology ?? "—"}", $"теги: {string.Join(", ", container.Tags)}"]));

        // DIAG008: маршруты шлюзов
        foreach (var row in diag.GatewayRoutes.Where(g => g.Target is null))
            list.Add(new Suspect("DIAG008", SuspectLevel.Medium, Titles["DIAG008"], $"{row.Gateway}: {row.Method} {row.Path ?? row.Route}",
                [$"кластер: {row.Cluster ?? "—"}", $"источник: {row.Source}"]));
        foreach (var route in model.GatewayRoutes.Where(g => g.Inferred))
            list.Add(new Suspect("DIAG008", SuspectLevel.Low, Titles["DIAG008"], $"{route.Gateway}: {route.Prefix} → {route.Target}",
                ["сервис за шлюзом найден догадкой", $"источник: {route.File}"]));

        // DIAG009: циклы синхронных вызовов между контейнерами
        foreach (var cycle in SyncCycles(elements, model.Relations))
            list.Add(new Suspect("DIAG009", SuspectLevel.Medium, Titles["DIAG009"], string.Join(" → ", cycle.Append(cycle[0])), []));

        // DIAG010: правила конфига, которые ничего не нашли
        foreach (var entry in r.Config.Elements.Where(e => !ElementRegistry.IsResource(e)))
        {
            var keys = ElementRegistry.KeysOf(entry);
            if (keys.Count == 0 || keys.Any(k => ElementKeyMatches(r, elements.Values, k))) continue;
            list.Add(new Suspect("DIAG010", SuspectLevel.Low, Titles["DIAG010"], $"elements[{entry.Label}]",
                ["нет проекта, элемента или папки с таким именем — запись реестра не применилась"]));
        }
        var resourceIds = new HashSet<string>(model.ResourceIds.Values, StringComparer.OrdinalIgnoreCase);
        resourceIds.UnionWith(model.PerServiceResources); // scope perService: сработал, если дал базу хотя бы одному сервису
        // выключенные ресурсы убраны из модели намеренно — не «ничего не нашли»
        foreach (var resource in r.Config.ResourceConfigs().Where(x => x.Enabled && !string.IsNullOrWhiteSpace(x.Id) && !resourceIds.Contains(x.Id)))
            list.Add(new Suspect("DIAG010", SuspectLevel.Low, Titles["DIAG010"],
                (string.Equals(resource.Kind, "actor", StringComparison.OrdinalIgnoreCase) ? "actors" : "elements") + $"[{resource.Id}]",
                ["ресурс не появился в модели: способы поиска (find) не совпали ни с одним сервисом"]));

        // DIAG013: слабые строки фронта, которые не стали связью (нет операции или подходит нескольким сервисам)
        foreach (var (frontend, strings) in diag.WeakFrontendStrings)
            list.Add(new Suspect("DIAG013", SuspectLevel.Low, Titles["DIAG013"], frontend,
                [$"строк без пары: {strings.Count}", .. strings.Take(10)]));

        // DIAG014: правило проекта (.c4gen/rules) ничего не дало или упало — разобрать, что выбирает правило
        if (r.Rules is { } rules)
        {
            foreach (var file in rules.Empty())
            {
                var details = new List<string> { "нет связей, контрактов, элементов, поправок и объявлений" };
                foreach (var link in file.Links)
                    details.Add($"link {link.At}: from без пары {link.UnmatchedFrom.Count}, to без пары {link.UnmatchedTo.Count}, без владельца {link.NoOwner}" +
                                (link.UnmatchedFrom.Count > 0 ? "; примеры from: " + string.Join(", ", link.UnmatchedFrom.Take(5)) : "") +
                                (link.UnmatchedTo.Count > 0 ? "; примеры to: " + string.Join(", ", link.UnmatchedTo.Take(5)) : ""));
                list.Add(new Suspect("DIAG014", SuspectLevel.Medium, Titles["DIAG014"], file.Name, details));
            }
            foreach (var file in rules.Files.Where(f => f.Error is not null))
                list.Add(new Suspect("DIAG014", SuspectLevel.High, Titles["DIAG014"], file.Name, ["ошибка: " + file.Error]));
            foreach (var (at, removed) in rules.Files.SelectMany(f => f.Removed).Where(x => x.Value == 0))
                list.Add(new Suspect("DIAG014", SuspectLevel.Low, Titles["DIAG014"], at, ["unrelate ничего не убрал"]));
        }

        // DIAG011: что сборка модели сама сочла странным
        foreach (var warning in diag.Warnings.Distinct(StringComparer.Ordinal))
            list.Add(new Suspect("DIAG011", SuspectLevel.Low, Titles["DIAG011"], "предупреждение", [warning]));
        foreach (var orphan in diag.Orphans)
            list.Add(new Suspect("DIAG011", SuspectLevel.Low, Titles["DIAG011"], orphan, ["библиотека не подключена ни к одному сервису"]));
        foreach (var reference in diag.DeployableReferences)
            list.Add(new Suspect("DIAG011", SuspectLevel.Medium, Titles["DIAG011"], reference, ["запускаемый проект ссылается на другой запускаемый"]));

        // DIAG012: внешние системы и адресаты, созданные без явного правила
        foreach (var auto in diag.AutoExternalSystems)
            list.Add(new Suspect("DIAG012", SuspectLevel.Low, Titles["DIAG012"], $"{auto.Container} → {auto.Target}",
                [$"внешняя система создана из клиента {auto.Client}"]));
        foreach (var auto in diag.AutoResolvedHttp)
            list.Add(new Suspect("DIAG012", SuspectLevel.Low, Titles["DIAG012"], $"{auto.Container} → {auto.Target}",
                [$"адресат клиента {auto.Client} выбран автоматически"]));

        return list
            // одна и та же строка из нескольких файлов окружений (appsettings.*.json) — один раз
            .DistinctBy(s => (s.Code, s.Subject, string.Join("|", s.Details)))
            .OrderByDescending(s => s.Level)
            .ThenBy(s => s.Code, StringComparer.Ordinal)
            .ThenBy(s => s.Subject, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Ближайший предок-контейнер (или сам элемент).</summary>
    private static string? ContainerOf(Dictionary<string, C4Element> elements, string fqn)
    {
        if (!elements.TryGetValue(fqn, out var element)) return null;
        for (var e = element; e is not null; e = e.Parent)
            if (e.Kind == "container") return e.Fqn;
        return null;
    }

    /// <summary>Сильно связные компоненты графа синхронных вызовов между контейнерами (Тарьян), размером больше одного.</summary>
    internal static List<List<string>> SyncCycles(Dictionary<string, C4Element> elements, IEnumerable<C4Relation> relations)
    {
        var graph = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var relation in relations.Where(x => x.Kind is not null && SyncKinds.Contains(x.Kind)))
        {
            var from = ContainerOf(elements, relation.Source);
            var to = ContainerOf(elements, relation.Target);
            if (from is null || to is null || from == to) continue;
            if (!graph.TryGetValue(from, out var set)) graph[from] = set = new SortedSet<string>(StringComparer.Ordinal);
            set.Add(to);
            graph.TryAdd(to, new SortedSet<string>(StringComparer.Ordinal));
        }

        var index = 0;
        var indexes = new Dictionary<string, int>(StringComparer.Ordinal);
        var lows = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<List<string>>();

        void Visit(string v)
        {
            indexes[v] = lows[v] = index++;
            stack.Push(v);
            onStack.Add(v);
            foreach (var w in graph[v])
            {
                if (!indexes.ContainsKey(w))
                {
                    Visit(w);
                    lows[v] = Math.Min(lows[v], lows[w]);
                }
                else if (onStack.Contains(w))
                {
                    lows[v] = Math.Min(lows[v], indexes[w]);
                }
            }
            if (lows[v] != indexes[v]) return;
            var component = new List<string>();
            string x;
            do
            {
                x = stack.Pop();
                onStack.Remove(x);
                component.Add(x);
            } while (x != v);
            if (component.Count > 1) result.Add(component.Order(StringComparer.Ordinal).ToList());
        }

        foreach (var v in graph.Keys.Order(StringComparer.Ordinal).ToList())
            if (!indexes.ContainsKey(v)) Visit(v);
        return result;
    }

    /// <summary>Ключ elements[…] совпадает с проектом, путём фронта, элементом или папкой элемента другого анализатора.</summary>
    private static bool ElementKeyMatches(EngineResult r, IEnumerable<C4Element> elements, string key) =>
        r.Projects.Values.Any(p => string.Equals(p.Name, key, StringComparison.OrdinalIgnoreCase)
                                   || string.Equals(p.RelativePath.Replace('\\', '/'), key.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase))
        || elements.Any(e => string.Equals(e.Id, key, StringComparison.OrdinalIgnoreCase)
                             || string.Equals(e.Title, key, StringComparison.OrdinalIgnoreCase)
                             || string.Equals(e.Fqn, key, StringComparison.OrdinalIgnoreCase)
                             || e.Metadata.Values.Any(v => string.Equals(v.Replace('\\', '/').TrimEnd('/'), key.Replace('\\', '/').TrimEnd('/'),
                                 StringComparison.OrdinalIgnoreCase)));

    /// <summary>Основание связи («путь:строка — что») → проект, в папке которого лежит файл.</summary>
    internal sealed class ProjectLocator
    {
        private readonly List<(string Dir, ProjectInfo Project)> dirs;
        private readonly string baseDir;

        public ProjectLocator(EngineResult r)
        {
            baseDir = r.Config.BaseDirectory is { Length: > 0 } dir ? dir : r.RootDir;
            dirs = r.Projects.Values
                .Where(p => !string.IsNullOrEmpty(p.FullPath))
                .Select(p => (Util.Paths.WithTrailingSeparator(p.ProjectDir), p))
                .OrderByDescending(x => x.Item1.Length)
                .ToList();
        }

        public ProjectInfo? ProjectOf(string evidence)
        {
            var path = PathOf(evidence);
            if (path is null) return null;
            string full;
            try
            {
                full = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(baseDir, path));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }
            foreach (var (dir, project) in dirs)
                if (full.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) return project;
            return null;
        }

        /// <summary>«src/A/B.cs:12 — что» → «src/A/B.cs»; без пути (только имя файла вне корня) — null.</summary>
        internal static string? PathOf(string evidence)
        {
            var dash = evidence.IndexOf(" — ", StringComparison.Ordinal);
            var path = (dash >= 0 ? evidence[..dash] : evidence).Trim();
            var colon = path.LastIndexOf(':');
            if (colon > 1 && path[(colon + 1)..].All(char.IsDigit) && colon + 1 < path.Length) path = path[..colon];
            return path.Contains('/') || path.Contains('\\') ? path : null;
        }
    }
}
