using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Orchestration;

/// <summary>Экосистема в папке профиля: найдена ли, подключена ли в конфиге, участвует ли в сборке.</summary>
/// <param name="Reason">Почему: «3 солюшена», «mod-list.json», «подключён в c4gen.json», «выключен».</param>
public sealed record DetectedAnalyzer(
    string Id,
    string Name,
    bool Detected,
    bool Enabled,
    string Reason,
    AnalyzerConfig? Settings,
    AnalyzerManifest? Manifest)
{
    public bool IsDotnet => string.Equals(Id, FragmentBridge.AnalyzerId, StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// Какие анализаторы участвуют в сборке. Профиль — это папка, а не солюшен: .NET — один из источников наравне с другими.
/// <list type="bullet">
/// <item>dotnet — если в папке есть солюшены (или они указаны источниками dotnet);</item>
/// <item>установленные анализаторы — по detect.files своего манифеста (только корень и неглубоко, без node_modules/bin/obj);</item>
/// <item>раздел analyzers в c4gen.json: enabled: false выключает найденный, запись без найденного — подключает явно.</item>
/// </list>
/// </summary>
public static class AnalyzerDiscovery
{
    internal const int MaxDepth = 3;
    internal static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bin", "obj", ".git", ".vs", ".idea", ".c4gen", "packages", "dist", "build", "out",
    };

    /// <summary>Установленные анализаторы: analyzers/ рядом с c4gen и %AppData%\c4gen\analyzers (первый по id выигрывает).</summary>
    public static IReadOnlyList<AnalyzerManifest> Installed()
    {
        var result = new Dictionary<string, AnalyzerManifest>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in ManifestRoots().Where(Directory.Exists))
        foreach (var file in Directory.EnumerateFiles(root, AnalyzerManifest.FileName, SearchOption.AllDirectories))
        {
            try
            {
                var manifest = ProtocolJson.ReadManifestFile(file);
                if (manifest.Supports(Fragment.CurrentProtocol)) result.TryAdd(manifest.Id, manifest);
            }
            catch (ProtocolException)
            {
                // битый манифест чужого анализатора не мешает остальным
            }
        }
        return result.Values.OrderBy(m => m.Id, StringComparer.Ordinal).ToList();
    }

    public static IEnumerable<string> ManifestRoots()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "analyzers");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "c4gen", "analyzers");
    }

    public static List<DetectedAnalyzer> Detect(string rootDir, C4GenConfig config, IReadOnlyList<string> inputs) =>
        Detect(rootDir, config, inputs, Installed());

    public static List<DetectedAnalyzer> Detect(string rootDir, C4GenConfig config, IReadOnlyList<string> inputs, IReadOnlyList<AnalyzerManifest> installed)
    {
        var result = new List<DetectedAnalyzer>();
        var manifests = installed.ToDictionary(m => m.Id, StringComparer.OrdinalIgnoreCase);

        // ---- .NET: по солюшенам (встроен, манифест — для описания)
        var dotnetSettings = config.Analyzers.GetValueOrDefault(FragmentBridge.AnalyzerId);
        var solutions = C4GenEngine.ResolveSolutions(inputs, config, rootDir, []);
        var dotnetFound = solutions.Count > 0;
        var dotnetOn = (dotnetSettings?.Enabled ?? true) && (dotnetFound || dotnetSettings?.Fragment is { Length: > 0 });
        result.Add(new DetectedAnalyzer(
            FragmentBridge.AnalyzerId,
            manifests.GetValueOrDefault(FragmentBridge.AnalyzerId)?.Name ?? ".NET",
            dotnetFound,
            dotnetOn,
            dotnetSettings is { Enabled: false } ? "выключен в c4gen.json"
            : dotnetFound ? (solutions.All(C4GenEngine.IsProjectFile)
                    ? Count(solutions.Count, "проект", "проекта", "проектов") + " без солюшена"
                    : Count(solutions.Count, "солюшен", "солюшена", "солюшенов"))
                + ": " + string.Join(", ", solutions.Take(3).Select(s => Path.GetFileName(s))) + (solutions.Count > 3 ? "…" : "")
            : dotnetSettings?.Fragment is { Length: > 0 } ? "готовый фрагмент"
            : "в папке не найдено: " + string.Join(", ", manifests.GetValueOrDefault(FragmentBridge.AnalyzerId)?.Detect?.Files.Take(2) ?? ["*.slnx", "*.sln"]),
            dotnetSettings,
            manifests.GetValueOrDefault(FragmentBridge.AnalyzerId)));

        // ---- установленные и подключённые
        var ids = manifests.Keys.Concat(config.Analyzers.Keys).Concat(config.Sources.Where(s => s.Enabled).Select(s => s.Analyzer))
            .Where(id => !string.Equals(id, FragmentBridge.AnalyzerId, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);
        foreach (var id in ids)
        {
            var manifest = manifests.GetValueOrDefault(id);
            var settings = config.Analyzers.GetValueOrDefault(id);
            var hit = config.DetectAnalyzers && manifest?.Detect is { } rule ? Match(rootDir, rule) : null;
            // источники в реестре включают анализатор так же, как найденные файлы
            var sources = config.SourcesOf(id).Select(s => s.Path).ToList();
            var detected = hit is not null || sources.Count > 0;
            var enabled = settings is null ? detected : settings.Enabled;
            var reason = settings is { Enabled: false } ? "выключен в c4gen.json"
                : sources.Count > 0 ? "источники: " + string.Join(", ", sources.Take(3)) + (sources.Count > 3 ? "…" : "")
                : detected ? "найдено: " + hit
                : settings is not null ? "подключён в c4gen.json"
                : "в папке не найдено";
            result.Add(new DetectedAnalyzer(id, manifest?.Name ?? id, detected, enabled, reason, settings, manifest));
        }
        return result;
    }

    /// <summary>Сообщение, когда участвовать некому.</summary>
    public static string NothingFound(string rootDir, IReadOnlyList<DetectedAnalyzer> analyzers)
    {
        var known = analyzers.Select(a => $"{a.Name} ({string.Join(", ", a.Manifest?.Detect?.Files ?? (a.IsDotnet ? ["*.slnx", "*.sln"] : ["подключается в c4gen.json"]))})");
        return $"В {rootDir} не найдено ничего, что умеют разбирать анализаторы: {string.Join("; ", known)}. " +
               "Выберите другую папку профиля или подключите анализатор в разделе analyzers c4gen.json.";
    }

    /// <summary>
    /// Первый файл по маскам detect: «имя» и «*.ext» — в корне, «*/имя» — уровнем ниже, «**/имя» — до трёх уровней.
    /// Возвращает относительный путь найденного или null.
    /// </summary>
    public static string? Match(string rootDir, DetectRule rule)
    {
        foreach (var pattern in rule.Files.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            var normalized = pattern.Replace('\\', '/');
            var (depth, mask) = normalized.StartsWith("**/", StringComparison.Ordinal) ? (MaxDepth, normalized[3..])
                : normalized.StartsWith("*/", StringComparison.Ordinal) ? (1, normalized[2..])
                : (0, normalized);
            if (mask.Contains('/')) continue;
            if (Find(rootDir, rootDir, mask, depth, rule.Exclude) is { } found) return found;
        }
        return null;
    }

    private static string? Find(string rootDir, string dir, string mask, int depth, List<string> exclude)
    {
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(dir, mask);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null;
        }
        foreach (var file in files)
        {
            var relative = Path.GetRelativePath(rootDir, file).Replace('\\', '/');
            if (!Glob.Any(relative, exclude)) return relative;
        }
        if (depth == 0) return null;

        IEnumerable<string> subdirs;
        try
        {
            subdirs = Directory.EnumerateDirectories(dir).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return null;
        }
        foreach (var sub in subdirs.Where(d => !SkipDirs.Contains(Path.GetFileName(d))))
            if (Find(rootDir, sub, mask, depth - 1, exclude) is { } found) return found;
        return null;
    }

    private static string Count(int n, string one, string few, string many)
    {
        var word = (n % 100) is >= 11 and <= 14 ? many : (n % 10) switch { 1 => one, >= 2 and <= 4 => few, _ => many };
        return $"{n} {word}";
    }
}
