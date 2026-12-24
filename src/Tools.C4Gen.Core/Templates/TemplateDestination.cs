using Tools.C4Gen.Engine;

namespace Tools.C4Gen.Templates;

internal static class TemplateDestination
{
    // Одинаковая трактовка путей профиля на Windows и Unix, включая UNC и потоки NTFS.
    internal static string[] Segments(string relative)
    {
        var segments = relative.Replace('\\', '/').Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrWhiteSpace(segment) || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c)))
                throw new C4GenException($"Недопустимый относительный путь: {relative}");
            var stem = segment.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (stem is "CON" or "NUL" or "AUX" or "PRN" or "CONIN$" or "CONOUT$" ||
                stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                "0123456789¹²³".Contains(stem[3]))
                throw new C4GenException($"Зарезервированное имя: {segment}");
        }
        return segments;
    }

    private static void CheckDirectory(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new C4GenException($"Запись через ссылку запрещена: {path}");
        if (!Directory.Exists(path)) throw new C4GenException($"Это не папка: {path}");
    }

    internal static string Resolve(string root, string relative, bool create)
    {
        var parts = Segments(relative);
        var dir = Path.GetFullPath(root);
        CheckDirectory(dir);
        foreach (var part in parts[..^1])
        {
            dir = Path.Combine(dir, part);
            if (create && !Path.Exists(dir)) Directory.CreateDirectory(dir);
            if (Path.Exists(dir)) CheckDirectory(dir);
        }
        var target = Path.Combine(dir, parts[^1]);
        if (Path.Exists(target) || new FileInfo(target).LinkTarget != null)
            throw new C4GenException($"Путь уже существует: {relative}");
        return target;
    }
}
