using System.Text;

namespace Tools.C4Gen.Config;

/// <summary>Чем кончилась запись c4gen.json: записан ли, целиком ли (точечно не вышло), почему.</summary>
/// <param name="Written">Файл записан (или уже совпадал).</param>
/// <param name="Whole">Записан целиком (<see cref="C4GenConfig.SerializeMinimal"/>): комментарии и порядок не сохранились.</param>
/// <param name="Problem">Почему точечно не вышло; null — вышло.</param>
public sealed record ConfigWriteResult(bool Written, bool Whole, string? Problem, JsoncResult Render);

/// <summary>
/// Один писатель c4gen.json для всех (0.7.9): редактор Desktop, мастер, scaffold, elements --apply. Есть файл — правятся
/// только изменённые ключи (<see cref="JsoncWriter"/>), комментарии и порядок остаются; нет файла — весь конфиг
/// (только отличия от умолчаний) со ссылкой на схему.
/// </summary>
public static class ConfigFile
{
    public const string SchemaReference = "./c4gen.schema.json";

    /// <summary>
    /// Текст c4gen.json для конфига. <paramref name="existingText"/> — текст файла (или проекта, от которого строится
    /// c4gen.proposed.json); пусто — новый файл целиком.
    /// </summary>
    public static JsoncResult Render(string? existingText, C4GenConfig config)
    {
        if (string.IsNullOrWhiteSpace(existingText))
        {
            config.Schema ??= SchemaReference;
            return new JsoncResult { Text = config.SerializeMinimal() };
        }
        return JsoncWriter.Write(existingText, ConfigDiff.Snapshot(config), config.BaseDirectory);
    }

    /// <summary>
    /// Записать c4gen.json. Точечно не вышло: <paramref name="wholeOnFailure"/> — записать целиком (CLI и мастер: рядом
    /// .bak или пользователь подтвердил), иначе не писать и вернуть причину (Desktop спрашивает).
    /// </summary>
    public static ConfigWriteResult Write(string path, C4GenConfig config, bool wholeOnFailure)
    {
        var existing = File.Exists(path) ? File.ReadAllText(path) : null;
        var render = Render(existing, config);
        var whole = false;
        string text;
        if (render.Ok) text = render.Text;
        else if (wholeOnFailure)
        {
            config.Schema ??= SchemaReference;
            text = config.SerializeMinimal();
            whole = true;
        }
        else return new ConfigWriteResult(false, false, render.Error, render);

        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (text != existing) File.WriteAllText(path, text, new UTF8Encoding(false));
        return new ConfigWriteResult(true, whole, render.Error, render);
    }

    /// <summary>Строка для журнала и консоли, если записано целиком.</summary>
    public static string WholeNote(ConfigWriteResult result) =>
        result.Whole ? $"c4gen.json записан целиком (точечно не вышло: {result.Problem}) — комментарии и порядок не сохранились." : "";
}
