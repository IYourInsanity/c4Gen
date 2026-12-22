using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tools.C4Gen.Config;

// Конфиг v2. Принцип: необязателен целиком и в любой части; всё только уточняет и расширяет поиск.
// [Description]/[Category] — единый источник для JSON Schema (c4gen schema), форм Desktop и справки.

[Description("Конфигурация генератора LikeC4. Необязательна целиком и в любой части.")]
public sealed class C4GenConfig
{
    [JsonPropertyName("$schema")]
    [Description("Путь к схеме — для автоподстановки в редакторе.")]
    public string? Schema { get; set; }

    /// <summary>Название проекта, если в конфиге не задано.</summary>
    public const string DefaultName = "Project";

    [Category("Общее")]
    [Description("Название проекта: заголовок модели и система по умолчанию. По умолчанию — Project.")]
    public string? Name { get; set; }

    /// <summary>Для CLI и CI; в Desktop папка модели — в профиле, поэтому в форме не показывается.</summary>
    [Category("Общее")]
    [Browsable(false)]
    [Description("Папка вывода относительно c4gen.json (CLI и CI). По умолчанию docs/c4. В Desktop — папка модели профиля.")]
    public string? Output { get; set; }

    [Category("Источники")]
    [Description("Реестр источников: что разбирать (солюшен, пакет npm, папка модов…), каким анализатором и в какую систему. " +
                 "Пусто — анализаторы сами ищут свои файлы в папке профиля.")]
    public List<SourceConfig> Sources { get; set; } = [];

    /// <summary>
    /// Что и как сканирует .NET: конфиги, OpenAPI, окружение, выключенные виды. Хранится в analyzers.dotnet.settings
    /// (configFiles, openApi, environment, disabled), здесь — разобранным для движка; заполняет <see cref="Normalize"/>.
    /// </summary>
    [JsonIgnore]
    public SourcesConfig Scan { get; set; } = new();

    /// <summary>Что не удалось разобрать при чтении (например, analyzers.dotnet.settings): движок выводит это предупреждениями.</summary>
    [JsonIgnore]
    public List<string> LoadNotes { get; } = [];

    [Category("Системы")]
    [Description("Системы (контуры): id, заголовок, описание. Что в систему входит — поле system у источника. Без раздела — одна система по названию проекта.")]
    public List<SystemConfig> Systems { get; set; } = [];

    [Category("Элементы")]
    [Description("Реестр элементов: сервисы, фронты, библиотеки, ресурсы (базы, кэши, брокеры…) и внешние системы. Значения записи " +
                 "главнее найденного, пустые поля — из анализа. Встроенные ресурсы (PostgreSQL, Redis, Kafka, Keycloak…) работают и без " +
                 "записи — их можно добавить из заготовки, чтобы поправить или выключить; запись с id встроенного заменяет его поля и способы поиска.")]
    public List<ElementEntry> Elements { get; set; } = [];

    [Category("Акторы")]
    [Description("Кто работает с системой (клиент, оператор) и с какими элементами реестра.")]
    public List<ActorConfig> Actors { get; set; } = [];

    [Category("Схемы")]
    [Description("Автоматические схемы, домены и фокус на элементе.")]
    public ViewsConfig Views { get; set; } = new();

    /// <summary>Справочник видов ресурсов: встроенные + .c4gen/catalogs/resource-kinds.json (читает <see cref="Normalize"/>).</summary>
    [JsonIgnore]
    public List<ResourceKindDef> ResourceKinds { get; set; } = global::Tools.C4Gen.Config.ResourceKinds.BuiltIn.ToList();

    /// <summary>
    /// Шаблоны HTTP-вызовов в конфигах сервисов — настройка .NET: analyzers.dotnet.settings.httpConfigTemplates
    /// (форма — вкладка «Анализаторы»). Здесь — разобранными для движка; заполняет <see cref="Normalize"/>.
    /// </summary>
    [JsonIgnore]
    public List<HttpConfigTemplate> HttpConfigTemplates { get; set; } = [];

    [Category("Общее")]
    [Description("Заголовки из имён проектов: какие префиксы и суффиксы срезать.")]
    public NamingConfig Naming { get; set; } = new();

    /// <summary>
    /// Технические соглашения .NET (события, HTTP-клиенты, слайсы, шлюзы, каталог API) — в analyzers.dotnet.settings
    /// (форма — вкладка «Анализаторы»). Здесь — разобранными для движка; заполняет <see cref="Normalize"/>.
    /// </summary>
    [JsonIgnore]
    public AdvancedConfig Advanced { get; set; } = new();

    [Category("Общее")]
    [EditedIn(ConfigPlace.Analyzers)]
    [Description("Анализаторы сами проверяют, есть ли их экосистема в папке профиля, и включаются. " +
                 "Выключите, чтобы работали только анализаторы с источниками или записью в analyzers. Какие установлены — раздел «Анализаторы» в Desktop.")]
    public bool DetectAnalyzers { get; set; } = true;

    [Browsable(false)]
    [EditedIn(ConfigPlace.Analyzers)]
    [Description("Анализаторы экосистем: id → настройки. Найденные в папке включаются сами (выключить — enabled: false); другие подключаются здесь " +
                 "готовым фрагментом (fragment) или процессом по манифесту. Настройки каждого описаны в его манифесте, форма — раздел «Анализаторы» в Desktop.")]
    [KeyDescription("id анализатора — из его манифеста (вкладка «Анализаторы»).")]
    public Dictionary<string, AnalyzerConfig> Analyzers { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [Category("Качество")]
    [EditedIn(ConfigPlace.Quality)]
    [Description("Анализ качества архитектуры: правила, слои, проверка пакетов. Всё необязательно — умолчания подходят большинству решений.")]
    public QualityConfig Quality { get; set; } = new();

    [Category("Правила")]
    [EditedIn(ConfigPlace.Rules)]
    [Description("Правила проекта на Lua (.c4gen/rules/*.lua): связи, которые c4gen сам не находит, по фактам анализаторов. " +
                 "Проверка: c4gen rules test. Справка — docs/rules/README.md.")]
    public RulesConfig Rules { get; set; } = new();

    // ------------------------------------------------------------------ загрузка

    [JsonIgnore]
    public List<RelationKindDef> RelationKinds { get; set; } = [];

    [JsonIgnore]
    public List<TagDef> TagDefinitions { get; set; } = [];

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    /// <summary>
    /// Чтение c4gen.json: неизвестное поле — ошибка. Старые форматы не читаются и не переводятся: поле, которого нет
    /// в текущем формате, лучше остановит генерацию, чем молча пропадёт.
    /// </summary>
    private static readonly JsonSerializerOptions StrictOptions = new(JsonOptions) { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    /// <summary>Каталог, относительно которого считаются пути конфига.</summary>
    [JsonIgnore]
    public string BaseDirectory { get; set; } = "";

    /// <summary>Объявления правил проекта (override, classify_messages) — заполняет оркестратор до построения модели.</summary>
    [JsonIgnore]
    public RuleDirectives Directives { get; set; } = new();

    public static C4GenConfig Load(string path, bool keepEmpty = false) =>
        Parse(File.ReadAllText(path), Path.GetDirectoryName(Path.GetFullPath(path))!, keepEmpty);

    /// <summary>
    /// Текст c4gen.json → конфиг. Читается только текущий формат: неизвестное поле — <see cref="JsonException"/>
    /// с путём к полю. Переводов со старых форматов нет (решение v40): поправьте файл по c4gen.example.jsonc.
    /// </summary>
    /// <param name="keepEmpty">
    /// Не выбрасывать пустые записи (система и актор без id, источник без пути, способ без значения, ссылка без to): так их видят
    /// редактор Desktop и <c>check-config</c> (0.7.7) — пустое поле остаётся в форме и ловится проверкой ссылок. Генерация читает
    /// без этого: движку пустые записи не нужны.
    /// </param>
    public static C4GenConfig Parse(string json, string baseDirectory, bool keepEmpty = false)
    {
        C4GenConfig config;
        try
        {
            RejectInternalKeys(json);
            config = JsonSerializer.Deserialize<C4GenConfig>(json, StrictOptions) ?? new C4GenConfig();
        }
        catch (JsonException ex)
        {
            var where = string.IsNullOrEmpty(ex.Path) ? "" : $" ({ex.Path})";
            throw new JsonException($"c4gen.json{where}: {ex.Message} Старые форматы не читаются: поле, которого нет в формате c4gen, " +
                                    "уберите или перенесите по c4gen.example.jsonc и справке.", ex.Path, ex.LineNumber, ex.BytePositionInLine, ex);
        }
        if (config.Views is null) throw new JsonException("$.views: нужен объект.", "$.views", null, null);
        config.Views.Validate();
        config.ValidateFinds();
        config.Normalize(baseDirectory, keepEmpty);
        return config;
    }

    /// <summary>Способы поиска в реестре: убранные (address, route, image, type), неизвестные, section без path — ошибка с подсказкой.</summary>
    private void ValidateFinds()
    {
        for (var i = 0; i < (Elements?.Count ?? 0); i++)
        {
            var entry = Elements![i];
            if (entry?.Find is null) continue;
            for (var j = 0; j < entry.Find.Count; j++)
                if (entry.Find[j] is { } find) ResourceFind.Validate(find, $"$.elements[{i}].find[{j}]");
        }
    }

    /// <summary>
    /// Поля ядра с [JsonIgnore] (advanced, httpConfigTemplates, scan…) сериализатор пропускает молча даже в строгом
    /// режиме — а это как раз бывшие разделы файла. Их ключ в корне — ошибка, как любое неизвестное поле.
    /// </summary>
    private static void RejectInternalKeys(string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        if (doc.RootElement.ValueKind != JsonValueKind.Object) return;
        foreach (var property in doc.RootElement.EnumerateObject())
            if (InternalKeys.Contains(property.Name))
                throw new JsonException($"The JSON property '{property.Name}' is not part of c4gen.json.", "$." + property.Name, null, null);
    }

    private static readonly HashSet<string> InternalKeys = typeof(C4GenConfig).GetProperties()
        .Where(p => p.GetCustomAttributes(typeof(JsonIgnoreAttribute), true).Length > 0)
        .Select(p => JsonNamingPolicy.CamelCase.ConvertName(p.Name))
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static C4GenConfig Default(string baseDirectory)
    {
        var config = new C4GenConfig();
        config.Normalize(baseDirectory);
        return config;
    }

    public string Serialize() => JsonSerializer.Serialize(this, JsonOptions);

    /// <summary>Только то, что отличается от умолчаний (для init и сохранения из Desktop): конфиг остаётся коротким.</summary>
    public string SerializeMinimal()
    {
        var node = JsonSerializer.SerializeToNode(this, JsonOptions)!;
        var defaults = JsonSerializer.SerializeToNode(new C4GenConfig(), JsonOptions)!;
        Prune(node, defaults);
        return node.ToJsonString(JsonOptions);
    }

    private static void Prune(System.Text.Json.Nodes.JsonNode node, System.Text.Json.Nodes.JsonNode? defaults)
    {
        if (node is not System.Text.Json.Nodes.JsonObject obj || defaults is not System.Text.Json.Nodes.JsonObject def) return;
        foreach (var (key, value) in obj.ToList())
        {
            var defaultValue = def[key];
            if (value is null || System.Text.Json.Nodes.JsonNode.DeepEquals(value, defaultValue)
                || value is System.Text.Json.Nodes.JsonArray { Count: 0 } && defaultValue is null or System.Text.Json.Nodes.JsonArray { Count: 0 }
                || value is System.Text.Json.Nodes.JsonObject { Count: 0 })
            {
                obj.Remove(key);
                continue;
            }
            if (defaultValue is System.Text.Json.Nodes.JsonObject && value is System.Text.Json.Nodes.JsonObject)
                Prune(value, defaultValue);
            else
                DropEmpty(value);
            if (value is System.Text.Json.Nodes.JsonObject { Count: 0 }) obj.Remove(key);
        }
    }

    /// <summary>Внутри словарей и списков (elements, actors, sources): убрать пустые массивы и объекты и enabled: true.</summary>
    private static void DropEmpty(System.Text.Json.Nodes.JsonNode? node)
    {
        if (node is System.Text.Json.Nodes.JsonArray array)
        {
            foreach (var item in array) DropEmpty(item);
            return;
        }
        if (node is not System.Text.Json.Nodes.JsonObject obj) return;
        foreach (var (key, value) in obj.ToList())
        {
            DropEmpty(value);
            if (value is null or System.Text.Json.Nodes.JsonArray { Count: 0 } or System.Text.Json.Nodes.JsonObject { Count: 0 }) obj.Remove(key);
            // enabled: true — умолчание у всех записей (источники, элементы, анализаторы)
            else if (key == "enabled" && value is System.Text.Json.Nodes.JsonValue flag && flag.TryGetValue<bool>(out var on) && on) obj.Remove(key);
        }
    }

    /// <summary>Убирает null из десериализации и приводит словари к регистронезависимым.</summary>
    public void Normalize(string baseDirectory, bool keepEmpty = false)
    {
        BaseDirectory = baseDirectory;
        Sources ??= [];
        Sources.RemoveAll(s => s is null || !keepEmpty && (string.IsNullOrWhiteSpace(s.Analyzer) || string.IsNullOrWhiteSpace(s.Path)));
        foreach (var source in Sources) source.Normalize();
        Systems ??= [];
        Systems.RemoveAll(s => s is null || !keepEmpty && string.IsNullOrWhiteSpace(s.Id));
        foreach (var s in Systems) s.Normalize();
        Elements ??= [];
        Elements.RemoveAll(e => e is null);
        foreach (var e in Elements) e.Normalize(keepEmpty);
        Actors ??= [];
        Actors.RemoveAll(a => a is null || !keepEmpty && string.IsNullOrWhiteSpace(a.Id));
        foreach (var a in Actors) a.Normalize(keepEmpty);
        HttpConfigTemplates ??= [];
        Rules ??= new RulesConfig();
        Rules.Files ??= [];
        Rules.Disabled ??= [];
        if (Rules.TimeoutSeconds <= 0) Rules.TimeoutSeconds = 10;
        HttpConfigTemplates.RemoveAll(t => t is null || string.IsNullOrWhiteSpace(t.Section));
        Naming ??= new NamingConfig();
        Naming.StripPrefixes ??= [];
        Naming.StripSuffixes ??= [];
        Advanced ??= new AdvancedConfig();
        Advanced.Normalize();
        Quality ??= new QualityConfig();
        Quality.Normalize();
        Analyzers = new Dictionary<string, AnalyzerConfig>(Analyzers ?? [], StringComparer.OrdinalIgnoreCase);
        var dotnetSettings = Analyzers.GetValueOrDefault(DotnetAnalyzerId)?.Settings;
        Scan = SourcesConfig.FromSettings(dotnetSettings, Scan);
        DotnetSettings.Read(dotnetSettings, this);
        ResourceKinds = global::Tools.C4Gen.Config.ResourceKinds.Load(baseDirectory);
        RelationKinds = DiagramCatalogs.LoadRelations(baseDirectory);
        TagDefinitions = DiagramCatalogs.LoadTags(baseDirectory);
    }

    /// <summary>Значение из настроек без переопределения текущего запуска.</summary>
    public string? ConfiguredEnvironment() =>
        SourcesConfig.FromSettings(Analyzers.GetValueOrDefault(DotnetAnalyzerId)?.Settings).Environment;

    internal const string DotnetAnalyzerId = "dotnet";

    /// <summary>Включённые источники анализатора.</summary>
    public IEnumerable<SourceConfig> SourcesOf(string analyzerId) =>
        Sources.Where(s => s.Enabled && string.Equals(s.Analyzer, analyzerId, StringComparison.OrdinalIgnoreCase));

    /// <summary>Проекты, исключённые по умолчанию, пока ни у одного источника не заданы свои исключения: сидеры, миграторы, бенчмарки.</summary>
    public static readonly IReadOnlyList<string> DefaultExcludedProjects = ["*Seed*", "*Migrator*", "*.Migrations", "*Benchmark*"];

    /// <summary>
    /// Исключённые проекты: исключения источников, если они заданы хоть у одного источника, иначе
    /// <see cref="DefaultExcludedProjects"/>.
    /// </summary>
    public IReadOnlyList<string> ExcludedProjects()
    {
        var fromSources = Sources.Where(s => s.Enabled).SelectMany(s => s.Exclude).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return Sources.Any(s => s.Enabled && s.Exclude.Count > 0) ? fromSources : DefaultExcludedProjects;
    }

    /// <summary>
    /// Ресурсы каталога для движка: записи реестра типа resource/external и акторы (вид actor).
    /// </summary>
    public List<ResourceConfig> ResourceConfigs()
    {
        var list = Elements.Where(e => e is not null && ElementRegistry.IsResource(e) && !string.IsNullOrWhiteSpace(e.Id))
            .Select(e => ElementRegistry.ToResource(e)).ToList();
        list.AddRange(Actors.Where(a => a is not null && !string.IsNullOrWhiteSpace(a.Id)).Select(a => ElementRegistry.ToResource(a)));
        return list;
    }

    /// <summary>
    /// Поправки найденных элементов (сервисы, фронты, библиотеки) по ключам привязки: имя проекта, папка фронта, id или fqn.
    /// Первая запись с ключом главнее.
    /// </summary>
    public Dictionary<string, ElementConfig> ElementOverrides()
    {
        var result = new Dictionary<string, ElementConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in Elements.Where(e => e is not null && !ElementRegistry.IsResource(e)))
        {
            var element = ElementRegistry.ToOverride(entry);
            foreach (var key in ElementRegistry.KeysOf(entry)) result.TryAdd(key, element);
        }
        return result;
    }

    /// <summary>Отпечаток того, что влияет на сбор фактов: при его смене кэш фактов сбрасывается.</summary>
    /// <summary>Способы поиска реестра, которые ищутся при разборе: code — по файлам кода, section — по конфигам.</summary>
    public IReadOnlyList<ResourceFind> ScanFinds() => (Elements ?? [])
        .Where(e => e is not null)   // и выключенные: выключенный ресурс узнаётся, чтобы убрать его связи
        .SelectMany(e => e.Find ?? [])
        .Where(f => f is not null && f.By is ResourceFind.Code or ResourceFind.Section && !f.IsEmpty)
        .GroupBy(f => f.Key, StringComparer.Ordinal)
        .Select(g => g.First())
        .ToList();

    public string ScanFingerprint() => JsonSerializer.Serialize(new
    {
        Scan.ConfigFiles,
        Scan.OpenApi,
        Frontend = Scan.Frontend.EndpointFiles,
        HttpConfigTemplates,
        Advanced.Events,
        Advanced.HttpClientMethods,
        Advanced.ApiClientConfigs,
        Markers = ResourceConfigs().SelectMany(r => r.EffectiveMatch().Types).Order(StringComparer.Ordinal),
        // способы code и section ищутся при разборе: поменялись — факты разбираются заново
        Finds = ScanFinds().Select(f => f.Key).Order(StringComparer.Ordinal),
        // 3: PublishAsync/SendAsync распознаются как публикация — старый кэш фактов недействителен
        Version = 3,
    });
}

/// <summary>
/// Реестр источников: одна запись — один вход анализатора (солюшен, пакет npm, папка модов). Виды и что предлагать —
/// в манифесте анализатора (sources), ядро про экосистемы не знает.
/// </summary>
public sealed class SourceConfig
{
    [Description("Идентификатор источника. Пусто — по имени файла или папки.")]
    public string? Id { get; set; }

    [Description("Анализатор (id из его манифеста): dotnet, node, factorio…")]
    public string Analyzer { get; set; } = "";

    [Description("Вид источника из манифеста анализатора: solution, project, package, mods… Пусто — первый вид анализатора.")]
    public string? Kind { get; set; }

    [Description("Файл или папка относительно c4gen.json; можно маску (frontend/*, **/*.slnx).")]
    public string Path { get; set; } = "";

    [Description("Система (id из раздела «Системы»), куда попадают элементы источника. Пусто — система по умолчанию.")]
    public string? System { get; set; }

    [Description("Что не разбирать (маски имён проектов или пакетов): сидеры, миграторы, бенчмарки.")]
    public List<string> Exclude { get; set; } = [];

    [Description("Выключенный источник не разбирается.")]
    public bool Enabled { get; set; } = true;

    /// <summary>id для показа: заданный или имя файла/папки без расширения.</summary>
    [JsonIgnore]
    public string DisplayId => !string.IsNullOrWhiteSpace(Id) ? Id!
        : global::System.IO.Path.GetFileNameWithoutExtension(Path.TrimEnd('/', '\\')) is { Length: > 0 } name ? name : Path;

    internal void Normalize()
    {
        Exclude ??= [];
        Path = Path.Trim();
    }
}

/// <summary>Настройки сканирования .NET, разобранные из analyzers.dotnet.settings (в c4gen.json этого раздела нет).</summary>
public sealed class SourcesConfig
{
    [Description("Конфиги сервисов относительно папки проекта (маски). Читают все анализаторы: HTTP-шаблоны, шлюзы, инфраструктура.")]
    public List<string> ConfigFiles { get; set; } = ["appsettings.json", "appsettings.*.json", "ocelot*.json", "yarp*.json", "reverseproxy*.json"];

    [Description("Основное окружение для уровня 2 (часть имени файла после «appsettings.»): его адреса приоритетнее. Пусто — все равноправны.")]
    public string? Environment { get; set; }

    [Description("Фронтенды.")]
    public FrontendSourceConfig Frontend { get; set; } = new();

    [Description("OpenAPI-спеки сервисов относительно папки проекта.")]
    public List<string> OpenApi { get; set; } = ["openapi/*.json", "openapi.json", "swagger.json"];

    [Description("Выключенные источники: frontend, openapi, events, grpc, gateways, code, config.")]
    public List<string> Disabled { get; set; } = [];

    public bool IsEnabled(string source) => !Disabled.Contains(source, StringComparer.OrdinalIgnoreCase);

    /// <summary>Ключи analyzers.dotnet.settings, которые разбираются сюда.</summary>
    public static readonly string[] SettingKeys = ["configFiles", "openApi", "environment", "disabled"];

    internal static List<string> Strings(System.Text.Json.Nodes.JsonArray array) =>
        array.Select(x => x is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList();

    /// <summary>analyzers.dotnet.settings → настройки сканирования (чего нет — умолчания).</summary>
    public static SourcesConfig FromSettings(System.Text.Json.Nodes.JsonObject? settings, SourcesConfig? into = null)
    {
        var scan = into ?? new SourcesConfig();
        if (settings is null) return scan;
        if (settings["configFiles"] is System.Text.Json.Nodes.JsonArray configFiles) scan.ConfigFiles = Strings(configFiles);
        if (settings["openApi"] is System.Text.Json.Nodes.JsonArray openApi) scan.OpenApi = Strings(openApi);
        if (settings["disabled"] is System.Text.Json.Nodes.JsonArray disabled) scan.Disabled = Strings(disabled);
        if (settings["environment"] is System.Text.Json.Nodes.JsonValue env && env.TryGetValue<string>(out var e) && e.Length > 0) scan.Environment = e;
        return scan;
    }

    /// <summary>Отличия от умолчаний → ключи analyzers.dotnet.settings (для сохранения).</summary>
    public void WriteTo(System.Text.Json.Nodes.JsonObject settings)
    {
        var defaults = new SourcesConfig();
        static System.Text.Json.Nodes.JsonArray Arr(IEnumerable<string> items) => new(items.Select(i => (System.Text.Json.Nodes.JsonNode?)System.Text.Json.Nodes.JsonValue.Create(i)).ToArray());
        if (!ConfigFiles.SequenceEqual(defaults.ConfigFiles, StringComparer.Ordinal)) settings["configFiles"] = Arr(ConfigFiles);
        if (!OpenApi.SequenceEqual(defaults.OpenApi, StringComparer.Ordinal)) settings["openApi"] = Arr(OpenApi);
        if (Disabled.Count > 0) settings["disabled"] = Arr(Disabled);
        if (!string.IsNullOrWhiteSpace(Environment)) settings["environment"] = Environment;
    }

    internal void Normalize()
    {
        ConfigFiles ??= [];
        Frontend ??= new FrontendSourceConfig();
        Frontend.EndpointFiles ??= [];
        OpenApi ??= [];
        Disabled ??= [];
    }
}

public sealed class FrontendSourceConfig
{
    [Description("Каталог endpoints фронта, относительно папки приложения (маски, ** — любая глубина).")]
    public List<string> EndpointFiles { get; set; } = ["src/**/endpoints*.ts", "src/**/endpoints*.js", "src/api/**/*.ts", "src/api/**/*.js"];
}

public sealed class SystemConfig
{
    [Description("Идентификатор системы.")]
    public string Id { get; set; } = "";

    [Description("Заголовок.")]
    public string? Title { get; set; }

    [Description("Описание.")]
    public string? Description { get; set; }

    [Description("Теги.")]
    public List<string> Tags { get; set; } = [];

    internal void Normalize()
    {
        Tags ??= [];
    }
}

/// <summary>
/// Ресурс для каталога (не раздел c4gen.json): встроенный (<see cref="ResourceCatalog.Defaults"/>, признаки — <see cref="Match"/>)
/// или из реестра элементов и акторов (<see cref="ElementRegistry.ToResource(ElementEntry)"/>, признаки — <see cref="Find"/>).
/// </summary>
public sealed class ResourceConfig
{
    [Description("Идентификатор. Совпадение со встроенным каталогом — дополнение встроенного ресурса.")]
    public string Id { get; set; } = "";

    [Description("Выключенный ресурс не попадает на схему вместе со связями (замена «Исключений»: Loki, Grafana, Seq…). " +
                 "Встроенный ресурс выключается записью с тем же id.")]
    public bool Enabled { get; set; } = true;

    [Description("Вид из справочника «Виды ресурсов»: database, cache, queue, search, storage, identity, external, actor или свой.")]
    public string? Kind { get; set; }

    [Description("internal — внутри границы системы; external — за границей (приглушённо, видно на уровне 1).")]
    public string? Owner { get; set; }

    [Description("shared — один элемент; perService — своя копия у каждого сервиса (по умолчанию для database).")]
    public string? Scope { get; set; }

    [Description("Заголовок.")]
    public string? Title { get; set; }

    [Description("Описание.")]
    public string? Description { get; set; }

    [Description("Технология (подпись на схеме).")]
    public string? Technology { get; set; }

    [Description("Как найти ресурс: пакет NuGet/npm, фрагмент кода, секция конфига (путь и маска значения). " +
                 "У встроенного ресурса свои способы заменяют встроенные признаки.")]
    public List<ResourceFind> Find { get; set; } = [];

    /// <summary>Признаки встроенного ресурса; у записи реестра пусто — её признаки в <see cref="Find"/>.</summary>
    [Browsable(false)]
    public MatchConfig Match { get; set; } = new();

    /// <summary>С чем работает сам ресурс: актор → фронт (actors[].uses); внешняя система → наш сервис (calls).</summary>
    [Browsable(false)]
    public List<string> Uses { get; set; } = [];

    /// <summary>Подписи отдельных связей из uses (по ссылке).</summary>
    [JsonIgnore]
    public Dictionary<string, string> UseTitles { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [Description("Теги.")]
    public List<string> Tags { get; set; } = [];

    internal void Normalize()
    {
        Match ??= new MatchConfig();
        Match.Normalize();
        Find ??= [];
        Find.RemoveAll(f => f is null || f.IsEmpty);
        foreach (var f in Find) f.Normalize();
        Uses ??= [];
        UseTitles ??= new(StringComparer.OrdinalIgnoreCase);
        Tags ??= [];
    }

    /// <summary>
    /// Признаки встроенного ресурса (match). Способы поиска записи реестра (find) в match не раскладываются: пакет с deep,
    /// фрагмент кода и значение в конфиге сопоставляет движок сам (<see cref="Resource.Finds"/>).
    /// </summary>
    public MatchConfig EffectiveMatch()
    {
        var match = new MatchConfig();
        match.MergeFrom(Match ?? new MatchConfig());
        return match;
    }
}

/// <summary>
/// Путь в конфиге против маски: сегменты через «:», * и ? — внутри сегмента (индекс массива — тоже сегмент), ** — любое число сегментов.
/// Без учёта регистра.
/// </summary>
public static class ConfigPath
{
    public static bool Matches(string? pattern, string path)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return true;
        var p = pattern.Split(':', StringSplitOptions.TrimEntries);
        var s = path.Split(':');
        return Match(p, 0, s, 0);
    }

    private static bool Match(string[] p, int pi, string[] s, int si)
    {
        while (pi < p.Length)
        {
            if (p[pi] == "**")
            {
                if (pi == p.Length - 1) return true;
                for (var k = si; k <= s.Length; k++)
                    if (Match(p, pi + 1, s, k)) return true;
                return false;
            }
            if (si >= s.Length || !Util.Glob.IsMatch(s[si], p[pi])) return false;
            pi++;
            si++;
        }
        return si == s.Length;
    }

    /// <summary>Узел или любой его предок подходит под маску: «Redis*» находит Redis:Host (секция есть).</summary>
    public static bool MatchesNodeOrParent(string? pattern, string path)
    {
        if (Matches(pattern, path)) return true;
        var parts = path.Split(':');
        for (var n = parts.Length - 1; n >= 1; n--)
            if (Matches(pattern, string.Join(':', parts.Take(n)))) return true;
        return false;
    }
}

/// <summary>
/// Способ найти элемент реестра: проект, пакет, фрагмент кода или значение в конфиге.
/// <list type="bullet">
/// <item>project — имя проекта, папка фронта, единица анализатора, id или fqn (привязка записи к найденному);</item>
/// <item>package — пакет NuGet или npm; deep — искать и в подключённых проектах (библиотеках), не только в проекте сервиса;</item>
/// <item>code — фрагмент кода с масками (AddKeycloakWebApi(, UseNpgsql); deep — и в подключённых библиотеках;</item>
/// <item>section — путь в конфиге (path, маски: * — один уровень, ** — любая глубина) и, по желанию, маска значения (value).</item>
/// </list>
/// Способы address, route, image и type убраны в v46 — загрузка конфига с ними падает с подсказкой.
/// </summary>
public sealed class ResourceFind
{
    public const string Project = "project";
    public const string Package = "package";
    public const string Code = "code";
    public const string Section = "section";

    /// <summary>Типы способов и подсказка к значению — для формы.</summary>
    public static readonly IReadOnlyList<(string Id, string Title, string Hint)> Kinds =
    [
        (Project, "Проект", "Сервис, фронт, библиотека: имя проекта, папка фронта, единица анализатора, id или fqn элемента"),
        (Package, "Пакет", "NuGet или npm: Npgsql, StackExchange.Redis, npm:ioredis; префикс через точку или маска"),
        (Code, "Код", "Фрагмент кода, маски * и ?: AddKeycloakWebApi(, UseNpgsql(*Payments*), IScoringClient. Пробел во фрагменте — любые пробелы, * не переходит на другую строку"),
        (Section, "Секция конфига", "Путь (Configuration:Routes:*:Host, Redis*, ** — где угодно) и, по желанию, маска значения (*keycloak.kuber*)"),
    ];


    [Description("Способ: project (проект), package (пакет), code (фрагмент кода), section (секция конфига).")]
    public string By { get; set; } = Project;

    [Description("Значение; маски * и ?. Проект — имя; пакет — id; код — фрагмент; секция — маска значения (пусто — секция есть).")]
    public string Value { get; set; } = "";

    [ForFind(Section)]
    [Description("Секция: путь через «:», маски — * один уровень (имя или индекс массива), ** — любая глубина. Configuration:Routes:*:Host, Redis*, **.")]
    public string? Path { get; set; }

    [ForFind(Code, Package)]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    [Description("Искать в глубине: и в подключённых проектах (библиотеках, транзитивно), а не только в проекте сервиса.")]
    public bool Deep { get; set; }

    /// <summary>Заголовок в списке формы: «Секция: Redis:Host = *redis*».</summary>
    [JsonIgnore]
    public string Title
    {
        get
        {
            var kind = Kinds.FirstOrDefault(k => k.Id == By).Title ?? By;
            var text = By == Section
                ? (Path ?? "") + (Value.Length > 0 ? " = " + Value : "")
                : Value;
            return kind + ": " + text + (Deep && By is Code or Package ? " (в глубине)" : "");
        }
    }

    /// <summary>Ключ способа для фактов сканеров: какой способ совпал (секция и код ищутся при разборе).</summary>
    [JsonIgnore]
    public string Key => By + "|" + (Path ?? "") + "|" + Value;

    /// <summary>Пустой способ (нечего искать) — убирается при загрузке.</summary>
    [JsonIgnore]
    public bool IsEmpty => string.IsNullOrWhiteSpace(Value) && (By != Section || string.IsNullOrWhiteSpace(Path));

    /// <summary>Адрес (хост, URL) как способ: значение в любом конфиге, содержащее адрес (section ** = *адрес*).</summary>
    public static ResourceFind ForAddress(string address) =>
        new() { By = Section, Path = "**", Value = "*" + address.Trim().Trim('*') + "*" };

    /// <summary>Имя HTTP-клиента как способ: фрагмент кода (code), он же сверяется с именем клиента вызова.</summary>
    public static ResourceFind ForClient(string name) => new() { By = Code, Value = name.Trim() };

    /// <summary>Добавить способ записи, если такого ещё нет (по ключу, без учёта регистра).</summary>
    public static bool AddTo(List<ResourceFind> finds, ResourceFind find)
    {
        if (find.IsEmpty || finds.Any(f => string.Equals(f.Key, find.Key, StringComparison.OrdinalIgnoreCase))) return false;
        finds.Add(find);
        return true;
    }

    /// <summary>
    /// Проверка при чтении c4gen.json: убранный или неизвестный способ, секция без пути — ошибка с подсказкой
    /// (старые форматы не переводятся, решение v40).
    /// </summary>
    internal static void Validate(ResourceFind find, string where)
    {
        if (Check(find.By, find.Value, find.Path, find.Deep) is { } issue)
            throw new JsonException($"c4gen.json ({where}): {issue.Message} {issue.Hint}", where, null, null);
    }

    /// <summary>
    /// Что не так со способом поиска и чем его заменить по подсказке (0.7.29): одна проверка для строгой загрузки
    /// (<see cref="Validate"/>) и для списка всех мест (<see cref="ConfigFormat.Check"/>). Замена — не перевод при загрузке:
    /// её применяет только пользователь, увидев «было → станет». null — способ в порядке.
    /// </summary>
    internal static FindIssue? Check(string? by, string? value, string? path, bool deep)
    {
        var way = (by ?? "").Trim().ToLowerInvariant();
        var v = (value ?? "").Trim();
        var hasPath = !string.IsNullOrWhiteSpace(path);
        switch (way)
        {
            case "address":
                return new("address", "способа address больше нет.",
                    "Адрес — значение в конфиге: { \"by\": \"section\", \"path\": \"**\", \"value\": \"*payments-api*\" } (path — где лежит адрес, ** — где угодно).",
                    v.Length > 0 ? Node(ForAddress(v)) : null);
            case "route":
                return new("route", "способа route больше нет.",
                    "Имя HTTP-клиента — фрагмент кода: { \"by\": \"code\", \"value\": \"IScoringClient\" }.",
                    v.Length > 0 ? Node(ForClient(v)) : null);
            case "image":
                return new("image", "способа image больше нет: образы Docker не разбираются.", "Уберите способ.", null, Remove: true);
            case "type":
                return new("type", "способ type заменён на code.",
                    "Фрагмент кода с масками: { \"by\": \"code\", \"value\": \"UseNpgsql\" }; \"deep\": true — искать и в подключённых библиотеках.",
                    v.Length > 0 ? Node(new ResourceFind { By = Code, Value = v, Deep = deep }) : null);
        }
        if (!Kinds.Any(k => k.Id == way))
            return new("способ", $"неизвестный способ '{by}'.", $"Есть: {string.Join(", ", Kinds.Select(k => k.Id))}.", null);
        if (way == Section && !hasPath)
            return new("section без path", "у section путь теперь в path, а value — маска значения.",
                "{ \"by\": \"section\", \"path\": \"Redis*\" } или { \"by\": \"section\", \"path\": \"**\", \"value\": \"*redis:6379*\" }.",
                // раньше value у section и было именем секции
                v.Length > 0 ? Node(new ResourceFind { By = Section, Path = v }) : null);
        if (hasPath && way != Section)
            return new("path", "path бывает только у section.", "Уберите path или смените способ на section.", null);
        if (deep && way is not (Code or Package))
            return new("deep", "deep бывает только у code и package.", "Уберите deep.",
                Node(new ResourceFind { By = way, Value = v, Path = hasPath ? path!.Trim() : null }));
        return null;
    }

    /// <summary>Способ как объект JSON для замены: by, path (у секции), value (если есть), deep (если включён).</summary>
    internal static System.Text.Json.Nodes.JsonObject Node(ResourceFind find)
    {
        var node = new System.Text.Json.Nodes.JsonObject { ["by"] = find.By };
        if (!string.IsNullOrWhiteSpace(find.Path)) node["path"] = find.Path;
        if (find.Value.Length > 0 || find.By != Section) node["value"] = find.Value;
        if (find.Deep) node["deep"] = true;
        return node;
    }

    internal void Normalize()
    {
        By = string.IsNullOrWhiteSpace(By) ? Project : By.Trim().ToLowerInvariant();
        Value = (Value ?? "").Trim();
        Path = string.IsNullOrWhiteSpace(Path) ? null : Path.Trim();
        if (By is not (Code or Package)) Deep = false;
    }
}

/// <summary>Что не так со способом поиска: группа для сводки, что не так, подсказка и замена (объект способа или «убрать»).</summary>
internal sealed record FindIssue(string Group, string Message, string Hint, System.Text.Json.Nodes.JsonObject? Replacement, bool Remove = false);

/// <summary>Поле способа поиска имеет смысл только для этих способов (path — section, deep — code и package): форма показывает поля своего способа.</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class ForFindAttribute(params string[] by) : Attribute
{
    public IReadOnlyList<string> By { get; } = by;

    public static bool Applies(System.Reflection.PropertyInfo property, string? by)
    {
        var only = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<ForFindAttribute>(property);
        if (only is null || string.IsNullOrWhiteSpace(by)) return true;
        return only.By.Contains(by.Trim(), StringComparer.OrdinalIgnoreCase);
    }
}

public sealed class MatchConfig
{
    [Description("Пакеты NuGet и npm (точно, префикс через точку или маска).")]
    public List<string> Packages { get; set; } = [];

    [Description("Типы и методы в коде (NpgsqlDataSource, UseNpgsql).")]
    public List<string> Types { get; set; } = [];

    [Description("Корневые секции конфигов (маски).")]
    public List<string> Sections { get; set; } = [];

    [Description("Адреса (маски): */realms/*.")]
    public List<string> Urls { get; set; } = [];

    [Description("Хосты (маски): *.payments.example.com.")]
    public List<string> Hosts { get; set; } = [];

    [Description("Имена маршрутов/HTTP-клиентов (маски): PaymentsApi.")]
    public List<string> Routes { get; set; } = [];

    [Description("Docker-образы (на будущее).")]
    public List<string> Images { get; set; } = [];

    /// <summary>Хосты и IP с портом (маски) встроенного каталога; в c4gen.json не пишется.</summary>
    [JsonIgnore]
    public List<string> Addresses { get; set; } = [];

    internal void Normalize()
    {
        Packages ??= [];
        Types ??= [];
        Sections ??= [];
        Urls ??= [];
        Hosts ??= [];
        Routes ??= [];
        Images ??= [];
        Addresses ??= [];
    }

    internal void MergeFrom(MatchConfig other)
    {
        Packages = Packages.Union(other.Packages, StringComparer.OrdinalIgnoreCase).ToList();
        Types = Types.Union(other.Types, StringComparer.Ordinal).ToList();
        Sections = Sections.Union(other.Sections, StringComparer.OrdinalIgnoreCase).ToList();
        Urls = Urls.Union(other.Urls, StringComparer.OrdinalIgnoreCase).ToList();
        Hosts = Hosts.Union(other.Hosts, StringComparer.OrdinalIgnoreCase).ToList();
        Routes = Routes.Union(other.Routes, StringComparer.OrdinalIgnoreCase).ToList();
        Images = Images.Union(other.Images, StringComparer.OrdinalIgnoreCase).ToList();
        Addresses = Addresses.Union(other.Addresses ?? new List<string>(), StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>
/// Поправка найденного элемента для движка (не раздел c4gen.json) — строится из записи реестра (<see cref="ElementRegistry.ToOverride"/>).
/// </summary>
public sealed class ElementConfig
{
    /// <summary>Как запись называется в сообщениях («elements: 'X' не найден»).</summary>
    [JsonIgnore]
    public string Key { get; set; } = "";

    /// <summary>Тип записи реестра (service, frontend, library) — для проверки расхождений с анализом.</summary>
    [JsonIgnore]
    public string? Type { get; set; }

    [Description("Закреплённый id (переименования заголовков его не меняют).")]
    public string? Id { get; set; }

    [Description("Технология (подпись на схеме).")]
    public string? Technology { get; set; }

    [Description("Заголовок.")]
    public string? Title { get; set; }

    [Description("Описание.")]
    public string? Description { get; set; }

    /// <summary>Секции конфига (путь и маска значения), значения в которых — адрес этого сервиса: кластер шлюза, URL в чужом конфиге.</summary>
    public List<ResourceFind> Hints { get; set; } = [];

    [Description("module (сервис без своего хоста) | gateway | ignore")]
    public string? Kind { get; set; }

    [Description("Система (id) — точечно, перекрывает systems.")]
    public string? System { get; set; }

    [Description("Для библиотеки: сервис-хозяин (имя проекта или id). Только ему приписываются события, HTTP и DbContext библиотеки; остальные подключившие просто зависят от неё. По умолчанию — по имени и папке.")]
    public string? Owner { get; set; }

    [Description("Теги.")]
    public List<string> Tags { get; set; } = [];

    /// <summary>Ручные связи записи (calls): сервис и фронт; у библиотеки пусто — её связи строит анализ.</summary>
    [JsonIgnore]
    public List<ElementLink> Calls { get; set; } = [];

    internal void Normalize()
    {
        Hints ??= [];
        Tags ??= [];
        Calls ??= [];
    }
}

public sealed class HttpConfigTemplate
{
    [Description("Путь секции через «:», «*» — любой ключ: ExternalHttp:Routes:*. Ключ под «*» — имя зависимости.")]
    public string Section { get; set; } = "";

    [Description("Поле с адресом внутри элемента (можно вложенное: Http:BaseUrl).")]
    public string Address { get; set; } = "Address";

    [Description("Поле-флаг отключения: true — зависимость не показывается.")]
    public string? Disabled { get; set; }

    [Description("Поле с адресом IdP: сервис получает токены (client credentials).")]
    public string? IdentityProvider { get; set; }
}

public sealed class NamingConfig
{
    [Description("Срезаемые префиксы. Пусто — общий префикс основной группы проектов.")]
    public List<string> StripPrefixes { get; set; } = [];

    [Description("Срезаемые суффиксы имени контейнера.")]
    public List<string> StripSuffixes { get; set; } = [".Api", ".WebApi", ".Web", ".Host", ".Worker", ".Service", ".App"];
}

public sealed class AdvancedConfig
{
    [Description("Интеграционные события.")]
    public EventsConfig Events { get; set; } = new();

    [Description("Методы регистрации HTTP-клиентов (первый generic-аргумент или строковый аргумент — имя клиента).")]
    public List<string> HttpClientMethods { get; set; } = ["AddRefitClient", "AddHttpClient"];

    [Description("Конфиги генераторов клиентов, где ищутся ссылки на чужие спеки.")]
    public List<string> ApiClientConfigs { get; set; } =
        ["*.nswag", "*/*.nswag", "orval.config.*", "openapi-ts.config.*", "openapitools.json", "kiota-lock.json", "*/kiota-lock.json", "package.json", "codegen.*"];

    [Description("Папки вертикальных слайсов.")]
    public List<string> FeatureFolders { get; set; } = ["Features", "Slices", "UseCases"];

    [Description("Маска имени проекта-шлюза.")]
    public string GatewayPattern { get; set; } = "*Gateway*";

    [Description("container — связи между сервисами от контейнера (по умолчанию); component — от компонента/слайса.")]
    public string CrossServiceDetail { get; set; } = "container";

    [Description("Писать каталог API и отслеживать изменения эндпоинтов.")]
    public bool ApiCatalog { get; set; } = true;

    internal void Normalize()
    {
        Events ??= new EventsConfig();
        Events.BaseTypes ??= [];
        Events.HandlerMethods ??= [];
        Events.PublishMethods ??= [];
        Events.Publishers ??= [];
        HttpClientMethods ??= [];
        ApiClientConfigs ??= [];
        FeatureFolders ??= [];
        GatewayPattern = string.IsNullOrWhiteSpace(GatewayPattern) ? "*Gateway*" : GatewayPattern;
        CrossServiceDetail = string.IsNullOrWhiteSpace(CrossServiceDetail) ? "container" : CrossServiceDetail.Trim().ToLowerInvariant();
    }
}

public sealed class EventsConfig
{
    [Description("Базовые типы интеграционных событий; наследники (транзитивно) — сообщения.")]
    public List<string> BaseTypes { get; set; } = ["IntegrationEvent", "IPartitionedIntegrationEvent"];

    [Description("Методы-обработчики: первый параметр — сообщение.")]
    public List<string> HandlerMethods { get; set; } =
        ["Handle", "HandleAsync", "Handles", "HandlesAsync", "Consume", "ConsumeAsync", "Orchestrate", "OrchestrateAsync", "Start", "StartAsync"];

    [Description("Методы публикации (Wolverine, MassTransit и т.п.). Вариант с Async учитывается сам: Publish → и PublishAsync.")]
    public List<string> PublishMethods { get; set; } = ["Publish", "Send", "Produce", "SchedulePublish", "ScheduleSend"];

    [Description("Явные издатели: событие → проекты (или id сервисов). Перекрывает найденное в коде — для событий, которые создаются в общих библиотеках.")]
    public Dictionary<string, List<string>> Publishers { get; set; } = [];
}

public sealed class QualityConfig
{
    [Description("Уровень правил: id правила (ARCH001, MSG001…) → off | info | warning | error. Не указано — уровень по умолчанию.")]
    public Dictionary<string, string> Rules { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    [Description("Не показывать находки: «ID» или «ID:маска» по объекту находки (сервис, проект, пакет). Например MSG002:*Audit*. ID может быть маской: S*:*.Tests. " +
                 "С причиной — объект { \"rule\": \"MSG002:AuditLogged\", \"reason\": \"аудит пишет в свою БД\" }.")]
    public List<QualityIgnore> Ignore { get; set; } = [];

    [Description("Слои снизу вверх (маски имён проектов). Слой может ссылаться только на слои ниже. Проекты вне слоёв не проверяются.")]
    public List<LayerConfig> Layers { get; set; } =
    [
        new() { Name = "Domain", Projects = ["*.Domain", "*.Domain.*", "*.Core.Domain"] },
        new() { Name = "Application", Projects = ["*.Application", "*.Application.*", "*.UseCases"] },
        new() { Name = "Infrastructure", Projects = ["*.Infrastructure", "*.Infrastructure.*", "*.Persistence", "*.Persistence.*", "*.DataAccess"] },
        new() { Name = "Api", Projects = ["*.Api", "*.WebApi", "*.Host", "*.Worker"] },
    ];

    [Description("Библиотеки, которые сервисы публикуют для других (маски): контракты, клиенты, SDK. Зависимость от них — не «чужие внутренности».")]
    public List<string> PublicLibraries { get; set; } =
        ["*.Contracts", "*.Contracts.*", "*.Client", "*.Clients", "*.Client.*", "*.Abstractions", "*.Sdk", "*.Events", "*.IntegrationEvents", "*.Messages", "*.Shared"];

    [Description("Пакеты, которым не место в доменном слое (маски).")]
    public List<string> DomainForbiddenPackages { get; set; } =
    [
        "Microsoft.EntityFrameworkCore*", "Npgsql*", "Dapper*", "WolverineFx*", "MassTransit*", "Confluent.Kafka*",
        "StackExchange.Redis*", "Elastic.*", "NEST", "Microsoft.AspNetCore*", "Refit*", "Grpc.*", "Microsoft.Extensions.Http*",
    ];

    [Description("Признаки Outbox в коде сервиса (подстроки). Сервис с БД, который публикует события без них, получает находку MSG001.")]
    public List<string> OutboxMarkers { get; set; } =
        ["Outbox", "UseEntityFrameworkCoreTransactions", "PersistMessagesWith", "EnrollDbContextInTransaction", "IDbContextOutbox"];

    [Description("Длиннее скольких синхронных шагов (HTTP/gRPC) цепочка вызовов между сервисами считается слишком длинной.")]
    public int MaxSyncChain { get; set; } = 3;

    [Description("Больше скольких сервисов один сервис может вызывать синхронно.")]
    public int MaxFanOut { get; set; } = 6;

    [Description("Проверять пакеты на уязвимости средствами их экосистем (нужны восстановленные зависимости и доступ к сети). Медленно — по команде «Полная проверка».")]
    public bool AuditPackages { get; set; } = true;

    [Description("npm audit: проверять и dev-зависимости фронтов (по умолчанию — только то, что попадает в сборку).")]
    public bool AuditDevDependencies { get; set; }

    [Description("Внешние отчёты SARIF (Sonar, Roslynator, CA, ESLint…): их находки попадают на вкладку «Качество» с привязкой к сервисам, базой и тепловой картой.")]
    public List<ExternalReportConfig> External { get; set; } = [];

    internal void Normalize()
    {
        Rules = new Dictionary<string, string>(Rules ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase);
        Ignore ??= [];
        Ignore.RemoveAll(x => x is null);
        Layers ??= [];
        Layers.RemoveAll(l => l is null || string.IsNullOrWhiteSpace(l.Name));
        foreach (var layer in Layers) layer.Projects ??= [];
        PublicLibraries ??= [];
        DomainForbiddenPackages ??= [];
        OutboxMarkers ??= [];
        if (MaxSyncChain < 1) MaxSyncChain = 3;
        if (MaxFanOut < 1) MaxFanOut = 6;
        External ??= [];
        External.RemoveAll(e => e is null);
        foreach (var source in External)
        {
            source.Name = string.IsNullOrWhiteSpace(source.Name) ? "sarif" : source.Name.Trim();
            source.Files ??= [];
            source.Rules ??= [];
            source.ExcludeRules ??= [];
            source.MinSeverity = string.IsNullOrWhiteSpace(source.MinSeverity) ? "info" : source.MinSeverity.Trim();
            if (source.MaxFindings < 0) source.MaxFindings = 0;
        }
    }
}

/// <summary>Источник внешних находок: отчёты SARIF, которые пишет сборка или другой инструмент.</summary>
public sealed class ExternalReportConfig
{
    [Description("Имя источника: так находки подписаны в отчёте и в фильтре «Экосистема» (sonar, roslyn, eslint…).")]
    public string Name { get; set; } = "sarif";

    [Description("Файлы SARIF 2.1 или 1.0 — пути и маски от папки c4gen.json: **/obj/*.sarif, artifacts/sonar.sarif. ** не заходит в obj/bin/node_modules — пишите obj явно.")]
    public List<string> Files { get; set; } = [];

    [Description("Какие правила брать (маски id): S*, CA2*. Пусто — все.")]
    public List<string> Rules { get; set; } = [];

    [Description("Какие правила пропускать (маски id): CS*, IDE*, AD0001.")]
    public List<string> ExcludeRules { get; set; } = [];

    [Description("Минимальный уровень находки: info | warning | error. Ниже — не попадает в отчёт.")]
    public string MinSeverity { get; set; } = "info";

    [Description("Брать находки в сгенерированном коде (obj, *.g.cs, *.Designer.cs, Migrations). По умолчанию — нет.")]
    public bool IncludeGenerated { get; set; }

    [Description("Не больше скольких находок из источника (остальное — заметка «Что не удалось проверить»). 0 — без ограничения.")]
    public int MaxFindings { get; set; } = 5000;
}

public sealed class LayerConfig
{
    [Description("Имя слоя.")]
    public string Name { get; set; } = "";

    [Description("Маски имён проектов слоя.")]
    public List<string> Projects { get; set; } = [];
}

public sealed class RulesConfig
{
    [Description("Выполнять правила при генерации.")]
    public bool Enabled { get; set; } = true;

    [Description("Файлы правил относительно папки c4gen.json (маски: * — в имени, ** — любые папки). Выполняются по алфавиту, все видят модель до правил; *.d.lua (подсказки редактора) не выполняются.")]
    public List<string> Files { get; set; } = [".c4gen/rules/*.lua"];

    [Description("Выключенные правила: имя файла (grpc.lua), путь от папки c4gen.json или маска. Файл остаётся в репозитории, но не выполняется.")]
    public List<string> Disabled { get; set; } = [];

    [Description("Лимит времени на один файл, секунды. Бесконечный цикл прерывается с файл:строка, остальные правила выполняются.")]
    public int TimeoutSeconds { get; set; } = 10;
}

public sealed class AnalyzerConfig
{
    [Description("Включён ли анализатор. Выключить — когда его экосистема есть в папке, но на схеме не нужна.")]
    public bool Enabled { get; set; } = true;

    [Description("Готовый фрагмент (путь относительно c4gen.json): анализатор не запускается, фрагмент читается из файла. Удобно для анализаторов на других языках и для CI.")]
    public string? Fragment { get; set; }

    [Description("Манифест анализатора (c4gen-analyzer.json), если он не лежит в analyzers/ рядом с c4gen: виды элементов, связей, контрактов и правила.")]
    public string? Manifest { get; set; }

    [Description("Раздел настроек, который получает сам анализатор при запуске (initialize.config).")]
    public System.Text.Json.Nodes.JsonObject? Settings { get; set; }
}

/// <summary>Что означает ключ словаря в конфиге (для редактора: подсказка у поля ключа).</summary>
[AttributeUsage(AttributeTargets.Property)]
public sealed class KeyDescriptionAttribute(string description) : Attribute
{
    public string Description { get; } = description;
}
