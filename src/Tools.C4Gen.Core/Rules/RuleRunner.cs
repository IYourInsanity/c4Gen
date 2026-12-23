using System.Text;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Rules;

/// <summary>
/// Правила проекта в конвейере:
/// <list type="number">
/// <item>первый проход (<see cref="Declare"/>) — до построения модели .NET: override и classify_messages → <see cref="RuleDirectives"/>;</item>
/// <item>второй проход (<see cref="Run"/>) — по снимку: связи, контракты, элементы → фрагмент «rules», он идёт в слияние последним;</item>
/// <item>после слияния — поправки: unrelate, tag, describe (<see cref="RulesRun.ApplyCorrections"/>).</item>
/// </list>
/// </summary>
public static class RuleRunner
{
    public const string AnalyzerId = "rules";
    public const string ElementPrefix = AnalyzerId + ":";

    /// <summary>Файл правил на диске: имя для отчётов, полный путь и метаданные из блока script.</summary>
    public sealed record RuleFileInfo(string Name, string FullPath, ScriptHeader Header, IReadOnlyList<ScriptProblem> Problems)
    {
        public bool Disabled => !Header.Enabled;

        /// <summary>
        /// Участвует в генерации модели. Скрипт с ошибкой в метаданных тоже попадает в прогон: он не выполнится,
        /// но ошибка со строкой будет видна в отчёте, а не потеряется молча.
        /// </summary>
        public bool Generates => Header.Enabled && (Problems.Count > 0 || Header.Type == ScriptType.Model);
    }

    /// <summary>Все файлы правил по rules.files, в том числе выключенные, — для списка в Desktop.</summary>
    public static List<RuleFileInfo> ListFiles(RulesConfig config, string baseDir, string rootDir) =>
        config.Files
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .SelectMany(m => RuleGlob.Files(baseDir, m))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f => !f.EndsWith(".d.lua", StringComparison.OrdinalIgnoreCase)) // аннотации LuaLS (c4gen.d.lua) — не правило
            .Order(StringComparer.OrdinalIgnoreCase)
            .Select(f => Info(NameOf(f, rootDir), f))
            .ToList();

    private static RuleFileInfo Info(string name, string fullPath)
    {
        string code;
        try
        {
            code = File.ReadAllText(fullPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new RuleFileInfo(name, fullPath, ScriptHeaderReader.Read(name, "").Header, new[] { new ScriptProblem(1, "файл не прочитан: " + ex.Message) });
        }
        var read = ScriptHeaderReader.Read(name, code);
        return new RuleFileInfo(name, fullPath, read.Header, read.Problems);
    }

    /// <param name="baseDir">Папка c4gen.json: от неё считаются маски rules.files.</param>
    /// <param name="rootDir">Папка профиля: от неё — имена файлов в отчётах и доказательствах.</param>
    /// <param name="only">
    /// rules test --only: имя файла без .lua (можно с папкой: messaging/events) или маска. Выключенные тоже — чтобы проверить перед включением.
    /// </param>
    public static List<RuleFile> FindFiles(RulesConfig config, string baseDir, string rootDir, string? only = null) =>
        ListFiles(config, baseDir, rootDir)
            .Where(f => only is null ? f.Generates : IsAsked(f, only) && (f.Problems.Count > 0 || f.Header.Type == ScriptType.Model))
            .Select(f => new RuleFile(f.Name, File.ReadAllText(f.FullPath)))
            .ToList();

    private static bool IsAsked(RuleFileInfo file, string only)
    {
        var asked = only.Replace('\\', '/');
        var path = "/" + file.Name[..^Path.GetExtension(file.Name).Length];
        return path.EndsWith("/" + asked, StringComparison.OrdinalIgnoreCase)
               || RuleGlob.IsMatch(Path.GetFileName(file.FullPath), only)
               || RuleGlob.IsMatch(file.Name, only);
    }

    public static string NameOf(string file, string rootDir)
    {
        var relative = Path.GetRelativePath(rootDir, file);
        return (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? file : relative).Replace('\\', '/');
    }

    /// <summary>Заготовки rules new --from: примеры из docs/rules/examples (встроены в сборку).</summary>
    public static readonly string[] Templates = ["grpc", "grpc-sdk", "yarp", "endpoints", "events", "manual"];

    /// <summary>Текст заготовки: пример по имени или пустое правило.</summary>
    public static string Template(string? from, string name)
    {
        var key = string.IsNullOrWhiteSpace(from) ? "blank" : from.Trim();
        var text = RuleHost.Resource($"Tools.C4Gen.Rules.examples.{key}.lua")
                   ?? throw new Engine.C4GenException($"rules new: заготовки «{from}» нет. Есть: {string.Join(", ", Templates)}.");
        return text.Replace("{name}", name, StringComparison.Ordinal);
    }

    /// <summary>Папка правил по первой маске rules.files (.c4gen/rules) от папки c4gen.json.</summary>
    public static string RulesDir(RulesConfig config, string baseDir)
    {
        var mask = config.Files.FirstOrDefault(m => !string.IsNullOrWhiteSpace(m)) ?? RulesConfig.DefaultFiles;
        return RuleGlob.Root(baseDir, mask);
    }

    /// <summary>Папки, за которыми следит rules test --watch: корни всех масок rules.files.</summary>
    public static IEnumerable<string> WatchDirs(RulesConfig config, string baseDir) =>
        config.Files.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => RuleGlob.Root(baseDir, m)).Distinct(StringComparer.OrdinalIgnoreCase);

    /// <summary>Условие «ключ=маска;ключ_not=маска1,маска2» (rules facts --where, панель «Факты» в Desktop).</summary>
    public sealed record WhereCondition(string Key, bool Negate, IReadOnlyList<string> Masks);

    public static List<WhereCondition> ParseWhere(string? where)
    {
        var list = new List<WhereCondition>();
        foreach (var part in (where ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) throw new Engine.C4GenException($"условие «{part}» — нужно ключ=маска (file_not=**/obj/**).");
            var key = part[..eq].Trim();
            if (!key.All(c => char.IsLetterOrDigit(c) || c == '_')) throw new Engine.C4GenException($"ключ «{key}» — только буквы, цифры и _.");
            var masks = part[(eq + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(m => m.Trim('"')).ToList();
            var negate = key.EndsWith("_not", StringComparison.Ordinal);
            list.Add(new WhereCondition(negate ? key[..^4] : key, negate, masks));
        }
        return list;
    }

    /// <summary>Подходит ли значение полей условию (как where в правилах: любая маска — совпало; _not — ни одна).</summary>
    public static bool Matches(IReadOnlyList<WhereCondition> conditions, Func<string, IEnumerable<string?>> field) =>
        conditions.All(c =>
        {
            var hit = field(c.Key).OfType<string>().Any(text => c.Masks.Any(m => RuleGlob.IsMatch(text, m)));
            return c.Negate ? !hit : hit;
        });

    private static string Lua(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n").Replace("\r", "") + "\"";

    /// <summary>Выборка для правила: facts.grpc_client:where { file_not = { "**/obj/**" } }.</summary>
    public static string FactsSnippet(string kind, string? where)
    {
        var name = kind.Trim();
        var conditions = ParseWhere(where)
            .Select(c => $"{c.Key}{(c.Negate ? "_not" : "")} = {{ {string.Join(", ", c.Masks.Select(Lua))} }}")
            .ToList();
        var selection = name.All(ch => char.IsLetterOrDigit(ch) || ch == '_') ? $"facts.{name}" : $"facts[{Lua(name)}]";
        return selection + (conditions.Count > 0 ? $":where {{ {string.Join(", ", conditions)} }}" : "");
    }

    /// <summary>
    /// Правило из командной строки для rules facts: show(facts["вид"]:where{…}, limit). Условие — «ключ=маска;ключ=маска1,маска2».
    /// </summary>
    public static RuleFile FactsQuery(string? kind, string? where, int limit)
    {
        if (string.IsNullOrWhiteSpace(kind)) return new RuleFile("rules-facts", "show(facts.all:group(\"kind\"), 200)");
        try
        {
            return new RuleFile("rules-facts", $"show({FactsSnippet(kind, where)}, {Math.Max(1, limit)})");
        }
        catch (Engine.C4GenException ex)
        {
            throw new Engine.C4GenException("rules facts: " + ex.Message);
        }
    }

    public static RuleLimits Limits(RulesConfig config) => new() { Timeout = TimeSpan.FromSeconds(config.TimeoutSeconds) };

    /// <summary>Первый проход: объявления каждого файла → directives. Ошибки здесь молчат — их покажет второй проход.</summary>
    public static List<RuleFileResult> Declare(IReadOnlyList<RuleFile> files, RuleDirectives directives, RuleLimits limits, CancellationToken ct = default)
    {
        var empty = new RuleSnapshot();
        var results = new List<RuleFileResult>();
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var result = RuleHost.Run(empty, file, limits, declare: true, ct);
            results.Add(result);
            if (result.Error is not null) continue;
            foreach (var (name, at) in result.Overrides)
            {
                directives.Overrides.Add(name);
                directives.Declared.Add(($"override {name}", at));
            }
            directives.DomainMessages.AddRange(result.DomainMessages);
            directives.IntegrationMessages.AddRange(result.IntegrationMessages);
            if (result.DomainMessages.Count > 0)
                directives.Declared.AddRange(result.Declarations.Where(d => d.What.StartsWith("classify", StringComparison.Ordinal)));
        }
        return results;
    }

    public static RulesRun Run(RuleSnapshot snapshot, IReadOnlyList<RuleFile> files, TimeSpan timeout, CancellationToken ct = default) =>
        Run(snapshot, files, new RuleLimits { Timeout = timeout }, null, ct);

    /// <param name="declared">Итог первого прохода: его объявления попадают в отчёт файла.</param>
    public static RulesRun Run(RuleSnapshot snapshot, IReadOnlyList<RuleFile> files, RuleLimits limits, IReadOnlyList<RuleFileResult>? declared,
        CancellationToken ct = default)
    {
        var run = new RulesRun(snapshot);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var result = RuleHost.Run(snapshot, file, limits, declare: false, ct);
            if (result.Error is null && declared?.FirstOrDefault(d => d.Name == file.Name) is { Error: null } first)
            {
                result.Declarations.AddRange(first.Declarations);
                result.Overrides.AddRange(first.Overrides);
            }
            CheckOverride(result);
            run.Files.Add(result);
        }
        return run;
    }

    private static readonly System.Text.RegularExpressions.Regex OverrideCall = new(
        @"^[ \t]*override[ \t]*(?:\([ \t]*)?(?:""(?<one>[^""]*)""|'(?<one>[^']*)'|\{(?<many>[^}]*)\})",
        System.Text.RegularExpressions.RegexOptions.Multiline);

    private static readonly System.Text.RegularExpressions.Regex Quoted = new(@"""([^""]*)""|'([^']*)'");

    /// <summary>
    /// Какие связки выключает файл (override "x", override { "a", "b" }) — по тексту, без запуска: метка в списке правил Desktop.
    /// Закомментированные строки не считаются.
    /// </summary>
    public static IReadOnlyList<string> OverridesIn(string code)
    {
        var names = new List<string>();
        foreach (System.Text.RegularExpressions.Match m in OverrideCall.Matches(code))
        {
            if (m.Groups["one"].Success) names.Add(m.Groups["one"].Value);
            else
                foreach (System.Text.RegularExpressions.Match q in Quoted.Matches(m.Groups["many"].Value))
                    names.Add(q.Groups[1].Success ? q.Groups[1].Value : q.Groups[2].Value);
        }
        return names.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>
    /// override, который ничего не заменил, — ошибка (0.7.22): связка выключена, правило не дало ни связей, ни контрактов,
    /// и схема с ним хуже, чем без него. Файл не применяется, как при любой ошибке.
    /// </summary>
    internal static void CheckOverride(RuleFileResult result)
    {
        if (result.Error is not null || result.Overrides.Count == 0 || result.Replaces) return;
        var names = result.OverrideNames;
        var what = string.Join("; ", names.Select(n => RuleDirectives.Switches.TryGetValue(n, out var d) ? $"{n} — {d}" : n));
        result.Error = $"{result.Overrides[0].At}: override {string.Join(", ", names)} — встроенная связка выключена ({what}), " +
                       "а правило дало 0 связей и контрактов: схема с ним хуже, чем без него. " +
                       "Уберите override или проверьте выборку правила через show(…).";
        result.EmptyOverride = true;
        result.Elements.Clear();
        result.Corrections.Clear();
    }

    /// <summary>
    /// override и classify_messages для контрактов других анализаторов (через границу экосистем): выключенная связка
    /// не должна прийти и оттуда. Фрагмент правил не трогается.
    /// </summary>
    public static void ApplyDirectives(RuleDirectives d, IEnumerable<Fragment> fragments)
    {
        if (d.IsEmpty) return;
        foreach (var f in fragments.Where(f => !string.Equals(f.Analyzer.Id, AnalyzerId, StringComparison.OrdinalIgnoreCase)))
        {
            var dotnet = string.Equals(f.Analyzer.Id, FragmentBridge.AnalyzerId, StringComparison.OrdinalIgnoreCase);
            var fronts = f.Elements.Where(e => e.Tags.Contains("frontend", StringComparer.OrdinalIgnoreCase)).Select(e => e.Id).ToHashSet(StringComparer.Ordinal);

            bool Off(Contract c) =>
                c.Kind == WellKnownContracts.GrpcMethod && d.Off(RuleDirectives.Grpc)
                || c.Kind == WellKnownContracts.MessageTopic && (d.Off(RuleDirectives.Messaging) || d.IsDomain(c.Key));

            f.Provides.RemoveAll(p => Off(p.Contract)
                                      || dotnet && d.Off(RuleDirectives.Yarp) && p.Contract.Kind == WellKnownContracts.HttpRoute
                                                && p.Contract.Attribute(ContractAttributes.Via) is { Length: > 0 });
            f.Requires.RemoveAll(r => Off(r.Contract)
                                      || d.Off(RuleDirectives.FrontendLiterals) && r.Contract.Kind == WellKnownContracts.HttpRoute
                                         && (dotnet
                                             ? r.Evidence.Any(e => e.What == nameof(FactKind.FrontendCall))
                                             : fronts.Contains(r.Element) && r.Contract.Attribute("spec") is null));
        }
    }

    /// <summary>«GET /api/x», «* /api/x», «/api/x» → нормализованный ключ http.route.</summary>
    internal static string HttpKey(string key)
    {
        var trimmed = key.Trim();
        var space = trimmed.IndexOf(' ');
        return space > 0 && !trimmed.StartsWith('/')
            ? ContractKeys.HttpRoute(trimmed[..space], trimmed[(space + 1)..].Trim())
            : ContractKeys.HttpRoute(null, trimmed);
    }
}

/// <summary>Итог прогона всех правил: по файлу — время, связи, контракты, поправки, ключи без пары, вывод show/print, ошибки.</summary>
public sealed class RulesRun(RuleSnapshot snapshot)
{
    public RuleSnapshot Snapshot { get; } = snapshot;
    public List<RuleFileResult> Files { get; } = [];
    public bool HasErrors => Files.Any(f => f.Error is not null);
    /// <summary>Предупреждения поправок (unrelate ничего не убрал, элемент не найден) — после <see cref="ApplyCorrections"/>.</summary>
    public List<string> CorrectionWarnings { get; } = [];

    private IEnumerable<RuleFileResult> Applied => Files.Where(f => f.Error is null);

    /// <summary>Фрагмент «rules»: связи, контракты, элементы; первое доказательство — само правило (файл:строка).</summary>
    public Fragment ToFragment(string version)
    {
        var fragment = new Fragment { Analyzer = new AnalyzerRef { Id = RuleRunner.AnalyzerId, Version = version } };
        foreach (var file in Applied)
        {
            foreach (var e in file.Elements)
            {
                var element = new FragmentElement
                {
                    Id = RuleRunner.ElementPrefix + e.Id,
                    C4 = e.C4,
                    Title = e.Title,
                    Parent = e.Parent,
                    Technology = e.Technology,
                    Description = e.Description,
                    Tags = e.Tags.ToList(),
                };
                element.Metadata["rule"] = e.At;
                fragment.Elements.Add(element);
            }

            foreach (var r in file.Relations)
            {
                fragment.Relations.Add(new FragmentRelation
                {
                    From = r.From,
                    To = r.To,
                    Kind = r.Kind,
                    Title = r.Title,
                    Technology = r.Technology,
                    Description = r.Description,
                    Inferred = r.Inferred,
                    Evidence = WithRule(r.At, r.Evidence),
                    Metadata = { ["rule"] = r.At },
                });
            }

            foreach (var c in file.Contracts)
            {
                var key = c.Kind == WellKnownContracts.HttpRoute ? RuleRunner.HttpKey(c.Key) : c.Key;
                var contract = new Contract(c.Kind, key) { Attributes = new Dictionary<string, string>(c.Attributes, StringComparer.Ordinal) };
                if (c.Provide)
                    fragment.Provides.Add(new ContractProvide { Element = c.Element, Contract = contract, Evidence = WithRule(c.At, c.Evidence) });
                else
                    fragment.Requires.Add(new ContractRequire
                    {
                        Element = c.Element,
                        Contract = contract,
                        Relation = c.Relation ?? "uses",
                        Title = c.Title,
                        Inferred = c.Inferred,
                        Evidence = WithRule(c.At, c.Evidence),
                    });
            }
        }
        return fragment;
    }

    private static List<EvidenceRef> WithRule(string at, IEnumerable<EvidenceRef> evidence)
    {
        var list = new List<EvidenceRef> { RuleEvidence(at) };
        list.AddRange(evidence);
        return list;
    }

    /// <summary>«.c4gen/rules/grpc.lua:7» → доказательство «файл:строка — правило».</summary>
    internal static EvidenceRef RuleEvidence(string at)
    {
        var colon = at.LastIndexOf(':');
        return colon > 0 && int.TryParse(at[(colon + 1)..], out var line)
            ? new EvidenceRef(at[..colon], line, "правило")
            : new EvidenceRef(at, 0, "правило");
    }

    /// <summary>Есть что применить после слияния.</summary>
    public bool HasCorrections => Applied.Any(f => f.Corrections.Count > 0);

    /// <summary>
    /// Поправки после слияния: unrelate (маски по заголовку, id, fqn; resource:&lt;id&gt;; ref элемента), tag, describe.
    /// </summary>
    /// <param name="byRef">ref → элемент модели (результат слияния: dotnet:&lt;fqn&gt;, id фрагментов, rules:&lt;id&gt;).</param>
    public void ApplyCorrections(C4Model model, IReadOnlyDictionary<string, C4Element>? byRef)
    {
        var byFqn = model.AllElements().GroupBy(e => e.Fqn, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        C4Element? Resolve(string reference)
        {
            if (byRef is not null && byRef.TryGetValue(reference, out var e)) return e;
            return reference.StartsWith(FragmentBridge.AnalyzerId + ":", StringComparison.Ordinal)
                ? byFqn.GetValueOrDefault(reference[(FragmentBridge.AnalyzerId.Length + 1)..])
                : null;
        }
        bool Matches(string fqn, string mask)
        {
            if (mask.StartsWith("resource:", StringComparison.Ordinal))
                return model.ResourceIds.TryGetValue(fqn, out var id) && RuleGlob.IsMatch(id, mask["resource:".Length..]);
            if (Resolve(mask) is { } exact) return exact.Fqn == fqn;
            if (!byFqn.TryGetValue(fqn, out var e)) return RuleGlob.IsMatch(fqn, mask);
            return RuleGlob.IsMatch(e.Title, mask) || RuleGlob.IsMatch(e.Id, mask) || RuleGlob.IsMatch(e.Fqn, mask);
        }

        foreach (var file in Applied)
        foreach (var c in file.Corrections)
        {
            switch (c.Kind)
            {
                case "unrelate":
                    var removed = model.Relations.RemoveAll(r =>
                        (c.From is null || Matches(r.Source, c.From))
                        && (c.To is null || Matches(r.Target, c.To))
                        && (c.RelationKind is null || RuleGlob.IsMatch(r.Kind ?? "", c.RelationKind)));
                    file.Removed[c.At] = file.Removed.GetValueOrDefault(c.At) + removed;
                    if (removed == 0)
                        CorrectionWarnings.Add($"Правило {c.At}: unrelate ничего не убрал (from = {c.From ?? "*"}, to = {c.To ?? "*"}" +
                                               (c.RelationKind is null ? ")" : $", kind = {c.RelationKind})"));
                    break;
                case "tag" or "describe":
                    if (c.Element is null || Resolve(c.Element) is not { } element)
                    {
                        CorrectionWarnings.Add($"Правило {c.At}: {c.Kind} — элемент {c.Element} не найден в модели");
                        break;
                    }
                    if (c.Kind == "tag") element.Tags.Add(Ids.ToId(c.Text ?? ""));
                    else element.Description = c.Text;
                    break;
            }
        }
    }

    /// <summary>Для вкладки «Проблемы»: ошибки правил, warn(), пустые поправки.</summary>
    public IEnumerable<string> Warnings()
    {
        foreach (var file in Files)
        {
            if (file.EmptyOverride) yield return $"Правило {file.Error}";
            else if (file.Error is not null) yield return $"Правило {file.Name} не применено: {file.Error}";
            foreach (var o in file.Output.Where(o => o.Kind == "warn")) yield return $"Правило {o.At}: {o.Text}";
        }
        foreach (var w in CorrectionWarnings) yield return w;
    }

    /// <summary>Файлы, которые ничего не дали: без связей, контрактов, элементов, поправок и объявлений (DIAG014).</summary>
    public IEnumerable<RuleFileResult> Empty() => Applied.Where(f => !f.Produced);

    /// <summary>Отчёт rules test: по каждому файлу — время, связи, контракты, поправки, ключи без пары, вывод, ошибки.</summary>
    public string Render(int maxKeys = 15)
    {
        var titles = Snapshot.Elements.GroupBy(e => e.Ref, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().Title, StringComparer.Ordinal);
        foreach (var e in Files.SelectMany(f => f.Elements)) titles.TryAdd(RuleRunner.ElementPrefix + e.Id, e.Title);
        string Title(string reference) => titles.GetValueOrDefault(reference) ?? reference;
        var before = Snapshot.Relations.Select(r => (r.From, r.To, Kind: r.Kind ?? "")).ToHashSet();

        var sb = new StringBuilder();
        if (Files.Count == 0) sb.AppendLine("Файлов правил нет (rules.files, по умолчанию .c4gen/rules/**/*.lua). Начать: c4gen rules init.");
        foreach (var file in Files)
        {
            var status = file.EmptyOverride ? "ОШИБКА: override без результата"
                : file.Error is not null ? "ОШИБКА" : file.Produced ? "ok" : "ничего не дало";
            sb.AppendLine($"── {file.Name} · {file.Elapsed.TotalMilliseconds:0} мс · {status}");
            if (file.Error is not null) sb.AppendLine($"   ✗ {file.Error}");

            foreach (var (what, at) in file.Declarations) sb.AppendLine($"   объявлено: {what}  ({at})");
            foreach (var e in file.Elements) sb.AppendLine($"   + элемент {e.Title} [{e.C4}]" + (e.Parent is null ? "" : $" в {Title(e.Parent)}") + $"  ({e.At})");

            var relations = file.Relations
                .GroupBy(r => (r.From, r.To, r.Kind))
                .Select(g => (g.Key, Titles: g.Select(r => r.Title).OfType<string>().Distinct(StringComparer.Ordinal).ToList(), g.First().Inferred, g.First().At))
                .ToList();
            var added = relations.Count(r => !before.Contains((r.Key.From, r.Key.To, r.Key.Kind)));
            var merged = relations.Count - added;
            if (relations.Count > 0)
                sb.AppendLine($"   связи: добавлено {added}" + (merged > 0 ? $", уже были (дополнены доказательствами) {merged}" : ""));
            foreach (var (key, names, inferred, at) in relations)
            {
                var mark = before.Contains((key.From, key.To, key.Kind)) ? "=" : "+";
                var label = names.Count == 0 ? "" : " «" + string.Join(", ", names.Take(5)) + (names.Count > 5 ? $", … ещё {names.Count - 5}" : "") + "»";
                sb.AppendLine($"   {mark} {Title(key.From)} → {Title(key.To)} [{key.Kind}{(inferred ? ", догадка" : "")}]{label}  ({at})");
            }

            foreach (var group in file.Contracts.GroupBy(c => (c.Provide, c.Element, c.Kind)))
            {
                var keys = group.Select(c => c.Key).Distinct(StringComparer.Ordinal).ToList();
                sb.AppendLine($"   {(group.Key.Provide ? "provide" : "need")} {group.Key.Kind} · {Title(group.Key.Element)}: {Keys(keys, maxKeys)}  ({group.First().At})");
            }

            foreach (var c in file.Corrections)
            {
                sb.AppendLine(c.Kind switch
                {
                    "unrelate" => $"   − unrelate from={c.From ?? "*"} to={c.To ?? "*"}" + (c.RelationKind is null ? "" : $" kind={c.RelationKind}") +
                                  (file.Removed.TryGetValue(c.At, out var n) ? $": убрано {n}" : "") + $"  ({c.At})",
                    "tag" => $"   # {Title(c.Element ?? "")}: тег {c.Text}  ({c.At})",
                    _ => $"   ✎ {Title(c.Element ?? "")}: описание  ({c.At})",
                });
            }

            foreach (var link in file.Links)
            {
                sb.Append($"   link {link.At}: связано пар {link.Linked}");
                if (link.NoOwner > 0) sb.Append($", без владельца {link.NoOwner}");
                if (link.Self > 0) sb.Append($", сам с собой {link.Self}");
                sb.AppendLine();
                if (link.UnmatchedFrom.Count > 0) sb.AppendLine($"     from без пары ({link.UnmatchedFrom.Count}): {Keys(link.UnmatchedFrom, maxKeys)}");
                if (link.UnmatchedTo.Count > 0) sb.AppendLine($"     to без пары ({link.UnmatchedTo.Count}): {Keys(link.UnmatchedTo, maxKeys)}");
            }

            foreach (var o in file.Output)
            {
                var text = o.Text.Replace("\n", "\n     ");
                sb.AppendLine(o.Kind switch
                {
                    "show" => $"   show {o.At}: {text}",
                    "warn" => $"   ! {o.At}: {text}",
                    _ => $"   {o.At}: {text}",
                });
            }
            sb.AppendLine();
        }
        foreach (var w in CorrectionWarnings) sb.AppendLine("! " + w);
        var errors = Files.Count(f => f.Error is not null);
        sb.AppendLine($"Итого: файлов {Files.Count}, с ошибками {errors}, связей {Applied.Sum(f => f.Relations.Count)}, " +
                      $"контрактов {Applied.Sum(f => f.Contracts.Count)}, поправок {Applied.Sum(f => f.Corrections.Count)}.");
        return sb.ToString();
    }

    private static string Keys(IReadOnlyList<string> keys, int max) =>
        string.Join(", ", keys.Take(max)) + (keys.Count > max ? $", … ещё {keys.Count - max}" : "");
}
