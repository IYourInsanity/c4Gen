namespace Tools.C4Gen.Util;

public static class Paths
{
    public static string Combine(string baseDir, string relative) =>
        Path.GetFullPath(Path.Combine(baseDir, relative
            .Replace('\\', Path.DirectorySeparatorChar)
            .Replace('/', Path.DirectorySeparatorChar)));

    public static bool IsInBuildOutput(string path)
    {
        var sep = Path.DirectorySeparatorChar;
        return path.Contains($"{sep}obj{sep}", StringComparison.OrdinalIgnoreCase)
               || path.Contains($"{sep}bin{sep}", StringComparison.OrdinalIgnoreCase);
    }

    public static string WithTrailingSeparator(string dir) =>
        Path.TrimEndingDirectorySeparator(dir) + Path.DirectorySeparatorChar;

    /// <summary>
    /// Раскрывает путь с масками относительно baseDir: «../../Frontend*», «apps/*/web», «config/appsettings.*.json».
    /// Возвращает существующие файлы и папки. Абсолютные пути тоже поддерживаются.
    /// </summary>
    public static List<string> ExpandGlob(string baseDir, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return [];
        var normalized = pattern.Trim().Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        var start = Path.IsPathRooted(normalized) ? Path.GetPathRoot(normalized)! : baseDir;
        var rest = Path.IsPathRooted(normalized) ? normalized[start.Length..] : normalized;

        var current = new List<string> { Path.GetFullPath(start) };
        var segments = rest.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            var segment = segments[i];
            var last = i == segments.Length - 1;
            var next = new List<string>();
            foreach (var dir in current.Where(d => Directory.Exists(d)))
            {
                if (segment == "**")
                {
                    // любая глубина, включая текущую папку
                    next.Add(dir);
                    next.AddRange(Descendants(dir));
                    continue;
                }

                if (segment is "." or ".." || (!segment.Contains('*') && !segment.Contains('?')))
                {
                    var candidate = Path.GetFullPath(Path.Combine(dir, segment));
                    if (Directory.Exists(candidate) || (last && File.Exists(candidate))) next.Add(candidate);
                    continue;
                }
                try
                {
                    next.AddRange(Directory.GetDirectories(dir, segment));
                    if (last) next.AddRange(Directory.GetFiles(dir, segment));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // недоступная папка — пропускаем
                }
            }
            current = next.Select(p => Path.GetFullPath(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        return current.Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static readonly HashSet<string> SkippedDirs = new(StringComparer.OrdinalIgnoreCase)
        { "node_modules", ".git", ".vs", ".idea", "bin", "obj", "dist", "build", "out", ".next", "coverage" };

    private static IEnumerable<string> Descendants(string dir)
    {
        string[] subs;
        try
        {
            subs = Directory.GetDirectories(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            subs = [];
        }
        foreach (var sub in subs)
        {
            if (SkippedDirs.Contains(Path.GetFileName(sub))) continue;
            yield return sub;
            foreach (var deeper in Descendants(sub)) yield return deeper;
        }
    }
}
