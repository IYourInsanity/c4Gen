namespace Tools.C4Gen.Desktop.ViewModels;

public sealed record HelpTopic(string Id, string Title, int Level, string Text)
{
    public string Indented => (Level > 0 ? "    " : "") + Title;
}

/// <summary>Поиск по справке без WPF: статья подходит, если в её заголовке или тексте есть все слова запроса.</summary>
public static class HelpSearch
{
    public static bool IsEmpty(string? query) => string.IsNullOrWhiteSpace(query);

    public static bool Matches(HelpTopic topic, string? query) =>
        IsEmpty(query) || query!.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(w => topic.Title.Contains(w, StringComparison.OrdinalIgnoreCase) || topic.Text.Contains(w, StringComparison.OrdinalIgnoreCase));

    public static IEnumerable<HelpTopic> Filter(IEnumerable<HelpTopic> topics, string? query) => topics.Where(t => Matches(t, query));

    /// <summary>Сообщение вместо пустой панели, когда ни одна статья не подошла.</summary>
    public static string NoMatchesText(string? query) =>
        $"По запросу «{query?.Trim()}» ничего не найдено. Проверьте написание или очистите поиск (Esc), чтобы вернуть оглавление.";
}
