using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Analysis;

/// <summary>
/// OpenAPI: какие спеки предоставляет проект (openapi/*.json) и на какие ссылается как клиент
/// (конфиги генераторов клиентов: .nswag, orval, openapi-typescript, kiota, скрипты package.json).
/// </summary>
internal static class OpenApiScanner
{
    private static readonly string[] Methods = ["get", "post", "put", "delete", "patch", "head", "options"];

    /// <summary>Путь к .json/.yaml или URL внутри любого текста (в кавычках или в командной строке скрипта).</summary>
    private static readonly Regex SpecToken = new(@"(?<![\w.])((?:https?://)?[^\s""'`,()=<>]+?\.(?:json|ya?ml))(?![\w])", RegexOptions.IgnoreCase);

    public static void ScanSpecs(ProjectInfo project, IReadOnlyList<string> patterns)
    {
        if (project.IsFrontend || !Directory.Exists(project.ProjectDir)) return;

        var files = patterns
            .SelectMany(p => Paths.ExpandGlob(project.ProjectDir, p))
            .Where(f => File.Exists(f) && f.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && !Paths.IsInBuildOutput(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.Ordinal);

        foreach (var file in files)
        {
            if (Parse(file) is { } doc) project.OpenApiDocs.Add(doc);
        }
    }

    /// <summary>Спека из файла (в т.ч. копия у фронта для генератора клиента); null — не openapi.</summary>
    public static OpenApiDoc? Parse(string file)
    {
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(file), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !(root.TryGetProperty("openapi", out _) || root.TryGetProperty("swagger", out _)))
                return null;

            string? title = null, version = null;
            if (root.TryGetProperty("info", out var info) && info.ValueKind == JsonValueKind.Object)
            {
                title = info.TryGetProperty("title", out var t) ? t.GetString() : null;
                version = info.TryGetProperty("version", out var v) ? v.GetString() : null;
            }

            var endpoints = new List<ApiEndpoint>();
            if (root.TryGetProperty("paths", out var paths) && paths.ValueKind == JsonValueKind.Object)
            {
                foreach (var path in paths.EnumerateObject())
                {
                    if (path.Value.ValueKind != JsonValueKind.Object) continue;
                    foreach (var method in Methods)
                    {
                        if (!path.Value.TryGetProperty(method, out var op) || op.ValueKind != JsonValueKind.Object) continue;
                        endpoints.Add(new ApiEndpoint(
                            method.ToUpperInvariant(),
                            path.Name,
                            Str(op, "operationId"),
                            op.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array && tags.GetArrayLength() > 0 ? tags[0].GetString() : null,
                            Str(op, "summary"),
                            Hash(op.GetRawText())));
                    }
                }
            }

            return new OpenApiDoc(file, string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(file) : title!, version, endpoints);
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>Ищет ссылки на спеки в конфигах генераторов клиентов (маски относительно папки проекта).</summary>
    public static void ScanClientConfigs(ProjectInfo project, IReadOnlyList<string> patterns)
    {
        if (!Directory.Exists(project.ProjectDir)) return;

        var files = patterns
            .SelectMany(p => Paths.ExpandGlob(project.ProjectDir, p))
            .Where(f => File.Exists(f) && !f.Contains("node_modules", StringComparison.OrdinalIgnoreCase) && !Paths.IsInBuildOutput(f))
            .Distinct(StringComparer.OrdinalIgnoreCase);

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

            var dir = Path.GetDirectoryName(file)!;
            foreach (Match m in SpecToken.Matches(text))
            {
                var token = m.Groups[1].Value;
                var isUrl = token.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || token.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
                var looksLikeSpec = token.Contains("openapi", StringComparison.OrdinalIgnoreCase) || token.Contains("swagger", StringComparison.OrdinalIgnoreCase);

                if (isUrl)
                {
                    if (looksLikeSpec) project.ApiReferences.Add(token);
                    continue;
                }

                string full;
                try
                {
                    full = Paths.Combine(dir, token);
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
                {
                    continue;
                }
                // Чужие package.json, tsconfig.json и т.п. не интересны: только существующие спеки.
                if (File.Exists(full) && (looksLikeSpec || IsOpenApiFile(full)))
                    project.ApiReferences.Add(full);
            }
        }

        var distinct = project.ApiReferences.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        project.ApiReferences.Clear();
        project.ApiReferences.AddRange(distinct);
    }

    private static bool IsOpenApiFile(string path)
    {
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var reader = new StreamReader(path);
            var buffer = new char[512];
            var read = reader.Read(buffer, 0, buffer.Length);
            var head = new string(buffer, 0, read);
            return head.Contains("\"openapi\"", StringComparison.Ordinal) || head.Contains("\"swagger\"", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string? Str(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string Hash(string text) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(text)))[..12];
}
