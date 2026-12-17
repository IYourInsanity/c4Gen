using System.Text;
using System.Text.RegularExpressions;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Output;

/// <summary>
/// Переименования элементов не должны ломать ручные файлы.
/// До перезаписи читаем из уже сгенерированных .c4, какой проект каким fqn был (по metadata project),
/// сравниваем с новой моделью и переписываем ссылки в manual/*.c4. Вложенные элементы переезжают вместе с родителем.
/// </summary>
public static class IdMigration
{
    private const string Marker = "// Сгенерировано c4gen";
    private static readonly Regex ExtendLine = new(@"^extend\s+([\w.\-]+)\s*\{$", RegexOptions.Compiled);
    private static readonly Regex ElementLine = new(@"^([A-Za-z_][\w\-]*)\s*=\s*[\w\-]+\s+'(?:\\.|[^'\\])*'\s*(\{)?$", RegexOptions.Compiled);
    private static readonly Regex ProjectLine = new(@"^project\s+'((?:\\.|[^'\\])*)'$", RegexOptions.Compiled);

    /// <summary>Проект → fqn в ранее сгенерированных файлах (самый короткий: контейнер важнее своего Host-компонента).</summary>
    public static Dictionary<string, string> ReadPrevious(string outDir)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(outDir)) return map;

        var manualDir = Path.GetFullPath(Path.Combine(outDir, "manual")) + Path.DirectorySeparatorChar;
        foreach (var file in Directory.EnumerateFiles(outDir, "*.c4", SearchOption.AllDirectories))
        {
            if (Path.GetFullPath(file).StartsWith(manualDir, StringComparison.OrdinalIgnoreCase)) continue;
            string[] lines;
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (IOException)
            {
                continue;
            }
            if (lines.Length == 0 || !lines[0].StartsWith(Marker, StringComparison.Ordinal)) continue;
            Parse(lines, map);
        }
        return map;
    }

    /// <summary>Наш вывод регулярный: одна конструкция на строку, «}» на отдельной строке.</summary>
    private static void Parse(string[] lines, Dictionary<string, string> map)
    {
        var stack = new Stack<string?>(); // fqn элемента или null для служебных блоков (model, metadata, style…)
        string? Current() => stack.FirstOrDefault(x => x is not null);

        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("//", StringComparison.Ordinal)) continue;

            if (line == "}")
            {
                if (stack.Count > 0) stack.Pop();
                continue;
            }

            var extend = ExtendLine.Match(line);
            if (extend.Success)
            {
                stack.Push(extend.Groups[1].Value);
                continue;
            }

            var element = ElementLine.Match(line);
            if (element.Success)
            {
                var parent = Current();
                var fqn = parent is null ? element.Groups[1].Value : $"{parent}.{element.Groups[1].Value}";
                if (element.Groups[2].Success) stack.Push(fqn);
                continue;
            }

            var project = ProjectLine.Match(line);
            if (project.Success && Current() is { } owner)
            {
                var name = project.Groups[1].Value.Replace("\\'", "'").Replace("\\\\", "\\");
                if (!map.TryGetValue(name, out var existing) || owner.Length < existing.Length) map[name] = owner;
                continue;
            }

            if (line.EndsWith('{')) stack.Push(null);
        }
    }

    /// <summary>Проект → fqn в новой модели.</summary>
    public static Dictionary<string, string> ReadCurrent(C4Model model)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var element in model.AllElements())
        {
            if (!element.Metadata.TryGetValue("project", out var name)) continue;
            if (!map.TryGetValue(name, out var existing) || element.Fqn.Length < existing.Length) map[name] = element.Fqn;
        }
        return map;
    }

    /// <summary>Старый fqn → новый (плюс БД сервиса: «…_db» идёт за контейнером).</summary>
    public static List<(string Old, string New)> Changes(Dictionary<string, string> previous, Dictionary<string, string> current)
    {
        var result = new List<(string Old, string New)>();
        foreach (var (project, oldFqn) in previous)
        {
            if (!current.TryGetValue(project, out var newFqn) || oldFqn == newFqn) continue;
            result.Add((oldFqn, newFqn));
            result.Add((oldFqn + "_db", newFqn + "_db"));
        }
        return result.Distinct().OrderByDescending(c => c.Old.Length).ToList();
    }

    /// <summary>Переписывает ссылки в manual/*.c4. Возвращает изменённые файлы.</summary>
    public static List<string> RewriteManual(string outDir, IReadOnlyList<(string Old, string New)> changes)
    {
        var updated = new List<string>();
        var manualDir = Path.Combine(outDir, "manual");
        if (changes.Count == 0 || !Directory.Exists(manualDir)) return updated;

        // Одним проходом, чтобы a→b и b→c не наложились; длинные fqn раньше коротких.
        var lookup = changes.GroupBy(c => c.Old, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First().New, StringComparer.Ordinal);
        var pattern = new Regex(@"(?<![\w.\-])(" + string.Join("|", changes.Select(c => Regex.Escape(c.Old))) + @")(?![\w\-])");

        foreach (var file in Directory.EnumerateFiles(manualDir, "*.c4", SearchOption.AllDirectories))
        {
            var text = File.ReadAllText(file);
            var replaced = pattern.Replace(text, m => lookup[m.Groups[1].Value]);
            if (replaced == text) continue;
            File.WriteAllText(file, replaced, new UTF8Encoding(false));
            updated.Add(Path.GetRelativePath(outDir, file).Replace('\\', '/'));
        }
        return updated;
    }
}
