using System.Text;
using System.Text.RegularExpressions;
using Tools.C4Gen.Engine;

namespace Tools.C4Gen.Templates;

public sealed record TemplateParameter(string Name, string? Default);
public sealed record TemplatePlan(string Path, string Text, IReadOnlyList<string> Problems);

public static class TemplateWriter
{
    private static readonly Regex Marker = new(@"\{\{(\.\.\.)?([\p{L}\p{Nd}_$]+)\}\}", RegexOptions.NonBacktracking);
    private static string Parameter(string key) => key == "project_dir" ? "project" : key;

    public static IReadOnlyList<TemplateParameter> Parameters(TemplateDefinition template)
    {
        var parameters = new Dictionary<string, TemplateParameter>();
        foreach (var source in new[] { template.OutputPath ?? "", template.Text })
        {
            foreach (Match match in Marker.Matches(source))
            {
                var key = match.Groups[2].Value;
                if (match.Groups[1].Success)
                    parameters.TryAdd(key, new(key, template.Parts.GetValueOrDefault(key, "")));
                else
                    parameters[Parameter(key)] = new(Parameter(key), null);
            }
        }
        return parameters.Values.ToList();
    }

    private static string Project(string root, string value, CancellationToken ct)
    {
        var explicitRoot = value.StartsWith("./") || value.StartsWith(@".\");
        var parts = TemplateDestination.Segments(explicitRoot ? value[2..] : value);
        if (explicitRoot || parts.Length > 1)
        {
            var path = string.Join('/', parts);
            var current = root;
            foreach (var segment in parts)
            {
                current = Path.Combine(current, segment);
                if (!Directory.Exists(current) || File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                    throw new C4GenException($"Папка проекта не найдена или является ссылкой: {path}");
            }
            return path;
        }
        var matches = TemplateFiles.Enumerate(root, ct, directories: true)
            .Where(p => Path.GetFileName(p).Equals(value, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw new C4GenException($"Папка проекта «{value}» не найдена."),
            _ => throw new C4GenException($"Найдено несколько папок «{value}». Укажите относительный путь в --project.")
        };
    }

    public static TemplatePlan Plan(TemplateDefinition template, IReadOnlyDictionary<string, string> values,
        string rootDir) => Plan(template, values, rootDir, CancellationToken.None);

    internal static TemplatePlan Plan(TemplateDefinition template, IReadOnlyDictionary<string, string> values,
        string rootDir, CancellationToken ct)
    {
        if (template.OutputPath == null) return new("", "", ["В шаблоне не задан path."]);
        var parameters = Parameters(template);
        var problems = new List<string>();
        var bindings = new Dictionary<string, string>();
        foreach (var parameter in parameters)
        {
            var value = values.TryGetValue(parameter.Name, out var supplied) ? supplied : parameter.Default;
            if (parameter.Default == null && string.IsNullOrWhiteSpace(value))
                problems.Add($"Не задан параметр --{parameter.Name}.");
            else bindings[parameter.Name] = value ?? "";
        }
        foreach (var key in values.Keys.Except(parameters.Select(p => p.Name)))
            problems.Add($"Неизвестный параметр --{key}.");
        if (problems.Count != 0) return new("", "", problems);

        string path = "", text = "";
        try
        {
            if (parameters.Any(p => p.Name == "project" && p.Default == null))
            {
                var project = Project(rootDir, bindings["project"], ct);
                bindings["project_dir"] = project;
                bindings["project"] = Path.GetFileName(project);
            }
            string Expand(Match match) => bindings[match.Groups[2].Value];
            if (Marker.Replace(template.OutputPath, "").Contains("{{"))
                return new("", "", ["Ошибка в параметре пути шаблона."]);
            path = Marker.Replace(template.OutputPath, Expand).Replace('\\', '/');
            TemplateDestination.Resolve(rootDir, path, create: false);
            text = Render(template.Text, Expand);
            if (template.Check(text, ct) is { } mismatch)
                problems.Add($"Строка {mismatch.Line}: ожидалось «{mismatch.Expected}», получено «{mismatch.Actual}».");
        }
        catch (Exception ex) when (ex is C4GenException or FormatException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            problems.Add(ex.Message);
        }
        return new(path, text, problems);
    }

    // Сохраняем исходные переводы строк и последний перенос. Подстановка однопроходная.
    private static string Render(string source, MatchEvaluator expand)
    {
        var result = new StringBuilder();
        for (int start = 0; start < source.Length;)
        {
            int end = source.IndexOfAny(['\r', '\n'], start);
            if (end < 0) end = source.Length;
            var line = source[start..end];
            var trimmed = line.Trim();
            var marker = Marker.Match(trimmed);
            bool omit = marker.Success && marker.Length == trimmed.Length && marker.Groups[1].Success &&
                expand(marker).Length == 0;
            int next = end;
            if (next < source.Length && source[next] == '\r') next++;
            if (next < source.Length && source[next] == '\n') next++;
            if (!omit) result.Append(Marker.Replace(line, expand)).Append(source, end, next - end);
            start = next;
        }
        return result.ToString();
    }

    public static void Write(TemplatePlan plan, string rootDir)
    {
        if (plan.Problems.Count != 0) throw new C4GenException(string.Join(Environment.NewLine, plan.Problems));
        var target = TemplateDestination.Resolve(rootDir, plan.Path, create: true);
        using var stream = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.UTF8.GetBytes(plan.Text));
    }
}
