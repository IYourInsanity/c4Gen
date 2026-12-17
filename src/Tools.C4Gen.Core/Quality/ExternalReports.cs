using System.Text.Json;
using System.Text.RegularExpressions;
using Tools.C4Gen.Analysis;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Quality;

/// <summary>
/// Находки чужих анализаторов из отчётов SARIF (quality.external): Sonar, Roslynator, CA/IDE компилятора, ESLint, Semgrep…
/// c4gen ничего не запускает и не компилирует — берёт готовые файлы, которые пишет сборка (ErrorLog) или CI.
/// <para>
/// Файл находки привязывается к элементу модели по папке: проект .NET → его контейнер (как правила NET), элемент другого
/// анализатора — по metadata path/folder. Дальше всё как у своих правил: уровни и off в quality.rules, quality.ignore,
/// базовая линия, тепловая карта, Markdown и SARIF.
/// </para>
/// </summary>
internal static partial class ExternalReports
{
    /// <param name="unavailable">Сюда — имена источников, отчёты которых не нашлись или не прочитались.</param>
    public static List<Finding> Run(EngineResult r, List<string> notes, List<string> unavailable, CancellationToken ct)
    {
        var findings = new List<Finding>();
        var baseDir = r.Config.BaseDirectory is { Length: > 0 } configDir ? configDir : r.RootDir;

        // настроенные источники (файлы — по маскам) + отчёты последней проверки кода (c4gen sonar), если она была
        var sources = r.Config.Quality.External
            .Select(source => (Source: source, Files: (List<string>?)null))
            .ToList();
        if (CodeAnalysis.AutoSource(r) is { } auto) sources.Add((auto.Source, auto.Files));
        if (sources.Count == 0) return findings;

        var locator = new ElementLocator(r);
        foreach (var (source, listed) in sources)
        {
            ct.ThrowIfCancellationRequested();
            var files = listed ?? source.Files
                .SelectMany(pattern => Paths.ExpandGlob(baseDir, pattern))
                .Where(f => File.Exists(f))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
            {
                notes.Add(listed is null
                    ? $"Внешний отчёт «{source.Name}»: по маскам {string.Join(", ", source.Files)} файлов нет — его находки не проверялись."
                    : $"Проверка кода: отчётов нет (сборка не прошла?) — находки «{source.Name}» не проверялись. Запустите проверку кода ещё раз.");
                unavailable.Add(source.Name);
                continue;
            }

            var results = new List<(SarifResult Result, string Report)>();
            var read = 0;
            foreach (var file in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var list = SarifReader.Read(file, r.RootDir);
                    results.AddRange(list.Select(x => (x, file)));
                    read++;
                    Stale(r, source, file, list, notes);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
                {
                    notes.Add($"Внешний отчёт «{source.Name}»: {Relative(r.RootDir, file)} не прочитан — {ex.Message}");
                }
            }
            if (read == 0)
            {
                unavailable.Add(source.Name);
                continue;
            }
            findings.AddRange(Convert(r, source, results, locator, notes));
        }
        return findings;
    }

    private static List<Finding> Convert(EngineResult r, ExternalReportConfig source, List<(SarifResult Result, string Report)> results,
        ElementLocator locator, List<string> notes)
    {
        var min = MinSeverity(source, notes);
        var selected = results
            .Where(x => source.Rules.Count == 0 || Glob.Any(x.Result.RuleId, source.Rules))
            .Where(x => !Glob.Any(x.Result.RuleId, source.ExcludeRules))
            .Where(x => x.Result.Severity >= min)
            .Where(x => source.IncludeGenerated || x.Result.File is null || !SourceScanner.IsGenerated(x.Result.File))
            // один и тот же файл в нескольких TargetFramework и в нескольких отчётах — одна находка
            .DistinctBy(x => (x.Result.RuleId, File: x.Result.File?.ToLowerInvariant(), x.Result.Line, x.Result.Message))
            .OrderBy(x => x.Result.File, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.Result.Line)
            .ThenBy(x => x.Result.RuleId, StringComparer.Ordinal)
            .ToList();

        // отпечаток без номера строки: правило + файл + сообщение (числа в нём — «#»); одинаковые в одном файле — по порядку
        var occurrences = new Dictionary<string, int>(StringComparer.Ordinal);
        var findings = new List<Finding>(selected.Count);
        foreach (var (result, report) in selected)
        {
            var file = result.File is null ? null : Relative(r.RootDir, result.File);
            var stable = $"{result.RuleId}|{file?.ToLowerInvariant() ?? "-"}|{Numbers().Replace(result.Message, "#")}";
            var n = occurrences[stable] = occurrences.GetValueOrDefault(stable) + 1;
            var (element, subject) = locator.Find(result.File);
            findings.Add(new Finding
            {
                RuleId = result.RuleId,
                Category = result.Category is { Length: > 0 } category ? category : source.Name,
                Title = result.Title is { Length: > 0 } title ? title : result.RuleId,
                Severity = result.Severity,
                Message = result.Message,
                Subject = subject ?? file ?? source.Name,
                Element = element?.Fqn,
                File = file,
                Line = result.Line,
                Evidence = [$"отчёт {source.Name}: {Relative(r.RootDir, report)}"],
                Fix = result.Description ?? "",
                HelpUrl = result.HelpUrl,
                Key = $"sarif:{source.Name}|{stable}" + (n > 1 ? "#" + n : ""),
                Analyzer = source.Name,
                Source = source.Name,
            });
        }

        if (source.MaxFindings > 0 && findings.Count > source.MaxFindings)
        {
            notes.Add($"Внешний отчёт «{source.Name}»: показаны {source.MaxFindings} из {findings.Count} находок (самые серьёзные) — " +
                      "сузьте rules/excludeRules/minSeverity или поднимите maxFindings.");
            findings = findings
                .OrderByDescending(f => f.Severity)
                .ThenBy(f => f.File, StringComparer.OrdinalIgnoreCase)
                .ThenBy(f => f.Line)
                .Take(source.MaxFindings)
                .ToList();
        }

        var unbound = findings.Count(f => f.File is not null && f.Element is null);
        if (unbound > 0)
            notes.Add($"Внешний отчёт «{source.Name}»: {unbound} находок в файлах вне сервисов модели (тесты, исключённые проекты, чужие папки) — на тепловой карте их нет.");
        return findings;
    }

    private static Severity MinSeverity(ExternalReportConfig source, List<string> notes)
    {
        var text = source.MinSeverity.Trim();
        if (string.Equals(text, "note", StringComparison.OrdinalIgnoreCase)) return Severity.Info;
        if (Enum.TryParse<Severity>(text, ignoreCase: true, out var parsed)) return parsed;
        notes.Add($"Внешний отчёт «{source.Name}»: minSeverity «{source.MinSeverity}» не понят (info | warning | error) — берутся все.");
        return Severity.Info;
    }

    /// <summary>Отчёт старше исходников, о которых он говорит: сборку не перезапускали — находки могут быть устаревшими.</summary>
    private static void Stale(EngineResult r, ExternalReportConfig source, string report, List<SarifResult> results, List<string> notes)
    {
        DateTime written;
        try
        {
            written = File.GetLastWriteTimeUtc(report);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }
        var newer = 0;
        foreach (var file in results.Select(x => x.File).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                if (File.Exists(file) && File.GetLastWriteTimeUtc(file) > written) newer++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // недоступный файл — не повод ругаться на отчёт
            }
        }
        if (newer > 0)
            notes.Add($"Внешний отчёт «{source.Name}»: {Relative(r.RootDir, report)} старше исходников ({newer} файлов изменены после него) — пересоберите, чтобы обновить находки.");
    }

    /// <summary>Внутри профиля — относительный путь через /, снаружи — полный (Desktop откроет и так).</summary>
    private static string Relative(string rootDir, string path)
    {
        var relative = Path.GetRelativePath(rootDir, path);
        return relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? path : relative.Replace('\\', '/');
    }

    [GeneratedRegex(@"\d+")]
    private static partial Regex Numbers();

    /// <summary>Файл → элемент модели по самой глубокой подходящей папке.</summary>
    private sealed class ElementLocator
    {
        private readonly List<(string Dir, C4Element? Element, string Subject)> dirs = [];

        public ElementLocator(EngineResult r)
        {
            // проекты .NET (и фронты, найденные .NET): контейнер проекта — для общих библиотек первый владелец
            foreach (var project in r.Projects.Values)
            {
                if (string.IsNullOrEmpty(project.FullPath)) continue;
                var container = r.Model.ContainerOfProject.GetValueOrDefault(project.FullPath);
                dirs.Add((Paths.WithTrailingSeparator(project.ProjectDir), container, container?.Title ?? project.Name));
            }
            // элементы других анализаторов: metadata path/folder (папка пакета, мода, приложения)
            foreach (var element in r.Model.AllElements())
            {
                foreach (var key in new[] { "path", "folder" })
                {
                    if (element.Metadata.GetValueOrDefault(key) is not { Length: > 0 } value) continue;
                    string full;
                    try
                    {
                        full = Path.GetFullPath(Path.IsPathRooted(value) ? value : Path.Combine(r.RootDir, value));
                    }
                    catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                    {
                        continue;
                    }
                    var dir = File.Exists(full) ? Path.GetDirectoryName(full) : full;
                    if (dir is null || !Directory.Exists(dir)) continue;
                    var owner = ContainerOrSelf(element);
                    dirs.Add((Paths.WithTrailingSeparator(dir), owner, owner.Title));
                }
            }
            dirs.Sort((a, b) => b.Dir.Length.CompareTo(a.Dir.Length));
        }

        public (C4Element? Element, string? Subject) Find(string? file)
        {
            if (file is null) return (null, null);
            foreach (var (dir, element, subject) in dirs)
                if (file.StartsWith(dir, StringComparison.OrdinalIgnoreCase)) return (element, subject);
            return (null, null);
        }

        private static C4Element ContainerOrSelf(C4Element element)
        {
            for (var e = element; e is not null; e = e.Parent)
                if (e.Kind == "container") return e;
            return element;
        }
    }
}
