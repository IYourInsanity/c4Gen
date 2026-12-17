using System.Net.Http;
using System.Text.Json;

namespace Tools.C4Gen.Analyzer.Factorio;

/// <summary>
/// Официальное описание API Factorio в машиночитаемом виде (runtime-api.json и prototype-api.json от разработчиков игры):
/// события, defines, классы с методами и атрибутами, глобальные объекты, данные событий, прототипы и их свойства.
/// По нему <see cref="ApiLinter"/> проверяет код модов.
/// </summary>
public sealed class FactorioApi
{
    /// <summary>Версия игры, для которой описан API («2.0.72»).</summary>
    public string Version { get; private set; } = "";

    /// <summary>Полные пути defines: «defines», «defines.events», «defines.events.on_tick».</summary>
    public HashSet<string> Defines { get; } = new(StringComparer.Ordinal);

    /// <summary>Событие → поля его данных (name, tick, entity…).</summary>
    public Dictionary<string, HashSet<string>> Events { get; } = new(StringComparer.Ordinal);

    /// <summary>Класс → (родитель, методы и атрибуты).</summary>
    public Dictionary<string, (string? Parent, HashSet<string> Members)> Classes { get; } = new(StringComparer.Ordinal);

    /// <summary>Глобальный объект (game, script, rendering…) → класс.</summary>
    public Dictionary<string, string> GlobalObjects { get; } = new(StringComparer.Ordinal);

    /// <summary>typename («assembling-machine») → имя прототипа («AssemblingMachinePrototype»).</summary>
    public Dictionary<string, string> PrototypeTypes { get; } = new(StringComparer.Ordinal);

    /// <summary>Прототип → (родитель, свойства с альтернативными именами, устарел, допускает свои ключи).</summary>
    public Dictionary<string, (string? Parent, HashSet<string> Properties, bool Deprecated, bool Custom)> Prototypes { get; } = new(StringComparer.Ordinal);

    public bool HasRuntime { get; private set; }
    public bool HasPrototypes { get; private set; }

    /// <summary>Есть ли член у класса (с учётом родителей).</summary>
    public bool HasMember(string className, string member)
    {
        for (var current = className; current is not null && Classes.TryGetValue(current, out var c); current = c.Parent)
            if (c.Members.Contains(member)) return true;
        return false;
    }

    /// <summary>Есть ли свойство у прототипа (с учётом родителей); свои ключи — если прототип их допускает.</summary>
    public bool HasProperty(string prototype, string property)
    {
        for (var current = prototype; current is not null && Prototypes.TryGetValue(current, out var p); current = p.Parent)
            if (p.Properties.Contains(property) || p.Custom) return true;
        return false;
    }

    // ================================================================== загрузка

    /// <summary>Из папки с runtime-api.json и/или prototype-api.json (например, Factorio/doc-html или кэш).</summary>
    public static FactorioApi Load(string folder)
    {
        var api = new FactorioApi();
        var version = "";
        var runtime = Path.Combine(folder, "runtime-api.json");
        if (File.Exists(runtime))
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(runtime));
            version = Text(doc.RootElement, "application_version") ?? version;
            api.ReadRuntime(doc.RootElement);
            api.HasRuntime = true;
        }
        var prototype = Path.Combine(folder, "prototype-api.json");
        if (File.Exists(prototype))
        {
            using var doc = JsonDocument.Parse(File.ReadAllBytes(prototype));
            version = Text(doc.RootElement, "application_version") ?? version;
            api.ReadPrototypes(doc.RootElement);
            api.HasPrototypes = true;
        }
        api.Version = version;
        return api;
    }

    private FactorioApi()
    {
    }

    private void ReadRuntime(JsonElement root)
    {
        foreach (var c in Array(root, "classes"))
        {
            var members = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in Array(c, "methods").Concat(Array(c, "attributes")))
                if (Text(m, "name") is { } name) members.Add(name);
            if (Text(c, "name") is { } className) Classes[className] = (Text(c, "parent"), members);
        }
        foreach (var e in Array(root, "events"))
            if (Text(e, "name") is { } name)
                Events[name] = Array(e, "data").Select(d => Text(d, "name")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var g in Array(root, "global_objects"))
            if (Text(g, "name") is { } name && g.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String)
                GlobalObjects[name] = type.GetString()!;
        Defines.Add("defines");
        foreach (var d in Array(root, "defines")) AddDefine("defines", d);
    }

    private void AddDefine(string prefix, JsonElement define)
    {
        if (Text(define, "name") is not { } name) return;
        var path = prefix + "." + name;
        Defines.Add(path);
        foreach (var value in Array(define, "values"))
            if (Text(value, "name") is { } v) Defines.Add(path + "." + v);
        foreach (var sub in Array(define, "subkeys")) AddDefine(path, sub);
    }

    private void ReadPrototypes(JsonElement root)
    {
        foreach (var p in Array(root, "prototypes"))
        {
            if (Text(p, "name") is not { } name) continue;
            var properties = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in Array(p, "properties"))
            {
                if (Text(property, "name") is { } prop) properties.Add(prop);
                if (Text(property, "alt_name") is { } alt) properties.Add(alt);
            }
            var deprecated = p.TryGetProperty("deprecated", out var d) && d.ValueKind == JsonValueKind.True;
            var custom = p.TryGetProperty("custom_properties", out var cp) && cp.ValueKind == JsonValueKind.Object;
            Prototypes[name] = (Text(p, "parent"), properties, deprecated, custom);
            if (Text(p, "typename") is { } typename) PrototypeTypes[typename] = name;
        }
        // defines есть и в prototype-api.json — пригодятся в data-стадии
        Defines.Add("defines");
        foreach (var d in Array(root, "defines")) AddDefine("defines", d);
    }

    private static string? Text(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().ToList()
            : Enumerable.Empty<JsonElement>();
}

/// <summary>
/// Где взять описание API: папка из настроек (api) → кэш %LocalAppData%\c4gen\factorio-api\&lt;версия&gt; → скачать с
/// lua-api.factorio.com (apiDownload, по умолчанию да). «latest» в кэше обновляется раз в неделю.
/// </summary>
public static class FactorioApiSource
{
    public static string CacheRoot { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "c4gen", "factorio-api");

    private static readonly string[] Files = ["runtime-api.json", "prototype-api.json"];

    /// <param name="folder">Папка с файлами (например, Factorio/doc-html) — приоритетнее скачивания.</param>
    /// <param name="version">Версия документации: latest или точная (2.0.72).</param>
    public static FactorioApi? Load(string? folder, string version, bool download, List<string> notes, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(folder))
        {
            if (Files.Any(f => File.Exists(Path.Combine(folder, f)))) return FactorioApi.Load(folder);
            notes.Add($"api: в {folder} нет runtime-api.json / prototype-api.json — сверка с API пропущена.");
            return null;
        }

        var cache = Path.Combine(CacheRoot, version);
        var fresh = Files.All(f => File.Exists(Path.Combine(cache, f)))
                    && (version != "latest" || DateTime.UtcNow - File.GetLastWriteTimeUtc(Path.Combine(cache, Files[0])) < TimeSpan.FromDays(7));
        if (fresh) return FactorioApi.Load(cache);
        if (!download)
        {
            if (Files.Any(f => File.Exists(Path.Combine(cache, f)))) return FactorioApi.Load(cache);
            notes.Add("API Factorio не скачан (apiDownload: false) и не указан (api) — сверка с API пропущена.");
            return null;
        }

        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("c4gen-factorio");
            Directory.CreateDirectory(cache);
            foreach (var file in Files)
            {
                var bytes = http.GetByteArrayAsync($"https://lua-api.factorio.com/{version}/{file}", ct).GetAwaiter().GetResult();
                File.WriteAllBytes(Path.Combine(cache, file), bytes);
            }
            return FactorioApi.Load(cache);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            // нет сети — берём что есть в кэше
            if (Files.Any(f => File.Exists(Path.Combine(cache, f))))
            {
                notes.Add($"API Factorio {version} не обновлён ({ex.Message}) — сверка по кэшу.");
                return FactorioApi.Load(cache);
            }
            notes.Add($"API Factorio {version} не скачан ({ex.Message}) — сверка с API пропущена. Укажите папку doc-html игры в настройке api.");
            return null;
        }
    }
}
