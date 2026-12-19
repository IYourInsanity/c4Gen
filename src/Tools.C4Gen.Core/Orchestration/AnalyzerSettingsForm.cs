using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Orchestration;

/// <summary>Как поле формы правится: по типу свойства в JSON Schema настроек анализатора.</summary>
public enum SettingKind
{
    /// <summary>Строка.</summary>
    Text,
    /// <summary>integer или number.</summary>
    Number,
    /// <summary>boolean — переключатель.</summary>
    Bool,
    /// <summary>Строка из enum — выпадающий список.</summary>
    Choice,
    /// <summary>Массив строк — чипы.</summary>
    List,
    /// <summary>Массив значений из items.enum — переключатели («Выключенные виды»).</summary>
    Flags,
    /// <summary>Объект с properties — вложенные поля (events).</summary>
    Object,
    /// <summary>Объект «ключ → массив строк» (additionalProperties) — таблица (events.publishers).</summary>
    Map,
    /// <summary>Всё остальное (массив объектов и т.п.) — JSON-текстом.</summary>
    Json,
}

/// <summary>
/// Поле формы настроек анализатора (0.7.24) — из свойства JSON Schema его манифеста (config.schema).
/// <see cref="Path"/> — путь внутри analyzers.&lt;id&gt;.settings: «configFiles», у вложенных — «events.baseTypes».
/// </summary>
public sealed class SettingField
{
    public required string Path { get; init; }
    /// <summary>Последний сегмент пути — имя ключа.</summary>
    public string Name => Path[(Path.LastIndexOf('.') + 1)..];
    public required string Title { get; init; }
    public string? Description { get; init; }
    public required SettingKind Kind { get; init; }
    /// <summary>integer — дробное число не принимается.</summary>
    public bool IsInteger { get; init; }
    /// <summary>Варианты Choice и Flags.</summary>
    public IReadOnlyList<string> Options { get; init; } = [];
    /// <summary>default из схемы (null — нет).</summary>
    public JsonNode? Default { get; init; }
    public IReadOnlyList<string> Examples { get; init; } = [];
    /// <summary>Вложенные поля у <see cref="SettingKind.Object"/>.</summary>
    public IReadOnlyList<SettingField> Children { get; init; } = [];

    /// <summary>Умолчание одной строкой — для подсказки «по умолчанию: …».</summary>
    public string? DefaultText => Default switch
    {
        null => null,
        JsonArray array => string.Join(", ", array.Select(AnalyzerSettingsForm.Scalar)),
        JsonValue value => AnalyzerSettingsForm.Scalar(value),
        _ => Default.ToJsonString(AnalyzerSettingsForm.Pretty),
    };
}

/// <summary>Группа полей — из нового поля <c>group</c> у свойства схемы; без него — «Настройки».</summary>
public sealed record SettingGroup(string Title, IReadOnlyList<SettingField> Fields);

/// <summary>Итог разбора текста поля: значение для записи (null — убрать ключ, вернуть умолчание) или ошибка.</summary>
public sealed record SettingInput(JsonNode? Value, string? Error)
{
    public bool IsValid => Error is null;
}

/// <summary>
/// Форма настроек анализатора по JSON Schema его манифеста (0.7.24). Ядро не знает экосистем: поля, группы, умолчания —
/// из схемы. Правка меняет один ключ (<see cref="Set"/>), «↺» убирает его — остальные ключи settings, в том числе
/// неизвестные схеме и значения не по схеме, остаются как были. Старая схема без <c>group</c> — одна группа «Настройки».
/// </summary>
public static class AnalyzerSettingsForm
{
    /// <summary>Группа полей без <c>group</c> в схеме.</summary>
    public const string DefaultGroup = "Настройки";

    internal static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly JsonDocumentOptions Lenient = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    /// <summary>Группы по схеме манифеста; схемы нет или она не читается — пусто, а причина — в <paramref name="problem"/>.</summary>
    public static IReadOnlyList<SettingGroup> Load(AnalyzerManifest manifest, out string? problem)
    {
        problem = null;
        if (manifest.Config?.Schema is not { Length: > 0 } schemaFile) return [];
        if (manifest.Directory is null)
        {
            problem = "папка манифеста неизвестна — схему настроек не найти";
            return [];
        }
        var path = System.IO.Path.Combine(manifest.Directory, schemaFile);
        if (!File.Exists(path))
        {
            problem = $"схема настроек не найдена: {path}";
            return [];
        }
        try
        {
            return Parse(JsonNode.Parse(File.ReadAllText(path), null, Lenient) as JsonObject);
        }
        catch (JsonException ex)
        {
            problem = $"схема настроек не читается: {ex.Message}";
            return [];
        }
    }

    /// <summary>Группы в порядке первого появления в схеме, поля — в порядке свойств.</summary>
    public static IReadOnlyList<SettingGroup> Parse(JsonObject? schema)
    {
        if (schema?["properties"] is not JsonObject properties) return [];
        var groups = new List<(string Title, List<SettingField> Fields)>();
        foreach (var (name, node) in properties)
        {
            if (node is not JsonObject property) continue;
            var title = Text(property, "group") is { Length: > 0 } g ? g.Trim() : DefaultGroup;
            var field = Field(name, property);
            var group = groups.FindIndex(x => string.Equals(x.Title, title, StringComparison.Ordinal));
            if (group < 0) groups.Add((title, [field]));
            else groups[group].Fields.Add(field);
        }
        return groups.Select(g => new SettingGroup(g.Title, g.Fields)).ToList();
    }

    private static SettingField Field(string path, JsonObject property)
    {
        var options = Strings(property["enum"]);
        var type = Text(property, "type");
        var items = property["items"] as JsonObject;
        var itemOptions = Strings(items?["enum"]);
        var itemType = items is null ? null : Text(items, "type") ?? (itemOptions.Count > 0 ? "string" : null);
        var children = new List<SettingField>();
        var kind = options.Count > 0 ? SettingKind.Choice : type switch
        {
            "boolean" => SettingKind.Bool,
            "integer" or "number" => SettingKind.Number,
            "string" => SettingKind.Text,
            "array" when itemOptions.Count > 0 => SettingKind.Flags,
            "array" when itemType == "string" => SettingKind.List,
            "object" when property["properties"] is JsonObject nested && nested.Count > 0 => SettingKind.Object,
            "object" when IsStringListMap(property) => SettingKind.Map,
            _ => SettingKind.Json,
        };
        if (kind == SettingKind.Object)
            foreach (var (name, node) in (JsonObject)property["properties"]!)
                if (node is JsonObject child) children.Add(Field(path + "." + name, child));
        return new SettingField
        {
            Path = path,
            Title = Text(property, "title") ?? path[(path.LastIndexOf('.') + 1)..],
            Description = Text(property, "description"),
            Kind = kind,
            IsInteger = type == "integer",
            Options = kind == SettingKind.Flags ? itemOptions : options,
            Default = property["default"]?.DeepClone(),
            Examples = property["examples"] is JsonArray examples ? examples.Select(e => e is JsonValue v ? Scalar(v) : e?.ToJsonString() ?? "").ToList() : [],
            Children = children,
        };
    }

    private static bool IsStringListMap(JsonObject property) =>
        property["additionalProperties"] is JsonObject values
        && Text(values, "type") == "array"
        && values["items"] is JsonObject items && Text(items, "type") == "string";

    // ================================================================== значения

    /// <summary>Значение поля в settings (null — ключа нет, действует умолчание).</summary>
    public static JsonNode? Value(JsonObject? settings, SettingField field) => Value(settings, field.Path);

    public static JsonNode? Value(JsonObject? settings, string path)
    {
        JsonNode? node = settings;
        foreach (var part in path.Split('.'))
        {
            if (node is not JsonObject obj || !obj.TryGetPropertyValue(part, out node)) return null;
        }
        return node;
    }

    /// <summary>
    /// Значение в c4gen.json подходит полю: тип совпадает со схемой. Нет — поле правится JSON-текстом, чтобы значение не
    /// потерялось (например, массив там, где схема ждёт строку).
    /// </summary>
    public static bool Fits(SettingField field, JsonNode? value) => value is null || field.Kind switch
    {
        SettingKind.Text => IsString(value),
        SettingKind.Number => value is JsonValue n && n.GetValueKind() == JsonValueKind.Number,
        SettingKind.Bool => value is JsonValue b && b.GetValueKind() is JsonValueKind.True or JsonValueKind.False,
        SettingKind.Choice => IsString(value),
        SettingKind.List or SettingKind.Flags => value is JsonArray a && a.All(IsString),
        SettingKind.Map => value is JsonObject m && m.All(p => p.Value is JsonArray a && a.All(IsString)),
        SettingKind.Object => value is JsonObject o && field.Children.All(c => Fits(c, o[c.Name])),
        _ => true,
    };

    /// <summary>Строки массива (List, Flags); не массив — пусто.</summary>
    public static List<string> Items(JsonNode? value) =>
        value is JsonArray array ? array.Select(n => n is JsonValue v ? Scalar(v) : n?.ToJsonString() ?? "").ToList() : [];

    /// <summary>Что видно в поле: значение или умолчание; строка — без кавычек, объект и массив — JSON с отступами.</summary>
    public static string Display(JsonNode? value) => value switch
    {
        null => "",
        JsonValue v => Scalar(v),
        _ => value.ToJsonString(Pretty),
    };

    /// <summary>Текст поля → значение по типу поля. Пустой текст — убрать ключ (вернуть умолчание).</summary>
    public static SettingInput Parse(SettingField field, string? text, bool asJson = false)
    {
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0) return new(null, null);
        if (asJson || field.Kind is SettingKind.Json or SettingKind.Object or SettingKind.Map)
        {
            try
            {
                var node = JsonNode.Parse(trimmed, null, Lenient);
                return new(node, null);
            }
            catch (JsonException ex)
            {
                return new(null, "не JSON: " + ex.Message);
            }
        }
        switch (field.Kind)
        {
            case SettingKind.Number:
                if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                    return new(null, "нужно число");
                if (field.IsInteger)
                {
                    if (number != Math.Floor(number) || Math.Abs(number) > long.MaxValue) return new(null, "нужно целое число");
                    return new(JsonValue.Create((long)number), null);
                }
                return new(JsonValue.Create(number), null);
            case SettingKind.Bool:
                return bool.TryParse(trimmed, out var flag) ? new(JsonValue.Create(flag), null) : new(null, "нужно true или false");
            case SettingKind.Choice when !field.Options.Contains(trimmed, StringComparer.Ordinal):
                return new(null, "нет такого варианта: " + string.Join(", ", field.Options));
            case SettingKind.List or SettingKind.Flags:
                return new(StringArray(trimmed.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)), null);
            default:
                return new(JsonValue.Create(trimmed), null);
        }
    }

    /// <summary>Массив строк из списка (чипы): пустой список — пустой массив, а не «убрать ключ».</summary>
    public static JsonArray StringArray(IEnumerable<string> items) =>
        new(items.Select(i => i.Trim()).Where(i => i.Length > 0).Select(i => (JsonNode?)JsonValue.Create(i)).ToArray());

    /// <summary>
    /// Записать одно значение по пути: null — убрать ключ (у вложенного объекта, оставшегося пустым, — и его). Остальные
    /// ключи settings не трогаются. Возвращает settings (новый объект, если его не было; null — пусто).
    /// </summary>
    public static JsonObject? Set(JsonObject? settings, string path, JsonNode? value)
    {
        var parts = path.Split('.');
        if (value is null)
        {
            if (settings is null) return null;
            Remove(settings, parts, 0);
            return settings.Count == 0 ? null : settings;
        }
        settings ??= new JsonObject();
        var node = settings;
        for (var i = 0; i < parts.Length - 1; i++)
        {
            if (node[parts[i]] is not JsonObject child)
            {
                child = new JsonObject();
                node[parts[i]] = child;
            }
            node = child;
        }
        node[parts[^1]] = value.Parent is null ? value : value.DeepClone();
        return settings;
    }

    private static void Remove(JsonObject node, string[] parts, int index)
    {
        if (index == parts.Length - 1)
        {
            node.Remove(parts[index]);
            return;
        }
        if (node[parts[index]] is not JsonObject child) return;
        Remove(child, parts, index + 1);
        if (child.Count == 0) node.Remove(parts[index]);
    }

    /// <summary>Ключи settings, которых нет в схеме (их форма не показывает, но и не трогает).</summary>
    public static IReadOnlyList<string> Unknown(JsonObject? settings, IReadOnlyList<SettingGroup> groups)
    {
        if (settings is null) return [];
        var known = groups.SelectMany(g => g.Fields).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        return settings.Select(p => p.Key).Where(k => !known.Contains(k)).ToList();
    }

    // ================================================================== помощники

    internal static string Scalar(JsonNode? node) => node is JsonValue v
        ? v.GetValueKind() switch
        {
            JsonValueKind.String => v.GetValue<string>(),
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            _ => v.ToJsonString(),
        }
        : node?.ToJsonString() ?? "";

    private static bool IsString(JsonNode? node) => node is JsonValue v && v.GetValueKind() == JsonValueKind.String;

    private static string? Text(JsonObject obj, string key) => obj[key] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static List<string> Strings(JsonNode? node) =>
        node is JsonArray array ? array.Select(n => n is JsonValue v ? Scalar(v) : n?.ToJsonString() ?? "").ToList() : [];
}
