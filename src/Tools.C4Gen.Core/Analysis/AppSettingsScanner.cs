using System.Text.Json;
using System.Text.RegularExpressions;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Analysis;

/// <summary>
/// Разбирает конфиги сервиса (sources.configFiles) и выдаёт сырые факты; что они значат — решает сопоставление:
///  • Section — каждая корневая секция (для resources[].match.sections);
///  • Url — каждый абсолютный адрес (для match.urls / match.hosts);
///  • HttpClient — исходящий вызов: по шаблону (httpConfigTemplates) или, где шаблон не сработал,
///    по ключам Url/BaseUrl/Address/Endpoint/Host (Extra — адрес);
///  • TokenClient — адрес IdP из шаблона (сервис получает токены);
///  • ConfigMatch — совпал способ поиска section из реестра (путь и маска значения).
/// Адрес под секцией с «grpc» в имени — клиент gRPC (Detail начинается с «grpc:»), см. <see cref="IsGrpcPath"/>.
/// Значения, кроме адресов и имён, никуда не попадают (секреты остаются в конфиге); исключение — значения, совпавшие
/// с маской значения способа section: их архитектор попросил искать сам.
/// </summary>
internal static class AppSettingsScanner
{
    /// <summary>Ключ адреса: Url, BaseAddress, Endpoint… и те же с приставкой gRPC (GrpcUrl, GrpcAddress).</summary>
    private static readonly Regex EndpointKey = new(@"^(base|grpc)?(url|uri|address|baseaddress|endpoint|host|server|authority)$", RegexOptions.IgnoreCase);

    /// <summary>Служебные корневые секции: не зависимости.</summary>
    private static readonly HashSet<string> SkippedRoots = new(StringComparer.OrdinalIgnoreCase)
        { "Logging", "AllowedHosts", "ConnectionStrings", "Serilog", "Kestrel", "OpenTelemetry", "HealthChecks" };

    /// <summary>Маршруты шлюзов разбирает GatewayConfigScanner — здесь их адреса не трогаем.</summary>
    private static readonly HashSet<string> GatewayRoots = new(StringComparer.OrdinalIgnoreCase) { "ReverseProxy", "Routes", "ReRoutes" };

    public static void Scan(ProjectInfo project, IReadOnlyList<string> patterns, IReadOnlyList<HttpConfigTemplate> templates,
        IReadOnlyList<ResourceFind>? sectionFinds = null)
    {
        if (project.IsFrontend || !Directory.Exists(project.ProjectDir)) return;

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in ConfigFiles(project, patterns))
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip,
                    AllowTrailingCommas = true,
                });
                if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;

                foreach (var root in doc.RootElement.EnumerateObject())
                    if (!SkippedRoots.Contains(root.Name)) project.Facts.Add(new SourceFact(FactKind.Section, root.Name, file, root.Name));

                // Сначала шаблоны: что они покрыли, эвристика не трогает (иначе отключённые маршруты всплывут).
                var covered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var template in templates) ApplyTemplate(doc.RootElement, template, project, file, covered);
                Walk(doc.RootElement, "", "", project, file, covered);
                if (sectionFinds is { Count: > 0 }) FindSections(doc.RootElement, "", sectionFinds, project, file);
                CollectKeys(doc.RootElement, "", 0, keys, project, file);
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // Битый конфиг — не повод падать.
            }
        }

        var distinct = project.Facts.Distinct().ToList();
        project.Facts.Clear();
        project.Facts.AddRange(distinct);
    }

    /// <summary>Сколько ключей конфига запоминается на проект (подсказки путей): дальше — только то, что уже есть.</summary>
    public const int MaxKeys = 400;

    private const int MaxKeyDepth = 8;

    /// <summary>
    /// Ключи конфига для подсказок путей карточки «Найти по» (0.7.30): каждый узел — объект, массив или значение — как факт
    /// <see cref="FactKind.ConfigKey"/>. Индексы массивов свёрнуты в «*» (<c>Configuration:Routes:*:Host</c>), значений нет —
    /// секреты в кэш не попадают. Одинаковый ключ из разных файлов проекта — один факт (файл — где встретился первым).
    /// </summary>
    private static void CollectKeys(JsonElement element, string path, int depth, HashSet<string> seen, ProjectInfo project, string file)
    {
        if (depth >= MaxKeyDepth) return;
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var child = path.Length == 0 ? property.Name : $"{path}:{property.Name}";
                    AddKey(child, seen, project, file);
                    CollectKeys(property.Value, child, depth + 1, seen, project, file);
                }
                break;
            case JsonValueKind.Array:
                var childPath = path.Length == 0 ? "*" : $"{path}:*";
                foreach (var item in element.EnumerateArray())
                {
                    AddKey(childPath, seen, project, file);
                    CollectKeys(item, childPath, depth + 1, seen, project, file);
                }
                break;
        }
    }

    private static void AddKey(string key, HashSet<string> seen, ProjectInfo project, string file)
    {
        if (seen.Count >= MaxKeys || !seen.Add(key)) return;
        project.Facts.Add(new SourceFact(FactKind.ConfigKey, key, file));
    }

    /// <summary>
    /// Способы поиска section: весь файл, включая служебные секции (ConnectionStrings, Logging). Без маски значения —
    /// узел с подходящим путём (или его потомок: «Redis*» находит Redis:Host); с маской — строковое, числовое или логическое
    /// значение листа с подходящим путём.
    /// </summary>
    private static void FindSections(JsonElement element, string path, IReadOnlyList<ResourceFind> finds, ProjectInfo project, string file)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var childPath = path.Length == 0 ? property.Name : $"{path}:{property.Name}";
                    MatchSection(property.Value, childPath, finds, project, file);
                    FindSections(property.Value, childPath, finds, project, file);
                }
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                {
                    var childPath = $"{path}:{i++}";
                    MatchSection(item, childPath, finds, project, file);
                    FindSections(item, childPath, finds, project, file);
                }
                break;
        }
    }

    /// <summary>
    /// Те же совпадения способа section, что даёт разбор (<see cref="FindSections"/> и <see cref="MatchSection"/>), но без записи
    /// фактов: путь узла и значение листа (null — у узла-объекта или при пустой маске). Для «Проверить способы» (<c>FindProbe</c>);
    /// правило отбора здесь и в разборе — одно, менять только вместе.
    /// </summary>
    internal static IReadOnlyList<(string Path, string? Leaf)> SectionMatches(JsonElement root, ResourceFind find)
    {
        var found = new List<(string, string?)>();
        // «где угодно» без маски значения — каждый узел каждого конфига: разбор такой способ пропускает
        if (find.Value.Length == 0 && find.Path is null or "**") return found;
        VisitNodes(root, "", find, found);
        return found;
    }

    private static void VisitNodes(JsonElement element, string path, ResourceFind find, List<(string, string?)> found)
    {
        void Check(JsonElement value, string childPath)
        {
            var leaf = value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
                _ => null,
            };
            if (ConfigPath.Matches(find.Path, childPath))
            {
                if (find.Value.Length == 0) found.Add((childPath, null));
                else if (leaf is not null && Glob.IsMatch(leaf, find.Value)) found.Add((childPath, leaf));
            }
            VisitNodes(value, childPath, find, found);
        }

        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                    Check(property.Value, path.Length == 0 ? property.Name : $"{path}:{property.Name}");
                break;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray()) Check(item, $"{path}:{i++}");
                break;
        }
    }

    private static void MatchSection(JsonElement value, string path, IReadOnlyList<ResourceFind> finds, ProjectInfo project, string file)
    {
        var leaf = value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => null,
        };
        foreach (var find in finds)
        {
            // «где угодно» без маски значения — каждый узел каждого конфига: смысла нет, только раздутый кэш
            if (find.Value.Length == 0 && find.Path is null or "**") continue;
            if (!ConfigPath.Matches(find.Path, path)) continue;
            if (find.Value.Length == 0) project.Facts.Add(new SourceFact(FactKind.ConfigMatch, find.Key, file, path));
            else if (leaf is not null && Glob.IsMatch(leaf, find.Value)) project.Facts.Add(new SourceFact(FactKind.ConfigMatch, find.Key, file, path, leaf));
        }
    }

    public static IEnumerable<string> ConfigFiles(ProjectInfo project, IReadOnlyList<string> patterns) =>
        patterns
            .SelectMany(p => Paths.ExpandGlob(project.ProjectDir, p))
            .Where(f => File.Exists(f) && f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !Paths.IsInBuildOutput(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal);

    /// <param name="section">Имя ближайшей именованной секции (индексы массивов пропускаются).</param>
    /// <param name="inProxy">Внутри секции YARP (по форме Routes + Clusters, как бы она ни называлась).</param>
    private static void Walk(JsonElement element, string path, string section, ProjectInfo project, string file, HashSet<string> covered,
        bool inProxy = false)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    if (path.Length == 0 && SkippedRoots.Contains(property.Name)) continue;
                    var childPath = path.Length == 0 ? property.Name : $"{path}:{property.Name}";
                    if (covered.Contains(childPath)) continue;
                    var inGateway = inProxy || GatewayRoots.Contains(childPath.Split(':')[0]) || GatewayConfigScanner.IsYarp(property.Name, property.Value);

                    if (property.Value.ValueKind == JsonValueKind.String)
                    {
                        var value = property.Value.GetString() ?? "";
                        if (IsAbsoluteUrl(value)) project.Facts.Add(new SourceFact(FactKind.Url, value, file, childPath));
                        if (!inGateway && path.Length > 0 && EndpointKey.IsMatch(property.Name) && LooksLikeAddress(value))
                            project.Facts.Add(new SourceFact(FactKind.HttpClient, section.Length > 0 ? section : Naming.LastSegment(path), file,
                                $"{(IsGrpcPath(childPath) ? GrpcOrigin : "config")}:{childPath}", value));
                    }
                    else
                    {
                        Walk(property.Value, childPath, property.Name, project, file, covered, inGateway);
                    }
                }
                break;

            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in element.EnumerateArray())
                    Walk(item, $"{path}:{i++}", section, project, file, covered, inProxy);
                break;
        }
    }

    private static void ApplyTemplate(JsonElement root, HttpConfigTemplate template, ProjectInfo project, string file, HashSet<string> covered)
    {
        var segments = template.Section.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var matches = new List<(string Path, string Key, JsonElement Value)>();
        Match(root, segments, 0, "", "", matches);

        foreach (var (path, key, entry) in matches)
        {
            covered.Add(path);
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (template.Disabled is { Length: > 0 } && Get(entry, template.Disabled) is { ValueKind: JsonValueKind.True }) continue;

            if (Get(entry, template.Address) is { ValueKind: JsonValueKind.String } address && LooksLikeAddress(address.GetString() ?? ""))
            {
                var url = address.GetString()!;
                project.Facts.Add(new SourceFact(FactKind.HttpClient, key, file, $"{(IsGrpcPath(path) ? GrpcOrigin : "template")}:{path}:{template.Address}", url));
                if (IsAbsoluteUrl(url)) project.Facts.Add(new SourceFact(FactKind.Url, url, file, $"{path}:{template.Address}"));
            }

            if (template.IdentityProvider is { Length: > 0 }
                && Get(entry, template.IdentityProvider) is { ValueKind: JsonValueKind.String } idp
                && !string.IsNullOrWhiteSpace(idp.GetString()))
            {
                project.Facts.Add(new SourceFact(FactKind.TokenClient, idp.GetString()!, file, $"{path}:{template.IdentityProvider}"));
            }
        }
    }

    private static void Match(JsonElement element, string[] segments, int index, string path, string key, List<(string, string, JsonElement)> results)
    {
        if (index == segments.Length)
        {
            results.Add((path, key, element));
            return;
        }
        if (element.ValueKind != JsonValueKind.Object) return;
        foreach (var property in element.EnumerateObject())
        {
            if (!Glob.IsMatch(property.Name, segments[index])) continue;
            Match(property.Value, segments, index + 1, path.Length == 0 ? property.Name : $"{path}:{property.Name}", property.Name, results);
        }
    }

    /// <summary>Значение по пути «A:B» без учёта регистра.</summary>
    private static JsonElement? Get(JsonElement element, string path)
    {
        var current = element;
        foreach (var segment in path.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (current.ValueKind != JsonValueKind.Object) return null;
            var found = false;
            foreach (var property in current.EnumerateObject())
            {
                if (!property.Name.Equals(segment, StringComparison.OrdinalIgnoreCase)) continue;
                current = property.Value;
                found = true;
                break;
            }
            if (!found) return null;
        }
        return current;
    }

    /// <summary>Происхождение адреса gRPC-клиента в Detail факта HttpClient: «grpc:Grpc:Payments:Address».</summary>
    public const string GrpcOrigin = "grpc";

    /// <summary>
    /// Адрес в секции gRPC (Grpc:Payments:Address, GrpcClients:Policy:Url, Services:Policy:Grpc:Address) —
    /// клиент gRPC, а не HTTP: связь получает вид grpc.
    /// </summary>
    public static bool IsGrpcPath(string path) =>
        path.Split(':').Any(segment => segment.Contains("grpc", StringComparison.OrdinalIgnoreCase));

    /// <summary>appsettings.Staging.Kube.json → «Staging.Kube», appsettings.json → «base».</summary>
    public static string EnvironmentOf(string file)
    {
        var name = Path.GetFileNameWithoutExtension(file);
        var dot = name.IndexOf('.');
        return dot < 0 ? "base" : name[(dot + 1)..];
    }

    private static bool IsAbsoluteUrl(string value) =>
        value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeAddress(string value) =>
        value.Length > 0 && !value.StartsWith('{') && !value.Contains(' ') && !value.All(c => char.IsDigit(c));
}
