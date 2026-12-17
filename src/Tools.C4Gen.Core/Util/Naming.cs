namespace Tools.C4Gen.Util;

public static class Naming
{
    private static readonly string[] ClientSuffixes = ["HttpClient", "Client", "Api", "Service", "Proxy", "Http"];

    /// <summary>
    /// Префикс для заголовков: общий префикс самой большой группы проектов с одинаковым первым сегментом.
    /// Посторонние проекты (Tools.*, Migrator) не обнуляют префикс основной части (Acme.*).
    /// </summary>
    public static string AutoPrefix(IEnumerable<string> names)
    {
        var main = names
            .GroupBy(n => n.Split('.')[0], StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .FirstOrDefault();
        return main is null || main.Count() < 2 ? "" : CommonPrefix(main);
    }

    /// <summary>Общий префикс по сегментам через точку: Acme.Service.A, Acme.Service.B → "Acme.Service.".</summary>
    public static string CommonPrefix(IEnumerable<string> names)
    {
        var split = names.Select(n => n.Split('.')).ToList();
        if (split.Count < 2) return "";
        var min = split.Min(s => s.Length);
        var k = 0;
        while (k < min - 1 && split.All(s => string.Equals(s[k], split[0][k], StringComparison.OrdinalIgnoreCase))) k++;
        return k == 0 ? "" : string.Join('.', split[0].Take(k)) + ".";
    }

    public static string StripPrefixes(string name, IReadOnlyList<string> prefixes)
    {
        foreach (var prefix in prefixes)
        {
            if (prefix.Length > 0 && name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return name[prefix.Length..].TrimStart('.');
        }
        return name;
    }

    public static string StripSuffixes(string name, IEnumerable<string> suffixes)
    {
        foreach (var suffix in suffixes.OrderByDescending(s => s.Length))
        {
            if (suffix.Length > 0 && name.Length > suffix.Length && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                return name[..^suffix.Length].TrimEnd('.');
        }
        return name;
    }

    /// <summary>Acme.Service.History.Domain относительно Acme.Service.History → Domain.</summary>
    public static string Relative(string projectName, string baseName, IReadOnlyList<string> prefixes) =>
        projectName.Length > baseName.Length + 1 && projectName.StartsWith(baseName + ".", StringComparison.OrdinalIgnoreCase)
            ? projectName[(baseName.Length + 1)..]
            : StripPrefixes(projectName, prefixes);

    public static string LastSegment(string name)
    {
        var i = name.LastIndexOfAny(['.', ':']);
        return i < 0 ? name : name[(i + 1)..];
    }

    public static string? LayerOf(string name)
    {
        bool Has(string s) => name.Contains(s, StringComparison.OrdinalIgnoreCase);
        if (Has("Domain")) return "Domain";
        if (Has("Application") || Has("UseCases")) return "Application";
        if (Has("Infrastructure") || Has("Persistence") || Has("Database")) return "Infrastructure";
        if (Has("Contracts") || Has("Abstractions") || Has("Shared")) return "Contracts";
        if (Has("Api") || Has("Web") || Has("Host")) return "Presentation";
        return null;
    }

    private static readonly HashSet<string> HostStopTokens = new(StringComparer.OrdinalIgnoreCase)
        { "api", "svc", "service", "services", "srv", "web", "app", "host", "http", "https", "internal", "backend", "server", "v1", "v2", "v3" };

    /// <summary>Ключ для сравнения: snake_case без подчёркиваний (PaymentGateway, payment-gateway → paymentgateway).</summary>
    public static string Key(string raw) => Ids.ToId(raw).Replace("_", "");

    /// <summary>IHistoryApi → historyapi → history (ключ для автосопоставления).</summary>
    public static string NormalizeClientName(string name)
    {
        var baseName = ClientBaseName(name);
        return baseName.Length == 0 ? "" : Key(baseName);
    }

    /// <summary>Полный хост из URL/«host:port» в нижнем регистре (включая localhost и IP); null, если не похоже на адрес.</summary>
    public static string? HostName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var host = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.Host
            : value.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split(':')[0];
        return string.IsNullOrWhiteSpace(host) || host.Contains(' ') ? null : host.ToLowerInvariant();
    }

    /// <summary>Хост из URL/«host:port»: первая DNS-метка. Для localhost/IP — null.</summary>
    public static string? HostLabel(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var host = Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length > 0
            ? uri.Host
            : value.Split('/', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Split(':')[0];
        if (string.IsNullOrWhiteSpace(host) || System.Net.IPAddress.TryParse(host, out _)) return null;
        var label = host.Split('.')[0];
        return label is "localhost" or "*" or "+" || !label.Any(char.IsLetter) ? null : label;
    }

    /// <summary>acme-registration-api → registration (служебные слова и префиксы выбрасываются).</summary>
    public static string HostKey(string label, IReadOnlySet<string> prefixTokens)
    {
        var tokens = label.Split(new[] { '-', '_' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !HostStopTokens.Contains(t) && !prefixTokens.Contains(t))
            .ToList();
        return tokens.Count == 0 ? "" : Key(string.Join("_", tokens));
    }

    private static readonly HashSet<string> TokenStopWords = new(StringComparer.OrdinalIgnoreCase)
        { "api", "client", "service", "services", "svc", "http", "https", "v1", "v2", "v3" };

    private static readonly HashSet<string> ServiceWords = new(StringComparer.OrdinalIgnoreCase)
        { "address", "addresses", "destinations", "destination", "url", "uri", "endpoint", "host", "routes", "route",
          "clusters", "cluster", "downstreamhostandports", "settings", "options", "config", "default" };

    /// <summary>Ключ без учёта порядка слов: InternalGateway и Gateway.Internal → «t:gatewayinternal».</summary>
    public static string TokenKey(string raw, IReadOnlySet<string> prefixTokens)
    {
        var tokens = Ids.ToId(raw).Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Where(t => !TokenStopWords.Contains(t) && !prefixTokens.Contains(t))
            .Order(StringComparer.Ordinal)
            .ToList();
        return tokens.Count == 0 ? "" : "t:" + string.Concat(tokens);
    }

    /// <summary>Имя похоже на название системы, а не на служебный ключ конфига (d1, Destinations, 0).</summary>
    public static bool IsMeaningfulName(string name) =>
        name.Count(c => char.IsLetter(c)) >= 3 && !ServiceWords.Contains(name) && !System.Text.RegularExpressions.Regex.IsMatch(name, @"^[a-z]\d+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>IHistoryApi → History, PaymentGatewayClient → PaymentGateway.</summary>
    /// <summary>Имена-заглушки в именованных клиентах: AddHttpClient(AccessSettings.ConnectionName) → берём AccessSettings.</summary>
    private static readonly HashSet<string> PlaceholderNames = new(StringComparer.OrdinalIgnoreCase)
        { "Name", "ClientName", "HttpClientName", "ConnectionName", "Key", "SectionName", "Section", "Id" };

    private static readonly string[] HolderSuffixes = ["Settings", "Options", "Configuration", "Config", "Constants", "Names"];

    public static string ClientBaseName(string name)
    {
        var s = LastSegment(name);
        var segments = name.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length >= 2 && PlaceholderNames.Contains(s))
        {
            s = segments[^2];
            foreach (var suffix in HolderSuffixes)
                if (s.Length > suffix.Length && s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    s = s[..^suffix.Length];
                    break;
                }
        }
        if (s.Length > 2 && s[0] == 'I' && char.IsUpper(s[1])) s = s[1..];
        bool changed;
        do
        {
            changed = false;
            foreach (var suffix in ClientSuffixes)
            {
                if (s.Length > suffix.Length && s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    s = s[..^suffix.Length];
                    changed = true;
                }
            }
        } while (changed);
        return s;
    }
}
