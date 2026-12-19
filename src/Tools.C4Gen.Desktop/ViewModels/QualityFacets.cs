using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Фасет слева в «Качестве» (0.7.26, макет 25).</summary>
public static class QualityFacet
{
    public const string Severity = "severity";
    public const string Category = "category";
    public const string Service = "service";
    public const string Analyzer = "analyzer";
}

/// <summary>Значение фасета со счётчиком: сколько находок останется, если его выбрать (с учётом остальных фасетов).</summary>
public sealed record FacetCount(string Facet, string Key, string Title, int Count);

/// <summary>
/// Что выбрано в фасетах: «новые / все», значения фасетов (внутри фасета — «или», между фасетами — «и») и поиск.
/// Пустой фасет — без ограничения. Ключ сервиса без элемента — пустая строка.
/// </summary>
public sealed class QualitySelection
{
    public bool OnlyNew { get; set; }
    public string Search { get; set; } = "";
    public Dictionary<string, HashSet<string>> Values { get; } = new(StringComparer.Ordinal);

    public bool IsSelected(string facet, string key) => Values.TryGetValue(facet, out var set) && set.Contains(key);

    /// <summary>Включить или снять значение фасета.</summary>
    public void Toggle(string facet, string key)
    {
        if (!Values.TryGetValue(facet, out var set)) Values[facet] = set = new HashSet<string>(StringComparer.Ordinal);
        if (!set.Remove(key)) set.Add(key);
    }

    public void Clear(string facet) => Values.Remove(facet);
}

/// <summary>Находки одного правила: одна строка списка со счётчиком, раскрывается в места.</summary>
public sealed record FindingGroup(string RuleId, string Title, string Severity, IReadOnlyList<FindingDto> Items, int Services, int New)
{
    public int Count => Items.Count;

    /// <summary>«2 · Платежи», «3 · 2 сервиса», «1».</summary>
    public string Summary(Func<string?, string> serviceTitle) => Services switch
    {
        0 => $"{Count}",
        1 => $"{Count} · {serviceTitle(Items[0].Element)}",
        _ => $"{Count} · {Services} {Plural(Services, "сервис", "сервиса", "сервисов")}",
    };

    private static string Plural(int n, string one, string few, string many) =>
        (n % 100) is >= 11 and <= 14 ? many : (n % 10) switch { 1 => one, >= 2 and <= 4 => few, _ => many };
}

/// <summary>
/// Фасеты и группы «Качества» без WPF: фильтр, счётчики «как в магазине» (у фасета — с учётом остальных фасетов, но не
/// его самого) и группировка по правилу. Порядок групп — новые, важность, число мест, id правила.
/// </summary>
public static class QualityFacets
{
    public static string KeyOf(FindingDto f, string facet) => facet switch
    {
        QualityFacet.Severity => f.Severity,
        QualityFacet.Category => f.Category,
        QualityFacet.Service => f.Element ?? "",
        QualityFacet.Analyzer => f.Analyzer,
        _ => "",
    };

    public static string SeverityTitle(string severity) => severity switch
    {
        "Error" => "Ошибки",
        "Warning" => "Предупреждения",
        _ => "Заметки",
    };

    /// <summary>Находка подходит выбору; <paramref name="except"/> — фасет, который не учитывать (для его счётчиков).</summary>
    public static bool Matches(FindingDto f, QualitySelection selection, string? except = null)
    {
        if (selection.OnlyNew && !f.IsNew) return false;
        foreach (var (facet, keys) in selection.Values)
            if (facet != except && keys.Count > 0 && !keys.Contains(KeyOf(f, facet))) return false;
        return string.IsNullOrWhiteSpace(selection.Search)
            || selection.Search.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .All(w => $"{f.RuleId} {f.Title} {f.Message} {f.Subject} {f.File} {f.Element}".Contains(w, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Значения фасета со счётчиками. Важность — в порядке ошибки, предупреждения, заметки; остальные — по убыванию.</summary>
    public static IReadOnlyList<FacetCount> Count(IEnumerable<FindingDto> findings, QualitySelection selection, string facet, Func<string, string>? title = null)
    {
        var all = findings.ToList();
        var matching = all.Where(f => Matches(f, selection, facet)).ToList();
        var keys = all.Select(f => KeyOf(f, facet)).Distinct(StringComparer.Ordinal);
        var counts = keys.Select(k => new FacetCount(facet, k,
            facet == QualityFacet.Severity ? SeverityTitle(k) : title?.Invoke(k) ?? k,
            matching.Count(f => KeyOf(f, facet) == k)));
        return facet == QualityFacet.Severity
            ? counts.OrderByDescending(c => Rank(c.Key)).ToList()
            : counts.OrderByDescending(c => c.Count).ThenBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>Сколько новых и всего — для переключателя «Новые / Все» (с учётом фасетов и поиска).</summary>
    public static (int New, int All) Totals(IEnumerable<FindingDto> findings, QualitySelection selection)
    {
        var onlyNew = selection.OnlyNew;
        selection.OnlyNew = false;
        try
        {
            var matching = findings.Where(f => Matches(f, selection)).ToList();
            return (matching.Count(f => f.IsNew), matching.Count);
        }
        finally
        {
            selection.OnlyNew = onlyNew;
        }
    }

    /// <summary>Группы по правилу из подходящих находок; места в группе — новые, затем по сервису и файлу.</summary>
    public static IReadOnlyList<FindingGroup> Group(IEnumerable<FindingDto> findings, QualitySelection selection) =>
        findings.Where(f => Matches(f, selection))
            .GroupBy(f => f.RuleId, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var items = g.OrderByDescending(f => f.IsNew).ThenBy(f => f.Element, StringComparer.Ordinal)
                    .ThenBy(f => f.File, StringComparer.OrdinalIgnoreCase).ThenBy(f => f.Line).ThenBy(f => f.Subject, StringComparer.Ordinal).ToList();
                var worst = items.MaxBy(f => f.Rank)!;
                return new FindingGroup(g.Key, worst.Title, worst.Severity, items,
                    items.Select(f => f.Element).Where(e => e is not null).Distinct(StringComparer.Ordinal).Count(),
                    items.Count(f => f.IsNew));
            })
            .OrderByDescending(g => g.New > 0)
            .ThenByDescending(g => Rank(g.Severity))
            .ThenByDescending(g => g.Count)
            .ThenBy(g => g.RuleId, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static int Rank(string severity) => severity switch { "Error" => 2, "Warning" => 1, _ => 0 };
}
