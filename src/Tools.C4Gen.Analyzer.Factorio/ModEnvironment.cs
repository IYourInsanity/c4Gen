namespace Tools.C4Gen.Analyzer.Factorio;

/// <summary>Сколько окружения основного мода брать из папки модов.</summary>
/// <param name="RequiredDepth">Глубина обязательных зависимостей; 0 — без ограничения.</param>
/// <param name="OptionalDepth">Глубина необязательных («?», «(?)»); 0 — не брать.</param>
/// <param name="Dependents">Моды папки, которые зависят от основного.</param>
/// <param name="LintEnvironment">Находки по коду и у модов окружения (по умолчанию — только у основного).</param>
public sealed record EnvironmentOptions(int RequiredDepth = 0, int OptionalDepth = 1, bool Dependents = true, bool LintEnvironment = false);

/// <summary>
/// Окружение основного мода: сам мод (папка профиля — репозиторий), его зависимости и моды, которые зависят от него.
/// Всё берётся из папки модов игры — там они уже скачаны (папки и zip). Сначала читаются только info.json всех модов
/// (это быстро), граф строится по ним, а Lua читается только у модов окружения.
/// Зависимости нет в папке — предупреждение, анализ идёт дальше.
/// </summary>
public static class ModEnvironment
{
    public static List<Mod> Build(Mod main, IReadOnlyList<Mod> available, IReadOnlyDictionary<string, ModListEntry>? modList,
        EnvironmentOptions options, List<string> warnings)
    {
        main.Role = "main";
        var versions = available.Where(m => m.Name != main.Name)
            .GroupBy(m => m.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        var chosen = new Dictionary<string, Mod>(StringComparer.Ordinal) { [main.Name] = main };

        Mod Choose(string name, string? constraint, string requiredBy)
        {
            var mod = ModReader.PickVersion(versions[name], modList?.GetValueOrDefault(name)?.Version, constraint, out var note);
            if (note is not null && !Fits(mod, constraint)) warnings.Add($"{requiredBy} → {name}: {note}");
            else if (note is not null) warnings.Add($"{name}: {note}");
            mod.Enabled = modList is null || modList.GetValueOrDefault(name) is { Enabled: true };
            return mod;
        }

        // ---- вниз: зависимости (обход в ширину — глубина считается от основного мода)
        var queue = new Queue<(Mod Mod, int Depth, bool Optional)>();
        queue.Enqueue((main, 0, false));
        while (queue.Count > 0)
        {
            var (mod, depth, viaOptional) = queue.Dequeue();
            foreach (var dep in mod.Dependencies)
            {
                if (dep.Kind == ModDependencyKind.Incompatible || ModReader.BuiltIn.ContainsKey(dep.Name)) continue;
                var optional = viaOptional || dep.Kind is ModDependencyKind.Optional or ModDependencyKind.HiddenOptional;
                var limit = optional ? options.OptionalDepth : options.RequiredDepth;
                if (optional && limit == 0 || limit > 0 && depth + 1 > limit) continue;
                if (chosen.ContainsKey(dep.Name)) continue;
                if (!versions.ContainsKey(dep.Name))
                {
                    if (!optional)
                        warnings.Add($"{mod.Name}: обязательная зависимость {dep.Name}{(dep.Constraint is null ? "" : " " + dep.Constraint)} не найдена в папке модов — анализ без неё");
                    continue;
                }
                var picked = Choose(dep.Name, dep.Constraint, mod.Name);
                picked.Role = "dependency";
                chosen[dep.Name] = picked;
                queue.Enqueue((picked, depth + 1, optional));
            }
        }

        // ---- вверх: кто в папке модов зависит от основного (новейшая версия каждого)
        if (options.Dependents)
        {
            foreach (var (name, list) in versions.OrderBy(v => v.Key, StringComparer.Ordinal))
            {
                if (chosen.ContainsKey(name)) continue;
                if (!list.Any(v => v.Dependencies.Any(d => d.Name == main.Name && d.Kind != ModDependencyKind.Incompatible))) continue;
                var candidate = Choose(name, null, main.Name);
                if (!candidate.Dependencies.Any(d => d.Name == main.Name && d.Kind != ModDependencyKind.Incompatible)) continue;
                candidate.Role = "dependent";
                chosen[name] = candidate;
            }
        }

        // ---- несовместимые: только если лежат в папке модов и включены — иначе конфликта нет
        foreach (var dep in main.Dependencies.Where(d => d.Kind == ModDependencyKind.Incompatible && versions.ContainsKey(d.Name) && !chosen.ContainsKey(d.Name)))
        {
            var conflict = Choose(dep.Name, null, main.Name);
            if (!conflict.Enabled) continue;
            conflict.Role = "conflict";
            chosen[dep.Name] = conflict;
        }

        return chosen.Values.OrderBy(m => m.Role == "main" ? 0 : 1).ThenBy(m => m.Name, StringComparer.Ordinal).ToList();
    }

    private static bool Fits(Mod mod, string? constraint) => ModReader.Satisfies(mod.Version, constraint);
}
