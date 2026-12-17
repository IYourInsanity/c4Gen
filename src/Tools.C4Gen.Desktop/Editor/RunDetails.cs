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
