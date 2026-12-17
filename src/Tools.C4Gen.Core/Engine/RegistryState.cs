using System.Text.Json;
using System.Text.Json.Serialization;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Engine;

public sealed record RegistryFindHit(string Key, int Count, string? Where, bool Deep = false);

/// <summary>Состояние записи реестра «Элементы» по последней генерации.</summary>
public sealed class RegistryEntryState
{
    public const string Found = "found";
    public const string Missing = "missing";
    public const string Disabled = "disabled";

    /// <summary>Номер записи в elements[] конфига этой генерации.</summary>
    public int Index { get; set; }
    /// <summary>Как запись называется в сообщениях (id, ключ проекта, заголовок).</summary>
    public string Label { get; set; } = "";
    public string? Type { get; set; }
    /// <summary>found — нашлась в модели; missing — не найдена в последней генерации; disabled — выключена.</summary>
    public string Status { get; set; } = Found;
    /// <summary>fqn элемента модели, к которому привязалась запись.</summary>
    public string? Element { get; set; }
    /// <summary>null — прогон до v58, точных данных ещё нет.</summary>
    public List<RegistryFindHit>? Hits { get; set; }
}

/// <summary>Элемент модели, которого нет в реестре: готовая запись и подсказки для окна предпросмотра.</summary>
public sealed class RegistryCandidate
{
    public string Fqn { get; set; } = "";
    /// <summary>Отмечен ли по умолчанию: библиотеки — нет (их в реестр добавляют ради хозяина, а не все подряд).</summary>
    public bool Suggested { get; set; } = true;
    /// <summary>Что проверить руками: адрес найден догадкой, внешняя система создана по имени клиента.</summary>
    public List<string> Notes { get; set; } = [];
    public ElementEntry Entry { get; set; } = new();
}

/// <summary>
/// Реестр «Элементы» против модели последней генерации: какие записи нашлись, какие нет, и какие элементы модели
/// в реестре не описаны («найдено N новых»). Пишется каждой генерацией в &lt;out&gt;/.c4gen/registry-state.json — не в
/// c4gen.json: статус меняется от запуска к запуску, а конфиг — это решения архитектора. Пополнение реестра — только по
/// выбору пользователя (<see cref="Apply"/>), без автозаписи.
/// </summary>
public sealed class RegistryState
{
    public DateTime Time { get; set; }
    public List<RegistryEntryState> Entries { get; set; } = [];
    public List<RegistryCandidate> New { get; set; } = [];

    [JsonIgnore]
    public int MissingCount => Entries.Count(e => e.Status == RegistryEntryState.Missing);

    private static readonly JsonSerializerOptions Json = new(C4GenConfig.JsonOptions)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Состояние записи реестра из редактора: по номеру, если там та же запись (совпало имя в сообщениях), иначе по имени,
    /// если оно единственное. После правок (добавление, удаление, переименование) номера сдвигаются — тогда выручает имя;
    /// новая запись, которой не было в генерации, — null.
    /// </summary>
    public RegistryEntryState? EntryFor(int index, ElementEntry entry)
    {
        var label = entry.Label;
        var at = Entries.FirstOrDefault(e => e.Index == index);
        if (at is not null && string.Equals(at.Label, label, StringComparison.OrdinalIgnoreCase)) return at;
        var same = Entries.Where(e => string.Equals(e.Label, label, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
        return same.Count == 1 ? same[0] : null;
    }

    public static string PathOf(string outDir) => Path.Combine(outDir, ".c4gen", "registry-state.json");

    public static void Save(string outDir, RegistryState state)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(PathOf(outDir))!);
            File.WriteAllText(PathOf(outDir), JsonSerializer.Serialize(state, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // подсказка для Desktop и CLI, генерацию не ломает
        }
    }

    public static RegistryState? Read(string outDir)
    {
        try
        {
            return File.Exists(PathOf(outDir)) ? JsonSerializer.Deserialize<RegistryState>(File.ReadAllText(PathOf(outDir)), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    // ================================================================== расчёт

    /// <summary>Сравнить реестр конфига с моделью генерации.</summary>
    public static RegistryState Compute(EngineResult r)
    {
        var model = r.Model;
        var config = r.Config;
        var state = new RegistryState { Time = DateTime.Now };

        // элементы, которые реестр может описать: контейнеры, библиотеки (общие и внутри сервиса), ресурсы
        var bound = model.AllElements().Where(e => !e.Metadata.ContainsKey("rule") && IsBindable(e)).ToList();
        var keysOf = bound.ToDictionary(e => e.Fqn, e => KeysOf(model, e), StringComparer.Ordinal);

        C4Element? ElementFor(ElementEntry entry)
        {
            var keys = ElementRegistry.KeysOf(entry).Select(Norm).ToList();
            return keys.Count == 0 ? null : bound.FirstOrDefault(e => !model.ResourceIds.ContainsKey(e.Fqn) && keysOf[e.Fqn].Overlaps(keys));
        }

        var resourceFqns = model.ResourceIds.GroupBy(kv => kv.Value, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(kv => kv.Key).Order(StringComparer.Ordinal).First(), StringComparer.OrdinalIgnoreCase);

        var projectPlaces = bound.Where(e => !model.ResourceIds.ContainsKey(e.Fqn))
            .SelectMany(e => keysOf[e.Fqn].Select(key => (Key: key, Element: e)))
            .ToLookup(x => x.Key, x => x.Element, StringComparer.OrdinalIgnoreCase);
        r.Diagnostics.FindReport.Clear();
        // ---- записи реестра: найдена / не найдена / выключена
        var covered = new HashSet<string>(StringComparer.Ordinal);
        var coveredResources = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < config.Elements.Count; i++)
        {
            var entry = config.Elements[i];
            if (entry is null) continue;
            var row = new RegistryEntryState { Index = i, Label = entry.Label, Type = entry.Type };
            if (ElementRegistry.IsResource(entry))
            {
                if (entry.Id is { Length: > 0 } id)
                {
                    coveredResources.Add(id);
                    row.Element = resourceFqns.GetValueOrDefault(id);
                    row.Status = row.Element is not null || model.PerServiceResources.Contains(id) ? RegistryEntryState.Found : RegistryEntryState.Missing;
                }
                else row.Status = RegistryEntryState.Missing;
            }
            else
            {
                var element = ElementFor(entry);
                if (element is not null) covered.Add(element.Fqn);
                row.Element = element?.Fqn;
                row.Status = element is not null ? RegistryEntryState.Found : RegistryEntryState.Missing;
            }
            // выключенный элемент убран со схемы намеренно — не «не найден»
            if (!entry.Enabled) row.Status = RegistryEntryState.Disabled;
            row.Hits = [];
            if (entry.Enabled)
            {
                foreach (var find in entry.Find.Where(f => f is not null && !f.IsEmpty))
                {
                    if (find.By == ResourceFind.Project && !ElementRegistry.IsResource(entry))
                        foreach (var match in projectPlaces[Norm(find.Value)])
                            r.Diagnostics.Match(find, match.Metadata.GetValueOrDefault("path") is { Length: > 0 } path
                                ? path : match.Fqn);
                    var places = r.Diagnostics.FindPlaces.GetValueOrDefault(find);
                    row.Hits.Add(new RegistryFindHit(find.Key, places?.Count ?? 0, places?.FirstOrDefault(), find.Deep));
                    r.Diagnostics.FindReport.Add((row.Label, RegistryRows.ForReport(find), places?.ToArray() ?? Array.Empty<string>()));
                }
            }
            state.Entries.Add(row);
        }

        // ---- новые: элементы модели без записи
        var actors = new HashSet<string>(config.Actors.Where(a => a is not null).Select(a => a.Id), StringComparer.OrdinalIgnoreCase);
        var inferred = r.Diagnostics.InferredMatches.ToList();
        foreach (var e in bound.Where(e => !covered.Contains(e.Fqn) && !model.ResourceIds.ContainsKey(e.Fqn)).OrderBy(e => e.Fqn, StringComparer.Ordinal))
        {
            if (e.Kind == "external_system")
            {
                if (coveredResources.Contains(e.Id)) continue; // уже описана записью с тем же id
                // внешняя система, созданная по имени клиента: запись с именами и адресами, по которым она нашлась
                var candidate = new RegistryCandidate
                {
                    Fqn = e.Fqn,
                    Entry = new ElementEntry { Type = ElementEntry.External, Id = e.Id, Title = e.Title },
                    Notes = ["создана по имени клиента — проверьте название; одинаковые системы склейте в одну запись"],
                };
                foreach (var m in inferred.Where(m => m.Auto && m.Target == e.Fqn).OrderBy(m => m.Client, StringComparer.Ordinal))
                {
                    ResourceFind.AddTo(candidate.Entry.Find, ResourceFind.ForClient(m.Client));
                    if (m.Host is not null) ResourceFind.AddTo(candidate.Entry.Find, ResourceFind.ForAddress(m.Host));
                }
                state.New.Add(candidate);
                continue;
            }

            var library = e.Kind is "library" or "component";
            var entry = new ElementEntry
            {
                Type = library ? ElementEntry.Library : e.Tags.Contains("frontend") ? ElementEntry.Frontend : ElementEntry.Service,
                Id = e.Id,
                Title = e.Title,
                Role = !library && e.Tags.Contains("module") ? "module" : null,
                Find = [new ResourceFind { By = ResourceFind.Project, Value = ProjectKey(model, e) }],
            };
            var notes = new List<string>();
            foreach (var m in inferred.Where(m => !m.Auto && m.Target == e.Fqn).OrderBy(m => m.Client, StringComparer.Ordinal))
                if (ResourceFind.AddTo(entry.Find, ResourceFind.ForAddress(m.Host ?? m.Client)))
                    notes.Add($"адрес «{m.Host ?? m.Client}» найден догадкой из {m.Container} — удалите, если неверно");
            state.New.Add(new RegistryCandidate { Fqn = e.Fqn, Suggested = !library, Entry = entry, Notes = notes });
        }

        // ресурсы каталога, которые дали элемент (или базы сервисам), но не записаны в реестр
        var resourceIds = model.ResourceIds.Values.Concat(model.PerServiceResources)
            .Where(id => !coveredResources.Contains(id) && !actors.Contains(id))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase);
        foreach (var id in resourceIds)
        {
            var fqn = resourceFqns.GetValueOrDefault(id);
            var element = fqn is null ? null : model.AllElements().FirstOrDefault(x => x.Fqn == fqn);
            if (element?.Kind == "actor") continue;
            state.New.Add(new RegistryCandidate
            {
                Fqn = fqn ?? id,
                Entry = new ElementEntry
                {
                    Type = element?.Kind == "external_system" ? ElementEntry.External : ElementEntry.Resource,
                    Id = id,
                    Title = element?.Title ?? ResourceCatalog.Defaults.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.OrdinalIgnoreCase))?.Title,
                },
                Notes = element is null ? new List<string> { "своя база у каждого сервиса (scope perService)" } : new List<string>(),
            });
        }
        return state;
    }

    /// <summary>
    /// Что из модели описывается записью реестра по ключу: контейнер, библиотека, проект внутри сервиса, внешняя система,
    /// созданная по имени клиента. Ресурсы каталога сверяются по id (<see cref="C4Model.ResourceIds"/>).
    /// </summary>
    private static bool IsBindable(C4Element e) =>
        e.Kind is "container" or "library"
        || e.Kind == "component" && e.Metadata.GetValueOrDefault("project") is { Length: > 0 } project && !IsOwnProject(e, project)
        || e.Parent is null && e.Kind == "external_system" && e.Tags.Contains("auto");

    /// <summary>Компонент — собственный проект сервиса (Payments.Api внутри контейнера Payments), а не библиотека: его описывает запись сервиса.</summary>
    private static bool IsOwnProject(C4Element component, string project)
    {
        for (var p = component.Parent; p is not null; p = p.Parent)
            if (string.Equals(p.Metadata.GetValueOrDefault("project"), project, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Ключи элемента для сравнения с ключами записей: id, fqn, проект, путь, папка фронта, ключи другого анализатора.</summary>
    private static HashSet<string> KeysOf(C4Model model, C4Element e)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Norm(e.Id), Norm(e.Fqn) };
        if (e.Metadata.GetValueOrDefault("project") is { Length: > 0 } project) keys.Add(Norm(project));
        if (e.Metadata.GetValueOrDefault("path") is { Length: > 0 } path) keys.Add(Norm(path));
        if (e.Tags.Contains("frontend") && e.Metadata.GetValueOrDefault("folder") is { Length: > 0 } folder) keys.Add(Norm(folder));
        foreach (var key in model.ElementKeys.GetValueOrDefault(e.Fqn) ?? new List<string>()) keys.Add(Norm(key));
        return keys;
    }

    /// <summary>Значение способа «проект» для новой записи: имя проекта, иначе первый ключ другого анализатора, иначе id.</summary>
    private static string ProjectKey(C4Model model, C4Element e) =>
        e.Metadata.GetValueOrDefault("project") is { Length: > 0 } project ? project
        : model.ElementKeys.GetValueOrDefault(e.Fqn)?.FirstOrDefault() ?? e.Id;

    private static string Norm(string value) => value.Replace('\\', '/').TrimEnd('/');

    // ================================================================== пополнение

    /// <summary>
    /// Добавить выбранные записи в реестр конфига. Запись, которая уже есть (тот же ключ проекта или id ресурса), пропускается —
    /// заданное пользователем не меняется. changes — что добавлено.
    /// </summary>
    public static int Apply(C4GenConfig config, IEnumerable<ElementEntry> entries, List<string> changes)
    {
        var added = 0;
        foreach (var entry in entries)
        {
            var exists = ElementRegistry.IsResource(entry)
                ? config.Elements.Any(e => ElementRegistry.IsResource(e) && string.Equals(e.Id, entry.Id, StringComparison.OrdinalIgnoreCase))
                : ElementRegistry.KeysOf(entry).Any(k => ElementRegistry.Find(config.Elements, k) is not null);
            if (exists) continue;
            config.Elements.Add(entry);
            added++;
            var finds = entry.Find.Where(f => f.By != ResourceFind.Project).Select(f => f.Title).ToList();
            changes.Add($"elements[{entry.Label}] ({entry.Type}){(entry.Title is null ? "" : $" «{entry.Title}»")}{(finds.Count > 0 ? ": " + string.Join(", ", finds) : "")}");
        }
        config.Normalize(config.BaseDirectory);
        return added;
    }
}
