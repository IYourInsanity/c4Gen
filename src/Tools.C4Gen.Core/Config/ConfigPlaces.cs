using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tools.C4Gen.Config;

/// <summary>
/// Где правится ключ корня c4gen.json, если не в «Настройках» (0.7.19): «Качество», «Правила», «Анализаторы» — свои разделы окна,
/// их ключей в «Настройках» нет. Без атрибута — «Настройки», раздел по [Category].
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class EditedInAttribute(string page) : Attribute
{
    public string Page { get; } = page;
}

/// <summary>
/// Место ключа конфига в окне: раздел (<see cref="Page"/>) и подраздел — раздел формы «Настроек» (по [Category]) или id анализатора.
/// </summary>
public sealed record ConfigPlace(string Page, string? Section)
{
    public const string Settings = "settings";
    public const string Quality = "quality";
    public const string Rules = "rules";
    public const string Analyzers = "analyzers";

    public override string ToString() => Section is null ? Page : $"{Page}/{Section}";
}

/// <summary>
/// Карта «ключ c4gen.json → место в окне». Одна на всё: навигация (переход к разделу), с 0.7.17 — точка у раздела с несохранённым,
/// с 0.7.7 — ошибка на поле с выходом. Ядро не знает про WPF: место — строка раздела.
/// </summary>
public static class ConfigPlaces
{
    /// <summary>Место свойства корня конфига: [EditedIn] или «Настройки» с разделом по [Category] (без него — «Общее»).</summary>
    public static ConfigPlace Of(PropertyInfo property)
    {
        var category = property.GetCustomAttribute<CategoryAttribute>()?.Category ?? "Общее";
        var page = property.GetCustomAttribute<EditedInAttribute>()?.Page ?? ConfigPlace.Settings;
        return new(page, page == ConfigPlace.Settings ? category : null);
    }

    /// <summary>
    /// Место по пути ключа: «quality.rules.ARCH001», «elements[3].find», «analyzers.dotnet.settings.openApi», «rules» — по первому сегменту;
    /// у анализаторов подраздел — id. Неизвестный ключ и $schema — null.
    /// </summary>
    public static ConfigPlace? For(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var segments = path.Trim().TrimStart('$', '.').Split('.', '[');
        var first = segments[0];
        if (Root(first) is not { } property) return null;
        var place = Of(property);
        if (place.Page == ConfigPlace.Analyzers && property.Name == nameof(C4GenConfig.Analyzers))
        {
            // настройки проверки кода (Sonar) правятся в «Качество › Настройки» (0.7.26), хотя лежат в analyzers.dotnet.settings
            if (segments.Length > 3 && Tools.C4Gen.Quality.CodeAnalysisSettings.IsKey(segments[1], segments[2], segments[3]))
                return new ConfigPlace(ConfigPlace.Quality, null);
            return place with { Section = segments.Length > 1 && segments[1].Length > 0 ? segments[1].TrimEnd(']') : null };
        }
        return place;
    }

    /// <summary>Разделы формы «Настроек» в порядке свойств конфига — без ключей, которые правятся в других разделах.</summary>
    public static IReadOnlyList<string> SettingsSections() =>
        Editable().Select(Of).Where(p => p.Page == ConfigPlace.Settings).Select(p => p.Section!).Distinct().ToList();

    /// <summary>Свойства корня, которые видны в формах (без $schema и [Browsable(false)]).</summary>
    public static IEnumerable<PropertyInfo> Editable() =>
        typeof(C4GenConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.CanRead && p.GetIndexParameters().Length == 0)
            .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always })
            .Where(p => p.GetCustomAttribute<BrowsableAttribute>()?.Browsable != false)
            .Where(p => JsonName(p) != "$schema");

    private static PropertyInfo? Root(string jsonName) =>
        typeof(C4GenConfig).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<JsonIgnoreAttribute>() is not { Condition: JsonIgnoreCondition.Always })
            .Where(p => JsonName(p) != "$schema")
            .FirstOrDefault(p => string.Equals(JsonName(p), jsonName, StringComparison.OrdinalIgnoreCase));

    private static string JsonName(PropertyInfo p) =>
        p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? JsonNamingPolicy.CamelCase.ConvertName(p.Name);
}
