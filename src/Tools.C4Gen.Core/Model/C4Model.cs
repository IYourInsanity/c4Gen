using Tools.C4Gen.Util;

namespace Tools.C4Gen.Model;

public sealed class C4Element
{
    private readonly HashSet<string> childIds = new(StringComparer.Ordinal);

    internal C4Element(string id, string kind, string title, C4Element? parent)
    {
        Id = id;
        Kind = kind;
        Title = title;
        Parent = parent;
        Fqn = parent is null ? id : $"{parent.Fqn}.{id}";
    }

    public string? DiagramKind { get; internal set; }
    public string Id { get; }
    public string Fqn { get; }
    public string Kind { get; }
    public string Title { get; set; }
    public C4Element? Parent { get; }
    public string? Technology { get; set; }
    public string? Description { get; set; }
    public SortedSet<string> Tags { get; } = new(StringComparer.Ordinal);
    public SortedDictionary<string, string> Metadata { get; } = new(StringComparer.Ordinal);
    public List<C4Element> Children { get; } = [];

    /// <summary>Солюшен, в папку которого пишется элемент. У вложенных берётся от родителя.</summary>
    public string? Solution { get; set; }
    public string? OwningSolution => Solution ?? Parent?.OwningSolution;

    /// <summary>Все солюшены, в которые входит проект элемента (определён элемент — в OwningSolution, но виден во вью каждого).</summary>
    public SortedSet<string> AllSolutions { get; } = new(StringComparer.OrdinalIgnoreCase);

    public bool InSolution(string solution) =>
        string.Equals(OwningSolution, solution, StringComparison.OrdinalIgnoreCase) || AllSolutions.Contains(solution);

    public C4Element AddChild(string desiredId, string kind, string title)
    {
        var child = new C4Element(Ids.Unique(desiredId, childIds), kind, title, this);
        Children.Add(child);
        return child;
    }

    public IEnumerable<C4Element> DescendantsAndSelf()
    {
        yield return this;
        foreach (var child in Children)
        foreach (var d in child.DescendantsAndSelf())
            yield return d;
    }

    public override string ToString() => Fqn;
}

/// <param name="Kind">Вид связи LikeC4: proxy | http | grpc | async | uses | hosts; null — обычная (зависимость проектов).</param>
/// <param name="Evidence">Откуда связь взялась: «файл:строка — что найдено».</param>
/// <param name="Inferred">Догадка (по похожему имени/хосту), а не подтверждённый признак.</param>
public sealed record C4Relation(
    string Source,
    string Target,
    string? Title,
    string? Technology = null,
    string? Kind = null,
    string? Description = null,
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? Evidence = null,
    bool Inferred = false);

/// <summary>
/// Признаки ресурсов одного контейнера (что найдено в коде и конфиге) — вход ResourceLinker.
/// </summary>
public sealed class ContainerResourceInput
{
    public const string Package = "package";
    public const string Type = "type";
    public const string Section = "section";
    public const string Url = "url";

    /// <summary>fqn контейнера.</summary>
    public string Element { get; set; } = "";
    public bool IsFrontend { get; set; }
    /// <summary>Признаки в порядке нахождения: пакеты проекта, затем типы/секции/адреса из кода и конфигов.</summary>
    public List<SignalFact> Signals { get; set; } = [];
    public List<ValueFact> DbContexts { get; set; } = [];
    public List<ValueFact> TokenClients { get; set; } = [];
    /// <summary>Совпавшие способы поиска записей реестра (пакет, код, секция) — сопоставлены движком, каталогу не нужны.</summary>
    public List<RegistryHit> RegistryHits { get; set; } = [];
}

/// <summary>Запись реестра найдена у контейнера: какой ресурс, где и чем (для доказательства связи).</summary>
public sealed record RegistryHit(string ResourceId, string File, int Line, string How);

/// <summary>Точки публикации и обработки сообщений (что анализатор нашёл), сопоставляет их MessagingLinker.</summary>
public sealed class MessagingInput
{
    /// <summary>Сервисы в порядке обработки: контейнер, проект, фреймворк сообщений по пакетам.</summary>
    public List<MessagingContainer> Containers { get; set; } = [];
    /// <summary>Точки в порядке нахождения (сервис → проект → факт → элемент-источник).</summary>
    public List<MessagingEndpoint> Endpoints { get; set; } = [];
    /// <summary>Сообщение → топики (Kafka/RabbitMQ), если известны.</summary>
    public Dictionary<string, List<string>> Topics { get; set; } = new(StringComparer.Ordinal);
}

public sealed record MessagingContainer(string Element, string Project, string ProjectPath, string? Framework);

/// <param name="Container">Контейнер-сервис (fqn; во фрагменте — id).</param>
/// <param name="Element">Откуда рисовать связь: контейнер или компонент (crossServiceDetail).</param>
/// <param name="Kind">publish | request | consume.</param>
/// <param name="Extra">weak — «создал экземпляр», не явная публикация.</param>
public sealed record MessagingEndpoint(string Container, string Element, string Message, string Kind, string File, int Line, string? Extra)
{
    public const string Publish = "publish";
    public const string Request = "request";
    public const string Consume = "consume";
}

public sealed record SignalFact(string Kind, string Value, string File, int Line);

/// <param name="Gateway">fqn шлюза.</param>
/// <param name="Prefix">Префикс пути маршрута без параметров и хвоста: /api/payments.</param>
/// <param name="Target">fqn сервиса (или ресурса) за шлюзом.</param>
/// <param name="File">Конфиг или код, где объявлен маршрут.</param>
/// <param name="Inferred">Сервис найден догадкой (по имени, сегменту пути).</param>
public sealed record GatewayRouteTarget(string Gateway, string Prefix, string Target, string File, bool Inferred);

public sealed record ValueFact(string Value, string? Detail, string File, int Line);

public sealed class C4Model
{
    private readonly HashSet<string> rootIds = new(StringComparer.Ordinal);

    public string Title { get; set; } = "";
    public List<C4Element> Roots { get; } = [];
    public List<C4Relation> Relations { get; } = [];
    /// <summary>Солюшен → fqn систем, в которые попали его контейнеры (порядок как во входных данных).</summary>
    public List<(string Solution, List<string> Systems)> Solutions { get; } = [];
    /// <summary>Полный путь проекта → контейнер, в который он входит (для общих библиотек — первый владелец).</summary>
    public Dictionary<string, C4Element> ContainerOfProject { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// fqn контейнера → проекты, чьи факты принадлежат ему (сам + библиотеки, где он хозяин).
    /// Нужен анализу качества: DbContext, публикации событий, Outbox — по тем же правилам «дома», что и связи.
    /// </summary>
    public Dictionary<string, List<string>> FactProjectsOf { get; } = new(StringComparer.Ordinal);
    /// <summary>fqn контейнера → все проекты, которые в него входят (кроме библиотек, чей дом — другой сервис).</summary>
    public Dictionary<string, List<string>> ResourceProjectsOf { get; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Виды связей из манифестов анализаторов (кроме встроенных): вид → строки style для specification LikeC4
    /// («line dashed», «color amber»).
    /// </summary>
    public SortedDictionary<string, List<string>> RelationshipStyles { get; } = new(StringComparer.Ordinal);
    /// <summary>fqn элемента → id ресурса каталога, из которого он создан (postgres, keycloak, client…).</summary>
    public Dictionary<string, string> ResourceIds { get; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Ресурсы каталога со scope perService, которые дали хотя бы одну базу сервиса (у каждого сервиса своя —
    /// в <see cref="ResourceIds"/> их нет). Для diagnose: правило сработало.
    /// </summary>
    public HashSet<string> PerServiceResources { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>fqn базы сервиса (scope perService) → id ресурса каталога, из которого она создана: чтобы выключенный ресурс убрал и их.</summary>
    public Dictionary<string, string> DatabaseResources { get; } = new(StringComparer.Ordinal);
    /// <summary>
    /// Сопоставленные маршруты шлюзов: что шлюз пропускает и куда. По ним анализатор dotnet предлагает контракты http.route
    /// («* /api/payments/**», via — сервис), чтобы фронты других экосистем находили шлюз.
    /// </summary>
    public List<GatewayRouteTarget> GatewayRoutes { get; } = [];
    /// <summary>Ключи имён контейнеров (Naming.Key, TokenKey) → fqn: по ним правила ищут элемент по адресу (host()).</summary>
    public Dictionary<string, List<string>> HostKeys { get; } = new(StringComparer.Ordinal);
    /// <summary>Подсказки elements.&lt;проект&gt;.hosts и C4Hosts: маска хоста → fqn контейнера.</summary>
    public List<(string Pattern, string Fqn)> HostHints { get; } = [];
    /// <summary>Слова общих префиксов проектов (acme) — выбрасываются из ключа хоста.</summary>
    public HashSet<string> PrefixTokens { get; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>
    /// fqn элемента другого анализатора → ключи привязки к реестру «Элементы» в порядке предпочтения: имена единиц,
    /// путь, папка, id во фрагменте. По ним реестр узнаёт «свой» элемент и предлагает способ поиска «проект» для нового.
    /// </summary>
    public Dictionary<string, List<string>> ElementKeys { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// calls записей реестра (v74), цель которых .NET не нашёл: fqn источника, ссылка, подпись и предупреждение.
    /// Цель может быть у другого анализатора — связь проводит NativeImporter и снимает предупреждение.
    /// </summary>
    public List<(string From, string To, string? Title, string Warning)> PendingCalls { get; } = [];

    public C4Element AddRoot(string desiredId, string kind, string title)
    {
        var element = new C4Element(Ids.Unique(desiredId, rootIds), kind, title, null);
        Roots.Add(element);
        return element;
    }

    public IEnumerable<C4Element> AllElements() => Roots.SelectMany(r => r.DescendantsAndSelf());

    public C4Element? Find(string fqn) =>
        AllElements().FirstOrDefault(e => string.Equals(e.Fqn, fqn, StringComparison.OrdinalIgnoreCase));
}
