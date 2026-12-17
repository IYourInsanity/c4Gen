using System.Text.Json;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Analysis;

/// <summary>
/// Находит React-приложения по package.json (dependencies/devDependencies содержат react) и делает из них
/// контейнеры. Если рядом лежит .esproj из солюшена — дополняет его npm-зависимостями, а не дублирует.
/// Заголовок, система, id — через c4gen.json (systems[].frontends, elements[папка]).
/// </summary>
internal static class FrontendScanner
{
    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", ".git", ".vs", ".idea", ".vscode", "bin", "obj", "dist", "build", "out", ".next", "coverage", "docs", "public" };

    private const int MaxDepth = 6;

    /// <param name="roots">Где искать (уже раскрытые папки). Пусто — rootDir.</param>
    public static List<ProjectInfo> Scan(string rootDir, IReadOnlyList<string> roots, IEnumerable<ProjectInfo> loaded)
    {
        var esprojByDir = loaded
            .Where(p => p.FullPath.EndsWith(".esproj", StringComparison.OrdinalIgnoreCase))
            .GroupBy(p => Paths.WithTrailingSeparator(p.ProjectDir), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var searchRoots = roots.Count > 0 ? roots : new[] { rootDir };
        var result = new List<ProjectInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var packageJson in searchRoots.SelectMany(r => FindApps(r, 0)))
        {
            if (!seen.Add(packageJson)) continue;
            var dir = Path.GetDirectoryName(packageJson)!;
            var dependencies = ReadDependencies(packageJson);
            if (dependencies is null) continue;
            var npm = dependencies.Select(d => "npm:" + d).Order(StringComparer.Ordinal).ToList();

            if (esprojByDir.TryGetValue(Paths.WithTrailingSeparator(dir), out var esproj))
            {
                esproj.Packages.AddRange(npm.Except(esproj.Packages).ToList());
                esproj.IsFrontend = true;
                continue;
            }

            var info = new ProjectInfo
            {
                Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)),
                FullPath = packageJson,
                Kind = ProjectKind.Spa,
                IsFrontend = true,
                RelativePath = Path.GetRelativePath(rootDir, dir).Replace('\\', '/'),
            };
            info.Packages.AddRange(npm);
            result.Add(info);
        }
        return result;
    }

    private static IEnumerable<string> FindApps(string dir, int depth)
    {
        if (depth > MaxDepth || !Directory.Exists(dir)) yield break;

        var packageJson = Path.Combine(dir, "package.json");
        if (File.Exists(packageJson) && ReadDependencies(packageJson)?.Contains("react") == true)
        {
            yield return packageJson;
            yield break; // внутрь приложения не спускаемся
        }

        IEnumerable<string> subDirs;
        try
        {
            subDirs = Directory.GetDirectories(dir).Order(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            subDirs = [];
        }

        foreach (var sub in subDirs)
        {
            var name = Path.GetFileName(sub);
            if (SkippedDirs.Contains(name) || name.StartsWith('.')) continue;
            foreach (var app in FindApps(sub, depth + 1)) yield return app;
        }
    }

    private static HashSet<string>? ReadDependencies(string packageJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(packageJson), new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            });
            var result = new HashSet<string>(StringComparer.Ordinal);
            foreach (var section in new[] { "dependencies", "devDependencies", "peerDependencies" })
            {
                if (doc.RootElement.TryGetProperty(section, out var deps) && deps.ValueKind == JsonValueKind.Object)
                    foreach (var dep in deps.EnumerateObject()) result.Add(dep.Name);
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            return null;
        }
    }
}
