using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Orchestration;

/// <summary>Связь, построенная по контракту: требующий нашёл предоставляющего (возможно, в другом анализаторе).</summary>
public sealed record ContractLink(
    string From,
    string To,
    string Relation,
    Contract Contract,
    string RequiredBy,
    string ProvidedBy,
    bool Inferred,
    bool Ambiguous,
    string? Title,
    // предоставляющий — шлюз, а это сервис за ним (attributes.via)
    string? Via,
    int Score,
    IReadOnlyList<EvidenceRef> Evidence,
    // id анализаторов сторон: связи dotnet ↔ dotnet строит ModelBuilder, а контракты правил (rules) на тех же элементах — нет
    string RequiredIn = "",
    string ProvidedIn = "");

/// <summary>Требование без пары (или с несколькими кандидатами при ambiguity = skip).</summary>
public sealed record UnmatchedRequire(string Analyzer, ContractRequire Require, IReadOnlyList<string> Candidates);

/// <summary>
/// Слабое требование (строка, похожая на путь), отброшенное без связи: ничего не подошло (кандидатов нет)
/// или подошли разные сервисы (кандидаты перечислены) — строка не вызов, а угадывать адресат нельзя.
/// </summary>
public sealed record WeakDrop(string Analyzer, ContractRequire Require, IReadOnlyList<string> Candidates);

/// <summary>Предоставленное событие, на которое никто не подписан (только для видов «издатель → подписчик»).</summary>
public sealed record UnusedProvide(string Analyzer, ContractProvide Provide);

public sealed class MatchResult
{
    public List<ContractLink> Links { get; } = [];
    public List<UnmatchedRequire> Unmatched { get; } = [];
    public List<UnusedProvide> Unused { get; } = [];
    /// <summary>Слабые требования (строки, похожие на путь) без связи: в модель не попадают, в diagnose — DIAG013.</summary>
    public List<WeakDrop> WeakDropped { get; } = [];

    /// <summary>Связи, слитые по (откуда, куда, вид): названия через запятую, доказательства вместе — как на схеме.</summary>
    public IEnumerable<ContractLink> Merged() =>
        Links.GroupBy(l => (l.From, l.To, l.Relation))
            .Select(g => g.First() with
            {
                Title = string.Join(", ", g.Select(l => l.Title).OfType<string>().Distinct(StringComparer.Ordinal)),
                Inferred = g.All(l => l.Inferred),
                Ambiguous = g.Any(l => l.Ambiguous),
                Evidence = g.SelectMany(l => l.Evidence).Distinct().ToList(),
            })
            .OrderBy(l => l.From, StringComparer.Ordinal)
            .ThenBy(l => l.To, StringComparer.Ordinal);
}

/// <summary>
/// Сопоставление контрактов между фрагментами: каждое requires ищет provides того же вида.
/// Режим совпадения, направление стрелки и поведение при нескольких кандидатах — из манифестов
/// (иначе <see cref="WellKnownContracts"/>, иначе точное совпадение «вызывающий → предоставляющий»).
/// Из подходящих побеждают самые точные: метод из спеки сервиса точнее маршрута шлюза с **.
/// </summary>
public static class ContractMatcher
{
    public static MatchResult Match(IReadOnlyList<Fragment> fragments, IEnumerable<AnalyzerManifest>? manifests = null)
    {
        var kinds = WellKnownContracts.All.ToDictionary(k => k.Id, StringComparer.Ordinal);
        foreach (var kind in (manifests ?? []).SelectMany(m => m.ContractKinds)) kinds[kind.Id] = kind;
        ContractKind KindOf(string id) => kinds.GetValueOrDefault(id) ?? new ContractKind { Id = id };

        var provides = fragments
            .SelectMany(f => f.Provides.Select(p => (Analyzer: f.Analyzer.Id, Provide: p)))
            .GroupBy(x => x.Provide.Contract.Kind, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var used = new HashSet<ContractProvide>(ReferenceEqualityComparer.Instance);
        var result = new MatchResult();

        foreach (var fragment in fragments)
        foreach (var require in fragment.Requires)
        {
            var kind = KindOf(require.Contract.Kind);
            var pool = (provides.GetValueOrDefault(require.Contract.Kind) ?? []).Where(x => x.Provide.Element != require.Element).ToList();
            var weak = require.Contract.Attribute(ContractAttributes.Weak) == "true" && kind.Match == MatchModes.PathTemplate;
            var candidates = weak
                ? WeakCandidates(require.Contract.Key, pool)
                : pool
                    .Select(x => (x.Analyzer, x.Provide, Score: ContractKeys.Match(kind.Match, require.Contract.Key, x.Provide.Contract.Key)))
                    .Where(x => x.Score is not null)
                    .ToList();
            if (candidates.Count == 0)
            {
                // слабое требование (строка, похожая на путь) без пары — не вызов, а просто строка
                if (weak) result.WeakDropped.Add(new WeakDrop(fragment.Analyzer.Id, require, []));
                else result.Unmatched.Add(new UnmatchedRequire(fragment.Analyzer.Id, require, []));
                continue;
            }

            // «все» — каждому подходящему (подписчики); иначе — только самым точным
            var best = candidates.Max(x => x.Score!.Value);
            var chosen = kind.Ambiguity == AmbiguityModes.All ? candidates : candidates.Where(x => x.Score == best).ToList();
            var byElement = chosen.GroupBy(x => x.Provide.Element, StringComparer.Ordinal).ToList();
            // шлюз с via на другого кандидата — тот же адресат: остаётся сам сервис (политика фронтов поведёт через шлюз)
            if (byElement.Count > 1)
            {
                var elements = byElement.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
                var direct = byElement.Where(g => !g.All(x => x.Provide.Contract.Attribute("via") is { } via && via != g.Key && elements.Contains(via))).ToList();
                if (direct.Count > 0) byElement = direct;
            }
            // слабой строке с несколькими адресатами не верим: «/api/${x}/create» подходит всем сервисам с create
            if (weak && byElement.Count > 1)
            {
                result.WeakDropped.Add(new WeakDrop(fragment.Analyzer.Id, require, byElement.Select(g => g.Key).ToList()));
                continue;
            }
            var ambiguous = byElement.Count > 1 && kind.Ambiguity != AmbiguityModes.All;

            if (ambiguous && kind.Ambiguity == AmbiguityModes.Skip)
            {
                result.Unmatched.Add(new UnmatchedRequire(fragment.Analyzer.Id, require, byElement.Select(g => g.Key).ToList()));
                continue;
            }

            foreach (var group in byElement)
            {
                var (providerAnalyzer, provider, _) = group.First();
                foreach (var x in group) used.Add(x.Provide);
                var forward = kind.Direction != Directions.ProviderToRequirer;
                result.Links.Add(new ContractLink(
                    From: forward ? require.Element : provider.Element,
                    To: forward ? provider.Element : require.Element,
                    Relation: require.Relation,
                    Contract: require.Contract,
                    RequiredBy: require.Element,
                    ProvidedBy: provider.Element,
                    Inferred: require.Inferred || ambiguous,
                    Ambiguous: ambiguous,
                    Title: require.Title ?? require.Contract.Key,
                    Via: provider.Contract.Attribute("via"),
                    Score: group.Max(x => x.Score!.Value),
                    Evidence: require.Evidence.Concat(group.SelectMany(x => x.Provide.Evidence)).Distinct().ToList(),
                    RequiredIn: fragment.Analyzer.Id,
                    ProvidedIn: providerAnalyzer));
            }
        }

        foreach (var (kindId, list) in provides)
        {
            if (KindOf(kindId).Direction != Directions.ProviderToRequirer) continue;
            foreach (var (analyzer, provide) in list.Where(x => !used.Contains(x.Provide)))
                result.Unused.Add(new UnusedProvide(analyzer, provide));
        }
        return result;
    }

    /// <summary>
    /// Слабое требование http.route (литерал кода, похожий на путь). Строже обычного совпадения:
    /// <list type="bullet">
    /// <item>только конкретные операции (без **);</item>
    /// <item>хотя бы один значимый литеральный сегмент: api, v1…vN, internal, public, external не в счёт;</item>
    /// <item>подстановка строки (${x}) совпадает только с параметром операции, а не с литералом
    /// (иначе «/api/${x}/create» подойдёт любому сервису с create);</item>
    /// <item>перед путём строки допускается до двух сегментов (базовый путь шлюза);</item>
    /// <item>строка короче пути операции на 1–2 незначимых ведущих сегмента (baseURL = /api, /api/v1).</item>
    /// </list>
    /// </summary>
    internal static List<(string Analyzer, ContractProvide Provide, int? Score)> WeakCandidates(string requiredKey,
        IReadOnlyList<(string Analyzer, ContractProvide Provide)> pool)
    {
        var (method, segments) = ContractKeys.ParseHttp(requiredKey);
        var concrete = pool
            .Where(x => !x.Provide.Contract.Key.Contains(ContractKeys.Rest, StringComparison.Ordinal))
            .Select(x => (x.Analyzer, x.Provide, Parsed: ContractKeys.ParseHttp(x.Provide.Contract.Key)))
            .ToList();
        for (var skip = 0; skip <= 2 && segments.Length - skip >= 2; skip++)
        {
            var required = segments.Skip(skip).ToArray();
            if (!required.Any(IsSignificant)) continue;
            var found = new List<(string Analyzer, ContractProvide Provide, int? Score)>();
            foreach (var (analyzer, provide, (providedMethod, provided)) in concrete)
            {
                if (method != "*" && providedMethod != "*" && method != providedMethod) continue;
                // ведущие незначимые сегменты операции, которых нет в строке (baseURL клиента)
                for (var lead = 0; lead <= 2 && lead < provided.Length; lead++)
                {
                    if (lead > 0 && IsSignificant(provided[lead - 1])) break;
                    if (WeakScore(required, provided.AsSpan(lead)) is not { } score || score < 3) continue;
                    var methodBonus = method == providedMethod && method != "*" ? 1 : 0;
                    found.Add((analyzer, provide, score + methodBonus - skip - lead));
                    break;
                }
            }
            if (found.Count > 0) return found;
        }
        return [];
    }

    /// <summary>Сегменты, которые есть почти в каждом пути и адресата не определяют.</summary>
    internal static bool IsSignificant(string segment) =>
        segment != ContractKeys.AnySegment
        && !InsignificantSegments.Contains(segment)
        && !(segment.Length >= 2 && (segment[0] is 'v' or 'V') && segment.Skip(1).All(char.IsAsciiDigit));

    private static readonly HashSet<string> InsignificantSegments = new(StringComparer.OrdinalIgnoreCase)
        { "api", "internal", "public", "external" };

    /// <summary>Посегментно: литерал = литерал — 2, параметр = параметр или литерал строки = параметр — 1; подстановка строки ≠ литерал.</summary>
    private static int? WeakScore(string[] required, ReadOnlySpan<string> provided)
    {
        if (required.Length != provided.Length) return null;
        var score = 0;
        for (var i = 0; i < required.Length; i++)
        {
            var r = required[i];
            var p = provided[i];
            if (r == ContractKeys.AnySegment)
            {
                if (p != ContractKeys.AnySegment) return null;
                score += 1;
            }
            else if (p == ContractKeys.AnySegment) score += 1;
            else if (string.Equals(r, p, StringComparison.OrdinalIgnoreCase)) score += 2;
            else return null;
        }
        return score;
    }
}
