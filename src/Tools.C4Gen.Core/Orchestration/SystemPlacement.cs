using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Orchestration;

/// <summary>
/// Что размещаем по системам: проект .NET, фронт или элемент любого анализатора. Политика размещения — одна для всех
/// (это решение оркестратора, а не анализатора): анализатор только сообщает факты.
/// </summary>
/// <param name="Name">Имя (проекта, мода, пакета).</param>
/// <param name="Groups">Группы единицы: солюшены для .NET, рабочая область для node, модпак для factorio.</param>
/// <param name="IsFrontend">Фронт: источник-солюшен его не забирает.</param>
/// <param name="RelativePath">Путь единицы относительно корня (для источников-папок).</param>
/// <param name="Forced">Система, заданная явно (system записи реестра, C4System).</param>
public sealed record PlacementSubject(
    string Name,
    IReadOnlyList<string> Groups,
    bool IsFrontend = false,
    string? RelativePath = null,
    string? Forced = null);

public static class SystemPlacement
{
    /// <summary>
    /// Правило системы: явная система (запись реестра, C4System) → поле system источника, из которого пришла единица.
    /// null — система по умолчанию (ландшафт для .NET, своя система анализатора для остальных).
    /// </summary>
    public static SystemConfig? Rule(C4GenConfig config, PlacementSubject s)
    {
        if (s.Forced is { Length: > 0 } forced)
            return config.Systems.FirstOrDefault(r => string.Equals(r.Id, forced, StringComparison.OrdinalIgnoreCase))
                   ?? new SystemConfig { Id = forced, Title = forced };

        if (config.Sources.FirstOrDefault(src => src.Enabled && src.System is { Length: > 0 } && SourceMatches(src, s)) is { System: { } systemId })
            return config.Systems.FirstOrDefault(r => string.Equals(r.Id, systemId, StringComparison.OrdinalIgnoreCase))
                   ?? new SystemConfig { Id = systemId, Title = systemId };

        return null;
    }

    /// <summary>
    /// Единица из этого источника: солюшен (.sln/.slnx) — по группам единицы; проект (.csproj…) — по имени;
    /// папка или маска — по пути единицы от папки профиля (сама папка или вложенное).
    /// </summary>
    public static bool SourceMatches(SourceConfig source, PlacementSubject s)
    {
        var path = source.Path.Replace('\\', '/').Trim();
        if (path.StartsWith("./", StringComparison.Ordinal)) path = path[2..];
        if (path.Length == 0) return false;
        if (path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
            return !s.IsFrontend && s.Groups.Any(g => SolutionMatches(g, path));
        if (path.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
            return SolutionMatches(s.Name, path);
        var folder = path.TrimEnd('/');
        return s.RelativePath is { Length: > 0 } relative
               && (Glob.IsMatch(relative.TrimEnd('/'), folder) || Glob.IsMatch(relative, folder + "/*"));
    }

    /// <summary>Солюшен источника: по имени файла (Acme.Backoffice*.slnx) или пути (../Portal/*.slnx).</summary>
    public static bool SolutionMatches(string solutionName, string pattern)
    {
        var name = Path.GetFileNameWithoutExtension(Path.GetFileName(pattern.Replace('\\', '/')));
        return Glob.IsMatch(solutionName, name) || Glob.IsMatch(solutionName, pattern);
    }

    /// <summary>Солюшен → системы его контейнеров (для view уровней 1–2). Считается по уже размещённой модели.</summary>
    public static void FillSolutions(C4Model model)
    {
        var containerElements = model.AllElements().Where(e => e.Kind == "container").ToList();
        foreach (var name in containerElements.SelectMany(c => c.AllSolutions.Append(c.OwningSolution ?? "")).Where(s => s.Length > 0)
                     .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase))
        {
            var systemsOfSolution = containerElements
                .Where(c => c.InSolution(name))
                .Select(c => c.Parent!.Fqn)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToList();
            model.Solutions.Add((name, systemsOfSolution));
        }
    }
}
