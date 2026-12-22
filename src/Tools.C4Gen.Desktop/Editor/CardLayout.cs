using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;

namespace Tools.C4Gen.Desktop.Editor;

/// <summary>Правила карточки без зависимости от WPF. В редакторе и проверке ссылок остаются исходные ключи.</summary>
internal static class CardLayout
{
    internal static string Label(string key) => key switch
    {
        "systems" => "Системы", "elements" => "Элементы", "actors" => "Акторы", "type" => "Тип", "id" => "Идентификатор",
        "title" => "Название", "enabled" => "Включён", "description" => "Описание",
        "kind" => "Вид", "role" => "Роль", "system" => "Система", "owner" => "Владелец",
        "boundary" => "Граница", "scope" => "Область действия", "technology" => "Технология",
        "find" => "Найти по", "calls" => "Связи", "tags" => "Теги", "uses" => "Работает с",
        "to" => "Элемент", _ => key,
    };

    internal static string TypeName(string type) => type switch
    {
        "service" => "Сервис", "gateway" => "Шлюз", "frontend" => "Фронтенд",
        "library" => "Библиотека", "resource" => "Ресурс", "external" => "Внешняя система",
        _ => type,
    };

    internal static ElementEntry? Create(string? filter, string? choice)
    {
        var type = filter ?? choice;
        if (type is null || !RegistryRows.FilterTypes.Contains(type)) return null;
        var entry = new ElementEntry();
        RegistryRows.ApplyType(entry, type);
        return entry;
    }

    /// <summary>Подсказка под заголовком «Связи» (calls записи реестра).</summary>
    internal const string CallsHint = "Связь от этого элемента к другому. Пустая подпись — «вызывает». Найденную анализом связь запись не дублирует, а подписывает.";

    /// <summary>Счётчик под «Найти по» в таблице: «связей · N»; нет связей или тип без связей — пусто.</summary>
    internal static string LinksText(ElementEntry entry)
    {
        if (string.Equals(entry.Type, ElementEntry.Library, StringComparison.OrdinalIgnoreCase)) return "";
        var count = entry.Calls.Count(c => c is not null && !string.IsNullOrWhiteSpace(c.To));
        return count > 0 ? $"связей · {count}" : "";
    }

    internal static string FindText(ElementEntry entry) =>
        RegistryRows.FindText(entry) is { Length: > 0 } text ? text : "—";

    internal static (string[] Main, string[] More) Group(IEnumerable<string> fields, bool missingType)
    {
        var keys = fields.ToArray();
        if (missingType) return (new[] { "type" }, Array.Empty<string>());
        // связи (uses актора, calls записи) — в основной части сразу после «Найти по» (v74, макет 30)
        var main = new[] { "type", "id", "title", "find", "uses", "calls" }.Intersect(keys).ToArray();
        return (main, keys.Except(main).ToArray());
    }

    // У системы и актора название рядом с id, у связи — рядом с целью.
    internal static bool ShareTitle(string first, string second) =>
        first is "id" or "to" && second == "title";

    internal static bool Expand<T>(bool expanded, IEnumerable<T> fields, Func<T, bool> hasError,
        Func<T, IEnumerable<T>> children) =>
        expanded || fields.Any(field => hasError(field) || children(field).Any(hasError));
}
