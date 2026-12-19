namespace Tools.C4Gen.Desktop.Editor;

/// <summary>Элемент модели в списке выбора: id (fqn) и отображаемое название.</summary>
public sealed record ElementChoice(string Id, string Title)
{
    /// <summary>Название отличается от id и показывается отдельной строкой.</summary>
    public bool HasTitle => Title.Length > 0 && !string.Equals(Title, Id, StringComparison.Ordinal);
    public string Caption => HasTitle ? Title : Id;

    /// <summary>Любая часть названия или id, без учёта регистра.</summary>
    public bool Matches(string query) => Id.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Title.Contains(query, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Поиск в списках «Элемент» и «Кроме элементов» на форме фокуса. Без WPF.</summary>
public static class ElementSearch
{
    /// <summary>Совпадения в исходном порядке. Пустой запрос — весь список.</summary>
    public static ElementChoice[] Filter(IReadOnlyList<ElementChoice> choices, string? query)
    {
        var text = query?.Trim() ?? "";
        return text.Length == 0 ? [.. choices] : choices.Where(c => c.Matches(text)).ToArray();
    }

    /// <summary>
    /// Значение, которое можно записать в конфиг по явному действию (Enter, «+»): точный id из списка.
    /// Поисковый текст, не совпадающий с id, даёт null. Пока модели нет (список пуст), id вводится вручную.
    /// </summary>
    public static string? Resolve(IReadOnlyList<ElementChoice> choices, string? text)
    {
        var value = text?.Trim() ?? "";
        if (value.Length == 0) return null;
        if (choices.Count == 0) return value;
        return choices.FirstOrDefault(c => string.Equals(c.Id, value, StringComparison.Ordinal))?.Id
            ?? choices.FirstOrDefault(c => string.Equals(c.Id, value, StringComparison.OrdinalIgnoreCase))?.Id;
    }
}
