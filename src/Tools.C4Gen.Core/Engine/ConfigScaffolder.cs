using Tools.C4Gen.Config;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Engine;

/// <summary>
/// Обратная генерация конфига: из того, что генератор нашёл и угадал, — явный c4gen.json.
///
///  • sources (солюшены — источники dotnet), analyzers (другие экосистемы), systems (по системе на солюшен, если их
///    несколько), naming.stripPrefixes.
///  • Реестр «Элементы» здесь не заполняется: элементы модели без записи — «найдено N новых» (<see cref="RegistryState"/>).
///  • Что угадать нельзя (неоднозначные адресаты, localhost, непокрытые пути фронтов) — в Notes.
///
/// Merge дописывает предложения в существующий конфиг, ничего в нём не перезаписывая.
/// </summary>
public static class ConfigScaffolder
{
    public sealed record Proposal(C4GenConfig Config, IReadOnlyList<string> Notes);

    public static Proposal Propose(EngineResult result)
    {
        var model = result.Model;
        var diag = result.Diagnostics;
        var c = new C4GenConfig { Schema = "./c4gen.schema.json", Name = result.Config.Name ?? model.Title };
        var notes = new List<string>();

        // ---- источники и системы
        // солюшены — источники .NET в реестре; при нескольких солюшенах — по системе на солюшен
        foreach (var solution in result.Solutions)
        {
            var name = Path.GetFileNameWithoutExtension(solution);
            c.Sources.Add(new SourceConfig
            {
                Analyzer = "dotnet",
                Kind = C4GenEngine.IsProjectFile(solution) ? "project" : "solution",
                Path = Path.GetRelativePath(result.Config.BaseDirectory, solution).Replace('\\', '/'),
                System = result.Solutions.Count > 1 ? Util.Ids.ToId(name) : null,
            });
        }

        // другие экосистемы папки: записываем явно — их видно в конфиге, их легко выключить и настроить
        foreach (var analyzer in result.Analyzers.Where(a => a.Enabled && !a.IsDotnet))
        {
            c.Analyzers[analyzer.Id] = analyzer.Settings ?? new AnalyzerConfig();
            notes.Add($"analyzers.{analyzer.Id}: {analyzer.Name} — {analyzer.Reason}. Настройки — analyzers.{analyzer.Id}.settings (Desktop › Анализаторы).");
        }
        // системы экосистем без .NET: своя система каждого анализатора — в systems[] с тем же id, чтобы её можно было переименовать
        foreach (var (_, systems) in model.Solutions.Where(x => result.Analyzers.Any(a => !a.IsDotnet && a.Enabled && a.Id == x.Solution)))
            foreach (var system in systems.Select(fqn => model.AllElements().FirstOrDefault(e => e.Fqn == fqn)).OfType<C4Element>())
                if (!c.Systems.Any(r => r.Id == system.Id)) c.Systems.Add(new SystemConfig { Id = system.Id, Title = system.Title });
        if (result.Solutions.Count > 1)
        {
            foreach (var solution in result.Solutions)
            {
                var name = Path.GetFileNameWithoutExtension(solution);
                c.Systems.Add(new SystemConfig { Id = Util.Ids.ToId(name), Title = name });
            }
            notes.Add("systems: по системе на солюшен — объедините, если несколько солюшенов образуют один контур; фронтам укажите систему в их источниках.");
        }
        if (diag.Prefixes.Count > 0) c.Naming.StripPrefixes = diag.Prefixes.ToList();

        // реестр «Элементы» пополняется отдельно: «найдено N новых» (RegistryState, c4gen elements)
        if (result.Registry is { New.Count: > 0 } registry)
            notes.Add($"Реестр «Элементы»: найдено новых — {registry.New.Count}. Добавить: c4gen elements --new --apply или кнопка после генерации в Desktop.");

        // ---- что угадать нельзя
        foreach (var a in diag.Ambiguous)
            notes.Add($"Неоднозначно: {a.Container} → '{a.Reference}' ({a.Candidates}) — добавьте нужному сервису в реестре адрес «{a.Reference}».");
        foreach (var issue in diag.UnresolvedHttp)
            notes.Add($"Без адресата: {issue.Container} → {issue.Client} ({issue.Origin}) — адрес у сервиса в реестре или внешняя система (type: external).");
        foreach (var (front, paths) in diag.UnmatchedFrontendCalls)
            notes.Add($"Фронт {front}: пути без адресата ({string.Join(", ", paths.Take(5))}{(paths.Count > 5 ? ", …" : "")}) — нужна openapi-спека сервиса или маршрут шлюза.");
        var infrastructure = model.AllElements().Where(e => e.Parent is null && e.Tags.Contains("infrastructure")).Select(e => e.Title).ToList();
        if (infrastructure.Count > 0)
            notes.Add($"Ресурсы узнаны по встроенному каталогу: {string.Join(", ", infrastructure)}. Переименовать/дополнить — запись реестра с тем же id.");

        c.Normalize(result.Config.BaseDirectory);
        return new Proposal(c, notes);
    }

    /// <summary>Дописывает предложение в существующий конфиг. Заданное пользователем не меняется; changes — что добавлено.</summary>
    public static C4GenConfig Merge(C4GenConfig existing, C4GenConfig proposed, List<string> changes)
    {
        existing.Schema ??= proposed.Schema;
        if (existing.Name is null && proposed.Name is not null)
        {
            existing.Name = proposed.Name;
            changes.Add($"name = {proposed.Name}");
        }
        var proposedDotnet = proposed.SourcesOf("dotnet").ToList();
        if (!existing.Sources.Any(s => string.Equals(s.Analyzer, "dotnet", StringComparison.OrdinalIgnoreCase)) && proposedDotnet.Count > 0)
        {
            foreach (var source in proposedDotnet)
            {
                // свои системы пользователя главнее: предложенная система — только если такая у пользователя есть (или систем нет)
                var system = existing.Systems.Count == 0
                             || existing.Systems.Any(r => string.Equals(r.Id, source.System, StringComparison.OrdinalIgnoreCase))
                    ? source.System
                    : null;
                existing.Sources.Add(new SourceConfig { Analyzer = source.Analyzer, Kind = source.Kind, Path = source.Path, System = system });
            }
            changes.Add($"sources: {string.Join(", ", proposedDotnet.Select(s => s.Path))}");
        }
        foreach (var (id, analyzer) in proposed.Analyzers.Where(a => !string.Equals(a.Key, "dotnet", StringComparison.OrdinalIgnoreCase)))
        {
            if (existing.Analyzers.ContainsKey(id)) continue;
            existing.Analyzers[id] = analyzer;
            changes.Add($"analyzers.{id}");
        }
        if (existing.Systems.Count == 0 && proposed.Systems.Count > 0)
        {
            existing.Systems = proposed.Systems.ToList();
            changes.Add($"systems: {string.Join(", ", proposed.Systems.Select(s => s.Id))}");
        }
        if (existing.Naming.StripPrefixes.Count == 0 && proposed.Naming.StripPrefixes.Count > 0)
        {
            existing.Naming.StripPrefixes = proposed.Naming.StripPrefixes.ToList();
            changes.Add($"naming.stripPrefixes = {string.Join(", ", proposed.Naming.StripPrefixes)}");
        }

        existing.Normalize(existing.BaseDirectory);
        return existing;
    }
}
