using System.ComponentModel;
using System.Reflection;
using System.Text.Json.Serialization;

namespace Tools.C4Gen.Config;

/// <summary>
/// Запись реестра «Элементы»: сервис, фронт, библиотека, ресурс или внешняя система. Значения записи главнее найденного
/// анализом, пустые поля берутся из анализа. Запись привязывается к найденному элементу способом поиска «проект»
/// (имя проекта, папка фронта, единица анализатора, id или fqn), а без него — по id.
/// </summary>
public sealed class ElementEntry
{
    public const string Service = "service";
    public const string Frontend = "frontend";
    public const string Library = "library";
    public const string Resource = "resource";
    public const string External = "external";

    public static readonly IReadOnlyList<string> Types = [Service, Frontend, Library, Resource, External];

    [Description("Тип: service (сервис), frontend (фронт), library (библиотека), resource (база, кэш, брокер…), external (внешняя система). " +
                 "Пусто — из анализа.")]
    public string? Type { get; set; }

    [Description("Идентификатор на схеме (закреплён: переименование проекта его не меняет). У сервиса пусто — из анализа.")]
    public string? Id { get; set; }

    [Description("Выключенный элемент не попадает на схему вместе со связями: сервис — как исключённый проект, ресурс — узнаётся, но убирается.")]
    public bool Enabled { get; set; } = true;

    [Description("Заголовок. Пусто — из анализа.")]
    public string? Title { get; set; }

    [Description("Описание. Пусто — из анализа.")]
    public string? Description { get; set; }

    [ForTypes(Resource, External)]
    [Description("Ресурс и внешняя система: вид из справочника «Виды ресурсов» (database, cache, queue, search, storage, identity, external или свой).")]
    public string? Kind { get; set; }

    [ForTypes(Service)]
    [Description("Сервис: module — сервис без своего хоста (проект-библиотека рисуется контейнером); gateway — шлюз.")]
    public string? Role { get; set; }

    [Description("Система (id из «Систем»). Пусто — система источника.")]
    public string? System { get; set; }

    [ForTypes(Library)]
    [Description("Библиотека: сервис-хозяин (id или имя проекта). Только ему приписываются события, HTTP и DbContext библиотеки. " +
                 "Пусто — по имени и папке.")]
    public string? Owner { get; set; }

    [ForTypes(Resource, External)]
    [Description("Ресурс: internal — внутри границы системы; external — за границей (приглушённо, видно на уровне 1).")]
    public string? Boundary { get; set; }

    [ForTypes(Resource)]
    [Description("Ресурс: shared — один элемент; perService — своя копия у каждого сервиса (по умолчанию у database).")]
    public string? Scope { get; set; }

    [Description("Технология (подпись на схеме). Пусто — из анализа.")]
    public string? Technology { get; set; }

    [Description("Как найти: проект (имя проекта, папка фронта, единица анализатора, id или fqn); пакет; фрагмент кода; " +
                 "секция конфига — путь и маска значения (у сервиса — адреса, под которыми его вызывают: кластер шлюза, URL в чужом конфиге).")]
    public List<ResourceFind> Find { get; set; } = [];

    [ForTypes(Service, Frontend, Resource, External)]
    [Description("Связи: к кому элемент обращается сам — id элемента с подписью связи. Связь, уже найденная анализом, не дублируется: " +
                 "из записи берётся подпись. У библиотеки нет: её связи строит анализ.")]
    public List<ElementLink> Calls { get; set; } = [];

    [Description("Теги (добавляются к найденным).")]
    public List<string> Tags { get; set; } = [];

    /// <summary>Колонка таблицы Desktop «Вид / роль»: вид ресурса или роль сервиса.</summary>
    [JsonIgnore]
    public string? KindOrRole => Kind ?? Role;

    /// <summary>Значения способа «проект» — ключи привязки к найденному элементу.</summary>
    [JsonIgnore]
    public IEnumerable<string> ProjectKeys => Find.Where(f => f.By == ResourceFind.Project).Select(f => f.Value).Where(v => v.Length > 0);

    /// <summary>Как запись называется в сообщениях: id, иначе первый ключ проекта, иначе заголовок.</summary>
    [JsonIgnore]
    public string Label => Id is { Length: > 0 } id ? id : ProjectKeys.FirstOrDefault() ?? Title ?? "(без id)";

    internal void Normalize(bool keepEmpty = false)
    {
        Type = string.IsNullOrWhiteSpace(Type) ? null : Type.Trim().ToLowerInvariant();
        Id = string.IsNullOrWhiteSpace(Id) ? null : Id.Trim();
        Role = string.IsNullOrWhiteSpace(Role) ? null : Role.Trim().ToLowerInvariant();
        Find ??= [];
        Find.RemoveAll(f => f is null || !keepEmpty && f.IsEmpty);
        foreach (var f in Find) f.Normalize();
        Calls ??= [];
        Calls.RemoveAll(c => c is null || !keepEmpty && string.IsNullOrWhiteSpace(c.To));
        Tags ??= [];
    }
}

/// <summary>Связь записи с элементом реестра: куда (id или ключ элемента) и подпись.</summary>
public sealed class ElementLink
{
    [Description("Элемент: id из реестра (или имя проекта, папка фронта).")]
    public string To { get; set; } = "";

    [Description("Подпись связи. Пусто — «работает через» у актора, «вызывает» у записи реестра.")]
    public string? Title { get; set; }

    /// <summary>Ячейка таблицы Desktop: «portal — работает через».</summary>
    public override string ToString() => string.IsNullOrWhiteSpace(Title) ? To : $"{To} — {Title}";
}

/// <summary>
/// Поле записи имеет смысл только для этих типов (service, frontend, library, resource, external): карточка Desktop
/// показывает поля своего типа. Без атрибута — поле общее; запись без типа показывает все поля.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ForTypesAttribute(params string[] types) : Attribute
{
    public IReadOnlyList<string> Types { get; } = types;

    /// <summary>Показывать ли поле записи с этим типом. Тип пустой или неизвестный — показывать всё.</summary>
    public static bool Applies(PropertyInfo property, string? type)
    {
        var only = property.GetCustomAttribute<ForTypesAttribute>();
        if (only is null || string.IsNullOrWhiteSpace(type)) return true;
        var t = type.Trim();
        if (!ElementEntry.Types.Contains(t, StringComparer.OrdinalIgnoreCase)) return true;
        return only.Types.Contains(t, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>Актор: кто работает с системой и с какими элементами реестра.</summary>
public sealed class ActorConfig
{
    [Description("Идентификатор.")]
    public string Id { get; set; } = "";

    [Description("Заголовок.")]
    public string? Title { get; set; }

    [Description("Описание.")]
    public string? Description { get; set; }

    [Description("С какими элементами работает: id из реестра (или имя проекта, папка фронта) и подпись связи.")]
    public List<ElementLink> Uses { get; set; } = [];

    [Description("Теги.")]
    public List<string> Tags { get; set; } = [];

    internal void Normalize(bool keepEmpty = false)
    {
        Id = (Id ?? "").Trim();
        Uses ??= [];
        Uses.RemoveAll(u => u is null || !keepEmpty && string.IsNullOrWhiteSpace(u.To));
        Tags ??= [];
    }
}

/// <summary>
/// Реестр элементов → представления для движка: ресурсы каталога (<see cref="ResourceConfig"/>) и поправки найденных
/// элементов (<see cref="ElementConfig"/>).
/// </summary>
public static class ElementRegistry
{
    private static readonly Lazy<HashSet<string>> BuiltInIds =
        new(() => ResourceCatalog.Defaults.Select(d => d.Id).ToHashSet(StringComparer.OrdinalIgnoreCase));

    /// <summary>Запись описывает ресурс каталога: тип resource/external; без типа — есть вид или это id встроенного ресурса.</summary>
    public static bool IsResource(ElementEntry e) =>
        e.Type is ElementEntry.Resource or ElementEntry.External
        || e.Type is null && (!string.IsNullOrWhiteSpace(e.Kind)
                              || e.Id is { Length: > 0 } id && !e.ProjectKeys.Any() && BuiltInIds.Value.Contains(id));

    /// <summary>Ресурс каталога из записи (тип resource/external).</summary>
    public static ResourceConfig ToResource(ElementEntry e)
    {
        var resource = new ResourceConfig
        {
            Id = e.Id ?? "",
            Enabled = e.Enabled,
            Kind = e.Kind ?? (e.Type == ElementEntry.External ? "external" : null),
            Owner = e.Boundary,
            Scope = e.Scope,
            Title = e.Title,
            Description = e.Description,
            Technology = e.Technology,
            Find = e.Find.Where(f => f.By != ResourceFind.Project).ToList(),
            Uses = e.Calls.Select(c => c.To).ToList(),
            Tags = e.Tags.ToList(),
        };
        foreach (var call in e.Calls.Where(c => !string.IsNullOrWhiteSpace(c.Title))) resource.UseTitles[call.To] = call.Title!;
        resource.Normalize();
        return resource;
    }

    /// <summary>Актор как ресурс каталога вида actor: так он рисуется и связывается, как раньше.</summary>
    public static ResourceConfig ToResource(ActorConfig a)
    {
        var resource = new ResourceConfig
        {
            Id = a.Id,
            Kind = "actor",
            Title = a.Title,
            Description = a.Description,
            Uses = a.Uses.Select(u => u.To).ToList(),
            Tags = a.Tags.ToList(),
        };
        foreach (var use in a.Uses.Where(u => !string.IsNullOrWhiteSpace(u.Title))) resource.UseTitles[use.To] = use.Title!;
        resource.Normalize();
        return resource;
    }

    /// <summary>Поправка найденного элемента из записи (сервис, фронт, библиотека; ключи — способы «проект», иначе id).</summary>
    public static ElementConfig ToOverride(ElementEntry e) => new()
    {
        Key = e.Label,
        Id = e.Id,
        Title = e.Title,
        Description = e.Description,
        Technology = e.Technology,
        Hints = e.Find.Where(f => f.By == ResourceFind.Section).ToList(),
        Kind = !e.Enabled ? "ignore" : e.Role,
        System = e.System,
        Owner = e.Owner,
        Tags = e.Tags.ToList(),
        Type = e.Type,
        Calls = e.Type == ElementEntry.Library ? [] : e.Calls.Where(c => !string.IsNullOrWhiteSpace(c.To)).ToList(),
    };

    /// <summary>Ключи привязки записи к найденному элементу.</summary>
    public static IReadOnlyList<string> KeysOf(ElementEntry e)
    {
        var keys = e.ProjectKeys.ToList();
        if (keys.Count == 0 && e.Id is { Length: > 0 } id) keys.Add(id);
        return keys;
    }

    /// <summary>Запись реестра, привязанная к ключу (проект, папка фронта, id) — для действий «исправить в конфиге».</summary>
    public static ElementEntry? Find(IEnumerable<ElementEntry> elements, string key) =>
        elements.FirstOrDefault(e => !IsResource(e) && KeysOf(e).Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase)))
        ?? elements.FirstOrDefault(e => string.Equals(e.Id, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Найти запись по ключу или добавить новую (тип и способ «проект» по ключу).</summary>
    public static ElementEntry FindOrAdd(List<ElementEntry> elements, string key, string? type = null)
    {
        var entry = Find(elements, key);
        if (entry is not null)
        {
            entry.Type ??= type;
            return entry;
        }
        entry = new ElementEntry { Type = type, Find = [new ResourceFind { By = ResourceFind.Project, Value = key }] };
        elements.Add(entry);
        return entry;
    }

    /// <summary>Ресурс по id (resource/external) — найти или добавить.</summary>
    public static ElementEntry FindOrAddResource(List<ElementEntry> elements, string id, string type, string? title)
    {
        var entry = elements.FirstOrDefault(e => IsResource(e) && string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        if (entry is not null) return entry;
        entry = new ElementEntry { Type = type, Id = id, Title = title };
        elements.Add(entry);
        return entry;
    }
}
