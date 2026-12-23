using Tools.C4Gen.Config;

namespace Tools.C4Gen.Rules;

public static class RuleNames
{
    /// <summary>Файл назван в rules.files явно, без маски: переименование или удаление оборвёт ссылку в конфиге.</summary>
    public static bool Protected(string path, RulesConfig config, string baseDir) =>
        config.Files.Where(m => !string.IsNullOrWhiteSpace(m) && m.IndexOfAny(['*', '?']) < 0)
            .Any(m => string.Equals(Path.GetFullPath(m.Replace('\\', '/'), baseDir), path, StringComparison.OrdinalIgnoreCase));

    public static string Normalize(string input)
    {
        var name = input.Trim();
        return name.EndsWith(".lua", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
    }

    /// <summary>Проверка до записи, включая ограничения имён файлов Windows и маски проекта.</summary>
    public static string? Problem(string name, string directory, RulesConfig config, string baseDir)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Введите имя правила.";
        if (name.Length > 251 || name.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c)) ||
            name.EndsWith('.') || name.EndsWith(' ')) return "Недопустимое имя файла.";
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (stem is "CON" or "NUL" or "AUX" or "PRN" ||
            (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3])))
            return "Это имя зарезервировано Windows.";
        if (name.EndsWith(".d", StringComparison.OrdinalIgnoreCase)) return "Файлы *.d.lua служат для подсказок.";
        var path = Path.Combine(directory, name + ".lua");
        if (File.Exists(path) || Directory.Exists(path)) return $"{name}.lua уже существует.";
        if (!config.Files.Where(m => !string.IsNullOrWhiteSpace(m)).Any(m =>
                RuleGlob.IsMatch(path, Path.Combine(baseDir, m).Replace('\\', '/'))))
            return "Путь не подходит ни под одну маску rules.files.";
        return null;
    }
}
