using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Orchestration;

/// <summary>
/// Элемент ресурса каталога (БД, кэш, брокер, IdP, внешняя система, актор) — как он выглядит в модели.
/// Каталог (встроенный + resources[] из c4gen.json) принадлежит оркестратору: анализатор ссылается на ресурс
/// как «resource:&lt;id&gt;», а заголовок, технологию, описание и теги берёт отсюда — одинаково для всех экосистем.
/// </summary>
public static class ResourceElements
{
    public static C4Element Create(C4Model model, Resource resource)
    {
        var element = model.AddRoot(Ids.ToId(resource.Id), resource.ElementKind, resource.Title);
        element.DiagramKind = resource.DiagramKind;
        element.Technology = resource.Kind is ResourceKind.Actor ? null : resource.Technology;
        element.Description = resource.Description;
        foreach (var tag in resource.Tags) element.Tags.Add(Ids.ToId(tag));
        if (resource.Kind is not (ResourceKind.Actor or ResourceKind.External)) element.Tags.Add("infrastructure");
        if (resource.External && resource.Kind is not (ResourceKind.Actor or ResourceKind.External)) element.Tags.Add("external");
        model.ResourceIds[element.Fqn] = resource.Id;
        return element;
    }

    /// <summary>Ресурсы, которые есть в модели всегда: акторы и внешние системы, объявленные в c4gen.json.</summary>
    public static IEnumerable<Resource> Declared(IEnumerable<Resource> catalog) =>
        catalog.Where(r => r.FromConfig && r.Kind is ResourceKind.Actor or ResourceKind.External);

    /// <summary>
    /// Ресурсы каталога по признаку: пакет, тип, секция, адрес (по маске адреса, затем по хосту), хост, имя маршрута.
    /// Один ресурс — не больше одного совпадения (первый подходящий признак).
    /// </summary>
    public static IEnumerable<(Resource Resource, string How)> Match(IEnumerable<Resource> catalog,
        string? package = null, string? type = null, string? section = null, string? url = null, string? host = null, string? route = null)
    {
        // адрес — хост и порт (порт есть у URL, «host:port», строки подключения); старые match.hosts сравниваются с хостом
        var (addressHost, port) = url is not null ? Address.OfUrl(url) : Address.Split(host);
        host = addressHost;
        foreach (var r in catalog)
        {
            if (r.Kind is ResourceKind.Actor) continue;
            var m = r.Match;
            if (package is not null && m.Packages.Any(p => ResourceCatalog.PackageMatches(package, p))) yield return (r, $"пакет {package}");
            else if (type is not null && m.Types.Contains(type, StringComparer.Ordinal)) yield return (r, $"тип {type}");
            else if (section is not null && Glob.Any(section, m.Sections)) yield return (r, $"секция {section}");
            else if (url is not null && Glob.Any(url, m.Urls)) yield return (r, $"адрес {url}");
            else if (host is not null && m.Addresses.Any(a => Address.Matches(a, host, port))) yield return (r, $"адрес {host}{(port is null ? "" : ":" + port)}");
            else if (host is not null && Glob.Any(host, m.Hosts)) yield return (r, $"хост {host}");
            else if (route is not null && Glob.Any(route, m.Routes)) yield return (r, $"маршрут {route}");
        }
    }

    /// <summary>Адрес из конфига: строка подключения («Host=db;Port=5432», «redis:6379,password=…») — по хосту и порту, иначе как URL.</summary>
    public static IEnumerable<(Resource Resource, string How)> MatchAddress(IEnumerable<Resource> catalog, string value) =>
        !value.Contains("://", StringComparison.Ordinal) && value.Contains('=')
            ? (HostOfConnectionString(value) is { } host ? Match(catalog, host: host) : Enumerable.Empty<(Resource Resource, string How)>())
            : Match(catalog, url: value);

    /// <summary>Признак ресурса из фрагмента (ResourceSignal) → совпадения каталога.</summary>
    public static IEnumerable<(Resource Resource, string How)> Match(IEnumerable<Resource> catalog, ResourceSignal signal) => signal.Kind switch
    {
        ResourceSignal.Package => Match(catalog, package: signal.Value).Concat(RegistryPackage(catalog, signal.Value)).DistinctBy(m => m.Resource.Id),
        ResourceSignal.Url when RegistryValue(catalog, signal.Value).FirstOrDefault() is { Resource: not null } byValue => [byValue],
        ResourceSignal.Type => Match(catalog, type: signal.Value),
        ResourceSignal.Section => Match(catalog, section: signal.Value),
        ResourceSignal.Url => Match(catalog, url: signal.Value),
        ResourceSignal.Host => Match(catalog, host: signal.Value),
        ResourceSignal.Route => Match(catalog, route: signal.Value),
        ResourceSignal.ConnectionString => HostOfConnectionString(signal.Value) is { } host ? Match(catalog, host: host) : Enumerable.Empty<(Resource Resource, string How)>(),
        _ => [],
    };

    /// <summary>
    /// Способ package записи реестра для фрагментов других анализаторов (npm и т.п.): у них нет «проекта сервиса» и deep —
    /// пакет единицы и есть пакет элемента.
    /// </summary>
    private static IEnumerable<(Resource Resource, string How)> RegistryPackage(IEnumerable<Resource> catalog, string package) =>
        catalog.Where(r => r.Kind is not ResourceKind.Actor
                           && r.Finds.Any(f => f.By == ResourceFind.Package && ResourceCatalog.PackageMatches(package, f.Value)))
            .Select(r => (r, $"пакет {package}"));

    /// <summary>Способ section записи реестра по значению (путь у фрагментов неизвестен): адрес из конфига другой экосистемы.</summary>
    private static IEnumerable<(Resource Resource, string How)> RegistryValue(IEnumerable<Resource> catalog, string value) =>
        catalog.Where(r => r.Kind is not ResourceKind.Actor
                           && r.Finds.Any(f => f.By == ResourceFind.Section && f.Value.Length > 0 && Glob.IsMatch(value, f.Value)))
            .Select(r => (r, $"адрес {value}"));

    /// <summary>
    /// «Host=db;Port=5432;…», «Server=tcp:x,1433;…», «Data Source=x», «redis:6379,password=…» → «хост[:порт]»;
    /// URL-строки (redis://, amqp://) — через адрес.
    /// </summary>
    internal static string? HostOfConnectionString(string value)
    {
        if (value.Contains("://", StringComparison.Ordinal))
        {
            var (h, p) = Address.OfUrl(value);
            return h is null ? null : p is null ? h : $"{h}:{p}";
        }
        string? host = null, port = null;
        foreach (var part in value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim();
            var text = part[(eq + 1)..].Trim();
            if (key.Equals("Host", StringComparison.OrdinalIgnoreCase) || key.Equals("Server", StringComparison.OrdinalIgnoreCase)
                || key.Equals("Data Source", StringComparison.OrdinalIgnoreCase) || key.Equals("Address", StringComparison.OrdinalIgnoreCase))
            {
                if (text.StartsWith("tcp:", StringComparison.OrdinalIgnoreCase)) text = text[4..];
                var cut = text.IndexOfAny([',', ':']);
                host ??= cut < 0 ? text : text[..cut];
                if (cut > 0 && port is null) port = new string(text[(cut + 1)..].TakeWhile(char.IsDigit).ToArray()) is { Length: > 0 } digits ? digits : null;
            }
            else if (key.Equals("Port", StringComparison.OrdinalIgnoreCase) && text.All(char.IsDigit) && text.Length > 0) port = text;
        }
        // StackExchange.Redis: «redis:6379,password=…» — без «=» в первой части
        if (host is null && value.Split(',')[0] is var first && !first.Contains('=') && first.Length > 0)
            (host, port) = Address.Split(first.Trim());
        return host is null ? null : port is null ? host : $"{host}:{port}";
    }
}

/// <summary>Адрес ресурса: хост (имя или IP) и порт. Маска адреса — «хост[:порт]», маски * и ? в обеих частях.</summary>
public static class Address
{
    /// <summary>«host:port» или «host» → части; IPv6 и прочее с несколькими «:» — целиком хост без порта.</summary>
    public static (string? Host, string? Port) Split(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return (null, null);
        var text = value.Trim();
        var colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon)
        {
            var port = text[(colon + 1)..];
            if (port.Length > 0 && port.All(c => char.IsDigit(c) || c is '*' or '?')) return (text[..colon], port);
        }
        return (text, null);
    }

    /// <summary>URL → хост и порт (явный; порт схемы по умолчанию не считается).</summary>
    public static (string? Host, string? Port) OfUrl(string url)
    {
        var host = Naming.HostName(url);
        if (host is null) return (null, null);
        var afterScheme = url.Contains("://", StringComparison.Ordinal) ? url[(url.IndexOf("://", StringComparison.Ordinal) + 3)..] : url;
        var authority = afterScheme.Split('/', '?', '#')[0];
        if (authority.Contains('@')) authority = authority[(authority.LastIndexOf('@') + 1)..];
        var (_, port) = Split(authority);
        return (host, port);
    }

    /// <summary>Маска «хост[:порт]» против адреса: хост — по маске; порт сверяется, только если он есть и в маске, и в адресе.</summary>
    public static bool Matches(string pattern, string host, string? port)
    {
        var (patternHost, patternPort) = Split(pattern);
        if (patternHost is null || !Glob.IsMatch(host, patternHost)) return false;
        return patternPort is null || port is null || Glob.IsMatch(port, patternPort);
    }
}
