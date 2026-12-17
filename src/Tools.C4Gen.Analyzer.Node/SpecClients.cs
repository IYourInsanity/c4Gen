using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Analyzer.Node;

/// <param name="Spec">Как записано в конфиге: путь или адрес.</param>
/// <param name="File">Конфиг генератора относительно корня профиля.</param>
/// <param name="FullPath">Спека на диске; null — адрес (не скачивается) или файла нет.</param>
internal sealed record SpecReference(string Spec, string File, int Line, string Generator, string? FullPath);

internal sealed record SpecEndpoint(string Method, string Path);

internal sealed record ApiSpec(string? Title, List<SpecEndpoint> Endpoints);

/// <summary>
/// Клиенты, сгенерированные по OpenAPI-спекам: orval, openapi-ts (hey-api), openapi-generator (openapitools.json), NSwag, Kiota,
/// openapi-typescript и swagger-typescript-api в scripts. Локальная копия спеки — источник вызовов: каждый метод спеки — требование
/// http.route, и оркестратор найдёт сервис с той же спекой (или шлюз). Спека по адресу не скачивается — только предупреждение.
/// </summary>
internal static partial class SpecClients
{
    /// <summary>Конфиги генераторов (маски имён файлов в папке приложения и уровнем ниже).</summary>
    public static readonly string[] DefaultConfigs =
        ["orval.config.*", "openapi-ts.config.*", "openapitools.json", "*.nswag", "kiota-lock.json", "openapi-codegen.config.*", "swagger-typescript-api.config.*"];

    private static readonly string[] Methods = ["get", "put", "post", "delete", "options", "head", "patch", "trace"];

    public static List<SpecReference> References(NodePackage package, string root, IReadOnlyList<string> configMasks)
    {
        var result = new List<SpecReference>();
        foreach (var config in ConfigFiles(package.Dir, configMasks))
        {
            string text;
            try
            {
                text = File.ReadAllText(config);
            }
            catch (IOException)
            {
                continue;
            }
            var name = Path.GetFileName(config);
            var generator = name.StartsWith("orval", StringComparison.OrdinalIgnoreCase) ? "orval"
                : name.StartsWith("openapi-ts", StringComparison.OrdinalIgnoreCase) ? "openapi-ts"
                : name.Equals("openapitools.json", StringComparison.OrdinalIgnoreCase) ? "openapi-generator"
                : name.EndsWith(".nswag", StringComparison.OrdinalIgnoreCase) ? "NSwag"
                : name.Equals("kiota-lock.json", StringComparison.OrdinalIgnoreCase) ? "Kiota"
                : Path.GetFileNameWithoutExtension(name);
            var pattern = generator switch
            {
                "openapi-generator" => InputSpec(),
                "NSwag" => NswagUrl(),
                "Kiota" => KiotaLocation(),
                _ => ConfigInput(),
            };
            foreach (Match m in pattern.Matches(text))
                Add(result, m.Groups["s"].Value, config, root, 1 + text.AsSpan(0, m.Index).Count('\n'), generator);
        }

        // scripts в package.json: openapi-generator-cli generate -i …, openapi-typescript …, swagger-typescript-api -p …
        foreach (var (script, command) in package.Scripts)
        {
            if (!command.Contains("openapi", StringComparison.OrdinalIgnoreCase) && !command.Contains("swagger", StringComparison.OrdinalIgnoreCase)
                && !command.Contains("orval", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (Match m in ScriptInput().Matches(command))
                Add(result, m.Groups["s"].Value, Path.Combine(package.Dir, "package.json"), root, package.LineOf(script), $"scripts.{script}");
        }
        return result
            .GroupBy(r => r.FullPath ?? r.Spec, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    private static void Add(List<SpecReference> result, string spec, string configFile, string root, int line, string generator)
    {
        spec = spec.Trim();
        if (!IsSpec(spec)) return;
        string? full = null;
        if (!spec.Contains("://", StringComparison.Ordinal))
        {
            var candidate = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(configFile)!, spec.Replace('/', Path.DirectorySeparatorChar)));
            if (File.Exists(candidate)) full = candidate;
        }
        result.Add(new SpecReference(spec, PackageScanner.Relative(root, configFile), line, generator, full));
    }

    /// <summary>Похоже на спеку: адрес или .json/.yaml/.yml (не package.json и не tsconfig).</summary>
    private static bool IsSpec(string value)
    {
        if (value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return true;
        var name = Path.GetFileName(value);
        if (name.Equals("package.json", StringComparison.OrdinalIgnoreCase) || name.StartsWith("tsconfig", StringComparison.OrdinalIgnoreCase)) return false;
        return name.EndsWith(".json", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".yml", StringComparison.OrdinalIgnoreCase);
    }

    private static IEnumerable<string> ConfigFiles(string dir, IReadOnlyList<string> masks)
    {
        var dirs = new List<string> { dir };
        try
        {
            dirs.AddRange(Directory.GetDirectories(dir)
                .Where(d => !PackageScanner.SkipDirs.Contains(Path.GetFileName(d)) && !Path.GetFileName(d).StartsWith('.')
                            && !File.Exists(Path.Combine(d, "package.json")))
                .Order(StringComparer.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        foreach (var d in dirs)
        {
            string[] files;
            try
            {
                files = Directory.GetFiles(d);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                continue;
            }
            foreach (var file in files.Order(StringComparer.OrdinalIgnoreCase))
                if (masks.Any(m => PathGlob.IsMatch(Path.GetFileName(file), m))) yield return file;
        }
    }

    /// <summary>Спека: заголовок (info.title) и методы (paths). JSON — полностью, YAML — по отступам (paths → путь → метод).</summary>
    public static ApiSpec? Load(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (IOException)
        {
            return null;
        }
        return path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? ParseJson(text) : ParseYaml(text);
    }

    internal static ApiSpec? ParseJson(string text)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("paths", out var paths) || paths.ValueKind != JsonValueKind.Object) return null;
            string? title = null;
            if (root.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object
                && info.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String) title = t.GetString();
            var endpoints = new List<SpecEndpoint>();
            foreach (var p in paths.EnumerateObject())
            {
                if (p.Value.ValueKind != JsonValueKind.Object) continue;
                foreach (var operation in p.Value.EnumerateObject())
                    if (Methods.Contains(operation.Name.ToLowerInvariant())) endpoints.Add(new SpecEndpoint(operation.Name.ToUpperInvariant(), p.Name));
            }
            return new ApiSpec(title, endpoints);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ApiSpec? ParseYaml(string text)
    {
        var lines = text.Replace("\r", "").Split('\n');
        string? title = null;
        var endpoints = new List<SpecEndpoint>();
        var section = "";
        var pathIndent = -1;
        var methodIndent = -1;
        string? currentPath = null;
        foreach (var line in lines)
        {
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith('#')) continue;
            var indent = line.Length - line.TrimStart().Length;
            if (indent == 0)
            {
                section = line.TrimEnd().TrimEnd(':');
                pathIndent = methodIndent = -1;
                currentPath = null;
                continue;
            }
            if (section == "info" && title is null && YamlKey().Match(line) is { Success: true } info && info.Groups["k"].Value == "title")
            {
                title = info.Groups["v"].Value.Trim().Trim('\'', '"');
                continue;
            }
            if (section != "paths") continue;
            if (pathIndent < 0) pathIndent = indent;
            if (indent == pathIndent)
            {
                var key = line.Trim().TrimEnd(':').Trim().Trim('\'', '"');
                currentPath = key.StartsWith('/') ? key : null;
                methodIndent = -1;
                continue;
            }
            if (currentPath is null || indent < pathIndent) continue;
            if (methodIndent < 0) methodIndent = indent;
            if (indent != methodIndent) continue;
            var name = line.Trim().TrimEnd(':').Trim();
            var colon = name.IndexOf(':');
            if (colon >= 0) name = name[..colon];
            if (Methods.Contains(name.ToLowerInvariant())) endpoints.Add(new SpecEndpoint(name.ToUpperInvariant(), currentPath));
        }
        return endpoints.Count == 0 && title is null ? null : new ApiSpec(title, endpoints);
    }

    // orval / openapi-ts / openapi-codegen: input: './spec.json', input: { target: '…' }, path, spec
    [GeneratedRegex(@"\b(?:input|target|spec|path|schema)\s*:\s*(?<q>['""`])(?<s>[^'""`]+)\k<q>")]
    private static partial Regex ConfigInput();

    [GeneratedRegex(@"""inputSpec""\s*:\s*""(?<s>[^""]+)""")]
    private static partial Regex InputSpec();

    [GeneratedRegex(@"""(?:url|json|swaggerUrl)""\s*:\s*""(?<s>[^""]+)""")]
    private static partial Regex NswagUrl();

    [GeneratedRegex(@"""descriptionLocation""\s*:\s*""(?<s>[^""]+)""")]
    private static partial Regex KiotaLocation();

    [GeneratedRegex(@"(?:(?:-i|--input|--spec|-p|--path|--schema)\s+|openapi-typescript\s+)(?<q>['""]?)(?<s>[^\s'""]+)\k<q>")]
    private static partial Regex ScriptInput();

    [GeneratedRegex(@"^\s+(?<k>[A-Za-z_]+)\s*:\s*(?<v>.*)$")]
    private static partial Regex YamlKey();
}
