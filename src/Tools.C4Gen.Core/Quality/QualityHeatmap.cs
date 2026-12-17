using System.Text;
using System.Text.Json;
using Tools.C4Gen.Model;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Quality;

/// <summary>
/// Тепловая карта качества на схеме LikeC4: view «Качество» с системами и контейнерами, раскрашенными по худшей находке
/// (красный — ошибки, жёлтый — предупреждения, голубой — заметки, зелёный — чисто). Находки компонента засчитываются
/// его контейнеру и системе.
/// <para>
/// Анализ качества сохраняет счётчики в &lt;out&gt;/.c4gen/heatmap.json и сразу пишет _quality/heatmap.c4;
/// генерация перерисовывает файл по сохранённым счётчикам для текущей модели — исчезнувшие элементы отпадают,
/// и схема не ломается между анализами.
/// </para>
/// </summary>
public static class QualityHeatmap
{
    public const string FileName = "_quality/heatmap.c4";

    public sealed record Counts(int Errors, int Warnings, int Infos)
    {
        public int Total => Errors + Warnings + Infos;
    }

    public sealed class Snapshot
    {
        public DateTimeOffset CreatedAt { get; set; }
        /// <summary>fqn элемента → находки, привязанные к нему напрямую.</summary>
        public Dictionary<string, Counts> Elements { get; set; } = new(StringComparer.Ordinal);
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };

    private static string SnapshotPath(string outDir) => Path.Combine(outDir, ".c4gen", "heatmap.json");

    public static Snapshot From(QualityReport report) => new()
    {
        CreatedAt = report.CreatedAt,
        Elements = report.Findings.Where(f => f.Element is { Length: > 0 })
            .GroupBy(f => f.Element!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key,
                g => new Counts(g.Count(f => f.Severity == Severity.Error), g.Count(f => f.Severity == Severity.Warning), g.Count(f => f.Severity == Severity.Info)),
                StringComparer.Ordinal),
    };

    /// <summary>После анализа качества: счётчики в .c4gen и view в папке модели.</summary>
    public static void Save(string outDir, C4Model model, string landscapeName, QualityReport report)
    {
        var snapshot = From(report);
        try
        {
            Directory.CreateDirectory(Path.Combine(outDir, ".c4gen"));
            File.WriteAllText(SnapshotPath(outDir), JsonSerializer.Serialize(snapshot, Json), new UTF8Encoding(false));
            var file = Render(model, landscapeName, snapshot);
            var path = Path.Combine(outDir, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file.Content, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // карта — подсказка, анализ она не ломает
        }
    }

    public static Snapshot? Load(string outDir)
    {
        try
        {
            return File.Exists(SnapshotPath(outDir)) ? JsonSerializer.Deserialize<Snapshot>(File.ReadAllText(SnapshotPath(outDir)), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>View тепловой карты для текущей модели (элементы, которых больше нет, пропускаются).</summary>
    public static GeneratedFile Render(C4Model model, string landscapeName, Snapshot snapshot)
    {
        // находка компонента — и его контейнеру, и системе
        var total = new Dictionary<C4Element, (int E, int W, int I)>();
        foreach (var (fqn, counts) in snapshot.Elements)
        {
            if (model.Find(fqn) is not { } element) continue;
            for (var e = element; e is not null; e = e.Parent)
            {
                var (err, warn, info) = total.GetValueOrDefault(e);
                total[e] = (err + counts.Errors, warn + counts.Warnings, info + counts.Infos);
            }
        }

        string Color(C4Element e) => total.TryGetValue(e, out var c)
            ? c.E > 0 ? "red" : c.W > 0 ? "amber" : c.I > 0 ? "sky" : "green"
            : "green";

        var systems = model.Roots.Where(r => r.Kind == "system").OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        var containers = systems.SelectMany(s => s.Children.Where(c => c.Kind == "container")).ToList();

        var sb = new StringBuilder();
        sb.Append($"{LikeC4Writer.Marker} ({landscapeName}). НЕ РЕДАКТИРУЙТЕ — файл перезаписывается.\n");
        sb.Append($"// Тепловая карта качества по анализу от {snapshot.CreatedAt:yyyy-MM-dd HH:mm}: красный — ошибки, жёлтый — предупреждения, голубой — заметки, зелёный — чисто.\n\n");
        sb.Append("views {\n");

        sb.Append("  view quality_landscape {\n");
        sb.Append("    title 'Качество / Тепловая карта · системы'\n");
        sb.Append($"    description '{Legend(total, systems)}'\n");
        sb.Append("    include *\n");
        foreach (var libs in model.Roots.Where(r => r.Kind == "libraries")) sb.Append($"    exclude {libs.Fqn}\n");
        AppendStyles(sb, systems, Color);
        sb.Append("    autoLayout TopBottom\n  }\n");

        if (containers.Count > 0)
        {
            sb.Append("\n  view quality_containers {\n");
            sb.Append("    title 'Качество / Тепловая карта · контейнеры'\n");
            sb.Append($"    description '{Legend(total, containers)}'\n");
            foreach (var system in systems.Where(s => s.Children.Any(c => c.Kind == "container"))) sb.Append($"    include {system.Fqn}.*\n");
            AppendStyles(sb, containers, Color);
            sb.Append("    autoLayout TopBottom\n  }\n");
        }
        sb.Append("}\n");
        return new GeneratedFile(FileName, sb.ToString());
    }

    private static void AppendStyles(StringBuilder sb, IEnumerable<C4Element> elements, Func<C4Element, string> color)
    {
        foreach (var group in elements.GroupBy(color).OrderBy(g => g.Key, StringComparer.Ordinal))
            sb.Append($"    style {string.Join(", ", group.Select(e => e.Fqn))} {{\n      color {group.Key}\n    }}\n");
    }

    /// <summary>Описание view: худшие элементы со счётчиками.</summary>
    private static string Legend(Dictionary<C4Element, (int E, int W, int I)> total, IEnumerable<C4Element> scope)
    {
        var worst = scope.Where(total.ContainsKey)
            .OrderByDescending(e => total[e].E).ThenByDescending(e => total[e].W).ThenByDescending(e => total[e].I)
            .Take(5)
            .Select(e => $"{e.Title}: {Count(total[e])}")
            .ToList();
        var text = "Красный — ошибки, жёлтый — предупреждения, голубой — заметки, зелёный — чисто."
                   + (worst.Count > 0 ? " Больше всего находок: " + string.Join("; ", worst) + "." : " Находок нет.")
                   + " Подробности — вкладка «Качество» или c4gen analyze.";
        return text.Replace("\\", "\\\\").Replace("'", "\\'");
    }

    private static string Count((int E, int W, int I) c) =>
        string.Join(" ", new[] { c.E > 0 ? $"{c.E} ош." : null, c.W > 0 ? $"{c.W} пред." : null, c.I > 0 ? $"{c.I} зам." : null }.OfType<string>());
}
