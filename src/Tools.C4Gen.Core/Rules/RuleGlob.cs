using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Rules;

/// <summary>
/// Маски правил (одинаково во where, els, файлах): * — любые символы, кроме /; ** — любые, включая /;
/// «**/» в начале или середине — ноль и больше папок; ? — один символ. Без учёта регистра.
/// «~» в начале — регулярное выражение .NET (поиск, не полное совпадение).
/// </summary>
public static class RuleGlob
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(1);

    public static bool IsMatch(string text, string mask)
    {
        var regex = Cache.GetOrAdd(mask, Compile);
        return regex.IsMatch(text.Replace('\\', '/'));
    }

    /// <exception cref="ArgumentException">Неверное регулярное выражение после «~».</exception>
    private static Regex Compile(string mask)
    {
        const RegexOptions options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
        if (mask.StartsWith('~')) return new Regex(mask[1..], options, RegexTimeout);
        return new Regex(ToPattern(mask), options, RegexTimeout);
    }

    internal static string ToPattern(string mask)
    {
        var m = mask.Replace('\\', '/');
        var sb = new StringBuilder("^");
        for (var i = 0; i < m.Length; i++)
        {
            var c = m[i];
            if (c == '*' && i + 1 < m.Length && m[i + 1] == '*')
            {
                var slash = i + 2 < m.Length && m[i + 2] == '/';
                var atStart = i == 0 || m[i - 1] == '/';
                if (slash && atStart)
                {
                    sb.Append("(?:.*/)?");
                    i += 2;
                }
                else
                {
                    sb.Append(".*");
                    i += 1;
                }
                continue;
            }
            sb.Append(c switch
            {
                '*' => "[^/]*",
                '?' => "[^/]",
                _ => Regex.Escape(c.ToString()),
            });
        }
        return sb.Append('$').ToString();
    }

    /// <summary>Папка до первого символа маски: «.c4gen/rules/*.lua» → &lt;baseDir&gt;/.c4gen/rules.</summary>
    public static string Root(string baseDir, string mask)
    {
        var normalized = mask.Replace('\\', '/');
        var full = Path.IsPathRooted(normalized) ? normalized : Path.Combine(baseDir, normalized).Replace('\\', '/');
        var wildcard = full.IndexOfAny(['*', '?']);
        var cut = full.LastIndexOf('/', wildcard < 0 ? full.Length - 1 : wildcard);
        return Path.GetFullPath(cut < 0 ? baseDir : full[..cut]);
    }

    /// <summary>Файлы по маске относительно папки: «.c4gen/rules/*.lua», «rules/**/*.lua». Абсолютная маска — как есть.</summary>
    public static IEnumerable<string> Files(string baseDir, string mask)
    {
        var normalized = mask.Replace('\\', '/');
        var full = Path.IsPathRooted(normalized) ? normalized : Path.Combine(baseDir, normalized).Replace('\\', '/');
        var wildcard = full.IndexOfAny(['*', '?']);
        if (wildcard < 0)
        {
            if (File.Exists(full)) yield return Path.GetFullPath(full);
            yield break;
        }
        var cut = full.LastIndexOf('/', wildcard);
        var root = cut < 0 ? "." : full[..cut];
        if (!Directory.Exists(root)) yield break;
        var pattern = full[(cut + 1)..];
        var recursive = pattern.Contains("**", StringComparison.Ordinal) || pattern.Contains('/');
        foreach (var file in Directory.EnumerateFiles(root, "*", recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (relative.Split('/').Any(s => s is "bin" or "obj" or "node_modules" or ".git")) continue;
            if (IsMatch(relative, pattern)) yield return Path.GetFullPath(file);
        }
    }
}
