using System.Text.Json.Nodes;

namespace Tools.C4Gen.Config;

/// <summary>
/// Спор об одном ключе: пока форма была открыта, файл правили снаружи, и обе правки задели один ключ с разным результатом.
/// Путь — внешний (более короткий) из двух: «elements[scoring]», если снаружи запись удалили, а у меня поменялся её title.
/// </summary>
/// <param name="Path">Внешний путь спора (<see cref="ConfigDiff.Format"/>): по нему выбирается «моё / снаружи».</param>
/// <param name="Mine">Мои изменения в этом споре (от сохранённого до формы).</param>
/// <param name="Theirs">Изменения снаружи в этом споре (от сохранённого до диска).</param>
public sealed record MergeConflict(string Path, IReadOnlyList<ConfigChange> Mine, IReadOnlyList<ConfigChange> Theirs)
{
    /// <summary>Тот же путь по шагам.</summary>
    public IReadOnlyList<ConfigPathSegment> Segments { get; init; } = [];

    /// <summary>Значение по пути в сохранённом — «было»; null — ключа не было.</summary>
    public JsonNode? Saved { get; init; }

    /// <summary>Значение по пути в форме — «моё»; null — ключ у меня убран.</summary>
    public JsonNode? Form { get; init; }

    /// <summary>Значение по пути на диске — «снаружи»; null — ключ убран снаружи.</summary>
    public JsonNode? Disk { get; init; }

    /// <summary>«было» коротко, одной строкой.</summary>
    public string SavedText => ConfigDiff.Short(Saved);

    /// <summary>«моё» коротко, одной строкой.</summary>
    public string MineText => ConfigDiff.Short(Form);

    /// <summary>«снаружи» коротко, одной строкой.</summary>
    public string TheirsText => ConfigDiff.Short(Disk);
}

/// <summary>Итог сравнения трёх снимков: сохранённый (основа), диск (правки снаружи) и форма (мои правки).</summary>
public sealed class MergeResult
{
    /// <summary>Мои изменения без споров — сливаются сами. Правка, которую снаружи сделали так же, сюда не входит.</summary>
    public IReadOnlyList<ConfigChange> Mine { get; init; } = [];

    /// <summary>Все изменения снаружи (от сохранённого до диска), в том числе спорные и совпавшие с моими.</summary>
    public IReadOnlyList<ConfigChange> Theirs { get; init; } = [];

    /// <summary>Споры: один ключ тронут с обеих сторон, результат разный.</summary>
    public IReadOnlyList<MergeConflict> Conflicts { get; init; } = [];

    /// <summary>Сколько моих изменений всего (без совпавших с внешними): сливаемые и спорные.</summary>
    public int MineCount => Mine.Count + Conflicts.Sum(c => c.Mine.Count);
}

/// <summary>
/// Слияние моих правок формы с правками c4gen.json снаружи (v53, И2). Три снимка (<see cref="ConfigDiff.Snapshot"/> или JSON
/// файла): <c>saved</c> — файл, каким его открыли или сохранили; <c>disk</c> — файл сейчас; <c>form</c> — форма. Снаружи =
/// <c>Compare(saved, disk)</c>, моё = <c>Compare(saved, form)</c>. Спор — пути совпадают или один начало другого по шагам
/// (<c>elements[x]</c> и <c>elements[x].title</c>; не <c>elements[xy]</c>), и значение по внешнему пути на диске и в форме
/// разное; одинаковая правка с обеих сторон — не спор и не моё изменение. Слияние — снимок диска + мои изменения без споров
/// + по спорам то, что выбрано. Текст с комментариями слиянием не занимается: снимок записывается в текст диска
/// <see cref="JsoncWriter"/> — всё, что добавили снаружи вне ключей (комментарии, порядок, пробелы), остаётся.
/// </summary>
public static class ConfigMerge
{
    public static MergeResult Compare(JsonNode? saved, JsonNode? disk, JsonNode? form)
    {
        var theirs = ConfigDiff.Compare(saved, disk);
        var mine = ConfigDiff.Compare(saved, form);

        // внешние пути споров: для каждой пересекающейся пары — более короткий путь, если на диске и в форме по нему разное
        var outers = new List<IReadOnlyList<ConfigPathSegment>>();
        foreach (var m in mine)
        {
            foreach (var t in theirs)
            {
                if (!Overlaps(m.Segments, t.Segments)) continue;
                var outer = m.Segments.Count <= t.Segments.Count ? m.Segments : t.Segments;
                if (JsonNode.DeepEquals(ConfigPatch.ValueAt(disk, outer), ConfigPatch.ValueAt(form, outer))) continue;
                if (!outers.Any(o => Same(o, outer))) outers.Add(outer);
            }
        }
        // спор внутри спора (запись и её поле) — один спор по внешнему пути
        var minimal = outers.Where(o => !outers.Any(other => other.Count < o.Count && IsPrefix(other, o))).ToList();

        var conflicts = new List<MergeConflict>();
        foreach (var outer in minimal)
        {
            conflicts.Add(new MergeConflict(
                ConfigDiff.Format(outer),
                mine.Where(m => IsPrefix(outer, m.Segments)).ToList(),
                theirs.Where(t => IsPrefix(outer, t.Segments)).ToList())
            {
                Segments = outer,
                Saved = ConfigPatch.ValueAt(saved, outer)?.DeepClone(),
                Form = ConfigPatch.ValueAt(form, outer)?.DeepClone(),
                Disk = ConfigPatch.ValueAt(disk, outer)?.DeepClone(),
            });
        }

        // мои без споров; задевшие внешние правки (но не спорные) — уже на диске в том же виде
        var free = mine
            .Where(m => !minimal.Any(o => IsPrefix(o, m.Segments)))
            .Where(m => !theirs.Any(t => Overlaps(m.Segments, t.Segments)))
            .ToList();
        return new MergeResult { Mine = free, Theirs = theirs, Conflicts = conflicts };
    }

    /// <summary>
    /// Снимок для записи: диск, к нему — мои изменения без споров и по спорам из <paramref name="takeMine"/> (пути
    /// <see cref="MergeConflict.Path"/>) значение формы по пути целиком; остальные споры остаются как на диске.
    /// </summary>
    public static JsonObject Merge(JsonNode? saved, JsonNode? disk, JsonNode? form, ISet<string> takeMine)
    {
        var result = Compare(saved, disk, form);
        var merged = disk?.DeepClone() as JsonObject ?? new JsonObject();
        foreach (var change in result.Mine)
            merged = ConfigPatch.Apply(merged, change, after: true, positionFrom: form);
        foreach (var conflict in result.Conflicts.Where(c => takeMine.Contains(c.Path)))
            merged = ConfigPatch.SetValue(merged, conflict.Segments, conflict.Form, form);
        return merged;
    }

    private static bool Overlaps(IReadOnlyList<ConfigPathSegment> a, IReadOnlyList<ConfigPathSegment> b) => IsPrefix(a, b) || IsPrefix(b, a);

    private static bool Same(IReadOnlyList<ConfigPathSegment> a, IReadOnlyList<ConfigPathSegment> b) => a.Count == b.Count && IsPrefix(a, b);

    /// <summary>Путь <paramref name="prefix"/> — тот же, что <paramref name="path"/>, или его начало по шагам.</summary>
    private static bool IsPrefix(IReadOnlyList<ConfigPathSegment> prefix, IReadOnlyList<ConfigPathSegment> path)
    {
        if (prefix.Count > path.Count) return false;
        for (var i = 0; i < prefix.Count; i++)
            if (prefix[i].IsItem != path[i].IsItem || !string.Equals(prefix[i].Name, path[i].Name, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }
}
