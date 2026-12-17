using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Util;

/// <summary>Простые маски: * и ?, без учёта регистра.</summary>
public static class Glob
{
    private static readonly ConcurrentDictionary<string, Regex> Cache = new(StringComparer.Ordinal);

    public static bool IsMatch(string text, string pattern) =>
        Cache.GetOrAdd(pattern, p => new Regex(
                "^" + Regex.Escape(p).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            .IsMatch(text);

    public static bool Any(string text, IEnumerable<string>? patterns) =>
        patterns is not null && patterns.Any(p => !string.IsNullOrWhiteSpace(p) && IsMatch(text, p));
}
