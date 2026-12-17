using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Analyzer.Factorio;

public enum ModDependencyKind
{
    Required,
    /// <summary>«? мод» — необязательная.</summary>
    Optional,
    /// <summary>«(?) мод» — необязательная, скрытая в интерфейсе.</summary>
    HiddenOptional,
    /// <summary>«! мод» — несовместим.</summary>
    Incompatible,
    /// <summary>«~ мод» — обязательная, но не влияет на порядок загрузки.</summary>
    NoLoadOrder,
}

/// <param name="Constraint">Ограничение версии («&gt;= 1.4»), если есть.</param>
/// <param name="Line">Строка в info.json (для доказательства).</param>
public sealed record ModDependency(string Name, ModDependencyKind Kind, string? Constraint, string Raw, int Line)
{
    /// <summary>Мод на него рассчитывает (всё, кроме «!»).</summary>
    public bool Declared => Kind != ModDependencyKind.Incompatible;
}

/// <summary>Мод: info.json + его Lua-файлы (из папки или zip).</summary>
public sealed class Mod
{
    public required string Name { get; init; }
    public required string Version { get; init; }
    public required string Title { get; init; }
    public string? FactorioVersion { get; init; }
    /// <summary>Где лежит, относительно папки mods: «logistics-core_1.4.2.zip/logistics-core» или «ui-tweaks».</summary>
    public required string Location { get; init; }
    public List<ModDependency> Dependencies { get; } = [];
    /// <summary>Путь внутри мода через «/» → текст (только .lua).</summary>
    public SortedDictionary<string, string> LuaFiles { get; } = new(StringComparer.Ordinal);
    /// <summary>locale/&lt;язык&gt;/*.cfg → текст (переводы названий).</summary>
    public SortedDictionary<string, string> LocaleFiles { get; } = new(StringComparer.Ordinal);
    public bool Enabled { get; set; } = true;
    /// <summary>Роль в окружении основного мода: main | dependency | dependent; null — обычная сборка.</summary>
    public string? Role { get; set; }
    /// <summary>Откуда читать файлы: папка мода или zip (с префиксом папки внутри архива).</summary>
    public string? SourcePath { get; init; }
    public string ZipPrefix { get; init; } = "";
    public bool FilesLoaded { get; set; }

    public string Evidence(string file) => Location.Length == 0 ? file : $"{Location}/{file}";
}

/// <summary>Запись mod-list.json: включён ли мод и закреплённая версия (если указана).</summary>
public sealed record ModListEntry(bool Enabled, string? Version);

/// <summary>Чтение сборки модов: папки и zip в папке mods, mod-list.json.</summary>
public static partial class ModReader
{
    /// <summary>Встроенные «моды» игры: их нет в папке mods, на схеме это внешняя система (игра и DLC).</summary>
    public static readonly IReadOnlyDictionary<string, string> BuiltIn = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["base"] = "Factorio (base)",
        ["core"] = "Factorio (core)",
        ["space-age"] = "Space Age (DLC)",
        ["quality"] = "Quality (DLC)",
        ["elevated-rails"] = "Elevated Rails (DLC)",
    };

    private const long MaxFile = 4 * 1024 * 1024;

    /// <summary>Все моды папки (одна версия каждого: закреплённая в mod-list.json или новейшая) с флагом Enabled.</summary>
    public static List<Mod> ReadAll(string modsDir, string? modListPath, bool includeDisabled, List<string> warnings)
    {
        // папка сама является модом (анализ одного мода без папки модов)
        if (File.Exists(Path.Combine(modsDir, "info.json")))
        {
            var result = new List<Mod>();
            if (ReadFolderHeader(modsDir, "", warnings) is { } single) result.Add(LoadFiles(single));
            return result;
        }

        var modList = ReadModList(modListPath ?? Path.Combine(modsDir, "mod-list.json"), warnings);
        var mods = new List<Mod>();
        foreach (var group in ReadHeaders(modsDir, warnings).GroupBy(m => m.Name, StringComparer.Ordinal))
        {
            var entry = modList?.GetValueOrDefault(group.Key);
            var mod = PickVersion(group.ToList(), entry?.Version, null, out var note);
            if (note is not null) warnings.Add($"{group.Key}: {note}");
            mod.Enabled = modList is null || entry is { Enabled: true };
            mods.Add(mod);
        }
        return mods.Where(m => m.Enabled || includeDisabled).OrderBy(m => m.Name, StringComparer.Ordinal).Select(LoadFiles).ToList();
    }

    /// <summary>Все моды папки модов — только info.json (быстро даже для сотен zip); файлы — <see cref="LoadFiles"/>.</summary>
    /// <param name="absolute">Location — полный путь (моды лежат вне папки профиля), иначе — относительно папки модов.</param>
    public static List<Mod> ReadHeaders(string modsDir, List<string> warnings, bool absolute = false)
    {
        var found = new List<Mod>();
        if (!Directory.Exists(modsDir)) return found;
        string Location(string path) => absolute ? Path.GetFullPath(path).Replace('\\', '/') : Path.GetFileName(path);
        foreach (var dir in Directory.EnumerateDirectories(modsDir).Order(StringComparer.OrdinalIgnoreCase))
            if (File.Exists(Path.Combine(dir, "info.json")) && ReadFolderHeader(dir, Location(dir), warnings) is { } mod) found.Add(mod);
        foreach (var zip in Directory.EnumerateFiles(modsDir, "*.zip").Order(StringComparer.OrdinalIgnoreCase))
            if (ReadZipHeader(zip, Location(zip), warnings) is { } mod) found.Add(mod);
        return found;
    }

    /// <summary>
    /// Версия мода: закреплённая в mod-list.json, иначе новейшая, подходящая под ограничение («&gt;= 1.4»).
    /// Подходящей нет — новейшая с пояснением.
    /// </summary>
    public static Mod PickVersion(IReadOnlyList<Mod> versions, string? pinned, string? constraint, out string? note)
    {
        note = null;
        var ordered = versions.OrderByDescending(m => ParseVersion(m.Version)).ToList();
        if (pinned is not null && ordered.FirstOrDefault(m => m.Version == pinned) is { } exact)
        {
            if (ordered.Count > 1) note = $"несколько версий ({string.Join(", ", ordered.Select(m => m.Version))}) — взята {exact.Version}, закреплённая в mod-list.json";
            return exact;
        }
        if (pinned is not null) note = $"в mod-list.json закреплена {pinned}, её нет в папке модов";
        var fitting = ordered.FirstOrDefault(m => Satisfies(m.Version, constraint));
        if (fitting is null)
        {
            note = $"нужна {constraint}, в папке модов есть {string.Join(", ", ordered.Select(m => m.Version))} — взята {ordered[0].Version}";
            return ordered[0];
        }
        if (ordered.Count > 1 && note is null) note = $"несколько версий ({string.Join(", ", ordered.Select(m => m.Version))}) — взята {fitting.Version}";
        return fitting;
    }

    /// <summary>«&gt;= 1.4», «= 2.0.1», «&lt; 3» — версии сравниваются по числам; без ограничения — любая.</summary>
    public static bool Satisfies(string version, string? constraint)
    {
        if (string.IsNullOrWhiteSpace(constraint)) return true;
        var parts = constraint.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length != 2) return true;
        var cmp = Normalize(ParseVersion(version)).CompareTo(Normalize(ParseVersion(parts[1])));
        return parts[0] switch
        {
            ">=" => cmp >= 0,
            ">" => cmp > 0,
            "<=" => cmp <= 0,
            "<" => cmp < 0,
            "=" => cmp == 0,
            _ => true,
        };
    }

    private static Version Normalize(Version v) => new(v.Major, Math.Max(v.Minor, 0), Math.Max(v.Build, 0));

    /// <summary>Папка мода целиком (info.json, Lua, переводы).</summary>
    public static Mod? ReadFolder(string dir, string location, List<string> warnings) =>
        ReadFolderHeader(dir, location, warnings) is { } mod ? LoadFiles(mod) : null;

    public static Mod? ReadFolderHeader(string dir, string location, List<string> warnings)
    {
        var mod = ParseInfo(File.ReadAllText(Path.Combine(dir, "info.json")), location, warnings, dir, "");
        return mod;
    }

    public static Mod? ReadZipHeader(string zipPath, string location, List<string> warnings)
    {
        try
        {
            using var archive = ZipFile.OpenRead(zipPath);
            // info.json в корневой папке архива: «мод_1.0.0/info.json»
            var info = archive.Entries
                .Where(e => e.Name == "info.json")
                .OrderBy(e => e.FullName.Count(c => c == '/'))
                .FirstOrDefault();
            if (info is null)
            {
                warnings.Add($"{Path.GetFileName(zipPath)}: нет info.json — не мод");
                return null;
            }
            var prefix = info.FullName[..^"info.json".Length];
            return ParseInfo(ReadEntry(info), location + (prefix.Length > 0 ? "/" + prefix.TrimEnd('/') : ""), warnings, zipPath, prefix);
        }
        catch (InvalidDataException ex)
        {
            warnings.Add($"{Path.GetFileName(zipPath)}: не читается как zip ({ex.Message})");
            return null;
        }
    }

    /// <summary>Читает Lua и переводы мода (из папки или zip), если ещё не прочитаны.</summary>
    public static Mod LoadFiles(Mod mod)
    {
        if (mod.FilesLoaded || mod.SourcePath is null) return mod;
        mod.FilesLoaded = true;
        if (Directory.Exists(mod.SourcePath))
        {
            var dir = mod.SourcePath;
            foreach (var file in Directory.EnumerateFiles(dir, "*.lua", SearchOption.AllDirectories))
            {
                if (new FileInfo(file).Length > MaxFile || IsTooling(Path.GetRelativePath(dir, file))) continue;
                mod.LuaFiles[Path.GetRelativePath(dir, file).Replace('\\', '/')] = File.ReadAllText(file);
            }
            var locale = Path.Combine(dir, "locale");
            if (Directory.Exists(locale))
                foreach (var file in Directory.EnumerateFiles(locale, "*.cfg", SearchOption.AllDirectories))
                    if (new FileInfo(file).Length <= MaxFile)
                        mod.LocaleFiles[Path.GetRelativePath(dir, file).Replace('\\', '/')] = File.ReadAllText(file);
            return mod;
        }
        try
        {
            using var archive = ZipFile.OpenRead(mod.SourcePath);
            var prefix = mod.ZipPrefix;
            foreach (var entry in archive.Entries.Where(e => e.FullName.StartsWith(prefix, StringComparison.Ordinal)
                                                             && e.FullName.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)
                                                             && e.Length <= MaxFile))
                mod.LuaFiles[entry.FullName[prefix.Length..]] = ReadEntry(entry);
            foreach (var entry in archive.Entries.Where(e => e.FullName.StartsWith(prefix + "locale/", StringComparison.Ordinal)
                                                             && e.FullName.EndsWith(".cfg", StringComparison.OrdinalIgnoreCase)
                                                             && e.Length <= MaxFile))
                mod.LocaleFiles[entry.FullName[prefix.Length..]] = ReadEntry(entry);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            // заголовок прочитался, а содержимое — нет: мод останется без кода, это видно по пустым этапам
        }
        return mod;
    }

    /// <summary>Папки разработки в репозитории мода (.git, node_modules, сборка) — не код мода.</summary>
    private static bool IsTooling(string relative)
    {
        var first = relative.Replace('\\', '/').Split('/')[0];
        return first.StartsWith('.') || first is "node_modules" or "build" or "dist";
    }

    private static string ReadEntry(ZipArchiveEntry entry)
    {
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static Mod? ParseInfo(string json, string location, List<string> warnings, string? sourcePath = null, string zipPrefix = "")
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            warnings.Add($"{location}/info.json: не JSON ({ex.Message})");
            return null;
        }
        using (doc)
        {
            var root = doc.RootElement;
            string? Text(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            var name = Text("name");
            if (string.IsNullOrWhiteSpace(name))
            {
                warnings.Add($"{location}/info.json: нет name");
                return null;
            }
            var mod = new Mod
            {
                Name = name,
                Version = Text("version") ?? "0.0.0",
                Title = Text("title") ?? name,
                FactorioVersion = Text("factorio_version"),
                Location = location,
                SourcePath = sourcePath,
                ZipPrefix = zipPrefix,
            };

            var lines = json.Split('\n');
            if (root.TryGetProperty("dependencies", out var deps) && deps.ValueKind == JsonValueKind.Array)
            {
                foreach (var dep in deps.EnumerateArray().Where(d => d.ValueKind == JsonValueKind.String))
                {
                    var raw = dep.GetString()!;
                    var line = Array.FindIndex(lines, l => l.Contains('"' + raw + '"', StringComparison.Ordinal)) + 1;
                    if (ParseDependency(raw, line) is { } parsed) mod.Dependencies.Add(parsed);
                }
            }
            else
            {
                // без dependencies игра считает, что мод зависит от base
                mod.Dependencies.Add(new ModDependency("base", ModDependencyKind.Required, null, "base", 0));
            }
            return mod;
        }
    }

    /// <summary>«? logistics-core &gt;= 1.4», «! legacy-belts», «(?) foo», «~ bar = 2.0», «base».</summary>
    public static ModDependency? ParseDependency(string raw, int line)
    {
        var text = raw.Trim();
        var kind = ModDependencyKind.Required;
        if (text.StartsWith("(?)", StringComparison.Ordinal)) (kind, text) = (ModDependencyKind.HiddenOptional, text[3..]);
        else if (text.StartsWith('?')) (kind, text) = (ModDependencyKind.Optional, text[1..]);
        else if (text.StartsWith('!')) (kind, text) = (ModDependencyKind.Incompatible, text[1..]);
        else if (text.StartsWith('~')) (kind, text) = (ModDependencyKind.NoLoadOrder, text[1..]);
        text = text.Trim();
        if (text.Length == 0) return null;

        var match = Constraint().Match(text);
        return match.Success
            ? new ModDependency(match.Groups["name"].Value.Trim(), kind, $"{match.Groups["op"].Value} {match.Groups["ver"].Value}", raw, line)
            : new ModDependency(text, kind, null, raw, line);
    }

    /// <summary>mod-list.json: имя → включён и закреплённая версия. null — файла нет (тогда включены все).</summary>
    public static Dictionary<string, ModListEntry>? ReadModList(string path, List<string> warnings)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            var result = new Dictionary<string, ModListEntry>(StringComparer.Ordinal);
            if (doc.RootElement.TryGetProperty("mods", out var mods) && mods.ValueKind == JsonValueKind.Array)
                foreach (var m in mods.EnumerateArray())
                    if (m.TryGetProperty("name", out var n) && n.GetString() is { } name)
                        result[name] = new ModListEntry(
                            !m.TryGetProperty("enabled", out var e) || e.ValueKind != JsonValueKind.False,
                            m.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null);
            return result;
        }
        catch (JsonException ex)
        {
            warnings.Add($"{Path.GetFileName(path)}: не JSON ({ex.Message}) — включены все моды");
            return null;
        }
    }

    public static Version ParseVersion(string version) =>
        System.Version.TryParse(version, out var v) ? v : new Version(0, 0);

    [GeneratedRegex(@"^(?<name>.+?)\s*(?<op><=|>=|<|>|=)\s*(?<ver>\S+)$")]
    private static partial Regex Constraint();
}
