using Tools.C4Gen.Util;

namespace Tools.C4Gen.Config;

/// <summary>
/// Объявления правил проекта (первый проход): какие встроенные связки выключены (override) и какие сообщения доменные
/// (classify_messages). Не из c4gen.json — их заполняет оркестратор перед построением модели; ModelBuilder и слияние
/// фрагментов читают их отсюда.
/// </summary>
public sealed class RuleDirectives
{
    public const string Grpc = "grpc";
    public const string Yarp = "yarp";
    public const string GatewaySpec = "gateway-spec";
    public const string HttpConfig = "http-config";
    public const string HttpCode = "http-code";
    public const string FrontendLiterals = "frontend-literals";
    public const string Messaging = "messaging";

    /// <summary>Встроенные связки, которые можно выключить, и что каждая делает.</summary>
    public static readonly IReadOnlyDictionary<string, string> Switches = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Grpc] = "gRPC: клиенты ↔ серверы по имени сервиса, адреса Grpc:* в конфигах, контракты grpc.method",
        [Yarp] = "маршруты шлюзов из конфигов и кода (YARP, Ocelot, RouteConfig) и контракты http.route шлюзов (via)",
        [GatewaySpec] = "шлюз → сервис по совпадению операций спек OpenAPI",
        [HttpConfig] = "HTTP-адреса из appsettings и httpConfigTemplates",
        [HttpCode] = "HTTP-клиенты из кода (AddHttpClient, Refit)",
        [FrontendLiterals] = "вызовы фронтов из каталогов endpoints и строк кода (в том числе слабые строки node)",
        [Messaging] = "события и запросы: издатели ↔ подписчики, контракты message.topic",
    };

    public HashSet<string> Overrides { get; } = new(StringComparer.Ordinal);
    /// <summary>Маски доменных сообщений: связей между контейнерами не дают, в DIAG006 не попадают.</summary>
    public List<string> DomainMessages { get; } = [];
    /// <summary>Маски-исключения: совпало с доменной маской, но это интеграционное сообщение.</summary>
    public List<string> IntegrationMessages { get; } = [];
    /// <summary>Где объявлено (для отчёта): «override grpc» → «.c4gen/rules/grpc.lua:3».</summary>
    public List<(string What, string At)> Declared { get; } = [];

    public bool IsEmpty => Overrides.Count == 0 && DomainMessages.Count == 0;

    public bool Off(string builtIn) => Overrides.Contains(builtIn);

    /// <summary>Сообщение доменное: совпало с domain и не совпало с integration (маски правил: *, **, ~регулярка).</summary>
    public bool IsDomain(string message) =>
        DomainMessages.Count > 0
        && DomainMessages.Any(m => Rules.RuleGlob.IsMatch(message, m))
        && !IntegrationMessages.Any(m => Rules.RuleGlob.IsMatch(message, m));
}
