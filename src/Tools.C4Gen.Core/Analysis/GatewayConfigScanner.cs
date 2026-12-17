using System.Text.Json;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Analysis;

/// <summary>
/// Маршруты шлюзов из конфигов: YARP (секция ReverseProxy или любая другая с Routes + Clusters, объектами или массивами)
/// и Ocelot (Routes/ReRoutes: DownstreamPathTemplate, DownstreamHostAndPorts, ServiceName для service discovery).
/// Файлы — gatewayConfigs (по умолчанию appsettings*, ocelot*, yarp*). Маршруты YARP в коде ищет SourceScanner.
/// </summary>
internal static class GatewayConfigScanner
{
    public static void Scan(ProjectInfo project, IReadOnlyList<string> patterns)
    {
        if (project.IsFrontend || !project.IsDeployable || !Directory.Exists(project.ProjectDir)) return;

        var files = patterns
            .SelectMany(p => Paths.ExpandGlob(project.ProjectDir, p))
            .Where(f => File.Exists(f) && f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !Paths.IsInBuildOutput(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal);

        foreach (var file in files)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
                var read = new FileScan();
                var start = project.GatewayRoutes.Count;
                Walk(doc.RootElement, project, file, 0, "", read);
                var count = project.GatewayRoutes.Count - start;
                project.GatewayFiles.Add(new GatewayFile(file, read.Sections.Count == 0 ? null : string.Join(", ", read.Sections),
                    count, read.Clusters, read.Note ?? (count == 0 ? "маршрутов нет" : null)));
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                project.GatewayFiles.Add(new GatewayFile(file, null, 0, 0, ex is JsonException ? "ошибка JSON" : "ошибка чтения"));
            }
        }
    }

    private sealed class FileScan
    {
        public List<string> Sections { get; } = [];
        public int Clusters { get; set; }
        public string? Note { get; set; }
    }

    /// <summary>Ищем секции ReverseProxy (YARP) и Routes/ReRoutes (Ocelot) на любой глубине.</summary>
    private static void Walk(JsonElement element, ProjectInfo project, string file, int depth, string parent, FileScan read)
    {
        if (element.ValueKind != JsonValueKind.Object || depth > 4) return;

        foreach (var property in element.EnumerateObject())
        {
            // YARP узнаём по форме (Routes + Clusters), а не по имени: LoadFromConfig(GetSection("ReverseProxyConfiguration"))
            var path = parent.Length == 0 ? property.Name : parent + ":" + property.Name;
            var value = property.Value;
            var yarp = IsYarp(property.Name, value);
            if (yarp || property.Name.Contains("ReverseProxy", StringComparison.OrdinalIgnoreCase))
            {
                read.Sections.Add(path);
                if (!TryGet(value, "Routes", out var routes) || routes.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array)
                    || !TryGet(value, "Clusters", out var clusters) || clusters.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
                    read.Note = "секция не в форме Routes + Clusters";
                if (TryGet(value, "Clusters", out var definitions))
                    read.Clusters += Items(definitions, "ClusterId").Count();
            }
            if (yarp) ReadYarp(value, project, file);
            else if ((property.Name.Equals("Routes", StringComparison.OrdinalIgnoreCase) || property.Name.Equals("ReRoutes", StringComparison.OrdinalIgnoreCase))
                     && value.ValueKind == JsonValueKind.Array)
            {
                read.Sections.Add(path);
                ReadOcelot(value, project, file);
            }
            else if (value.ValueKind == JsonValueKind.Object)
                Walk(value, project, file, depth + 1, path, read);
        }
    }

    /// <summary>Секция YARP: ReverseProxy или любой объект с Routes и Clusters (имя секции задаёт код).</summary>
    internal static bool IsYarp(string name, JsonElement value) =>
        value.ValueKind == JsonValueKind.Object
        && (name.Equals("ReverseProxy", StringComparison.OrdinalIgnoreCase)
            || TryGet(value, "Routes", out var routes) && routes.ValueKind is JsonValueKind.Object or JsonValueKind.Array
               && TryGet(value, "Clusters", out var clusters) && clusters.ValueKind is JsonValueKind.Object or JsonValueKind.Array);

    private static void ReadYarp(JsonElement proxy, ProjectInfo project, string file)
    {
        if (TryGet(proxy, "Routes", out var routes))
        {
            foreach (var (key, route) in Items(routes, "RouteId"))
            {
                var path = TryGet(route, "Match", out var match) ? Str(match, "Path") : null;
                project.GatewayRoutes.Add(new GatewayRoute(key, Str(route, "ClusterId"), path, path, file, "YARP"));
            }
        }

        if (TryGet(proxy, "Clusters", out var clusters))
        {
            foreach (var (clusterId, cluster) in Items(clusters, "ClusterId"))
            {
                if (!TryGet(cluster, "Destinations", out var destinations)) continue;
                foreach (var (_, destination) in Items(destinations, "Name"))
                    if (Str(destination, "Address") is { } address) project.AddClusterAddress(clusterId, address);
            }
        }
    }

    private static void ReadOcelot(JsonElement routes, ProjectInfo project, string file)
    {
        var index = 0;
        foreach (var route in routes.EnumerateArray())
        {
            index++;
            if (route.ValueKind != JsonValueKind.Object) continue;
            var downstream = Str(route, "DownstreamPathTemplate");
            var upstream = Str(route, "UpstreamPathTemplate");
            if (downstream is null && upstream is null) continue;

            // ServiceName — service discovery (хоста нет); иначе свой «кластер» на маршрут.
            var serviceName = Str(route, "ServiceName");
            var clusterId = serviceName ?? $"{Path.GetFileName(file)}#{index}";
            if (TryGet(route, "DownstreamHostAndPorts", out var hosts) && hosts.ValueKind == JsonValueKind.Array)
            {
                foreach (var host in hosts.EnumerateArray())
                    if (host.ValueKind == JsonValueKind.Object && Str(host, "Host") is { } h) project.AddClusterAddress(clusterId, h);
            }

            var routeId = Str(route, "Key") ?? upstream ?? downstream!;
            project.GatewayRoutes.Add(new GatewayRoute(routeId, clusterId, downstream ?? upstream, upstream ?? downstream, file, "Ocelot"));
        }
    }

    /// <summary>YARP позволяет и словарь {"id": {...}}, и массив [{"RouteId": "id", ...}].</summary>
    private static IEnumerable<(string Key, JsonElement Value)> Items(JsonElement container, string idProperty)
    {
        if (container.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in container.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Object) yield return (p.Name, p.Value);
        }
        else if (container.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var item in container.EnumerateArray())
            {
                i++;
                if (item.ValueKind == JsonValueKind.Object) yield return (Str(item, idProperty) ?? $"#{i}", item);
            }
        }
    }

    private static bool TryGet(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in element.EnumerateObject())
            {
                if (p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    value = p.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static string? Str(JsonElement element, string name) =>
        TryGet(element, name, out var value) && value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
