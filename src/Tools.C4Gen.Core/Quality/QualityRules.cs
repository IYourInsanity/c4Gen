using Tools.C4Gen.Config;
using Tools.C4Gen.Templates;

namespace Tools.C4Gen.Quality;

/// <summary>Каталог правил. Тексты — для отчёта, SARIF, Desktop и справки (c4gen analyze --rules).</summary>
public static class QualityRules
{
    public const string Architecture = "Архитектура";
    public const string Data = "Данные";
    public const string Messaging = "События";
    public const string Api = "API и фронты";
    public const string Packages = "Пакеты";
    public const string Code = "Код .NET";

    public static readonly QualityRule SyncCycle = new("ARCH001", Architecture, "Цикл синхронных вызовов между сервисами", Severity.Warning,
        "Сервисы вызывают друг друга по HTTP/gRPC по кругу: отказ одного валит всех, развернуть их по отдельности сложно, легко получить бесконечную рекурсию запросов.",
        "Разорвите цикл: одно из направлений замените событием, вынесите общую логику в третий сервис или объедините сервисы, если они на самом деле одно целое.");

    public static readonly QualityRule LongChain = new("ARCH002", Architecture, "Длинная цепочка синхронных вызовов", Severity.Info,
        "Запрос проходит через несколько сервисов подряд: задержки складываются, доступность перемножается.",
        "Сократите цепочку: кэшируйте данные у вызывающего, получайте их событиями заранее или агрегируйте в одном месте. Порог — quality.maxSyncChain.");

    public static readonly QualityRule FanOut = new("ARCH003", Architecture, "Сервис синхронно зависит от многих сервисов", Severity.Info,
        "Сервис ходит синхронно во многие другие: он доступен, только пока доступны все они.",
        "Проверьте, не стал ли сервис оркестратором всего подряд. Часть данных можно получать событиями. Порог — quality.maxFanOut.");

    public static readonly QualityRule ForeignInternals = new("ARCH004", Architecture, "Зависимость от внутренностей другого сервиса", Severity.Warning,
        "Сервис ссылается на внутреннюю библиотеку другого сервиса (домен, приложение, инфраструктуру): изменения внутри одного ломают другой, границы сервисов размываются.",
        "Зависьте от контрактов (*.Contracts, клиент, события), а не от внутренностей. Если библиотека и правда общая — укажите это в quality.publicLibraries или owner у библиотеки в реестре элементов.");

    public static readonly QualityRule DeployableReference = new("ARCH005", Architecture, "Ссылка на запускаемый проект", Severity.Warning,
        "Проект ссылается на другой запускаемый проект (Api, Worker): в сборку попадает чужой хост со всеми зависимостями.",
        "Вынесите нужное в библиотеку (контракты, клиент) и ссылайтесь на неё. Если это модульный монолит — пометьте модуль в реестре элементов: role = module.");

    public static readonly QualityRule LayerViolation = new("ARCH006", Architecture, "Нарушение слоёв", Severity.Warning,
        "Проект нижнего слоя ссылается на проект верхнего (например, Domain → Infrastructure).",
        "Разверните зависимость: интерфейс в нижнем слое, реализация в верхнем. Слои настраиваются в quality.layers.");

    public static readonly QualityRule DomainInfrastructure = new("ARCH007", Architecture, "Инфраструктура в доменном слое", Severity.Warning,
        "Доменный проект подключает инфраструктурный пакет (EF Core, брокер, HTTP…): домен перестаёт быть независимым от технологий.",
        "Перенесите код, которому нужен пакет, в Infrastructure; в домене оставьте интерфейс. Список пакетов — quality.domainForbiddenPackages.");

    public static readonly QualityRule TransitiveInfrastructure = new("ARCH008", Architecture, "Инфраструктура приходит транзитивно", Severity.Warning,
        "Сервис или шлюз получает хранилище, кэш или брокер только через чужие библиотеки: подключил контракты или клиент, а с ними приехала реализация (Npgsql, Redis, Kafka). Сам он это не использует, но собирается и разворачивается со всеми зависимостями.",
        "Разделите библиотеку на абстракции и реализацию: контракты и клиенты зависят только от абстракций, реализацию подключает хост, которому она нужна. Цепочка ссылок — в доказательствах находки.");

    public static readonly QualityRule SharedDbContext = new("DATA001", Data, "Один DbContext в нескольких сервисах", Severity.Warning,
        "Один и тот же DbContext используется несколькими сервисами — это общая база: схема меняется только синхронно, сервисы не независимы.",
        "У каждого сервиса — свои данные. Чужие данные получайте через API или события; общий DbContext — признак, что граница сервисов проведена не там.");

    public static readonly QualityRule NoOutbox = new("MSG001", Messaging, "Публикация событий без Outbox", Severity.Warning,
        "Сервис пишет в свою БД и публикует события, но признаков Outbox в коде не найдено: при сбое между коммитом и отправкой событие теряется (или уходит без коммита).",
        "Публикуйте через Outbox (Wolverine: UseEntityFrameworkCoreTransactions / PersistMessagesWith…, MassTransit: AddEntityFrameworkOutbox). Свой механизм — добавьте его признак в quality.outboxMarkers.");

    public static readonly QualityRule Unconsumed = new("MSG002", Messaging, "Событие без подписчиков", Severity.Info,
        "Событие публикуется, но в решении его никто не обрабатывает.",
        "Если потребитель внешний — опишите его в resources (uses). Если событие больше не нужно — удалите публикацию.");

    public static readonly QualityRule Unpublished = new("MSG003", Messaging, "Событие без издателя", Severity.Warning,
        "Событие обрабатывается, но в решении его никто не публикует: обработчик — мёртвый код или издатель внешний.",
        "Внешний издатель — опишите его в resources (uses). Издатель в общей библиотеке — advanced.events.publishers. Иначе удалите обработчик.");

    public static readonly QualityRule UnknownEndpoint = new("API001", Api, "Фронт вызывает несуществующий метод", Severity.Warning,
        "Путь из каталога endpoints фронта не нашёлся ни в маршрутах шлюзов, ни в OpenAPI-спеках сервисов: опечатка, удалённый метод или спека устарела.",
        "Сверьте путь с API сервиса. Если метод есть, но спеки нет — добавьте openapi.json в openApi настроек .NET.");

    public static readonly QualityRule GatewayBypass = new("API002", Api, "Фронт обходит шлюз", Severity.Warning,
        "Фронт ходит в сервис напрямую, хотя этот сервис опубликован через шлюз: в обход авторизации, лимитов и единого адреса.",
        "Направьте вызовы через шлюз (базовый адрес API фронта) или уберите маршрут шлюза, если сервис публичный сам по себе.");

    public static readonly QualityRule VulnerableNuGet = new("DEP001", Packages, "Уязвимый NuGet-пакет", Severity.Warning,
        "Пакет (прямой или транзитивный) имеет известную уязвимость по данным источников NuGet (GitHub Advisory Database).",
        "Обновите пакет до исправленной версии (в Directory.Packages.props при CPM). Транзитивный — поднимите версию явной ссылкой.");

    public static readonly QualityRule VulnerableNpm = new("DEP002", Packages, "Уязвимый npm-пакет", Severity.Warning,
        "Пакет фронта имеет известную уязвимость (npm audit).",
        "npm audit fix или обновление прямой зависимости, которая тянет пакет; для транзитивных — overrides в package.json.");

    // ---- правила кода (Analysis/CodeRules): по синтаксису Roslyn, без компиляции

    public static readonly QualityRule DualWrite = new("NET001", Code, "Запись в БД и публикация без Outbox", Severity.Warning,
        "В одном методе вызываются SaveChanges и Publish/Send, а Outbox не используется: между коммитом и отправкой событие может потеряться или уйти без записи.",
        "Публикуйте через Outbox: Wolverine — IDbContextOutbox и SaveChangesAndFlushMessagesAsync (или транзакционные обработчики), MassTransit — EF Outbox.");

    public static readonly QualityRule CrossSlice = new("NET002", Code, "Срез зависит от другого среза", Severity.Warning,
        "Vertical Slice: код среза (Features/<срез>/…) использует типы, объявленные в другом срезе. Срезы перестают меняться независимо.",
        "Общее вынесите в Shared/домен; взаимодействие срезов — через сообщения (команды/события) или публичный контракт. Ложное срабатывание — quality.ignore NET002:<проект>.");

    public static readonly QualityRule OpenAggregate = new("NET003", Code, "Публичные сеттеры у агрегата", Severity.Info,
        "DDD: сущность или агрегат (наследник Entity/AggregateRoot) с публичными сеттерами — инварианты можно нарушить в обход методов домена.",
        "Сделайте сеттеры private/init, изменения состояния — методами агрегата, которые проверяют правила.");

    public static readonly QualityRule AsyncVoid = new("NET004", Code, "async void", Severity.Warning,
        "Исключение в async void уходит в контекст синхронизации и роняет процесс; дождаться завершения метода нельзя.",
        "Возвращайте Task. async void допустим только в обработчиках событий UI.");

    public static readonly QualityRule SyncOverAsync = new("NET005", Code, "Синхронное ожидание асинхронного кода", Severity.Warning,
        ".Result, .Wait() и GetAwaiter().GetResult() блокируют поток пула: под нагрузкой — голодание потоков и взаимоблокировки.",
        "Используйте await по всей цепочке вызовов.");

    public static readonly QualityRule SaveInLoop = new("NET006", Code, "SaveChanges в цикле", Severity.Warning,
        "Сохранение на каждой итерации — отдельный запрос и транзакция к БД, а при сбое посередине — частичная запись.",
        "Накопите изменения и сохраните один раз после цикла (или пакетами).");

    public static readonly QualityRule NewHttpClient = new("NET007", Code, "new HttpClient()", Severity.Warning,
        "HttpClient, созданный напрямую, не переиспользует соединения (исчерпание портов) или не видит смены DNS (если он статический).",
        "IHttpClientFactory: AddHttpClient / типизированные клиенты (Refit — AddRefitClient).");

    public static readonly QualityRule EmptyCatch = new("NET008", Code, "Пустой catch", Severity.Warning,
        "Исключение молча проглатывается: сбой не виден ни в логах, ни вызывающему.",
        "Залогируйте, обработайте осмысленно или пробросьте. Если игнорирование задумано — оставьте комментарий и отключите находку в quality.ignore.");

    public static readonly QualityRule SystemClock = new("NET009", Code, "DateTime.Now вместо TimeProvider", Severity.Info,
        "Текущее время берётся напрямую: его не подменить в тестах, а Now зависит от часового пояса сервера.",
        "Внедряйте TimeProvider (.NET 8+) и берите время через GetUtcNow().");

    public static readonly IReadOnlyList<QualityRule> All =
    [
        SyncCycle, LongChain, FanOut, ForeignInternals, DeployableReference, LayerViolation, DomainInfrastructure, TransitiveInfrastructure,
        SharedDbContext, NoOutbox, Unconsumed, Unpublished, UnknownEndpoint, GatewayBypass, VulnerableNuGet, VulnerableNpm,
        DualWrite, CrossSlice, OpenAggregate, AsyncVoid, SyncOverAsync, SaveInLoop, NewHttpClient, EmptyCatch, SystemClock,
    ];

    public static IReadOnlyList<QualityRule> ForProfile(C4GenConfig config, string root) =>
        All.Concat(TemplateDefinition.Active(config, root).Select(TemplateQuality.Describe)).ToList();

    public static QualityRule? Find(string id) => All.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));
}
