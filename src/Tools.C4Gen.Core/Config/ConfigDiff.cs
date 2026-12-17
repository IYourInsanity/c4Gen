using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tools.C4Gen.Config;

/// <summary>Что случилось с ключом: добавлен, удалён, изменён.</summary>
public enum ConfigChangeKind
{
    Added,
    Removed,
    Changed,
}

/// <summary>
/// Шаг пути ключа: свойство объекта (<see cref="IsItem"/> = false) или запись массива по ключу записи (id; у источников —
/// analyzer:path; у записей без ключа — «#номер»).
/// </summary>
public readonly record struct ConfigPathSegment(string Name, bool IsItem);

/// <summary>
/// Одно изменение c4gen.json (0.7.17): путь по ключам, а не по номерам строк файла, — его же берут «Что изменится» и точки
/// несохранённого, а в И2 — точечное сохранение JSONC и слияние с правками снаружи.
/// </summary>
public sealed record ConfigChange(IReadOnlyList<ConfigPathSegment> Segments, ConfigChangeKind Kind, JsonNode? Before, JsonNode? After)
{
    /// <summary>Путь для людей и для <see cref="ConfigPlaces.For"/>: «elements[payments].find[#0].value», «quality.rules.ARCH008».</summary>
    public string Path => ConfigDiff.Format(Segments);

    /// <summary>Место в окне (раздел, подраздел); null — ключ вне форм.</summary>
    public ConfigPlace? Place => ConfigPlaces.For(Path);

    /// <summary>
    /// Ключ записи или свойства сразу под путём <paramref name="parent"/>: для «elements» — id записи («payments»), для
    /// «quality.rules» — имя правила, для «analyzers» — id анализатора. null — изменение не под этим путём.
    /// </summary>
    public string? KeyUnder(string parent)
    {
        var prefix = ConfigDiff.Parse(parent);
        if (Segments.Count <= prefix.Count) return null;
        for (var i = 0; i < prefix.Count; i++)
            if (!string.Equals(Segments[i].Name, prefix[i], StringComparison.OrdinalIgnoreCase)) return null;
        return Segments[prefix.Count].Name;
    }

    /// <summary>Значение до — коротко, одной строкой; нет ключа — «(нет)».</summary>
    public string BeforeText => ConfigDiff.Short(Before);

    /// <summary>Значение после — коротко, одной строкой; нет ключа — «(нет)».</summary>
    public string AfterText => ConfigDiff.Short(After);

    /// <summary>Строка для списка: «+ elements[payments] {…}», «− actors[client]», «quality.rules.ARCH008: (нет) → error».</summary>
    public override string ToString() => Kind switch
    {
        ConfigChangeKind.Added when Segments[^1].IsItem => $"+ {Path} {AfterText}",
        ConfigChangeKind.Removed when Segments[^1].IsItem => $"− {Path}",
        _ => $"{Path}: {BeforeText} → {AfterText}",
    };
}

/// <summary>
/// Разница двух c4gen.json по ключам (0.7.17). Объекты сравниваются по свойствам (отсутствующий объект — пустой), массивы
/// объектов — по ключу записи (<see cref="KeyOf(JsonObject)"/>): удалённая запись не делает изменёнными все следующие;
/// добавленная и удалённая запись — одно изменение целиком. Массивы значений (теги, маски) — одно изменение на весь
/// массив. Порядок записей не сравнивается. $schema не сравнивается.
/// </summary>
public static class ConfigDiff
{
    private static readonly char[] Separators = new[] { '.', '[', ']' };

    private static readonly JsonSerializerOptions ShortJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Снимок конфига для сравнения: то же, что пишет сохранение (только отличия от умолчаний).</summary>
    public static JsonNode? Snapshot(C4GenConfig config) => JsonNode.Parse(config.SerializeMinimal());

    /// <summary>Разница текстов JSON (без комментариев — снимки <see cref="Snapshot"/>).</summary>
    public static IReadOnlyList<ConfigChange> Compare(string before, string after) =>
        Compare(JsonNode.Parse(string.IsNullOrWhiteSpace(before) ? "{}" : before),
            JsonNode.Parse(string.IsNullOrWhiteSpace(after) ? "{}" : after));

    /// <summary>Разница двух снимков; порядок — как в «после», удалённое — следом за своим местом.</summary>
    public static IReadOnlyList<ConfigChange> Compare(JsonNode? before, JsonNode? after)
    {
        var changes = new List<ConfigChange>();
        CompareNode([], before, after, changes, root: true);
        return changes;
    }

    /// <summary>
    /// Ключ записи массива: id; у источников — «analyzer:path»; иначе name; null — у записи нет ключа (сравнивается по номеру).
    /// </summary>
    public static string? KeyOf(JsonObject item)
    {
        if (Text(item, "id") is { } id) return id;
        if (Text(item, "analyzer") is { } analyzer && Text(item, "path") is { } path) return analyzer + ":" + path;
        return Text(item, "name");
    }

    /// <summary>Ключ записи списка конфига (строка таблицы Desktop) — тот же, что у разницы; без ключа — «#номер».</summary>
    public static string KeyOf(object item, int index) =>
        JsonSerializer.SerializeToNode(item, item.GetType(), C4GenConfig.JsonOptions) is JsonObject obj && KeyOf(obj) is { } key
            ? key
            : "#" + index;

    private static string? Text(JsonObject item, string name) =>
        item.TryGetPropertyValue(name, out var value) && value is JsonValue v && v.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    private static void CompareNode(List<ConfigPathSegment> path, JsonNode? before, JsonNode? after, List<ConfigChange> changes, bool root = false)
    {
        if (before is null && after is null) return;
        if (before is JsonObject or null && after is JsonObject or null)
        {
            CompareObjects(path, (JsonObject?)before, (JsonObject?)after, changes, root);
            return;
        }
        if (before is JsonArray or null && after is JsonArray or null && Items(before).Concat(Items(after)) is var all
            && all.Any() && all.All(x => x is JsonObject))
        {
            CompareRecords(path, (JsonArray?)before, (JsonArray?)after, changes);
            return;
        }
        if (JsonNode.DeepEquals(before, after)) return;
        var kind = before is null ? ConfigChangeKind.Added : after is null ? ConfigChangeKind.Removed : ConfigChangeKind.Changed;
        changes.Add(new ConfigChange(path.ToArray(), kind, before?.DeepClone(), after?.DeepClone()));
    }

    private static void CompareObjects(List<ConfigPathSegment> path, JsonObject? before, JsonObject? after, List<ConfigChange> changes, bool root)
    {
        var keys = new List<string>();
        if (after is not null) keys.AddRange(after.Select(x => x.Key));
        if (before is not null) keys.AddRange(before.Select(x => x.Key).Where(k => after is null || !after.ContainsKey(k)));
        foreach (var key in keys)
        {
            if (root && key == "$schema") continue;
            JsonNode? b = null, a = null;
            before?.TryGetPropertyValue(key, out b);
            after?.TryGetPropertyValue(key, out a);
            path.Add(new ConfigPathSegment(key, false));
            CompareNode(path, b, a, changes);
            path.RemoveAt(path.Count - 1);
        }
    }

    private static void CompareRecords(List<ConfigPathSegment> path, JsonArray? before, JsonArray? after, List<ConfigChange> changes)
    {
        var b = Keyed(before);
        var a = Keyed(after);
        // повтор ключа (две записи с одним id, пока их правят) — весь массив по номерам
        if (HasDuplicates(b) || HasDuplicates(a))
        {
            b = ByIndex(before);
            a = ByIndex(after);
        }
        var old = b.ToDictionary(x => x.Key, x => x.Item, StringComparer.OrdinalIgnoreCase);
        var now = a.Select(x => x.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, item) in a)
        {
            path.Add(new ConfigPathSegment(key, true));
            if (old.TryGetValue(key, out var previous)) CompareNode(path, previous, item, changes);
            else changes.Add(new ConfigChange(path.ToArray(), ConfigChangeKind.Added, null, item.DeepClone()));
            path.RemoveAt(path.Count - 1);
        }
        foreach (var (key, item) in b.Where(x => !now.Contains(x.Key)))
        {
            path.Add(new ConfigPathSegment(key, true));
            changes.Add(new ConfigChange(path.ToArray(), ConfigChangeKind.Removed, item.DeepClone(), null));
            path.RemoveAt(path.Count - 1);
        }
    }

    private static IEnumerable<JsonNode?> Items(JsonNode? array) => array as JsonArray ?? Enumerable.Empty<JsonNode?>();

    private static List<(string Key, JsonObject Item)> Keyed(JsonArray? array) =>
        Items(array).Select((x, i) => (KeyOf((JsonObject)x!) ?? "#" + i, (JsonObject)x!)).ToList();

    private static List<(string Key, JsonObject Item)> ByIndex(JsonArray? array) =>
        Items(array).Select((x, i) => ("#" + i, (JsonObject)x!)).ToList();

    private static bool HasDuplicates(List<(string Key, JsonObject Item)> items) =>
        items.GroupBy(x => x.Key, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1);

    /// <summary>Путь строкой: свойства — через точку (с точкой или скобкой в имени — ["имя"]), записи — [ключ].</summary>
    public static string Format(IReadOnlyList<ConfigPathSegment> segments)
    {
        var text = new System.Text.StringBuilder();
        foreach (var s in segments)
        {
            if (s.IsItem) text.Append('[').Append(s.Name).Append(']');
            else if (s.Name.IndexOfAny(Separators) >= 0) text.Append("[\"").Append(s.Name).Append("\"]");
            else
            {
                if (text.Length > 0) text.Append('.');
                text.Append(s.Name);
            }
        }
        return text.ToString();
    }

    /// <summary>Имена шагов простого пути «quality.rules», «elements» (для <see cref="ConfigChange.KeyUnder"/>).</summary>
    public static IReadOnlyList<string> Parse(string path) =>
        path.Split(Separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Значение одной строкой, до 120 знаков; нет значения — «(нет)».</summary>
    public static string Short(JsonNode? node)
    {
        if (node is null) return "(нет)";
        var text = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node.ToJsonString(ShortJson);
        return text.Length <= 120 ? text : text[..117] + "…";
    }
}
