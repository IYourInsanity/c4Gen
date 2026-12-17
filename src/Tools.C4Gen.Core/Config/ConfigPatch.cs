using System.Text.Json.Nodes;

namespace Tools.C4Gen.Config;

/// <summary>
/// Точечные правки снимка c4gen.json по пути ключей. «Вернуть» одно изменение из «Что изменится» (0.7.9, решение 17.12):
/// в снимке формы значение по пути ключа становится прежним — поле получает старое значение или убирается, добавленная
/// запись убирается, удалённая возвращается на своё место. Слияние с правками снаружи (v53, <see cref="ConfigMerge"/>)
/// применяет «моё» изменение к снимку диска или ставит по пути значение формы целиком. Остальные изменения не трогаются.
/// </summary>
public static class ConfigPatch
{
    /// <summary>
    /// Применить одно изменение: значение по пути становится <see cref="ConfigChange.After"/> (<paramref name="after"/> = true)
    /// или <see cref="ConfigChange.Before"/>; null — ключ убирается. Добавленная запись массива встаёт на своё место по
    /// <paramref name="positionFrom"/> (нет там — в конец).
    /// </summary>
    /// <param name="into">Снимок, к которому применяется (<see cref="ConfigDiff.Snapshot"/> или JSON с диска); не меняется.</param>
    /// <param name="change">Изменение из <see cref="ConfigDiff.Compare(JsonNode?, JsonNode?)"/>.</param>
    /// <param name="after">true — результат изменения («моё» при слиянии), false — состояние до него («Вернуть»).</param>
    /// <param name="positionFrom">Снимок, по которому ищется место записи в массиве: у «Вернуть» — сохранённый, у слияния — форма.</param>
    /// <returns>Новый снимок.</returns>
    public static JsonObject Apply(JsonNode? into, ConfigChange change, bool after, JsonNode? positionFrom) =>
        SetValue(into, change.Segments, after ? change.After : change.Before, positionFrom);

    /// <summary>
    /// «Вернуть»: <see cref="Apply"/> со значением «до» и местом по сохранённому снимку.
    /// </summary>
    /// <param name="form">Снимок формы (<see cref="ConfigDiff.Snapshot"/>).</param>
    /// <param name="change">Изменение из <see cref="ConfigDiff.Compare(JsonNode?, JsonNode?)"/> между <paramref name="saved"/> и формой.</param>
    /// <param name="saved">Снимок сохранённого — место удалённой записи.</param>
    /// <returns>Новый снимок формы (исходный не меняется).</returns>
    public static JsonObject Revert(JsonNode? form, ConfigChange change, JsonNode? saved) => Apply(form, change, after: false, saved);

    /// <summary>
    /// Поставить по пути <paramref name="path"/> значение <paramref name="value"/> (null — убрать ключ или запись целиком).
    /// Недостающие объекты по пути создаются; запись массива, которой нет, — ошибка.
    /// </summary>
    /// <exception cref="InvalidOperationException">Путь не совпадает со снимком: нет записи, нужной по пути.</exception>
    public static JsonObject SetValue(JsonNode? into, IReadOnlyList<ConfigPathSegment> path, JsonNode? value, JsonNode? positionFrom)
    {
        var root = into?.DeepClone() as JsonObject ?? new JsonObject();
        if (path.Count == 0) return root;
        Set(root, positionFrom, path, 0, value?.DeepClone());
        return root;
    }

    /// <summary>Значение по пути ключей; null — нет такого ключа или записи.</summary>
    public static JsonNode? ValueAt(JsonNode? root, IReadOnlyList<ConfigPathSegment> path)
    {
        var node = root;
        foreach (var segment in path)
        {
            if (node is null) return null;
            if (segment.IsItem)
            {
                if (node is not JsonArray array) return null;
                var index = IndexOf(array, segment.Name);
                node = index < 0 ? null : array[index];
            }
            else
            {
                if (node is not JsonObject obj) return null;
                var name = obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, segment.Name, StringComparison.OrdinalIgnoreCase));
                node = name is null ? null : obj[name];
            }
        }
        return node;
    }

    private static void Set(JsonNode container, JsonNode? savedContainer, IReadOnlyList<ConfigPathSegment> path, int i, JsonNode? value)
    {
        var segment = path[i];
        var last = i == path.Count - 1;
        if (container is JsonObject obj && !segment.IsItem)
        {
            var name = obj.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, segment.Name, StringComparison.OrdinalIgnoreCase)) ?? segment.Name;
            JsonNode? savedChild = null;
            (savedContainer as JsonObject)?.TryGetPropertyValue(segment.Name, out savedChild);
            if (last)
            {
                if (value is null) obj.Remove(name);
                else obj[name] = value;
                return;
            }
            obj.TryGetPropertyValue(name, out var child);
            if (child is null)
            {
                if (value is null) return;   // убирать нечего — пустые объекты по пути не создаются
                child = path[i + 1].IsItem ? new JsonArray() : new JsonObject();
                obj[name] = child;
            }
            Set(child, savedChild, path, i + 1, value);
            return;
        }
        if (container is JsonArray array && segment.IsItem)
        {
            var index = IndexOf(array, segment.Name);
            var savedArray = savedContainer as JsonArray;
            var savedIndex = savedArray is null ? -1 : IndexOf(savedArray, segment.Name);
            if (last)
            {
                if (value is null)
                {
                    if (index >= 0) array.RemoveAt(index);
                    return;
                }
                if (index >= 0)
                {
                    array[index] = value;
                    return;
                }
                array.Insert(savedIndex < 0 ? array.Count : Math.Min(savedIndex, array.Count), value);
                return;
            }
            if (index < 0 || array[index] is not { } item)
            {
                if (value is null) return;
                throw new InvalidOperationException($"нет записи {segment.Name} — правку не применить");
            }
            Set(item, savedIndex >= 0 ? savedArray![savedIndex] : null, path, i + 1, value);
            return;
        }
        throw new InvalidOperationException($"{ConfigDiff.Format(path)}: путь не совпадает с конфигом — правку не применить");
    }

    /// <summary>Запись по ключу (id, analyzer:path, name) или по «#номеру».</summary>
    private static int IndexOf(JsonArray array, string key)
    {
        if (key.StartsWith('#') && int.TryParse(key.AsSpan(1), out var number))
            return number >= 0 && number < array.Count ? number : -1;
        for (var i = 0; i < array.Count; i++)
            if (array[i] is JsonObject item && string.Equals(ConfigDiff.KeyOf(item), key, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }
}
