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
        if (NameProblem(name, "файла") is { } invalid) return invalid;
        if (name.EndsWith(".d", StringComparison.OrdinalIgnoreCase)) return "Файлы *.d.lua служат для подсказок.";
        var path = Path.Combine(directory, name + ".lua");
        if (File.Exists(path) || Directory.Exists(path)) return $"{name}.lua уже существует.";
        if (!config.Files.Where(m => !string.IsNullOrWhiteSpace(m)).Any(m =>
                RuleGlob.IsMatch(path, Path.Combine(baseDir, m).Replace('\\', '/'))))
            return "Путь не подходит ни под одну маску rules.files.";
        return null;
    }

    /// <summary>«messaging\events/» → «messaging/events»; пусто — папка правил.</summary>
    public static string NormalizeFolder(string input) => string.Join('/', input.Replace('\\', '/').Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

    /// <summary>Проверка папки внутри папки правил. Существовать она не обязана.</summary>
    public static string? FolderProblem(string folder)
    {
        foreach (var part in folder.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (NameProblem(part, "папки") is { } invalid) return invalid;
            if (part.ToLowerInvariant() is "bin" or "obj" or "node_modules" or ".git") return $"Папку {part} c4gen не просматривает.";
        }
        return null;
    }

    private static string? NameProblem(string name, string what)
    {
        if (name.Length > 251 || name.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c)) ||
            name.EndsWith('.') || name.EndsWith(' ')) return $"Недопустимое имя {what}.";
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "NUL" or "AUX" or "PRN" ||
               (stem.Length == 4 && stem[..3] is "COM" or "LPT" && "123456789¹²³".Contains(stem[3]))
            ? "Это имя зарезервировано Windows." : null;
    }
}
