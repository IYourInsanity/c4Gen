using System.Text;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Protocol;

/// <summary>
/// Ключи контрактов: нормализация (её делает анализатор — он знает свой синтаксис) и сопоставление (делает оркестратор).
/// Сопоставление возвращает «точность» совпадения: из нескольких подходящих предоставляющих побеждает самый точный —
/// так метод из спеки сервиса (`POST /api/payments/create`) точнее маршрута шлюза (`* /api/payments/**`).
/// </summary>
public static partial class ContractKeys
{
    public const string AnySegment = "{}";
    public const string Rest = "**";

    // ================================================================== http.route

    /// <summary>
    /// «МЕТОД /путь»: метод заглавными или *, без схемы, хоста, query и завершающего /;
    /// параметры {id}, {id:int}, ${id}, :id → {}; {*rest}, {**rest} → **.
    /// </summary>
    public static string HttpRoute(string? method, string path)
    {
        var m = string.IsNullOrWhiteSpace(method) ? "*" : method.Trim().ToUpperInvariant();
        return $"{m} {HttpPath(path)}";
    }

    public static string HttpPath(string path)
    {
        var p = path.Trim();
        // абсолютный адрес и шаблон ${API}/… — оставить только путь
        if (p.Contains("://", StringComparison.Ordinal))
        {
            var start = p.IndexOf("://", StringComparison.Ordinal) + 3;
            var slash = p.IndexOf('/', start);
            p = slash < 0 ? "/" : p[slash..];
        }
        p = LeadingTemplate().Replace(p, "");
        var cut = p.IndexOfAny(['?', '#']);
        if (cut >= 0) p = p[..cut];

        var segments = p.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Segment).ToList();
        return "/" + string.Join('/', segments);
    }

    private static string Segment(string s)
    {
        if (s == Rest) return Rest;
        if (s.StartsWith("{**", StringComparison.Ordinal) || s.StartsWith("{*", StringComparison.Ordinal)) return Rest;
        if (s.Contains('{') || s.Contains("${", StringComparison.Ordinal) || s.StartsWith(':') || s == "*") return AnySegment;
        return s;
    }

    /// <summary>Метод и сегменты пути из ключа «МЕТОД /путь» (без метода — любой).</summary>
    public static (string Method, string[] Segments) ParseHttp(string key)
    {
        var trimmed = key.Trim();
        var space = trimmed.IndexOf(' ');
        var (method, path) = space > 0 && !trimmed.StartsWith('/') ? (trimmed[..space], trimmed[(space + 1)..]) : ("*", trimmed);
        return (method.ToUpperInvariant(), path.Split('/', StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>
    /// Совпадение пути по шаблону: {} — один любой сегмент, ** — любой хвост (на любой из сторон).
    /// Точность: литеральный сегмент — 2, параметр — 1, хвост — 0. null — не совпало.
    /// </summary>
    public static int? MatchHttp(string requiredKey, string providedKey)
    {
        var (rm, rs) = ParseHttp(requiredKey);
        var (pm, ps) = ParseHttp(providedKey);
        if (rm != "*" && pm != "*" && rm != pm) return null;
        var score = MatchSegments(rs, 0, ps, 0);
        return score is null ? null : score + (rm == pm && rm != "*" ? 1 : 0);
    }

    private static int? MatchSegments(string[] r, int i, string[] p, int j)
    {
        if (i == r.Length && j == p.Length) return 0;
        if (j < p.Length && p[j] == Rest)
        {
            int? best = null;
            for (var k = i; k <= r.Length; k++)
            {
                var s = MatchSegments(r, k, p, j + 1);
                if (s is not null && (best is null || s > best)) best = s;
            }
            return best;
        }
        if (i < r.Length && r[i] == Rest)
        {
            int? best = null;
            for (var k = j; k <= p.Length; k++)
            {
                var s = MatchSegments(r, i + 1, p, k);
                if (s is not null && (best is null || s > best)) best = s;
            }
            return best;
        }
        if (i == r.Length || j == p.Length) return null;

        int score;
        if (r[i] == AnySegment || p[j] == AnySegment) score = 1;
        else if (string.Equals(r[i], p[j], StringComparison.OrdinalIgnoreCase)) score = 2;
        else return null;
        var rest = MatchSegments(r, i + 1, p, j + 1);
        return rest is null ? null : rest + score;
    }

    // ================================================================== общее

    /// <summary>Совпадение по режиму вида контракта (<see cref="MatchModes"/>). null — не совпало; больше — точнее.</summary>
    public static int? Match(string mode, string requiredKey, string providedKey) => mode switch
    {
        MatchModes.PathTemplate => MatchHttp(requiredKey, providedKey),
        MatchModes.CaseInsensitive => string.Equals(requiredKey, providedKey, StringComparison.OrdinalIgnoreCase) ? 1 : null,
        MatchModes.Glob => GlobMatch(requiredKey, providedKey) ? 1 + providedKey.Count(c => c is not ('*' or '?')) : null,
        _ => string.Equals(requiredKey, providedKey, StringComparison.Ordinal) ? 1 : null,
    };

    /// <summary>Маска предоставляющего (* — любые символы, ? — один) против ключа требующего.</summary>
    public static bool GlobMatch(string text, string pattern)
    {
        var regex = new StringBuilder("^");
        foreach (var c in pattern)
        {
            regex.Append(c switch
            {
                '*' => ".*",
                '?' => ".",
                _ => Regex.Escape(c.ToString()),
            });
        }
        regex.Append('$');
        return Regex.IsMatch(text, regex.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>${API}/…, ${baseUrl}… в начале пути из JS — база адреса, не часть маршрута.</summary>
    [GeneratedRegex(@"^\$\{[^}]*\}")]
    private static partial Regex LeadingTemplate();
}
