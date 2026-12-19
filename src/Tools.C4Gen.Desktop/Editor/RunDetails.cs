using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Orchestration;

namespace Tools.C4Gen.Desktop.Editor;

/// <summary>Один и тот же срез журнала для карточки реестра и выбранного элемента модели.</summary>
public sealed record GatewayDetails(string Heading, string Files, string Routes)
{
    public static GatewayDetails? For(RunLog? log, string? fqn)
    {
        if (fqn is null || log?.Gateways?.FirstOrDefault(g => g?.Gateway == fqn) is not
            { Files: { } files, Routes: { } routes } gateway) return null;
        var heading = $"Что прочитано · {log.Time:dd.MM HH:mm} · маршрутов {routes.Count}";
        var read = $"Файлов {files.Count} · маршрутов из кода {gateway.CodeRoutes}" +
            string.Concat(files.OfType<GatewayFile>().Select(f =>
                $"\n{f.File} · {f.Section ?? "—"} · маршрутов {f.Routes}, кластеров {f.Clusters}" +
                (f.Note is null ? "" : $" · {f.Note}")));
        var targets = routes.Count == 0 ? "Маршруты не найдены" :
            string.Join("\n", routes.OfType<GatewayRouteRun>().OrderBy(r => r.Target is not null).Select(r =>
                $"{r.Route} {r.Prefix} → {r.Target ?? "нет цели"} [{r.How}]" +
                (r.Address is null ? "" : $" · {r.Address}")));
        return new(heading, read, targets);
    }
}

/// <summary>Только представление. Причина и числа берутся из результата анализа.</summary>
public sealed record SourceDetails(string Summary, string? Units = null, bool Stale = false,
    bool ShowMask = false, bool ShowAnalyzers = false)
{
    public static SourceDetails For(RunLog? log, SourceConfig source, int index)
    {
        if (log?.Sources is not { Count: > 0 } rows) return new("Нет данных");
        var key = SourceRun.FingerprintOf(source);
        var at = rows.FirstOrDefault(r => r?.Index == index);
        var match = rows.FirstOrDefault(r => r is { Index: >= 0 } && r.Fingerprint == key);
        if (match is not null)
        {
            var details = From(match);
            if (match.Nothing != "disabled") return details;
            return source.Enabled
                ? details with { Summary = "Анализатор выключен" }
                : details with { Summary = "Источник выключен", ShowAnalyzers = false };
        }
        if (at is null) return new("Нет данных для этой строки");
        if (at.Fingerprint is null && at.Path == source.Path && at.Kind == source.Kind &&
            at.Analyzer == source.Analyzer && (source.Enabled || at.Nothing == "disabled"))
        {
            var old = From(at);
            return old with { Summary = "Старый журнал · проверены только путь, вид и анализатор · " + old.Summary };
        }
        return new("Изменён после генерации", Stale: true, ShowMask: true);
    }

    public static SourceDetails From(SourceRun run)
    {
        var reason = run.Nothing switch
        {
            "mask" => "Маска не совпала ни с одним файлом",
            "disabled" => "Источник или анализатор выключен",
            "excluded" => "Всё исключено масками",
            "no-deployable" => "Нет развёртываемых приложений",
            "analyzer-error" => "Ошибка анализатора",
            _ => run.Nothing,
        };
        var counts = $"Файлов {run.Files} · единиц {run.Units} → контейнеров {run.Containers}" +
            (run.Libraries > 0 ? $" · библиотек {run.Libraries}" : "") +
            (run.Excluded > 0 ? $" · исключено {run.Excluded}" : "");
        var units = string.Join("\n", (run.UnitsList ?? []).OfType<SourceUnit>().Select(UnitText));
        return new(reason ?? counts, reason is null ? units : (counts + "\n" + units).TrimEnd(),
            ShowMask: run.Index >= 0 && run.Nothing == "mask",
            ShowAnalyzers: run.Nothing is "disabled" or "analyzer-error");
    }

    private static string UnitText(SourceUnit unit)
    {
        var kind = unit.Kind switch
        {
            "excluded" => "исключён",
            "library" => "библиотека",
            "container" => "контейнер",
            "other" => "без контейнера",
            _ => unit.Kind,
        };
        return $"{unit.Name} · {kind}" + (unit.Element is null ? "" : $" → {unit.Element}") +
            (unit.Reason is null ? "" : $" · {unit.Reason}") +
            (string.IsNullOrEmpty(unit.Path) ? "" : $"\n    {unit.Path}");
    }
}

/// <summary>
/// Элемент модели, найденный по соглашениям анализатора (строка «По соглашениям» журнала, Index = -1): строка «Авто» в
/// таблице «Элементы», только для просмотра. Система и id — из fqn сгенерированной модели, тип и название — из кандидата
/// реестра (<see cref="Tools.C4Gen.Engine.RegistryState.New"/>), если он есть. Агрегат анализатора отдельной строкой не бывает.
/// </summary>
public sealed record AutoElement(string Fqn, string Id, string SystemId, string? Type, string? Title, string Analyzer,
    IReadOnlyList<SourceUnit> Units)
{
    /// <summary>«Найти по» в строке таблицы: откуда элемент и в какой он системе.</summary>
    public string FindText => $"по соглашениям · {Analyzer}" + (SystemId.Length > 0 ? $" · система {SystemId}" : "");

    /// <summary>Пути единиц анализатора, давших элемент, — для карточки.</summary>
    public string UnitsText => string.Join("\n", Units.Select(u => string.IsNullOrEmpty(u.Path) ? u.Name : $"{u.Name} · {u.Path}"));

    /// <summary>
    /// Контейнеры из строк «По соглашениям» последней генерации. Элемент, к которому привязалась явная запись реестра, пропускается.
    /// Без журнала (до первой генерации) — пусто.
    /// </summary>
    public static IReadOnlyList<AutoElement> From(RunLog? log, Tools.C4Gen.Engine.RegistryState? registry)
    {
        if (log?.Sources is not { Count: > 0 } runs) return [];
        var bound = new HashSet<string>((registry?.Entries ?? []).Select(e => e?.Element).OfType<string>(), StringComparer.Ordinal);
        var candidates = new Dictionary<string, Tools.C4Gen.Engine.RegistryCandidate>(StringComparer.Ordinal);
        foreach (var candidate in registry?.New ?? [])
            if (candidate is { Fqn.Length: > 0, Entry: not null }) candidates.TryAdd(candidate.Fqn, candidate);
        var units = new Dictionary<string, (string Analyzer, List<SourceUnit> Units)>(StringComparer.Ordinal);
        foreach (var run in runs.Where(r => r is { Index: -1 }))
        foreach (var unit in (run.UnitsList ?? []).OfType<SourceUnit>())
        {
            if (unit is not { Kind: "container", Element: { Length: > 0 } element } || bound.Contains(element)) continue;
            if (!units.TryGetValue(element, out var found)) units[element] = found = (run.Analyzer, new List<SourceUnit>());
            found.Units.Add(unit);
        }
        return units.Select(pair =>
            {
                var fqn = pair.Key;
                var dot = fqn.IndexOf('.');
                var entry = candidates.GetValueOrDefault(fqn)?.Entry;
                var id = entry?.Id is { Length: > 0 } known ? known : fqn[(fqn.LastIndexOf('.') + 1)..];
                return new AutoElement(fqn, id, dot > 0 ? fqn[..dot] : "", entry?.Type,
                    entry?.Title is { Length: > 0 } title ? title : pair.Value.Units[0].Name, pair.Value.Analyzer, pair.Value.Units);
            })
            .OrderBy(a => a.SystemId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>Автострока не дублирует явную запись с тем же id (текущие правки формы учитываются).</summary>
    public static IReadOnlyList<AutoElement> Visible(IReadOnlyList<AutoElement> all, IEnumerable<string?> explicitIds)
    {
        var taken = new HashSet<string>(explicitIds.OfType<string>().Where(id => id.Length > 0), StringComparer.OrdinalIgnoreCase);
        return taken.Count == 0 ? all : all.Where(a => !taken.Contains(a.Id)).ToList();
    }
}
