namespace Tools.C4Gen.Config;

/// <summary>Чей id меняют (0.7.18): запись реестра, система или актор.</summary>
public enum LinkKind
{
    /// <summary>Запись реестра «Элементы»: на неё ссылаются <c>actors[].uses[].to</c>, <c>elements[].calls[].to</c>, <c>elements[].owner</c>.</summary>
    Element,

    /// <summary>Система: на неё ссылаются <c>sources[].system</c> и <c>elements[].system</c>.</summary>
    System,

    /// <summary>Актор: на него в c4gen.json никто не ссылается.</summary>
    Actor,
}

/// <summary>
/// Место c4gen.json, где встречается id (0.7.18): путь для перехода к полю и фраза для людей («актор client — работает через»).
/// Путь — тот же вид, что у <see cref="ConfigProblem.Path"/> (<c>$.actors[0].uses[0].to</c>), поэтому к полю ведёт тот же переход.
/// </summary>
public sealed record ConfigReference(LinkKind Kind, string Path, string Text)
{
    /// <summary>Путь без «$.»: «actors[0].uses[0].to».</summary>
    public string Place => ConfigFormat.ShortPath(Path);
}

public static partial class ConfigLinks
{
    /// <summary>
    /// Все места конфига, где записан этот id (0.7.18); сравнение без учёта регистра, как при проверке ссылок. Что считается ссылкой —
    /// ровно то, что проверяет <see cref="Check"/>: поля, которых у типа записи нет в карточке (<c>owner</c> не у библиотеки), не в счёт.
    /// Ссылка по имени проекта (способ «проект») — не ссылка на id, её смена id не задевает. Актор — ссылок нет.
    /// </summary>
    public static IReadOnlyList<ConfigReference> References(C4GenConfig config, LinkKind kind, string id) =>
        Walk(config, kind, id).Select(x => x.Reference).ToList();

    /// <summary>
    /// Заменить id во всех местах, где на него ссылаются (0.7.18). Сама запись, чей id меняют, не трогается — её id уже новый.
    /// Пустой новый id и тот же id — ничего не меняют. Возвращает места, которые поменялись.
    /// </summary>
    public static IReadOnlyList<ConfigReference> Rename(C4GenConfig config, LinkKind kind, string oldId, string newId)
    {
        var to = newId?.Trim() ?? "";
        if (to.Length == 0 || string.Equals(oldId?.Trim(), to, StringComparison.Ordinal)) return [];
        var places = Walk(config, kind, oldId).ToList();
        foreach (var (_, set) in places) set(to);
        return places.Select(x => x.Reference).ToList();
    }

    private static IEnumerable<(ConfigReference Reference, Action<string> Set)> Walk(C4GenConfig config, LinkKind kind, string id)
    {
        var key = id?.Trim() ?? "";
        if (key.Length == 0 || kind == LinkKind.Actor) yield break;

        bool Is(string? value) => string.Equals(value?.Trim(), key, StringComparison.OrdinalIgnoreCase);

        var elements = config.Elements ?? [];
        if (kind == LinkKind.Element)
        {
            var actors = config.Actors ?? [];
            for (var i = 0; i < actors.Count; i++)
            {
                var actor = actors[i];
                for (var j = 0; j < actor.Uses.Count; j++)
                {
                    var link = actor.Uses[j];
                    if (Is(link.To))
                        yield return (new ConfigReference(kind, $"$.actors[{i}].uses[{j}].to", $"актор {actor.Id} — работает через"), v => link.To = v);
                }
            }
            for (var i = 0; i < elements.Count; i++)
            {
                var entry = elements[i];
                if (Applies(nameof(ElementEntry.Calls), entry))
                    for (var j = 0; j < entry.Calls.Count; j++)
                    {
                        var link = entry.Calls[j];
                        if (Is(link.To))
                            yield return (new ConfigReference(kind, $"$.elements[{i}].calls[{j}].to", $"запись {entry.Label} — вызывает"), v => link.To = v);
                    }
                if (Applies(nameof(ElementEntry.Owner), entry) && Is(entry.Owner))
                    yield return (new ConfigReference(kind, $"$.elements[{i}].owner", $"библиотека {entry.Label} — хозяин"), v => entry.Owner = v);
            }
            yield break;
        }

        var sources = config.Sources ?? [];
        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            if (Is(source.System))
                yield return (new ConfigReference(kind, $"$.sources[{i}].system", $"источник {source.DisplayId} — система"), v => source.System = v);
        }
        for (var i = 0; i < elements.Count; i++)
        {
            var entry = elements[i];
            if (Is(entry.System))
                yield return (new ConfigReference(kind, $"$.elements[{i}].system", $"запись {entry.Label} — система"), v => entry.System = v);
        }
    }
}
