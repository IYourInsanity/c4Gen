using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Quality;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Orchestration;

/// <summary>
/// Фрагменты анализаторов «по протоколу» (не через мост v2): элементы встают в общую модель, связи — как есть,
/// связи между фрагментами — по контрактам (<see cref="ContractMatcher"/>).
/// Уровни C4 переводятся в виды модели c4gen (system, container, component, actor, external_system),
/// вид из манифеста (mod, stage…) становится тегом — по нему можно фильтровать и стилизовать view.
/// Каждый анализатор получает свою «папку» в выводе (как солюшен): &lt;id&gt;/1-context, 2-containers, 3-components.
/// </summary>
/// <remarks>
/// Политика оркестратора — та же, что у .NET (ModelBuilder), но по тегам и контрактам, без знания экосистемы:
/// <list type="bullet">
/// <item>elements[…] из c4gen.json — по id элемента, пути и папке (metadata path/folder), имени единицы: id, система, заголовок, теги, ignore;</item>
/// <item>resources[].uses — актор или внешняя система → элемент анализатора;</item>
/// <item>фронт (тег frontend) → сервис: через шлюз своей системы, если шлюз его пропускает (provides http.route с via);
/// подпись — сервис, как у .NET; вызов без адресата — находка API001;</item>
/// <item>фронт в общей системе попадает в солюшены бэка этой системы (вью уровня 2 солюшена).</item>
/// </list>
/// </remarks>
public static class NativeImporter
{
    public sealed record Input(Fragment Fragment, AnalyzerManifest? Manifest);

    public sealed class Result
    {
        internal List<(ResourceFind Find, string Place)> FindPlaces { get; } = [];
        public List<Finding> Findings { get; } = [];
        public List<string> Warnings { get; } = [];
        /// <summary>id фрагмента → элемент модели (и для фрагмента моста: dotnet:&lt;fqn&gt;).</summary>
        public Dictionary<string, C4Element> Elements { get; } = new(StringComparer.Ordinal);
        /// <summary>
        /// Предупреждения .NET, которые сняты: elements[…] или resources[].uses ссылались на элемент другого анализатора
        /// (ModelBuilder его не знал). Оркестратор убирает их из диагностики.
        /// </summary>
        public HashSet<string> Resolved { get; } = new(StringComparer.Ordinal);
        /// <summary>Вызовы фронтов без адресата: (заголовок фронта, путь) — в диагностику, по ним правило API001.</summary>
        public List<(string Front, string Path)> UnmatchedFrontendCalls { get; } = [];
        /// <summary>
        /// Слабые строки (похожие на путь), отброшенные без связи: (заголовок элемента, строка с причиной) — в diagnose, DIAG013.
        /// </summary>
        public List<(string Element, string Entry)> WeakDropped { get; } = [];
        /// <summary>Элементы, выключенные через elements[…].kind = ignore: связи с ними пропускаются молча.</summary>
        internal HashSet<string> Ignored { get; } = new(StringComparer.Ordinal);
        /// <summary>Ключи для resources[].uses: id, путь, папка, имя единицы, заголовок → элемент.</summary>
        internal Dictionary<string, C4Element> ByKey { get; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>Запись реестра (ключ записи) → её элемент у этого анализатора: источник calls (v74).</summary>
        internal Dictionary<string, C4Element> Configured { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    private const string HttpTechnology = "HTTPS / JSON";

    /// <param name="model">Модель, в которую добавлять (уже с элементами моста dotnet, если он был).</param>
    /// <param name="all">Все фрагменты, включая фрагмент моста: контракты сопоставляются между всеми.</param>
    /// <param name="config">systems[] — размещение по системам общее для всех анализаторов (<see cref="SystemPlacement"/>).</param>
    /// <param name="dotnetWarnings">
    /// Предупреждения модели .NET, если она строилась: resources[].uses к элементам других анализаторов проводятся только там,
    /// где .NET ссылку не нашёл (иначе связь уже есть). null — .NET не участвовал, uses проводятся все.
    /// </param>
    public static Result Merge(C4Model model, C4GenConfig config, IReadOnlyList<Input> natives, IReadOnlyList<Input> all,
        IReadOnlyCollection<string>? dotnetWarnings = null)
    {
        var result = new Result();
        var catalog = ResourceCatalog.Build(config.ResourceConfigs(), [], config.ResourceKinds);

        // элементы моста доступны по id фрагмента — для связей и контрактов через границу
        foreach (var element in model.AllElements()) result.Elements[FragmentBridge.AnalyzerId + ":" + element.Fqn] = element;
        foreach (var bridge in all.Where(i => string.Equals(i.Fragment.Analyzer.Id, FragmentBridge.AnalyzerId, StringComparison.OrdinalIgnoreCase)))
        foreach (var (id, fqn) in FragmentBridge.FqnsOf(bridge.Fragment))
            if (model.Find(fqn) is { } bridged) result.Elements[id] = bridged;

        foreach (var (fragment, manifest) in natives)
        {
            AddElements(model, config, fragment, manifest, result, landscape: dotnetWarnings is not null);
            AddRelations(model, config, fragment, manifest, result);
            AddFindings(fragment, manifest, result);
            foreach (var d in fragment.Diagnostics)
                result.Warnings.Add($"{fragment.Analyzer.Id}: {d.Message}" + (d.File is null ? "" : $" ({d.File}{(d.Line > 0 ? ":" + d.Line : "")})"));
            AddResourceUses(model, catalog, fragment, manifest, result);
        }
        AddConfiguredUses(model, catalog, result, dotnetWarnings);

        // связи между фрагментами по контрактам
        var match = ContractMatcher.Match(all.Select(i => i.Fragment).ToList(), all.Select(i => i.Manifest).OfType<AnalyzerManifest>());
        var styles = all.SelectMany(i => i.Manifest?.RelationKinds ?? []).GroupBy(k => k.Id).ToDictionary(g => g.Key, g => g.First());
        var http = new HttpPolicy(model, result, all);
        // связи dotnet ↔ dotnet уже построил ModelBuilder — по контрактам только через границу экосистем.
        // Решает анализатор, объявивший контракт, а не префикс id: контракты правил (rules) на элементах dotnet проходят
        static bool Dotnet(string analyzer) => string.Equals(analyzer, FragmentBridge.AnalyzerId, StringComparison.OrdinalIgnoreCase);

        // одно требование — одна группа: из нескольких шлюзов выбирается шлюз своей системы (как у .NET)
        foreach (var group in match.Links
                     .Where(l => !(Dotnet(l.RequiredIn) && Dotnet(l.ProvidedIn)))
                     .Where(l => !result.Ignored.Contains(l.From) && !result.Ignored.Contains(l.To))
                     .GroupBy(l => (l.RequiredBy, l.Contract.Kind, l.Contract.Key, l.Title)))
        {
            var resolved = new List<(ContractLink Link, C4Element From, C4Element To, string? Title, string? Technology)>();
            foreach (var link in group)
            {
                if (!result.Elements.TryGetValue(link.From, out var from) || !result.Elements.TryGetValue(link.To, out var to))
                {
                    result.Warnings.Add($"Контракт {link.Contract}: элемент {link.From} или {link.To} не найден в модели.");
                    continue;
                }
                if (link.Contract.Kind == WellKnownContracts.HttpRoute)
                {
                    var (target, service) = http.Route(link, from, to);
                    resolved.Add((link, from, target, service.Title, HttpTechnology));
                }
                else resolved.Add((link, from, to, link.Title, null));
            }

            var chosen = group.Key.Kind == WellKnownContracts.HttpRoute ? http.PreferOwnSystem(resolved) : resolved;
            foreach (var (link, from, to, title, technology) in chosen)
            {
                if (from == to) continue;
                var kind = RelationKindId(link.Relation);
                Register(model, kind, styles.GetValueOrDefault(link.Relation));
                // выбор шлюза своей системы снимает неоднозначность: остался один — это уже не догадка
                var inferred = chosen.Count == 1 && link.Ambiguous ? link.Inferred && resolved.Count == 1 : link.Inferred;
                AddOrMerge(model, new C4Relation(from.Fqn, to.Fqn, title, technology, kind,
                    Evidence: link.Evidence.Select(e => FragmentBridge.FormatEvidence(e)).ToList(), Inferred: inferred));
            }
        }

        // о несопоставленных событиях .NET уже сказал ModelBuilder («потребитель/издатель вне решения»)
        foreach (var u in match.Unmatched.Where(u => !Dotnet(u.Analyzer) && !result.Ignored.Contains(u.Require.Element)))
        {
            var element = result.Elements.GetValueOrDefault(u.Require.Element);
            var title = element?.Title ?? u.Require.Element;
            if (u.Require.Contract.Kind == WellKnownContracts.HttpRoute && element is not null && HttpPolicy.IsFrontend(element) && u.Candidates.Count == 0)
            {
                result.UnmatchedFrontendCalls.Add((title, PathOf(u.Require.Contract.Key)));
                continue;
            }
            result.Warnings.Add($"{title}: нет пары для {u.Require.Contract}" +
                                (u.Candidates.Count > 0 ? $" (кандидаты: {string.Join(", ", u.Candidates)})" : ""));
        }
        foreach (var w in match.WeakDropped.Where(w => !result.Ignored.Contains(w.Require.Element)))
        {
            var title = result.Elements.GetValueOrDefault(w.Require.Element)?.Title ?? w.Require.Element;
            var where = w.Require.Evidence.FirstOrDefault() is { } e ? $" ({e.File}{(e.Line > 0 ? ":" + e.Line : "")})" : "";
            var why = w.Candidates.Count == 0
                ? "нет операции"
                : "подходит нескольким: " + string.Join(", ", w.Candidates.Select(c => result.Elements.GetValueOrDefault(c)?.Title ?? c).Order(StringComparer.Ordinal));
            result.WeakDropped.Add((title, $"{PathOf(w.Require.Contract.Key)} — {why}{where}"));
        }
        foreach (var u in match.Unused.Where(u => !Dotnet(u.Analyzer) && !result.Ignored.Contains(u.Provide.Element)))
        {
            var title = result.Elements.GetValueOrDefault(u.Provide.Element)?.Title ?? u.Provide.Element;
            result.Warnings.Add($"{title}: {u.Provide.Contract} никому не нужен (нет подписчиков)");
        }
        // ручные связи — последними: найденная анализаторами и контрактами связь только получает подпись записи
        AddElementCalls(model, config, catalog, result, dotnetWarnings);
        return result;
    }

    /// <summary>
    /// calls сервисов и фронтов из реестра (v74): источник — элемент этого анализатора по записи, а для элементов .NET —
    /// только те связи, цель которых .NET не нашёл (<see cref="C4Model.PendingCalls"/>). Слияние — <see cref="Building.ConfiguredCalls"/>.
    /// </summary>
    private static void AddElementCalls(C4Model model, C4GenConfig config, IReadOnlyList<Resource> catalog, Result result,
        IReadOnlyCollection<string>? dotnetWarnings)
    {
        C4Element? Target(string reference)
        {
            if ((result.ByKey.GetValueOrDefault(reference) ?? model.Find(reference)) is { } known) return known;
            // элемент .NET по имени проекта (как в AliasIndex), иначе по id, если он один
            var byProject = model.ContainerOfProject
                .Where(kv => string.Equals(Path.GetFileNameWithoutExtension(kv.Key), reference, StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Value).Distinct().Take(2).ToList();
            if (byProject.Count == 1) return byProject[0];
            var byId = model.AllElements().Where(e => string.Equals(e.Id, reference, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            if (byId.Count == 1) return byId[0];
            // внешняя система или актор из реестра, которых ещё нет в модели (без .NET их никто не создал): как у uses — общий элемент
            if (ResourceElements.Declared(catalog).FirstOrDefault(r => string.Equals(r.Id, reference, StringComparison.OrdinalIgnoreCase)) is { } declared)
            {
                var fqn = model.ResourceIds.FirstOrDefault(x => string.Equals(x.Value, declared.Id, StringComparison.OrdinalIgnoreCase)).Key;
                return fqn is not null ? model.Find(fqn) : ResourceElements.Create(model, declared);
            }
            return null;
        }

        foreach (var element in config.ElementOverrides().Values.Distinct().Where(e => e.Calls.Count > 0))
        {
            if (!result.Configured.TryGetValue(element.Key, out var from)) continue;
            foreach (var link in element.Calls)
            {
                var to = Target(link.To.Trim());
                if (to is null)
                {
                    var warning = Building.ConfiguredCalls.NotFound(element, link.To.Trim());
                    if (dotnetWarnings is null || !dotnetWarnings.Contains(warning)) result.Warnings.Add(warning);
                    continue;
                }
                Building.ConfiguredCalls.Apply(model.Relations, from, to, link);
            }
        }

        if (dotnetWarnings is null) return;
        foreach (var (fromFqn, reference, title, warning) in model.PendingCalls)
        {
            if (model.Find(fromFqn) is not { } from || Target(reference) is not { } to) continue;
            Building.ConfiguredCalls.Apply(model.Relations, from, to, new ElementLink { To = reference, Title = title });
            result.Resolved.Add(warning);
        }
    }

    /// <summary>«GET /api/x/{}» → «/api/x/{}».</summary>
    private static string PathOf(string key)
    {
        var (_, segments) = ContractKeys.ParseHttp(key);
        return "/" + string.Join('/', segments);
    }

    // ================================================================== элементы

    /// <param name="landscape">
    /// .NET участвует: фронт без правила systems[] идёт в систему ландшафта по умолчанию — туда, куда его положил бы .NET.
    /// </param>
    private static void AddElements(C4Model model, C4GenConfig config, Fragment fragment, AnalyzerManifest? manifest, Result result, bool landscape)
    {
        var id = fragment.Analyzer.Id;
        var area = Ids.ToId(id);
        var systems = new List<string>();
        var placed = new HashSet<C4Element>(); // системы из systems[] (общие с другими анализаторами)
        var created = new List<(FragmentElement Source, C4Element Element)>();
        C4Element? defaultSystem = null;

        void Used(C4Element system)
        {
            if (!systems.Contains(system.Fqn)) systems.Add(system.Fqn);
        }

        C4Element DefaultSystem()
        {
            if (defaultSystem is not null) return defaultSystem;
            // своя система анализатора; заголовок и описание — из systems[] с тем же id, если она там описана
            if (config.Systems.FirstOrDefault(r => Ids.ToId(r.Id) == area) is { } described)
            {
                defaultSystem = SystemFor(described);
                defaultSystem.Solution ??= id;
                return defaultSystem;
            }
            defaultSystem = model.AddRoot(area, "system", manifest?.Name ?? id);
            defaultSystem.Solution = id;
            Used(defaultSystem);
            return defaultSystem;
        }

        // группы элемента — группы его единиц (модпак, рабочая область, солюшен с .esproj): по ним работают источники-солюшены
        var units = fragment.Units.ToDictionary(u => u.Id, StringComparer.Ordinal);
        var overrides = config.ElementOverrides();
        IReadOnlyList<string> GroupsOf(FragmentElement fe) => fe.Units
            .Select(u => units.GetValueOrDefault(u))
            .OfType<FragmentUnit>()
            .SelectMany(u => UnitGroups(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        SystemConfig? RuleOf(FragmentElement fe, ElementConfig? ec) => SystemPlacement.Rule(config, new PlacementSubject(
            fe.Title, GroupsOf(fe), fe.Tags.Contains("frontend"), fe.Metadata.GetValueOrDefault("path"),
            ec?.System is { Length: > 0 } forced ? forced : fe.Metadata.GetValueOrDefault("system")));

        // система ландшафта по умолчанию (как у .NET: id и заголовок — имя ландшафта) — общая
        C4Element LandscapeSystem()
        {
            var systemId = Ids.ToId(model.Title);
            var system = model.Roots.FirstOrDefault(r => r.Id == systemId && r.Kind == "system") ?? model.AddRoot(systemId, "system", model.Title);
            placed.Add(system);
            Used(system);
            return system;
        }

        // система из systems[]: уже созданная dotnet или другим анализатором — общая
        C4Element SystemFor(SystemConfig rule)
        {
            var systemId = Ids.ToId(rule.Id);
            var system = model.Roots.FirstOrDefault(r => r.Id == systemId && r.Kind == "system");
            if (system is null)
            {
                system = model.AddRoot(systemId, "system", rule.Title ?? rule.Id);
                system.Description = rule.Description;
                foreach (var tag in rule.Tags) system.Tags.Add(Ids.ToId(tag));
            }
            placed.Add(system);
            Used(system);
            return system;
        }

        // родители раньше детей: порядок фрагмента не гарантирован
        var pending = fragment.Elements.ToList();
        while (pending.Count > 0)
        {
            var progress = false;
            foreach (var fe in pending.ToList())
            {
                var ec = ConfigFor(overrides, fe, units);
                if (ec is not null) result.Resolved.Add($"elements: '{ec.Key}' не найден.");
                if (string.Equals(ec?.Kind?.Trim(), "ignore", StringComparison.OrdinalIgnoreCase)
                    || fe.Parent is not null && result.Ignored.Contains(fe.Parent))
                {
                    result.Ignored.Add(fe.Id);
                    pending.Remove(fe);
                    progress = true;
                    continue;
                }

                C4Element? parent = null;
                if (fe.Parent is not null && !result.Elements.TryGetValue(fe.Parent, out parent)) continue;

                var kind = KindOf(fe.C4);
                var localId = ec?.Id is { Length: > 0 } pinned ? Ids.ToId(pinned) : LocalId(fe);
                var topLevel = parent is null || parent.Parent is null && parent.Kind == "system";
                var rule = topLevel && kind is "system" or "container" or "component" ? RuleOf(fe, ec) : null;

                C4Element element;
                if (kind == "system" && rule is not null)
                {
                    // своя система анализатора совпала с systems[] — её содержимое уходит туда, сама она не рисуется
                    result.Elements[fe.Id] = SystemFor(rule);
                    pending.Remove(fe);
                    progress = true;
                    continue;
                }
                if (rule is not null) element = SystemFor(rule).AddChild(localId, kind, fe.Title);
                else if (parent is not null) element = parent.AddChild(localId, kind, fe.Title);
                else if (kind is "container" or "component")
                    element = (landscape && fe.Tags.Contains("frontend") && model.Title.Length > 0 ? LandscapeSystem() : DefaultSystem()).AddChild(localId, kind, fe.Title);
                else
                {
                    element = model.AddRoot(localId, kind, fe.Title);
                    if (kind == "system")
                    {
                        element.Solution = id;
                        Used(element);
                    }
                }
                // в общей системе файлы элемента всё равно в папке анализатора
                if (element.Parent is { } owner && placed.Contains(owner)) element.Solution = id;

                element.Technology = ec?.Technology is { Length: > 0 } pinnedTechnology ? pinnedTechnology : fe.Technology;
                element.Description = fe.Description;
                element.Tags.Add(area);
                if (!string.IsNullOrWhiteSpace(fe.Kind)) element.Tags.Add(Ids.ToId(fe.Kind));
                foreach (var tag in fe.Tags) element.Tags.Add(Ids.ToId(tag));
                foreach (var (key, value) in fe.Metadata) element.Metadata[Ids.ToId(key)] = value;
                if (ec is not null)
                {
                    if (!string.IsNullOrWhiteSpace(ec.Title)) element.Title = ec.Title;
                    if (!string.IsNullOrWhiteSpace(ec.Description)) element.Description = ec.Description;
                    foreach (var tag in ec.Tags) element.Tags.Add(Ids.ToId(tag));
                }
                result.Elements[fe.Id] = element;
                if (ec is not null) result.Configured.TryAdd(ec.Key, element);
                // id записи (как в реестре и в uses.to) — тоже ключ: «acme_portal» при имени проекта «acme-portal»
                foreach (var key in KeysOf(fe, units).Append(element.Title).Append(element.Id)) result.ByKey.TryAdd(key, element);
                model.ElementKeys[element.Fqn] = RegistryKeysOf(fe, units);
                created.Add((fe, element));
                pending.Remove(fe);
                progress = true;
            }
            if (progress) continue;
            foreach (var fe in pending) result.Warnings.Add($"{id}: элемент {fe.Id} пропущен — родитель {fe.Parent} не найден");
            break;
        }

        // фронт в общей системе — в солюшены бэка этой системы (как фронт .NET без солюшена): он виден во вью солюшена
        foreach (var (_, element) in created.Where(x => x.Element.Kind == "container" && x.Element.Tags.Contains("frontend")))
        {
            if (element.Parent is not { } system || !placed.Contains(system)) continue;
            var own = system.Children
                .Where(c => c != element && c.Kind == "container" && !c.Tags.Contains("frontend"))
                .SelectMany(c => c.AllSolutions.Append(c.OwningSolution ?? ""))
                .Where(s => s.Length > 0 && !string.Equals(s, id, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (own.Count == 0) continue;
            element.Solution = own[0];
            element.AllSolutions.UnionWith(own);
        }

        // своя «папка» анализатора — только если в ней что-то осталось
        var owned = systems.Where(fqn => model.Find(fqn) is { } s && s.DescendantsAndSelf().Any(e => string.Equals(e.Solution, id, StringComparison.OrdinalIgnoreCase))).ToList();
        if (owned.Count > 0) model.Solutions.Add((id, owned));
    }

    /// <summary>Все группы единицы (солюшены с .esproj, рабочая область); нет списка — основная.</summary>
    private static IEnumerable<string> UnitGroups(FragmentUnit unit)
    {
        if (unit.Groups.Count > 0) return unit.Groups;
        return unit.Group is { Length: > 0 } group ? new[] { group } : Array.Empty<string>();
    }

    /// <summary>Ключи привязки к реестру в порядке предпочтения для новой записи: имена единиц, путь, папка, id во фрагменте.</summary>
    private static List<string> RegistryKeysOf(FragmentElement fe, IReadOnlyDictionary<string, FragmentUnit> units)
    {
        var keys = fe.Units.Select(u => units.GetValueOrDefault(u)).OfType<FragmentUnit>().Select(u => u.Name).ToList();
        if (fe.Metadata.GetValueOrDefault("path") is { Length: > 0 } path) keys.Add(path);
        if (fe.Metadata.GetValueOrDefault("folder") is { Length: > 0 } folder) keys.Add(folder);
        keys.Add(fe.Id);
        return keys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Ключи, по которым элемент ищут в elements[…] и resources[].uses: id, путь, имя единицы, папка.</summary>
    private static IEnumerable<string> KeysOf(FragmentElement fe, IReadOnlyDictionary<string, FragmentUnit> units)
    {
        yield return fe.Id;
        if (fe.Metadata.GetValueOrDefault("path") is { Length: > 0 } path) yield return path;
        foreach (var unit in fe.Units.Select(u => units.GetValueOrDefault(u)).OfType<FragmentUnit>()) yield return unit.Name;
        if (fe.Metadata.GetValueOrDefault("folder") is { Length: > 0 } folder) yield return folder;
    }

    private static ElementConfig? ConfigFor(IReadOnlyDictionary<string, ElementConfig> overrides, FragmentElement fe, IReadOnlyDictionary<string, FragmentUnit> units)
    {
        foreach (var key in KeysOf(fe, units))
            if (overrides.TryGetValue(key, out var ec)) return ec;
        return null;
    }

    /// <summary>«factorio:logistics-core.data» с родителем «factorio:logistics-core» → data; без родителя — имя после «:».</summary>
    private static string LocalId(FragmentElement fe)
    {
        var raw = fe.Parent is not null && fe.Id.StartsWith(fe.Parent + ".", StringComparison.Ordinal)
            ? fe.Id[(fe.Parent.Length + 1)..]
            : fe.Id[(fe.Id.IndexOf(':') + 1)..];
        return Ids.ToId(raw);
    }

    private static string KindOf(string c4) => c4 switch
    {
        C4Levels.System => "system",
        C4Levels.Container => "container",
        C4Levels.Component => "component",
        C4Levels.Person => "actor",
        _ => "external_system",
    };

    // ================================================================== связи

    private static void AddRelations(C4Model model, C4GenConfig config, Fragment fragment, AnalyzerManifest? manifest, Result result)
    {
        var styles = manifest?.RelationKinds.ToDictionary(k => k.Id) ?? [];
        foreach (var r in fragment.Relations)
        {
            if (result.Ignored.Contains(r.From) || result.Ignored.Contains(r.To)) continue;
            var from = Resolve(model, config, r.From, result);
            var to = Resolve(model, config, r.To, result);
            if (from is null || to is null)
            {
                result.Warnings.Add($"{fragment.Analyzer.Id}: связь {r.From} → {r.To} пропущена — элемент не найден");
                continue;
            }
            var kind = RelationKindId(r.Kind);
            Register(model, kind, styles.GetValueOrDefault(r.Kind));
            AddOrMerge(model, new C4Relation(
                from.Fqn, to.Fqn, r.Title, r.Technology, kind, r.Description,
                r.Tags.Count == 0 ? null : r.Tags.Select(t => Ids.ToId(t)).ToList(),
                r.Evidence.Count == 0 ? null : r.Evidence.Select(e => FragmentBridge.FormatEvidence(e)).ToList(),
                r.Inferred));
        }
    }

    /// <summary>id элемента, «system:&lt;id&gt;» (система из systems[]) или «resource:&lt;id&gt;» — ресурс каталога (создаётся по каталогу, если его ещё нет).</summary>
    private static C4Element? Resolve(C4Model model, C4GenConfig config, string reference, Result result)
    {
        if (result.Elements.TryGetValue(reference, out var element)) return element;
        if (reference.StartsWith("system:", StringComparison.Ordinal))
        {
            var systemId = Ids.ToId(reference["system:".Length..]);
            return model.Roots.FirstOrDefault(r => r.Id == systemId && r.Kind == "system");
        }
        if (!reference.StartsWith("resource:", StringComparison.Ordinal)) return null;

        var resourceId = reference["resource:".Length..];
        var fqn = model.ResourceIds.FirstOrDefault(x => string.Equals(x.Value, resourceId, StringComparison.OrdinalIgnoreCase)).Key;
        if (fqn is not null) return model.Find(fqn);
        var resource = ResourceCatalog.Build(config.ResourceConfigs(), [], config.ResourceKinds)
            .FirstOrDefault(r => string.Equals(r.Id, resourceId, StringComparison.OrdinalIgnoreCase));
        return resource is null ? null : ResourceElements.Create(model, resource);
    }

    private static string RelationKindId(string kind) => Ids.ToId(kind);

    /// <summary>Вид связи → specification LikeC4 (стиль из манифеста).</summary>
    private static void Register(C4Model model, string kind, RelationKind? style)
    {
        if (model.RelationshipStyles.ContainsKey(kind)) return;
        var lines = new List<string>();
        if (style?.Color is { Length: > 0 } color) lines.Add($"color {color}");
        if (style?.Line is { Length: > 0 } line) lines.Add($"line {line}");
        if (style?.Head is { Length: > 0 } head) lines.Add($"head {head}");
        model.RelationshipStyles[kind] = lines;
    }

    /// <summary>
    /// HTTP-вызовы по контракту http.route — по тем же правилам, что фронты .NET в ModelBuilder:
    /// предоставляющий — шлюз (via — сервис за ним) или сам сервис (спека OpenAPI); фронт идёт к сервису через шлюз своей системы,
    /// если шлюз его пропускает; шлюз чужой системы при своих шлюзах — значит, вызов напрямую. Подпись связи — сервис.
    /// </summary>
    private sealed class HttpPolicy
    {
        private readonly Result result;
        private readonly List<C4Element> gateways;
        private readonly List<(C4Element Gateway, C4Element Service)> routes = [];

        public HttpPolicy(C4Model model, Result result, IReadOnlyList<Input> all)
        {
            this.result = result;
            gateways = model.AllElements().Where(IsGateway).ToList();
            foreach (var provide in all.SelectMany(i => i.Fragment.Provides))
            {
                if (provide.Contract.Kind != WellKnownContracts.HttpRoute || provide.Contract.Attribute("via") is not { Length: > 0 } via) continue;
                if (result.Elements.TryGetValue(provide.Element, out var gateway) && result.Elements.TryGetValue(via, out var service))
                    routes.Add((gateway, service));
            }
        }

        public static bool IsFrontend(C4Element e) => e.Tags.Contains("frontend");
        private static bool IsGateway(C4Element e) => e.Kind == "container" && e.Tags.Contains("gateway");

        private static C4Element Root(C4Element e)
        {
            while (e.Parent is not null) e = e.Parent;
            return e;
        }

        /// <summary>Шлюзы, через которые ходит фронт: своей системы, а если в ней шлюзов нет — любые.</summary>
        private List<C4Element> GatewaysFor(C4Element front)
        {
            var own = gateways.Where(g => Root(g) == Root(front)).ToList();
            return own.Count > 0 ? own : gateways;
        }

        /// <returns>Куда рисовать стрелку и какой сервис подписать.</returns>
        public (C4Element Target, C4Element Service) Route(ContractLink link, C4Element from, C4Element to)
        {
            var service = link.Via is { Length: > 0 } via && result.Elements.TryGetValue(via, out var behind) ? behind : to;
            if (!IsFrontend(from)) return (to, service);

            var candidates = GatewaysFor(from);
            if (IsGateway(to))
            {
                // шлюз чужой системы, а свои шлюзы есть — фронт ходит к сервису напрямую (API002 покажет обход)
                return candidates.Contains(to) || service == to ? (to, service) : (service, service);
            }
            var gateway = candidates.FirstOrDefault(g => routes.Any(r => r.Gateway == g && r.Service == to));
            return (gateway ?? to, service);
        }

        /// <summary>Несколько адресатов одного вызова: остаются те, что в системе фронта (если такие есть).</summary>
        public List<(ContractLink Link, C4Element From, C4Element To, string? Title, string? Technology)> PreferOwnSystem(
            List<(ContractLink Link, C4Element From, C4Element To, string? Title, string? Technology)> links)
        {
            var distinct = links.GroupBy(l => l.To).Select(g => g.First()).ToList();
            if (distinct.Count <= 1 || !IsFrontend(distinct[0].From)) return distinct;
            var own = distinct.Where(l => Root(l.To) == Root(l.From)).ToList();
            return own.Count > 0 ? own : distinct;
        }
    }

    // ================================================================== ресурсы

    /// <summary>
    /// Признаки ресурсов (пакет, адрес, строка подключения…) → ресурсы каталога оркестратора → связи.
    /// Тот же каталог и то же сопоставление, что у .NET: postgres из npm-пакета pg и из Npgsql — один элемент.
    /// Пакет без совпадения — обычная зависимость, о нём не предупреждаем; адрес и строка подключения — предупреждение.
    /// </summary>
    private static void AddResourceUses(C4Model model, IReadOnlyList<Resource> catalog, Fragment fragment, AnalyzerManifest? manifest, Result result)
    {
        var styles = manifest?.RelationKinds.ToDictionary(k => k.Id) ?? [];
        foreach (var uses in fragment.Resources.GroupBy(u => u.Element, StringComparer.Ordinal))
        {
            if (result.Ignored.Contains(uses.Key)) continue;
            if (!result.Elements.TryGetValue(uses.Key, out var from))
            {
                result.Warnings.Add($"{fragment.Analyzer.Id}: признак ресурса у {uses.Key} пропущен — элемент не найден");
                continue;
            }
            var hits = new List<(ResourceUse Use, Resource Resource, string How)>();
            foreach (var use in uses)
            {
                var matches = ResourceElements.Match(catalog, use.Signal).ToList();
                if (matches.Count == 0)
                {
                    if (use.Signal.Kind != ResourceSignal.Package)
                        result.Warnings.Add($"{from.Title}: {use.Signal.Kind} «{use.Signal.Value}» не похож ни на один ресурс каталога (elements[].find)");
                    continue;
                }
                foreach (var match in matches)
                foreach (var find in match.Resource.Finds)
                {
                    var matched = use.Signal.Kind switch
                    {
                        ResourceSignal.Package => find.By == ResourceFind.Package && ResourceCatalog.PackageMatches(use.Signal.Value, find.Value),
                        ResourceSignal.Url => find.By == ResourceFind.Section && find.Value.Length > 0 && Glob.IsMatch(use.Signal.Value, find.Value),
                        _ => false,
                    };
                    if (!matched) continue;
                    if (use.Evidence.Count == 0) result.FindPlaces.Add((find, from.Fqn));
                    foreach (var evidence in use.Evidence)
                        result.FindPlaces.Add((find, evidence.File + (evidence.Line > 0 ? $":{evidence.Line}" : "")));
                }
                hits.AddRange(matches.Select(m => (use, m.Resource, m.How)));
            }
            // общий OIDC не нужен, если узнан конкретный IdP (Keycloak и т. п.) — как у .NET
            if (hits.Any(h => h.Resource.Kind == ResourceKind.Identity && h.Resource.Id != "oidc"))
                hits.RemoveAll(h => h.Resource.Id == "oidc");

            foreach (var (use, resource, how) in hits)
            {
                var fqn = model.ResourceIds.FirstOrDefault(x => string.Equals(x.Value, resource.Id, StringComparison.OrdinalIgnoreCase)).Key;
                var to = fqn is not null ? model.Find(fqn)! : ResourceElements.Create(model, resource);
                var kind = RelationKindId(use.Relation);
                Register(model, kind, styles.GetValueOrDefault(use.Relation));
                var evidence = use.Evidence.Count > 0
                    ? use.Evidence.Select(e => FragmentBridge.FormatEvidence(e)).ToList()
                    : [$"{fragment.Analyzer.Id} — {how}"];
                var title = use.Title ?? (resource.Kind == ResourceKind.Identity
                    ? HttpPolicy.IsFrontend(from) ? "вход пользователя" : "проверка токенов"
                    : resource.Title);
                AddOrMerge(model, new C4Relation(from.Fqn, to.Fqn, title, resource.Technology, kind, Evidence: evidence));
            }
        }
    }

    /// <summary>
    /// uses акторов и calls внешних систем из реестра к элементам других анализаторов: актор → фронт, внешняя система → сервис.
    /// Тот же вид связи, что у .NET (ModelBuilder.AddResourceUses).
    /// </summary>
    private static void AddConfiguredUses(C4Model model, IReadOnlyList<Resource> catalog, Result result, IReadOnlyCollection<string>? dotnetWarnings)
    {
        foreach (var resource in catalog.Where(r => r.Uses.Count > 0))
        foreach (var reference in resource.Uses)
        {
            if (!result.ByKey.TryGetValue(reference, out var to)) continue;
            var warning = $"{resource.ConfigLabel}.uses: '{reference}' не найден.";
            if (dotnetWarnings is not null && !dotnetWarnings.Contains(warning)) continue; // .NET уже провёл эту связь
            if (resource.PerService && resource.Kind != ResourceKind.Actor)
            {
                // БД perService — от каждой копии (payments_db…), общей БД не создаём (решение 22.12)
                foreach (var copy in model.DatabaseResources.Where(x => string.Equals(x.Value, resource.Id, StringComparison.OrdinalIgnoreCase))
                             .Select(x => model.Find(x.Key)).OfType<C4Element>())
                    Building.ConfiguredCalls.Apply(model.Relations, copy, to,
                        new ElementLink { To = reference, Title = resource.UseTitles.GetValueOrDefault(reference) });
                result.Resolved.Add(warning);
                continue;
            }
            var fqn = model.ResourceIds.FirstOrDefault(x => string.Equals(x.Value, resource.Id, StringComparison.OrdinalIgnoreCase)).Key;
            var from = fqn is not null ? model.Find(fqn)! : ResourceElements.Create(model, resource);
            if (from == to) continue;
            if (resource.Kind == ResourceKind.Actor)
                AddOrMerge(model, new C4Relation(from.Fqn, to.Fqn, resource.UseTitle(reference), Evidence: ["c4gen.json"]));
            else
                Building.ConfiguredCalls.Apply(model.Relations, from, to,
                    new ElementLink { To = reference, Title = resource.UseTitles.GetValueOrDefault(reference) });
            result.Resolved.Add(warning);
        }
    }

    // ================================================================== слияние

    /// <summary>
    /// Одна стрелка на пару элементов и вид связи — как у .NET (RelationAccumulator): подписи и технологии через запятую,
    /// доказательства вместе, догадка — только если догадками были все. Так связи разных анализаторов
    /// (и контрактов) с одним элементом не дублируются на схеме.
    /// </summary>
    internal static void AddOrMerge(C4Model model, C4Relation relation)
    {
        var index = model.Relations.FindIndex(r => r.Source == relation.Source && r.Target == relation.Target && r.Kind == relation.Kind);
        if (index < 0)
        {
            model.Relations.Add(relation);
            return;
        }
        var existing = model.Relations[index];
        static string? Join(string? a, string? b)
        {
            var parts = new[] { a, b }.SelectMany(x => (x ?? "").Split(", ", StringSplitOptions.RemoveEmptyEntries)).Distinct(StringComparer.Ordinal).ToList();
            return parts.Count == 0 ? null : string.Join(", ", parts);
        }
        var inferred = existing.Inferred && relation.Inferred;
        var tags = (existing.Tags ?? []).Concat(relation.Tags ?? []).Distinct(StringComparer.Ordinal).Where(t => inferred || t != "inferred").ToList();
        var evidence = (existing.Evidence ?? []).Concat(relation.Evidence ?? []).Distinct(StringComparer.Ordinal).ToList();
        model.Relations[index] = existing with
        {
            Title = Join(existing.Title, relation.Title),
            Technology = Join(existing.Technology, relation.Technology),
            Description = existing.Description ?? relation.Description,
            Tags = tags.Count == 0 ? null : tags,
            Evidence = evidence.Count == 0 ? null : evidence,
            Inferred = inferred,
        };
    }

    // ================================================================== находки

    private static void AddFindings(Fragment fragment, AnalyzerManifest? manifest, Result result)
    {
        foreach (var f in fragment.Findings)
        {
            var rule = manifest?.Rules.FirstOrDefault(r => string.Equals(r.Id, f.RuleId, StringComparison.OrdinalIgnoreCase));
            var known = QualityRules.Find(f.RuleId);
            result.Findings.Add(new Finding
            {
                RuleId = f.RuleId,
                Category = rule?.Category ?? known?.Category ?? fragment.Analyzer.Id,
                Title = rule?.Title ?? known?.Title ?? f.RuleId,
                Severity = Enum.TryParse<Severity>(f.Severity, out var severity) ? severity : Severity.Warning,
                Message = f.Message,
                Subject = f.Subject,
                Element = f.Element is not null && result.Elements.TryGetValue(f.Element, out var element) ? element.Fqn : null,
                File = f.File,
                Line = f.Line,
                Evidence = f.Evidence,
                Fix = rule?.Fix ?? known?.Fix ?? "",
                HelpUrl = f.HelpUrl,
                Key = $"{fragment.Analyzer.Id}|{f.Key}",
                Analyzer = fragment.Analyzer.Id,
            });
        }
    }
}
