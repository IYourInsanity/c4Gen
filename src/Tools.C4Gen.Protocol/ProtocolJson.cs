using System.Reflection;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tools.C4Gen.Protocol;

/// <summary>Ошибка формата: фрагмент или манифест не читается.</summary>
public sealed class ProtocolException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>JSON протокола: camelCase, пустые значения не пишутся, при чтении — комментарии и лишние запятые допустимы.</summary>
public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = Create(indented: true);

    /// <summary>Однострочный вариант — для сообщений stdio (одно сообщение — одна строка).</summary>
    public static readonly JsonSerializerOptions Compact = Create(indented: false);

    private static JsonSerializerOptions Create(bool indented) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = indented,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static Fragment ReadFragment(string json) => Read<Fragment>(json, "фрагмент");

    public static Fragment ReadFragmentFile(string path)
    {
        try
        {
            return ReadFragment(File.ReadAllText(path));
        }
        catch (IOException ex)
        {
            throw new ProtocolException($"Не удалось прочитать {path}: {ex.Message}", ex);
        }
    }

    public static AnalyzerManifest ReadManifestFile(string path)
    {
        try
        {
            var manifest = Read<AnalyzerManifest>(File.ReadAllText(path), "манифест");
            manifest.Directory = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
            return manifest;
        }
        catch (IOException ex)
        {
            throw new ProtocolException($"Не удалось прочитать {path}: {ex.Message}", ex);
        }
    }

    public static string Write(Fragment fragment, bool indented = true) =>
        JsonSerializer.Serialize(fragment, indented ? Options : Compact);

    public static void WriteFile(string path, Fragment fragment)
    {
        var dir = System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(path));
        if (dir is not null) Directory.CreateDirectory(dir);
        File.WriteAllText(path, Write(fragment), new System.Text.UTF8Encoding(false));
    }

    private static T Read<T>(string json, string what) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options) ?? throw new ProtocolException($"Пустой {what}.");
        }
        catch (JsonException ex)
        {
            var where = ex.LineNumber is { } line ? $" (строка {line + 1})" : "";
            throw new ProtocolException($"Не JSON-{what}{where}: {ex.Message}", ex);
        }
    }
}

/// <summary>JSON Schema протокола, вшитые в сборку: для Desktop, редакторов и внешних валидаторов.</summary>
public static class ProtocolSchemas
{
    public static string Fragment => Load("fragment.v1.schema.json");
    public static string Manifest => Load("analyzer-manifest.v1.schema.json");

    private static string Load(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                           ?? throw new InvalidOperationException($"Схема {name} не вшита в сборку.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
