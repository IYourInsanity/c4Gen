using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Quality;

/// <summary>
/// Уязвимые пакеты: `dotnet list package --vulnerable` по каждому солюшену и `npm audit` по каждому фронту.
/// Обе команды нуждаются в сети и в восстановленных зависимостях (obj/project.assets.json, package-lock.json);
/// чего не хватает — попадает в Notes, а не в находки.
/// Одна находка — один пакет+версия (а не проект): транзитивный пакет в двадцати проектах — это одна задача.
/// </summary>
internal static class PackageAudit
{
    public static List<Finding> Run(EngineResult r, List<string> notes, Action<string> progress, CancellationToken ct)
    {
        var findings = new List<Finding>();
        foreach (var solution in r.Solutions)
        {
            ct.ThrowIfCancellationRequested();
            progress($"dotnet list package --vulnerable: {Path.GetFileName(solution)}");
            NuGet(r, solution, findings, notes, ct);
        }

        var fronts = r.Projects.Values.Where(p => p.IsFrontend)
            .GroupBy(p => p.ProjectDir, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var front in fronts)
        {
            ct.ThrowIfCancellationRequested();
            progress($"npm audit: {front.Name}");
            Npm(r, front, findings, notes, ct);
        }
        return findings;
    }

    // ================================================================== NuGet

    private sealed record NuGetHit(string Package, string Version, string Project, bool Transitive, Severity Severity, List<string> Advisories);

    private static void NuGet(EngineResult r, string solution, List<Finding> findings, List<string> notes, CancellationToken ct)
    {
        var (code, output, error) = Run("dotnet", $"list \"{solution}\" package --vulnerable --include-transitive --format json --output-version 1",
            r.RootDir, TimeSpan.FromMinutes(10), ct);
        var json = ExtractJson(output);
        if (json is null)
        {
            notes.Add($"NuGet ({Path.GetFileName(solution)}): проверка не выполнена (код {code}). {FirstLine(error, output)}");
            return;
        }

        var hits = new List<NuGetHit>();
        using (var doc = JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            if (root.TryGetProperty("problems", out var problems))
            {
                foreach (var problem in problems.EnumerateArray())
                {
                    var text = problem.TryGetProperty("text", out var t) ? t.GetString() : null;
                    var project = problem.TryGetProperty("project", out var pr) ? Path.GetFileName(pr.GetString()) : null;
                    if (text is not null) notes.Add($"NuGet: {(project is null ? "" : project + ": ")}{text}");
                }
            }
            if (!root.TryGetProperty("projects", out var projects)) return;
            foreach (var project in projects.EnumerateArray())
            {
                var path = project.TryGetProperty("path", out var p) ? p.GetString() ?? "" : "";
                if (!project.TryGetProperty("frameworks", out var frameworks)) continue;
                foreach (var framework in frameworks.EnumerateArray())
                {
                    Collect(framework, "topLevelPackages", false);
                    Collect(framework, "transitivePackages", true);
                }

                void Collect(JsonElement framework, string property, bool transitive)
                {
                    if (!framework.TryGetProperty(property, out var packages)) return;
                    foreach (var package in packages.EnumerateArray())
                    {
                        if (!package.TryGetProperty("vulnerabilities", out var vulnerabilities)) continue;
                        var severity = Severity.Info;
                        var advisories = new List<string>();
                        foreach (var v in vulnerabilities.EnumerateArray())
                        {
                            var level = v.TryGetProperty("severity", out var s) ? s.GetString() : null;
                            var url = v.TryGetProperty("advisoryurl", out var u) ? u.GetString() : null;
                            var mapped = MapSeverity(level);
                            if (mapped > severity) severity = mapped;
                            if (url is not null) advisories.Add($"{level ?? "?"}: {url}");
                        }
                        hits.Add(new NuGetHit(
                            package.TryGetProperty("id", out var id) ? id.GetString() ?? "?" : "?",
                            package.TryGetProperty("resolvedVersion", out var rv) ? rv.GetString() ?? "?" : "?",
                            path, transitive, severity, advisories));
                    }
                }
            }
        }

        foreach (var group in hits.GroupBy(h => (h.Package, h.Version)).OrderBy(g => g.Key.Package, StringComparer.OrdinalIgnoreCase))
        {
            var severity = group.Max(h => h.Severity);
            var services = group
                .Select(h => (h, Container: r.Model.ContainerOfProject.GetValueOrDefault(Path.GetFullPath(h.Project))))
                .ToList();
            var direct = group.Any(h => !h.Transitive);
            var where = services
                .Select(x => $"{x.Container?.Title ?? Path.GetFileNameWithoutExtension(x.h.Project)} ({Path.GetFileNameWithoutExtension(x.h.Project)}{(x.h.Transitive ? ", транзитивно" : "")})")
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            var firstDirect = group.FirstOrDefault(h => !h.Transitive) ?? group.First();
            findings.Add(new Finding
            {
                RuleId = QualityRules.VulnerableNuGet.Id,
                Category = QualityRules.VulnerableNuGet.Category,
                Title = QualityRules.VulnerableNuGet.Title,
                Severity = severity,
                Message = $"{group.Key.Package} {group.Key.Version} — {(direct ? "прямая" : "транзитивная")} зависимость, уязвимость {SeverityName(severity)}; проектов: {group.Select(h => h.Project).Distinct().Count()}.",
                Subject = group.Key.Package,
                Element = services.Select(x => x.Container?.Fqn).FirstOrDefault(f => f is not null),
                File = Relative(r.RootDir, firstDirect.Project),
                Evidence = group.SelectMany(h => h.Advisories).Distinct(StringComparer.Ordinal).Concat(where).ToList(),
                Fix = QualityRules.VulnerableNuGet.Fix,
                HelpUrl = group.SelectMany(h => h.Advisories).Select(a => a[(a.IndexOf(": ", StringComparison.Ordinal) + 2)..]).FirstOrDefault(),
                Key = $"nuget|{group.Key.Package.ToLowerInvariant()}|{group.Key.Version}",
            });
        }
    }

    // ================================================================== npm

    private static void Npm(EngineResult r, ProjectInfo front, List<Finding> findings, List<string> notes, CancellationToken ct)
    {
        var dir = front.ProjectDir;
        if (!File.Exists(Path.Combine(dir, "package-lock.json")))
        {
            var manager = File.Exists(Path.Combine(dir, "pnpm-lock.yaml")) ? "pnpm"
                : File.Exists(Path.Combine(dir, "yarn.lock")) ? "yarn"
                : null;
            notes.Add(manager is null
                ? $"npm ({front.Name}): нет package-lock.json — проверка пропущена."
                : $"npm ({front.Name}): {manager}-проекты пока не проверяются (нужен package-lock.json).");
            return;
        }

        var omitDev = r.Config.Quality.AuditDevDependencies ? "" : " --omit=dev";
        var (file, args) = OperatingSystem.IsWindows()
            ? ("cmd.exe", $"/c npm audit --json{omitDev}")
            : ("npm", $"audit --json{omitDev}");
        var (code, output, error) = Run(file, args, dir, TimeSpan.FromMinutes(5), ct);
        var json = ExtractJson(output);
        if (json is null)
        {
            notes.Add($"npm ({front.Name}): проверка не выполнена (код {code}). {FirstLine(error, output)}");
            return;
        }

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var err))
        {
            var summary = err.TryGetProperty("summary", out var s) ? s.GetString() : err.ToString();
            notes.Add($"npm ({front.Name}): {summary}");
            return;
        }
        if (!root.TryGetProperty("vulnerabilities", out var vulnerabilities)) return;

        var container = r.Model.ContainerOfProject.GetValueOrDefault(front.FullPath);
        foreach (var item in vulnerabilities.EnumerateObject().OrderBy(v => v.Name, StringComparer.Ordinal))
        {
            var v = item.Value;
            var severity = MapSeverity(v.TryGetProperty("severity", out var sev) ? sev.GetString() : null);
            var range = v.TryGetProperty("range", out var rg) ? rg.GetString() ?? "" : "";
            var isDirect = v.TryGetProperty("isDirect", out var d) && d.ValueKind == JsonValueKind.True;
            var advisories = new List<string>();
            var via = new List<string>();
            if (v.TryGetProperty("via", out var viaArray))
            {
                foreach (var entry in viaArray.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.String) via.Add(entry.GetString()!);
                    else if (entry.ValueKind == JsonValueKind.Object)
                        advisories.Add($"{(entry.TryGetProperty("title", out var t) ? t.GetString() : "уязвимость")}" +
                                       (entry.TryGetProperty("url", out var u) ? $": {u.GetString()}" : ""));
                }
            }
            // пакет, уязвимый только «через» другой, — шум: исправляется вместе с первоисточником
            if (advisories.Count == 0 && via.Count > 0 && !isDirect) continue;

            var fix = v.TryGetProperty("fixAvailable", out var fa)
                ? fa.ValueKind switch
                {
                    JsonValueKind.True => "есть исправление (npm audit fix)",
                    JsonValueKind.Object => $"исправление: {(fa.TryGetProperty("name", out var n) ? n.GetString() : "")} {(fa.TryGetProperty("version", out var fv) ? fv.GetString() : "")}".Trim()
                                            + (fa.TryGetProperty("isSemVerMajor", out var major) && major.ValueKind == JsonValueKind.True ? " (мажорное обновление)" : ""),
                    _ => "исправления пока нет",
                }
                : "";
            findings.Add(new Finding
            {
                RuleId = QualityRules.VulnerableNpm.Id,
                Category = QualityRules.VulnerableNpm.Category,
                Title = QualityRules.VulnerableNpm.Title,
                Severity = severity,
                Message = $"{item.Name} ({range}) в {front.Name} — {(isDirect ? "прямая" : "транзитивная")} зависимость, уязвимость {SeverityName(severity)}. {fix}".Trim(),
                Subject = item.Name,
                Element = container?.Fqn,
                File = Relative(r.RootDir, Path.Combine(dir, "package.json")),
                Evidence = advisories.Concat(via.Select(x => "через " + x)).Distinct(StringComparer.Ordinal).ToList(),
                Fix = QualityRules.VulnerableNpm.Fix,
                HelpUrl = advisories.Select(a => a.Contains(": http", StringComparison.Ordinal) ? a[(a.IndexOf(": http", StringComparison.Ordinal) + 2)..] : null).FirstOrDefault(a => a is not null),
                Key = $"npm|{front.Name}|{item.Name}|{range}",
            });
        }
    }

    // ================================================================== общее

    private static Severity MapSeverity(string? level) => level?.ToLowerInvariant() switch
    {
        "critical" or "high" => Severity.Error,
        "moderate" or "medium" => Severity.Warning,
        _ => Severity.Info,
    };

    private static string SeverityName(Severity s) => s switch
    {
        Severity.Error => "высокая",
        Severity.Warning => "средняя",
        _ => "низкая",
    };

    private static string Relative(string root, string path)
    {
        var relative = Path.GetRelativePath(root, path);
        return relative.StartsWith("..", StringComparison.Ordinal) ? path : relative.Replace('\\', '/');
    }

    /// <summary>JSON из вывода: инструменты иногда печатают строки до него (предупреждения dotnet, баннеры npm).</summary>
    private static string? ExtractJson(string output)
    {
        var start = output.IndexOf('{');
        var end = output.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        var json = output[start..(end + 1)];
        try
        {
            using (JsonDocument.Parse(json))
            {
                return json;
            }
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string FirstLine(params string[] texts) =>
        texts.SelectMany(t => t.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).FirstOrDefault() ?? "";

    internal static (int Code, string Output, string Error) Run(string file, string args, string workDir, TimeSpan timeout, CancellationToken ct)
    {
        var info = new ProcessStartInfo(file, args)
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        info.Environment["NO_COLOR"] = "1";
        info.Environment["DOTNET_CLI_UI_LANGUAGE"] = "en";
        info.Environment["DOTNET_NOLOGO"] = "1";
        // MSBuildLocator прописал в наш процесс пути своего SDK: дочерний dotnet должен выбрать SDK сам (global.json репозитория)
        foreach (var name in new[] { "MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "MSBuildSDKsPath", "MSBuildLoadMicrosoftTargetsReadOnly" })
            info.Environment.Remove(name);
        Process? process;
        try
        {
            process = Process.Start(info);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            return (-1, "", $"{file} не найден: {ex.Message}");
        }
        if (process is null) return (-1, "", $"{file} не запустился");
        using (process)
        {
            process.StandardInput.Close();
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var error = process.StandardError.ReadToEndAsync(ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(timeout);
            try
            {
                process.WaitForExitAsync(limit.Token).GetAwaiter().GetResult();
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                }
                ct.ThrowIfCancellationRequested();
                return (-1, "", $"{file} не завершился за {timeout.TotalMinutes:0} мин.");
            }
            return (process.ExitCode, Safe(output), Safe(error));
        }

        static string Safe(Task<string> task)
        {
            try
            {
                return task.GetAwaiter().GetResult();
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException)
            {
                return "";
            }
        }
    }
}
