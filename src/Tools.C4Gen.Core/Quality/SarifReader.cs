using System.Text.Json;

namespace Tools.C4Gen.Quality;

/// <summary>Одна запись чужого отчёта SARIF: правило, уровень, текст и место (абсолютный путь файла или null).</summary>
internal sealed record SarifResult(
    string RuleId,
    Severity Severity,
    string Message,
    string? File,
    int Line,
    string? Title,
    string? Category,
    string? Description,
    string? HelpUrl);

/// <summary>
/// Чтение SARIF 2.1.0 и 1.0.0 — того, что пишут компилятор C# (ErrorLog: Sonar, CA, IDE, Roslynator…), ESLint, CodeQL,
/// Semgrep и другие. Берём только то, что нужно для находки: правило и его описание, уровень, сообщение, файл и строку.
/// Подавленные в коде (#pragma, SuppressMessage), «прошедшие» и «отсутствующие в базе» записи пропускаются.
/// </summary>
internal static class SarifReader
{
    private static readonly JsonDocumentOptions Options = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = 256,
    };

    private sealed record RuleInfo(string Id, string? Title, string? Category, string? Description, string? HelpUrl, string? DefaultLevel,
        IReadOnlyDictionary<string, string> MessageStrings);

    /// <param name="path">Файл отчёта.</param>
    /// <param name="rootDir">Корень профиля: от него — относительные пути без uriBaseId.</param>
    public static List<SarifResult> Read(string path, string rootDir)
    {
        using var stream = File.OpenRead(path);
        using var doc = JsonDocument.Parse(stream, Options);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("runs", out var runs) || runs.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("не SARIF: нет runs");

        var version = Str(root, "version") ?? "2.1.0";
        var legacy = version.StartsWith("1.", StringComparison.Ordinal);
        var results = new List<SarifResult>();
        foreach (var run in runs.EnumerateArray())
        {
            if (run.ValueKind != JsonValueKind.Object) continue;
            if (legacy) ReadRunV1(run, rootDir, results);
            else ReadRunV2(run, rootDir, results);
        }
        return results;
    }

    // ================================================================== SARIF 2.1.0

    private static void ReadRunV2(JsonElement run, string rootDir, List<SarifResult> results)
    {
        var rules = new Dictionary<string, RuleInfo>(StringComparer.Ordinal);
        var driverRules = new List<RuleInfo>();
        if (run.TryGetProperty("tool", out var tool) && tool.ValueKind == JsonValueKind.Object)
        {
            if (tool.TryGetProperty("driver", out var driver)) driverRules = RulesOf(driver, rules);
            if (tool.TryGetProperty("extensions", out var extensions) && extensions.ValueKind == JsonValueKind.Array)
                foreach (var extension in extensions.EnumerateArray()) RulesOf(extension, rules);
        }

        var bases = new Dictionary<string, string>(StringComparer.Ordinal);
        if (run.TryGetProperty("originalUriBaseIds", out var baseIds) && baseIds.ValueKind == JsonValueKind.Object)
            foreach (var property in baseIds.EnumerateObject())
                if (Str(property.Value, "uri") is { } uri && LocalPath(uri, null, rootDir) is { } dir) bases[property.Name] = dir;

        if (!run.TryGetProperty("results", out var list) || list.ValueKind != JsonValueKind.Array) return;
        foreach (var result in list.EnumerateArray())
        {
            if (result.ValueKind != JsonValueKind.Object) continue;
            if (Str(result, "kind") is "pass" or "notApplicable" or "informational") continue;
            if (Str(result, "baselineState") == "absent") continue;
            if (IsSuppressed(result)) continue;

            var ruleId = Str(result, "ruleId");
            if (ruleId is null && result.TryGetProperty("rule", out var ruleRef)) ruleId = Str(ruleRef, "id");
            var index = Int(result, "ruleIndex");
            if (ruleId is null && index >= 0 && index < driverRules.Count) ruleId = driverRules[index].Id;
            if (string.IsNullOrWhiteSpace(ruleId)) continue;
            var rule = rules.GetValueOrDefault(ruleId)
                       ?? (index >= 0 && index < driverRules.Count && driverRules[index].Id == ruleId ? driverRules[index] : null);

            var level = Str(result, "level") ?? rule?.DefaultLevel ?? "warning";
            var message = MessageV2(result, rule);

            string? file = null;
            var line = 0;
            if (result.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array)
            {
                foreach (var location in locations.EnumerateArray())
                {
                    if (!location.TryGetProperty("physicalLocation", out var physical)) continue;
                    if (physical.TryGetProperty("artifactLocation", out var artifact) && Str(artifact, "uri") is { } uri)
                    {
                        var baseDir = Str(artifact, "uriBaseId") is { } baseId ? bases.GetValueOrDefault(baseId) : null;
                        file = LocalPath(uri, baseDir, rootDir);
                    }
                    if (physical.TryGetProperty("region", out var region)) line = Math.Max(0, Int(region, "startLine"));
                    if (file is not null) break;
                }
            }

            results.Add(new SarifResult(ruleId, SeverityOf(level), message ?? rule?.Title ?? ruleId, file, line,
                rule?.Title, rule?.Category, rule?.Description, rule?.HelpUrl));
        }
    }

    private static List<RuleInfo> RulesOf(JsonElement component, Dictionary<string, RuleInfo> all)
    {
        var list = new List<RuleInfo>();
        if (component.ValueKind != JsonValueKind.Object || !component.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var rule in rules.EnumerateArray())
        {
            if (Str(rule, "id") is not { } id) continue;
            var messages = new Dictionary<string, string>(StringComparer.Ordinal);
            if (rule.TryGetProperty("messageStrings", out var strings) && strings.ValueKind == JsonValueKind.Object)
                foreach (var property in strings.EnumerateObject())
                    if (Text(property.Value) is { } text) messages[property.Name] = text;

            var info = new RuleInfo(
                id,
                Text(rule, "shortDescription") ?? Str(rule, "name"),
                rule.TryGetProperty("properties", out var properties) ? Str(properties, "category") : null,
                Text(rule, "fullDescription"),
                Str(rule, "helpUri"),
                rule.TryGetProperty("defaultConfiguration", out var configuration) ? Str(configuration, "level") : null,
                messages);
            list.Add(info);
            all.TryAdd(id, info);
        }
        return list;
    }

    /// <summary>message.text, иначе шаблон правила message.id с arguments ({0}, {1}…).</summary>
    private static string? MessageV2(JsonElement result, RuleInfo? rule)
    {
        if (!result.TryGetProperty("message", out var message)) return null;
        if (Text(message) is { Length: > 0 } text) return text;
        if (Str(message, "id") is not { } id || rule?.MessageStrings.GetValueOrDefault(id) is not { } template) return null;
        if (!message.TryGetProperty("arguments", out var arguments) || arguments.ValueKind != JsonValueKind.Array) return template;
        var i = 0;
        foreach (var argument in arguments.EnumerateArray())
        {
            template = template.Replace("{" + i + "}", argument.ValueKind == JsonValueKind.String ? argument.GetString() : argument.GetRawText(), StringComparison.Ordinal);
            i++;
        }
        return template;
    }

    /// <summary>Подавлено в коде или принято: suppressions без статуса или со статусом accepted.</summary>
    private static bool IsSuppressed(JsonElement result)
    {
        if (!result.TryGetProperty("suppressions", out var suppressions) || suppressions.ValueKind != JsonValueKind.Array) return false;
        foreach (var suppression in suppressions.EnumerateArray())
        {
            var status = Str(suppression, "status");
            if (status is null or "accepted") return true;
        }
        return false;
    }

    // ================================================================== SARIF 1.0.0 (ErrorLog без version=2.1)

    private static void ReadRunV1(JsonElement run, string rootDir, List<SarifResult> results)
    {
        var rules = new Dictionary<string, RuleInfo>(StringComparer.Ordinal);
        if (run.TryGetProperty("rules", out var map) && map.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in map.EnumerateObject())
            {
                var rule = property.Value;
                var id = Str(rule, "id") ?? property.Name;
                rules[id] = new RuleInfo(
                    id,
                    Text(rule, "shortDescription") ?? Str(rule, "name"),
                    rule.TryGetProperty("properties", out var properties) ? Str(properties, "category") : null,
                    Text(rule, "fullDescription"),
                    Str(rule, "helpUri"),
                    Str(rule, "defaultLevel"),
                    new Dictionary<string, string>());
            }
        }

        if (!run.TryGetProperty("results", out var list) || list.ValueKind != JsonValueKind.Array) return;
        foreach (var result in list.EnumerateArray())
        {
            if (result.ValueKind != JsonValueKind.Object) continue;
            if (Str(result, "ruleId") is not { Length: > 0 } ruleId) continue;
            var level = Str(result, "level") ?? rules.GetValueOrDefault(ruleId)?.DefaultLevel ?? "warning";
            if (level is "pass" or "notApplicable") continue;
            if (result.TryGetProperty("suppressionStates", out var states) && states.ValueKind == JsonValueKind.Array && states.GetArrayLength() > 0) continue;

            string? file = null;
            var line = 0;
            if (result.TryGetProperty("locations", out var locations) && locations.ValueKind == JsonValueKind.Array)
            {
                foreach (var location in locations.EnumerateArray())
                {
                    if (!location.TryGetProperty("resultFile", out var resultFile)) continue;
                    if (Str(resultFile, "uri") is { } uri) file = LocalPath(uri, null, rootDir);
                    if (resultFile.TryGetProperty("region", out var region)) line = Math.Max(0, Int(region, "startLine"));
                    if (file is not null) break;
                }
            }

            var rule = rules.GetValueOrDefault(ruleId);
            results.Add(new SarifResult(ruleId, SeverityOf(level), Text(result, "message") ?? rule?.Title ?? ruleId, file, line,
                rule?.Title, rule?.Category, rule?.Description, rule?.HelpUrl));
        }
    }

    // ================================================================== помощники

    internal static Severity SeverityOf(string level) => level switch
    {
        "error" => Severity.Error,
        "warning" => Severity.Warning,
        _ => Severity.Info, // note, none, open, review
    };

    /// <summary>file:///C:/x.cs → C:\x.cs; относительный — от baseDir (uriBaseId) или от корня профиля; http(s) — null.</summary>
    internal static string? LocalPath(string uri, string? baseDir, string rootDir)
    {
        if (string.IsNullOrWhiteSpace(uri)) return null;
        if (Uri.TryCreate(uri, UriKind.Absolute, out var absolute))
        {
            if (absolute.IsFile) return Path.GetFullPath(absolute.LocalPath);
            // «C:/x.cs» на Windows — Uri с одной буквой схемы; всё прочее (http…) — не файл профиля
            if (absolute.Scheme.Length > 1) return null;
        }
        var relative = Uri.UnescapeDataString(uri).Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(relative)) return Path.GetFullPath(relative);
        return Path.GetFullPath(Path.Combine(baseDir ?? rootDir, relative));
    }

    private static string? Str(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static int Int(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number
        && value.TryGetInt32(out var number)
            ? number
            : -1;

    /// <summary>Строка или объект { text, markdown }.</summary>
    private static string? Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? Text(value) : null;

    private static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Object => Str(value, "text") ?? Str(value, "markdown"),
        _ => null,
    };
}
