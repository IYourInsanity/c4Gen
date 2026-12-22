using System.Collections;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Tools.C4Gen.Config;

/// <summary>
/// Справочники, на которые ссылается c4gen.json (0.7.7): сейчас виды ресурсов; виды связей (0.7.11) добавятся сюда же.
/// Desktop передаёт несохранённый список из «Справочников», CLI — список из файла.
/// </summary>
public sealed record ConfigCatalogs(IReadOnlyList<ResourceKindDef> Kinds)
{
    /// <summary>Справочники, загруженные вместе с конфигом (встроенные + .c4gen/catalogs/resource-kinds.json).</summary>
    public static ConfigCatalogs Of(C4GenConfig config) =>
        new(config.ResourceKinds is { Count: > 0 } kinds ? kinds : global::Tools.C4Gen.Config.ResourceKinds.BuiltIn);
}

/// <summary>
/// Проверка ссылок c4gen.json (0.7.7): куда ведут system, kind, to, owner, нет ли повторов id и пустых обязательных полей.
/// Ошибка — генерация нарисует не то (нет цели, дубль id, нет системы или вида); предупреждение — работает, но хрупко или зря
/// (выключенная цель, имя проекта вместо id, скрытое поле со значением). Ядро знает только реестр и справочники: сервис, который нашёл
/// анализ, но которого нет в «Элементах», для проверки не существует.
/// Конфиг нужно читать с <c>keepEmpty</c>, иначе пустые записи пропадут до проверки. Те же правила — в <c>c4gen check-config</c> и в Desktop.
/// </summary>
public static partial class ConfigLinks
{
    public const string RuleSourceSystem = "source-system";
    public const string RuleElementSystem = "element-system";
    public const string RuleKind = "kind";
    public const string RuleTarget = "target";
    public const string RuleOwner = "owner";
    public const string RuleDuplicate = "duplicate-id";
    public const string RuleEmpty = "empty";
    public const string RuleDisabled = "disabled-target";
    public const string RuleProjectKey = "project-key";
    public const string RuleHidden = "hidden-field";
    public const string RuleLibraryCalls = "library-calls";
    public const string RuleDuplicateLink = "duplicate-link";

    /// <summary>Все места со ссылками: сначала ошибки, затем предупреждения; внутри уровня — в порядке файла.</summary>
    public static IReadOnlyList<ConfigProblem> Check(C4GenConfig config, ConfigCatalogs? catalogs = null)
    {
        catalogs ??= ConfigCatalogs.Of(config);
        var problems = new List<ConfigProblem>();
        var systems = (config.Systems ?? []).Where(s => s is not null && !string.IsNullOrWhiteSpace(s.Id)).Select(s => s.Id.Trim()).ToList();
        var systemSet = new HashSet<string>(systems, StringComparer.OrdinalIgnoreCase);
        var kinds = catalogs.Kinds.Select(k => k.Id).Where(id => !string.IsNullOrWhiteSpace(id)).ToList();
        var kindSet = new HashSet<string>(kinds, StringComparer.OrdinalIgnoreCase);
        var elements = config.Elements ?? [];
        var targets = new Targets(elements);

        // источники
        for (var i = 0; i < (config.Sources?.Count ?? 0); i++)
        {
            var system = config.Sources![i].System?.Trim();
            if (!string.IsNullOrEmpty(system) && !systemSet.Contains(system))
                problems.Add(MissingSystem($"$.sources[{i}].system", system, systems, RuleSourceSystem));
        }

        // системы
        CheckIds(problems, "systems", (config.Systems ?? []).Select(s => s?.Id), "системы", required: true);

        // реестр
        CheckIds(problems, "elements", elements.Select(e => e.Id), "записи", required: false);
        for (var i = 0; i < elements.Count; i++)
        {
            var e = elements[i];
            var at = $"$.elements[{i}]";

            var system = e.System?.Trim();
            if (!string.IsNullOrEmpty(system) && !systemSet.Contains(system))
                problems.Add(MissingSystem($"{at}.system", system, systems, RuleElementSystem));

            if (!string.IsNullOrWhiteSpace(e.Kind) && Applies(nameof(ElementEntry.Kind), e) && !kindSet.Contains(e.Kind.Trim()))
            {
                var similar = SimilarIds(e.Kind.Trim(), kinds);
                problems.Add(new ConfigProblem($"{at}.kind", $"вида «{e.Kind.Trim()}» нет в справочнике видов ресурсов.",
                    similar.Count > 0 ? $"Возможно, {string.Join(", ", similar)}. Или добавьте вид в «Справочниках»." : "Добавьте вид в «Справочниках» или выберите из списка.")
                { Group = "вид", Rule = RuleKind, Similar = similar });
            }

            for (var j = 0; j < e.Find.Count; j++)
            {
                var find = e.Find[j];
                if (find.By is ResourceFind.Project or ResourceFind.Package or ResourceFind.Code && string.IsNullOrWhiteSpace(find.Value))
                    problems.Add(Empty($"{at}.find[{j}].value", $"у способа «{find.By}» нужно значение: {Hint(find.By)}"));
            }

            if (Applies(nameof(ElementEntry.Owner), e) && !string.IsNullOrWhiteSpace(e.Owner))
                CheckOwner(problems, targets, $"{at}.owner", e.Owner.Trim());

            if (Applies(nameof(ElementEntry.Calls), e))
            {
                // одна цель — одна связь: вторая строка с той же целью — ошибка, чтобы подпись не зависела от порядка строк.
                // Цель сравнивается по записи реестра (id главнее ключа проекта: «acme_portal» и «acme-portal» — одна запись),
                // неизвестная — по тексту ссылки (о ней скажет CheckLink).
                var firstByEntry = new Dictionary<ElementEntry, int>(ReferenceEqualityComparer.Instance);
                var firstByText = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (var j = 0; j < e.Calls.Count; j++)
                {
                    var to = e.Calls[j].To?.Trim() ?? "";
                    if (to.Length > 0)
                    {
                        var entry = targets.Resolve(to).Entry;
                        int was;
                        var seen = entry is not null ? firstByEntry.TryGetValue(entry, out was) : firstByText.TryGetValue(to, out was);
                        if (seen)
                        {
                            var same = string.Equals(e.Calls[was].To?.Trim(), to, StringComparison.OrdinalIgnoreCase) ? "" : $" («{e.Calls[was].To?.Trim()}» — та же запись)";
                            problems.Add(new ConfigProblem($"{at}.calls[{j}].to", $"связь с «{to}» уже задана в calls[{was}]{same}.",
                                $"Оставьте одну строку: подпись — в calls[{was}].")
                            { Group = "повтор связи", Rule = RuleDuplicateLink });
                            continue;
                        }
                        if (entry is not null) firstByEntry[entry] = j;
                        else firstByText[to] = j;
                    }
                    CheckLink(problems, targets, $"{at}.calls[{j}].to", e.Calls[j].To);
                }
            }

            CheckHidden(problems, e, at);
        }

        // акторы
        var actors = config.Actors ?? [];
        CheckIds(problems, "actors", actors.Select(a => a?.Id), "актора", required: true);
        for (var i = 0; i < actors.Count; i++)
            for (var j = 0; j < actors[i].Uses.Count; j++)
                CheckLink(problems, targets, $"$.actors[{i}].uses[{j}].to", actors[i].Uses[j].To);

        return problems.OrderBy(p => p.Level).ToList();
    }

    // ------------------------------------------------------------------ правила

    private static ConfigProblem MissingSystem(string path, string system, IReadOnlyList<string> systems, string rule)
    {
        var similar = SimilarIds(system, systems);
        return new ConfigProblem(path, $"система «{system}» не описана в «Системах».",
            similar.Count > 0 ? $"Возможно, {string.Join(", ", similar)}. Или создайте систему." : "Создайте систему или поправьте id.")
        { Group = "система", Rule = rule, Similar = similar };
    }

    private static ConfigProblem Empty(string path, string hint) =>
        new(path, "обязательное поле пустое.", hint) { Group = "пусто", Rule = RuleEmpty };

    private static string Hint(string by) => by switch
    {
        ResourceFind.Project => "имя проекта, папка фронта, единица анализатора, id или fqn.",
        ResourceFind.Package => "NuGet или npm: Npgsql, npm:ioredis.",
        _ => "фрагмент кода: UseNpgsql(, IScoringClient.",
    };

    /// <summary>Повторы id и пустой id (где он обязателен). Повтором считается второй и следующие.</summary>
    private static void CheckIds(List<ConfigProblem> problems, string section, IEnumerable<string?> ids, string what, bool required)
    {
        var first = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        foreach (var raw in ids)
        {
            var id = raw?.Trim();
            var path = $"$.{section}[{index}].id";
            if (string.IsNullOrEmpty(id))
            {
                if (required) problems.Add(Empty(path, "id — латиница, цифры, «_» и «-»."));
            }
            else if (first.TryGetValue(id, out var was))
            {
                problems.Add(new ConfigProblem(path, $"id «{id}» повторяется: он уже у {what} {was + 1}.", "id должен быть уникальным в своём разделе.")
                { Group = "повтор id", Rule = RuleDuplicate });
            }
            else first[id] = index;
            index++;
        }
    }

    private static void CheckLink(List<ConfigProblem> problems, Targets targets, string path, string? to)
    {
        var key = to?.Trim() ?? "";
        if (key.Length == 0)
        {
            problems.Add(Empty(path, "id записи реестра (или имя проекта)."));
            return;
        }
        var found = targets.Resolve(key);
        if (found.Entry is null)
        {
            var similar = SimilarIds(key, targets.Names());
            problems.Add(new ConfigProblem(path, $"«{key}» — нет в реестре.",
                similar.Count > 0 ? $"Похожие: {string.Join(", ", similar)}. Или создайте запись {key}." : $"Создайте запись {key} или поправьте ссылку.")
            { Group = "ссылка", Rule = RuleTarget, Similar = similar });
            return;
        }
        Soft(problems, path, key, found);
    }

    private static void CheckOwner(List<ConfigProblem> problems, Targets targets, string path, string owner)
    {
        var found = targets.Resolve(owner);
        if (found.Entry is null)
        {
            var similar = SimilarIds(owner, targets.Names(service: true));
            problems.Add(new ConfigProblem(path, $"хозяина «{owner}» нет в реестре.",
                similar.Count > 0 ? $"Похожие: {string.Join(", ", similar)}. Или создайте запись сервиса {owner}." : $"Хозяин — сервис из реестра: создайте запись {owner} или поправьте ссылку.")
            { Group = "хозяин", Rule = RuleOwner, Similar = similar });
            return;
        }
        if (!IsService(found.Entry))
        {
            problems.Add(new ConfigProblem(path, $"хозяин «{owner}» — не сервис, а запись типа {found.Entry.Type ?? "resource"}.", "Хозяин библиотеки — запись типа service.")
            { Group = "хозяин", Rule = RuleOwner, Similar = targets.Names(service: true).Take(3).ToList() });
            return;
        }
        Soft(problems, path, owner, found);
    }

    /// <summary>Предупреждения у найденной цели: выключена; ссылка по имени проекта, когда у записи есть id.</summary>
    private static void Soft(List<ConfigProblem> problems, string path, string key, (ElementEntry? Entry, bool ByKey) found)
    {
        var entry = found.Entry!;
        if (found.ByKey && entry.Id is { Length: > 0 } id)
            problems.Add(new ConfigProblem(path, $"«{key}» — имя проекта; ссылка держится, пока проект не переименуют.", $"Заменить на {id}.")
            { Level = ConfigLevel.Warning, Group = "имя проекта", Rule = RuleProjectKey, Similar = [id] });
        if (!entry.Enabled)
            problems.Add(new ConfigProblem(path, $"запись «{entry.Label}» выключена (enabled: false).", "Связи с ней на схеме не будет. Включите запись или уберите ссылку.")
            { Level = ConfigLevel.Warning, Group = "выключена", Rule = RuleDisabled });
    }

    /// <summary>Скрытое поле: значение у поля, которое карточка не показывает у этого типа (поле не своего типа).</summary>
    private static void CheckHidden(List<ConfigProblem> problems, ElementEntry e, string at)
    {
        foreach (var property in HiddenFields(e))
        {
            var name = JsonNamingPolicy.CamelCase.ConvertName(property.Name);
            if (property.Name == nameof(ElementEntry.Calls) && string.Equals(e.Type, ElementEntry.Library, StringComparison.OrdinalIgnoreCase))
            {
                // у библиотеки связи строит анализ: ручные связи не проводятся, поэтому это ошибка, а не забытое значение
                problems.Add(new ConfigProblem($"{at}.{name}", "у библиотеки связи строит анализ: calls не используется.",
                    "Уберите calls или задайте связи у сервиса-хозяина.")
                { Group = "связи библиотеки", Rule = RuleLibraryCalls });
                continue;
            }
            problems.Add(new ConfigProblem($"{at}.{name}", $"поле {name} у типа {e.Type} не используется, но в файле есть значение.", "Очистите поле.")
            { Level = ConfigLevel.Warning, Group = "скрытое поле", Rule = RuleHidden });
        }
    }

    /// <summary>
    /// Поля записи, которых карточка у её типа не показывает (поле не своего типа), но значение в файле есть: так остаётся после
    /// смены типа (0.7.16). У записи без типа (или с неизвестным) поля скрытыми не бывают.
    /// </summary>
    public static IReadOnlyList<PropertyInfo> HiddenFields(ElementEntry e)
    {
        if (e.Type is null || !ElementEntry.Types.Contains(e.Type, StringComparer.OrdinalIgnoreCase)) return [];
        return typeof(ElementEntry).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.GetCustomAttribute<ForTypesAttribute>() is not null && !ForTypesAttribute.Applies(p, e.Type))
            .Where(p => HasValue(p.GetValue(e)))
            .ToList();
    }

    /// <summary>Очистить поле записи: строка — в null, список — пустой.</summary>
    public static void Clear(ElementEntry e, PropertyInfo property)
    {
        if (property.GetValue(e) is IList list) list.Clear();
        else if (property.PropertyType == typeof(string) && property.CanWrite) property.SetValue(e, null);
    }

    private static bool HasValue(object? value) => value switch
    {
        null => false,
        string s => !string.IsNullOrWhiteSpace(s),
        ICollection c => c.Count > 0,
        _ => false,
    };

    private static bool Applies(string property, ElementEntry e) =>
        ForTypesAttribute.Applies(typeof(ElementEntry).GetProperty(property)!, e.Type);

    private static bool IsService(ElementEntry e) =>
        string.Equals(e.Type, ElementEntry.Service, StringComparison.OrdinalIgnoreCase)
        || e.Type is null && !ElementRegistry.IsResource(e);

    // ------------------------------------------------------------------ цели ссылок

    /// <summary>Что видно по ссылке: записи реестра по id и по ключам проекта (id главнее).</summary>
    private sealed class Targets
    {
        private readonly List<ElementEntry> entries;
        private readonly Dictionary<string, ElementEntry> byId = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, ElementEntry> byKey = new(StringComparer.OrdinalIgnoreCase);

        public Targets(IEnumerable<ElementEntry> elements)
        {
            entries = elements.ToList();
            foreach (var e in entries)
            {
                if (e.Id is { Length: > 0 } id) byId.TryAdd(id, e);
                foreach (var key in e.ProjectKeys) byKey.TryAdd(key, e);
            }
        }

        public (ElementEntry? Entry, bool ByKey) Resolve(string to) =>
            byId.TryGetValue(to, out var byIdEntry) ? (byIdEntry, false)
            : byKey.TryGetValue(to, out var byKeyEntry) ? (byKeyEntry, true)
            : (null, false);

        /// <summary>Имена для «похожих»: id записи, а у записи без id — её ключи проекта.</summary>
        public IReadOnlyList<string> Names(bool service = false) => entries
            .Where(e => !service || IsService(e))
            .SelectMany(e => e.Id is { Length: > 0 } id ? new[] { id } : e.ProjectKeys.ToArray())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>До трёх похожих id по расстоянию правки (регистр не важен), ближайшие первыми; само значение не предлагается.</summary>
    public static IReadOnlyList<string> SimilarIds(string value, IEnumerable<string> candidates)
    {
        var lower = value.ToLowerInvariant();
        var limit = Math.Max(2, value.Length / 3);
        return candidates
            .Where(c => !string.Equals(c, value, StringComparison.OrdinalIgnoreCase))
            .Select(c => (Id: c, Distance: ConfigFormat.Distance(lower, c.ToLowerInvariant())))
            .Where(x => x.Distance <= limit)
            .OrderBy(x => x.Distance).ThenBy(x => x.Id, StringComparer.Ordinal)
            .Select(x => x.Id)
            .Take(3)
            .ToList();
    }

    // ------------------------------------------------------------------ вывод

    public static int Errors(IEnumerable<ConfigProblem> problems) => problems.Count(p => p.Level == ConfigLevel.Error);

    public static int Warnings(IEnumerable<ConfigProblem> problems) => problems.Count(p => p.Level == ConfigLevel.Warning);

    /// <summary>«2 ошибки, 1 предупреждение»; пусто — «ссылки в порядке».</summary>
    public static string Summary(IReadOnlyList<ConfigProblem> problems)
    {
        if (problems.Count == 0) return "ссылки в порядке";
        var parts = new List<string>();
        if (Errors(problems) is > 0 and var errors) parts.Add($"{errors} {Plural(errors, "ошибка", "ошибки", "ошибок")}");
        if (Warnings(problems) is > 0 and var warnings) parts.Add($"{warnings} {Plural(warnings, "предупреждение", "предупреждения", "предупреждений")}");
        return string.Join(", ", parts);
    }

    private static string Plural(int n, string one, string few, string many) => (n % 100 is >= 11 and <= 14 ? 5 : n % 10) switch
    {
        1 => one,
        2 or 3 or 4 => few,
        _ => many,
    };

    /// <summary>Строки файла (с 1) у мест: по пути, а если такого поля в файле нет — по ближайшему родителю.</summary>
    public static IReadOnlyList<ConfigProblem> WithLines(IReadOnlyList<ConfigProblem> problems, string json)
    {
        if (problems.Count == 0 || string.IsNullOrWhiteSpace(json)) return problems;
        var spans = JsonSpans.Index(Encoding.UTF8.GetBytes(json));
        return problems.Select(p => p with { Line = LineOf(spans, p.Path) ?? p.Line }).ToList();
    }

    private static int? LineOf(Dictionary<string, JsonSpan> spans, string path)
    {
        while (path.Length > 1)
        {
            if (spans.TryGetValue(path, out var span)) return span.Line;
            var cut = path.LastIndexOfAny(['.', '[']);
            if (cut <= 0) return null;
            path = path[..cut];
        }
        return null;
    }

    /// <summary>
    /// Весь вывод <c>c4gen check-config</c>: сначала формат, затем отдельным списком ссылки (0.7.7). Пока файл не в формате, он не
    /// загружается и ссылки не проверяются — об этом строка в конце.
    /// </summary>
    public static ConfigReport Report(string file, string json, string baseDirectory)
    {
        var format = ConfigFormat.Check(json, baseDirectory);
        var text = new StringBuilder(format.ToText(file));
        if (!format.Ok)
        {
            text.AppendLine();
            text.AppendLine("Ссылки не проверены: сначала приведите файл к формату c4gen.");
            return new ConfigReport(text.ToString(), false, 0, 0);
        }
        var config = C4GenConfig.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json, baseDirectory, keepEmpty: true);
        var problems = WithLines(Check(config), json);
        text.AppendLine();
        text.Append(ToText(file, problems));
        return new ConfigReport(text.ToString(), true, Errors(problems), Warnings(problems));
    }

    /// <summary>Вывод c4gen check-config после проверки формата: каждое место — что не так, подсказка, похожие.</summary>
    public static string ToText(string file, IReadOnlyList<ConfigProblem> problems)
    {
        var sb = new StringBuilder();
        if (problems.Count == 0)
        {
            sb.AppendLine($"{file}: ссылки в порядке.");
            return sb.ToString();
        }
        sb.AppendLine($"{file}: ссылки — {Summary(problems)}.");
        foreach (var p in problems)
        {
            sb.AppendLine();
            sb.AppendLine($"  {p.Place}");
            sb.AppendLine($"    {(p.Level == ConfigLevel.Error ? "ошибка" : "предупреждение")}: {p.Message}");
            if (p.Hint is not null) sb.AppendLine($"    {p.Hint}");
        }
        return sb.ToString();
    }
}

/// <summary>Итог <see cref="ConfigLinks.Report"/>: текст для консоли и что в нём: формат в порядке, сколько ошибок и предупреждений ссылок.</summary>
public sealed record ConfigReport(string Text, bool FormatOk, int Errors, int Warnings)
{
    /// <summary>Код выхода 1: не в формате или есть ошибки ссылок (одни предупреждения — не сбой).</summary>
    public bool Failed => !FormatOk || Errors > 0;
}
