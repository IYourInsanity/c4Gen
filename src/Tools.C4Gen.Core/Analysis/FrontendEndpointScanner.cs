using System.Text.RegularExpressions;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Analysis;

/// <summary>
/// Каталог endpoints фронта (sources.frontend.endpointFiles): строковые литералы с путями API и адресами.
/// '/api/payments/{id}', `${API_URL}/payments/${id}`, "https://api.example.com/x" → FrontendCall.
/// Дальше пути сопоставляются с маршрутами шлюзов и с paths из openapi-спек.
/// </summary>
internal static class FrontendEndpointScanner
{
    private static readonly Regex Literal = new(@"(['""`])((?:(?!\1)[^\r\n\\]|\\.)*)\1", RegexOptions.Compiled);
    private static readonly Regex Placeholder = new(@"\$\{[^}]*\}", RegexOptions.Compiled);
    private static readonly string[] AssetExtensions = [".png", ".svg", ".jpg", ".jpeg", ".gif", ".css", ".scss", ".ico", ".woff", ".woff2", ".ttf", ".json", ".html"];

    public static void Scan(ProjectInfo frontend, IReadOnlyList<string> patterns)
    {
        if (!frontend.IsFrontend || !Directory.Exists(frontend.ProjectDir)) return;

        var files = patterns
            .SelectMany(p => Paths.ExpandGlob(frontend.ProjectDir, p))
            .Where(f => File.Exists(f) && !f.Contains("node_modules", StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal);

        foreach (var file in files)
        {
            string text;
            try
            {
                text = File.ReadAllText(file);
            }
            catch (IOException)
            {
                continue;
            }

            foreach (Match m in Literal.Matches(text))
            {
                if (Normalize(m.Groups[2].Value) is not { } call) continue;
                var line = 1 + text.AsSpan(0, m.Index).Count('\n');
                frontend.Facts.Add(new SourceFact(FactKind.FrontendCall, call, file, Line: line));
            }
        }

        var distinct = frontend.Facts.Distinct().ToList();
        frontend.Facts.Clear();
        frontend.Facts.AddRange(distinct);
    }

    /// <summary>Приводит литерал к пути (/payments/{x}) или URL; всё остальное — null.</summary>
    internal static string? Normalize(string raw)
    {
        var value = Placeholder.Replace(raw.Trim(), "{x}");
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return value;

        // `${API}/payments` → /payments: базовый адрес в начале отбрасываем.
        while (value.StartsWith("{x}", StringComparison.Ordinal)) value = value[3..];
        if (!value.StartsWith('/') || value.StartsWith("//", StringComparison.Ordinal)) return null;
        if (!value.Any(c => char.IsLetter(c))) return null;
        if (value.Contains(' ')) return null;
        if (AssetExtensions.Any(e => value.EndsWith(e, StringComparison.OrdinalIgnoreCase))) return null;
        var query = value.IndexOf('?');
        return query > 0 ? value[..query] : value;
    }
}
