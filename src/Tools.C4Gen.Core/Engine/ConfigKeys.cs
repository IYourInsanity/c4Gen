using System.Text.Json;
using System.Text.Json.Serialization;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Engine;

/// <summary>Ключ конфига последней генерации и проекты, где он встретился.</summary>
public sealed class ConfigKeyEntry
{
    /// <summary>Путь через «:», индексы массивов — «*»: <c>Configuration:Routes:*:Host</c>.</summary>
    public string Path { get; set; } = "";

    /// <summary>Имена проектов, в чьих конфигах есть ключ.</summary>
    public List<string> Projects { get; set; } = [];

    [JsonIgnore]
    public int ProjectCount => Projects.Count;

    /// <summary>«2 проекта» для подсказки: конфиг есть у любого проекта, не только у сервиса.</summary>
    [JsonIgnore]
    public string CountText => Plural(ProjectCount);

    /// <summary>«1 проект», «2 проекта», «5 проектов».</summary>
    public static string Plural(int n)
    {
        var word = n % 10 == 1 && n % 100 != 11 ? "проект"
            : n % 10 is >= 2 and <= 4 && n % 100 is not (>= 12 and <= 14) ? "проекта"
            : "проектов";
        return $"{n} {word}";
    }
}

/// <summary>
/// Подсказки путей для способа section карточки «Найти по» (0.7.30, макет 18): ключи конфигов последней генерации,
/// только пути, без значений — секреты в файл не попадают. Пишется генерацией в &lt;out&gt;/.c4gen/config-keys.json из фактов
/// <see cref="FactKind.ConfigKey"/> (их собирает <c>AppSettingsScanner</c>); Desktop читает его так же, как registry-state.json.
/// </summary>
public sealed class ConfigKeysState
{
    public DateTime Time { get; set; }
    public List<ConfigKeyEntry> Keys { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new(C4GenConfig.JsonOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string PathOf(string outDir) => System.IO.Path.Combine(outDir, ".c4gen", "config-keys.json");

    /// <summary>Собрать ключи из фактов проектов; пути по алфавиту, проекты внутри пути — тоже.</summary>
    public static ConfigKeysState Compute(IEnumerable<ProjectInfo> projects)
    {
        var byPath = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var project in projects)
        foreach (var fact in project.Facts.Where(f => f.Kind == FactKind.ConfigKey && f.Value.Length > 0))
        {
            if (!byPath.TryGetValue(fact.Value, out var names)) byPath[fact.Value] = names = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            names.Add(project.Name);
        }
        return new ConfigKeysState
        {
            Time = DateTime.Now,
            Keys = byPath.Select(kv => new ConfigKeyEntry { Path = kv.Key, Projects = kv.Value.ToList() }).ToList(),
        };
    }

    /// <summary>
    /// Записать. Пустой набор (конфиги не разбирались) прежний файл не затирает: подсказки лучше устаревшие, чем никакие.
    /// </summary>
    public static void Save(string outDir, ConfigKeysState state)
    {
        if (state.Keys.Count == 0) return;
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathOf(outDir))!);
            File.WriteAllText(PathOf(outDir), JsonSerializer.Serialize(state, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // подсказки для Desktop, генерацию не ломают
        }
    }

    public static ConfigKeysState? Read(string outDir)
    {
        try
        {
            return File.Exists(PathOf(outDir)) ? JsonSerializer.Deserialize<ConfigKeysState>(File.ReadAllText(PathOf(outDir)), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// Подсказки к тому, что набрано в поле пути: ключи, содержащие набранное (без учёта регистра), сначала начинающиеся с него,
    /// затем те, что есть у большего числа проектов. Хвостовые «*» и «:» отбрасываются («Redis*» → «Redis»), «*» внутри пути
    /// остаётся как есть; пусто и «**» — самые частые ключи. Путь, набранный целиком, не предлагается. Не больше <paramref name="limit"/>.
    /// </summary>
    public IReadOnlyList<ConfigKeyEntry> Suggest(string? typed, int limit = 8)
    {
        var text = (typed ?? "").Trim().TrimEnd('*', ':').TrimStart(':');
        IEnumerable<ConfigKeyEntry> found = text.Length == 0
            ? Keys.OrderByDescending(k => k.ProjectCount).ThenBy(k => k.Path, StringComparer.Ordinal)
            : Keys.Where(k => k.Path.Contains(text, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(k => k.Path.StartsWith(text, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(k => k.ProjectCount)
                .ThenBy(k => k.Path, StringComparer.Ordinal);
        return found.Where(k => !string.Equals(k.Path, (typed ?? "").Trim(), StringComparison.Ordinal)).Take(limit).ToList();
    }
}
