using System.IO;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Desktop.Services;

/// <summary>Относительно чего считается маска поля конфига.</summary>
public enum MaskBase
{
    None,
    /// <summary>Папка c4gen.json (solutions, frontend.paths).</summary>
    ConfigDir,
    /// <summary>Папка каждого .csproj (configFiles, openApi, apiClientConfigs).</summary>
    Projects,
    /// <summary>Папка каждого фронта — где лежит package.json (endpointFiles).</summary>
    Frontends,
    /// <summary>Имена проектов и папок фронтов (исключения источников).</summary>
    ProjectNames,
}

/// <summary>«Что найдёт эта маска» — прямо в редакторе, до запуска генерации.</summary>
public static class MaskPreview
{
    private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", ".git", ".vs", ".idea", "bin", "obj", "dist", "build", "out", ".next", "coverage", "docs" };

    /// <summary>Ключ — «Тип.Свойство» класса конфига.</summary>
    public static MaskBase BaseOf(Type owner, string property) => (owner.Name, property) switch
    {
        ("FrontendSourceConfig", "Paths") => MaskBase.ConfigDir,
        ("SourcesConfig", "ConfigFiles" or "OpenApi") => MaskBase.Projects,
        ("AdvancedConfig", "ApiClientConfigs") => MaskBase.Projects,
        ("FrontendSourceConfig", "EndpointFiles") => MaskBase.Frontends,
        ("SourceConfig", "Exclude") => MaskBase.ProjectNames,
        _ => MaskBase.None,
    };

    public static string Run(MaskBase kind, IReadOnlyList<string> masks, string configDir, string root)
    {
        if (masks.Count == 0) return "Список пуст — работают умолчания.";
        var lines = new List<string>();
        switch (kind)
        {
            case MaskBase.ConfigDir:
                foreach (var mask in masks)
                {
                    var found = Paths.ExpandGlob(configDir, mask).ToList();
                    lines.Add($"{mask}: {found.Count}");
                    lines.AddRange(found.Take(15).Select(f => "    " + Relative(root, f)));
                }
                break;

            case MaskBase.Projects or MaskBase.Frontends:
            {
                var dirs = (kind == MaskBase.Projects ? FindDirs(root, "*.csproj") : FindDirs(root, "package.json")).ToList();
                foreach (var mask in masks)
                {
                    var found = dirs.SelectMany(d => Paths.ExpandGlob(d, mask).Where(f => File.Exists(f))).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    var owners = found.Select(f => dirs.First(d => f.StartsWith(d, StringComparison.OrdinalIgnoreCase))).Distinct().Count();
                    lines.Add($"{mask}: {found.Count} файлов в {owners} из {dirs.Count} {(kind == MaskBase.Projects ? "проектов" : "фронтов")}");
                    lines.AddRange(found.Take(15).Select(f => "    " + Relative(root, f)));
                    if (found.Count > 15) lines.Add($"    … и ещё {found.Count - 15}");
                }
                break;
            }

            case MaskBase.ProjectNames:
            {
                var names = FindDirs(root, "*.csproj").SelectMany(d => Directory.GetFiles(d, "*.csproj")).Select(f => Path.GetFileNameWithoutExtension(f))
                    .Concat(FindDirs(root, "package.json").Select(d => Path.GetFileName(Path.TrimEndingDirectorySeparator(d))))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();
                foreach (var mask in masks)
                {
                    var found = names.Where(n => Glob.IsMatch(n, mask)).ToList();
                    lines.Add($"{mask}: {found.Count}");
                    lines.AddRange(found.Take(30).Select(n => "    " + n));
                }
                break;
            }

            default:
                return "";
        }
        return string.Join(Environment.NewLine, lines);
    }

    private static IEnumerable<string> FindDirs(string root, string marker)
    {
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((root, 0));
        while (stack.Count > 0)
        {
            var (dir, depth) = stack.Pop();
            string[] subs;
            bool hit;
            try
            {
                hit = Directory.EnumerateFiles(dir, marker).Any();
                subs = depth < 8 ? Directory.GetDirectories(dir) : Array.Empty<string>();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            if (hit)
            {
                yield return Paths.WithTrailingSeparator(dir);
                if (marker == "package.json") continue; // внутрь фронта не спускаемся
            }
            foreach (var sub in subs)
            {
                var name = Path.GetFileName(sub);
                if (!Skipped.Contains(name) && !name.StartsWith('.')) stack.Push((sub, depth + 1));
            }
        }
    }

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace('\\', '/');
}
