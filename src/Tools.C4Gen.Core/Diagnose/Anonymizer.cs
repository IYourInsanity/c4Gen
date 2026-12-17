using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Tools.C4Gen.Diagnose;

/// <summary>
/// Обезличивание для диагностического отчёта: каждое «предметное» слово (Policy, Bgs, Kasko…) заменяется псевдонимом
/// W07 — одним и тем же везде (имена проектов, fqn, маршруты, топики, пути, тексты). Так сохраняется всё, на чём держатся
/// эвристики c4gen: общие префиксы, совпадения имён, форма маршрутов, суффиксы Api/Gateway/Tests.
/// <para>
/// Не трогаются: общие слова разработки (Api, Service, Gateway, Domain, Created, Handler…), слова короче трёх букв,
/// id правил (ARCH008, NET001, DIAG005),
/// числа, публичные пакеты (Microsoft.*, Npgsql, WolverineFx, axios…), кириллица из сообщений самого c4gen.
/// IPv4, GUID и e-mail маскируются целиком.
/// </para>
/// Таблица псевдонимов хранится локально (mapping.json) и в отчёт не попадает: по ней «W07» расшифровывается обратно.
/// </summary>
public sealed partial class Anonymizer
{
    private readonly Dictionary<string, int> words;
    private int next;
    private readonly string rootDir;
    /// <summary>
    /// Имена, которых точно не должно быть в отчёте (проекты, солюшены, заголовки, слова компании, пользователь) — для дочистки
    /// и проверки утечек. Отдельные слова, заменённые псевдонимами, сюда не попадают: иначе дочистка задевала бы ключи JSON
    /// и общие слова, случайно совпавшие с предметными.
    /// </summary>
    private readonly HashSet<string> sensitive = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Первые сегменты имён проектов (BGS, FTF): пакеты с ними — внутренние.</summary>
    private readonly HashSet<string> companyWords = new(StringComparer.OrdinalIgnoreCase);

    private Anonymizer(string rootDir, Dictionary<string, int> words, int next)
    {
        this.rootDir = rootDir;
        this.words = words;
        this.next = next;
    }

    public static Anonymizer Create(string rootDir) => new(rootDir, new Dictionary<string, int>(StringComparer.Ordinal), 1);

    // ================================================================== таблица псевдонимов

    private sealed class MappingFile
    {
        public int Version { get; set; } = 1;
        public int Next { get; set; } = 1;
        /// <summary>Исходное слово (в нижнем регистре) → номер псевдонима.</summary>
        public SortedDictionary<string, int> Words { get; set; } = new(StringComparer.Ordinal);
    }

    private static readonly JsonSerializerOptions MappingJson = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    /// <summary>Загрузить таблицу прошлых запусков: псевдонимы стабильны между отчётами.</summary>
    public static Anonymizer Load(string mappingPath, string rootDir)
    {
        if (!File.Exists(mappingPath)) return Create(rootDir);
        try
        {
            var file = JsonSerializer.Deserialize<MappingFile>(File.ReadAllText(mappingPath), MappingJson);
            if (file is null) return Create(rootDir);
            var map = new Dictionary<string, int>(file.Words, StringComparer.Ordinal);
            var max = map.Count == 0 ? 0 : map.Values.Max();
            return new Anonymizer(rootDir, map, Math.Max(file.Next, max + 1));
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return Create(rootDir);
        }
    }

    public void Save(string mappingPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(mappingPath)!);
        var file = new MappingFile { Next = next, Words = new SortedDictionary<string, int>(words, StringComparer.Ordinal) };
        File.WriteAllText(mappingPath, JsonSerializer.Serialize(file, MappingJson), new UTF8Encoding(false));
    }

    /// <summary>Расшифровать текст с псевдонимами (W07Gateway → PolicyGateway) по таблице.</summary>
    public string Decode(string text)
    {
        var reverse = words.GroupBy(p => p.Value).ToDictionary(g => g.Key, g => g.First().Key);
        return TokenPattern().Replace(text, m =>
        {
            if (!int.TryParse(m.Groups[2].Value, out var n) || !reverse.TryGetValue(n, out var original)) return m.Value;
            // «_» после псевдонима ставит Identifier перед цифрами — при расшифровке он не нужен
            return m.Groups[1].Value == "W" && original.Length > 0 ? char.ToUpperInvariant(original[0]) + original[1..] : original;
        });
    }

    public int Count => words.Count;

    // ================================================================== слова и имена

    /// <summary>Отметить строки, которые не должны появиться в отчёте: имена проектов, заголовки, пользователь, корень.</summary>
    public void AddSensitive(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var trimmed = value.Trim();
        if (trimmed.Length < 3 || IsGenericPhrase(trimmed)) return;
        sensitive.Add(trimmed);
    }

    /// <summary>Первые сегменты имён проектов — «слова компании»: внутренние пакеты начинаются с них.</summary>
    public void AddCompanyWord(string? word)
    {
        if (string.IsNullOrWhiteSpace(word) || word.Length < 2 || Generic.Contains(word)) return;
        companyWords.Add(word);
        AddSensitive(word);
    }

    /// <summary>Одно слово (горб CamelCase): общее — как есть, предметное — W07/w07.</summary>
    public string Word(string word)
    {
        if (word.Length == 0 || word.All(char.IsDigit) || word.Length <= 2 || Generic.Contains(word) || PublicPackagePrefixes.Contains(word)) return word;
        if (!word.All(c => c < 128)) return word; // кириллица и прочее — не трогаем (сообщения самого c4gen)
        var key = word.ToLowerInvariant();
        if (!words.TryGetValue(key, out var n)) words[key] = n = next++;
        return (char.IsUpper(word[0]) ? "W" : "w") + n.ToString("00");
    }

    /// <summary>Идентификатор без разделителей: горбы по отдельности (PolicyGatewayApi → W07GatewayApi).</summary>
    public string Identifier(string identifier)
    {
        // id правил (ARCH008, NET001, DIAG005, RCS1001) — словарь самого c4gen и анализаторов, не предметные слова
        if (RuleId().IsMatch(identifier)) return identifier;
        var sb = new StringBuilder(identifier.Length);
        var previousToken = false;
        foreach (Match hump in Humps().Matches(identifier))
        {
            var replaced = Word(hump.Value);
            // W07 и следующий горб из цифр слились бы в W072 — разделяем
            if (previousToken && replaced.Length > 0 && char.IsDigit(replaced[0])) sb.Append('_');
            sb.Append(replaced);
            previousToken = replaced != hump.Value;
        }
        return sb.ToString();
    }

    /// <summary>
    /// Свободный текст: каждое латинское слово — через <see cref="Identifier"/>; IPv4, GUID, e-mail, URL с учётными
    /// данными маскируются; кириллица и знаки остаются.
    /// </summary>
    public string Text(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text ?? "";
        var masked = Email().Replace(text, "user@host");
        masked = Guid().Replace(masked, "00000000-0000-0000-0000-000000000000");
        masked = Ipv4().Replace(masked, m => "ip-" + Word("ip" + m.Value.Replace('.', 'x')).TrimStart('W', 'w'));
        masked = Credentials().Replace(masked, "${scheme}://***@");
        masked = MaskRoot(masked);
        return Latin().Replace(masked, m => Identifier(m.Value));
    }

    /// <summary>Путь файла: внутри корня — относительный, вне — только имя файла; затем по словам.</summary>
    public string FilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        var value = path;
        if (Path.IsPathRooted(value))
        {
            var relative = Path.GetRelativePath(rootDir, value);
            value = relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative) ? Path.GetFileName(value) : relative;
        }
        return Text(value.Replace('\\', '/'));
    }

    /// <summary>Пакет: публичный — как есть, внутренний (по слову компании или неизвестный) — по словам.</summary>
    public string Package(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return id;
        var name = id.StartsWith("npm:", StringComparison.OrdinalIgnoreCase) ? id[4..] : id;
        var prefix = id.Length > name.Length ? "npm:" : "";
        var segments = name.TrimStart('@').Split('.', '/', '-', '_');
        if (segments.Any(s => companyWords.Contains(s))) return prefix + Text(name);
        if (prefix.Length > 0)
        {
            // npm: scope из известных — публичный; без scope — публичный, если нет слов компании
            if (!name.StartsWith('@')) return id;
            var scope = name[1..].Split('/')[0];
            return PublicNpmScopes.Contains(scope) ? id : prefix + Text(name);
        }
        return PublicPackagePrefixes.Contains(segments[0]) ? id : Text(name);
    }

    private string MaskRoot(string text)
    {
        if (rootDir.Length < 4) return text;
        var root = rootDir.TrimEnd('\\', '/');
        return text
            .Replace(root + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase)
            .Replace(root.Replace('\\', '/') + "/", "", StringComparison.OrdinalIgnoreCase)
            .Replace(root, "<root>", StringComparison.OrdinalIgnoreCase);
    }

    // ================================================================== дочистка и проверка утечек

    /// <summary>
    /// Последний рубеж: исходные слова и имена, всё же оставшиеся в тексте (пришли мимо обезличивания), заменяются
    /// псевдонимами или «[скрыто]». Возвращает число замен.
    /// </summary>
    public (string Text, int Redacted) Redact(string text)
    {
        var count = 0;
        var result = text;
        // снимок: Text() пополняет набор новыми словами
        foreach (var value in sensitive.OrderByDescending(s => s.Length).ToList())
        {
            var replacement = Text(value);
            if (string.Equals(replacement, value, StringComparison.Ordinal))
            {
                // латиница из одних общих слов («Service.Gateway») ничего не раскрывает; кириллица (заголовки) — скрыть
                if (value.All(c => c < 128)) continue;
                replacement = "[скрыто]";
            }
            result = ReplaceWhole(result, value, replacement, ref count);
        }
        return (result, count);
    }

    /// <summary>Какие чувствительные строки остались в тексте (для проверки после дочистки) — сами строки, только локально.</summary>
    public List<string> FindLeaks(string text)
    {
        var found = new List<string>();
        foreach (var value in sensitive)
        {
            if (value.All(c => c < 128) && string.Equals(Text(value), value, StringComparison.Ordinal)) continue; // только общие слова
            var dummy = 0;
            if (!string.Equals(ReplaceWhole(text, value, "\u0000", ref dummy), text, StringComparison.Ordinal)) found.Add(value);
        }
        return found;
    }

    /// <summary>
    /// Замена целого слова или горба CamelCase без учёта регистра: «Policy» в «MyPolicyApi» заменяется,
    /// «rate» в «Generated» — нет (внутри горба).
    /// </summary>
    private static string ReplaceWhole(string text, string value, string replacement, ref int count)
    {
        var sb = new StringBuilder(text.Length);
        var start = 0;
        var local = 0;
        while (true)
        {
            var at = text.IndexOf(value, start, StringComparison.OrdinalIgnoreCase);
            if (at < 0) break;
            var end = at + value.Length;
            var before = at > 0 ? text[at - 1] : ' ';
            var after = end < text.Length ? text[end] : ' ';
            var first = text[at];
            var last = text[end - 1];
            var leftOk = !char.IsLetterOrDigit(before) || (char.IsLower(before) && char.IsUpper(first)) || (char.IsDigit(before) && char.IsLetter(first));
            var rightOk = !char.IsLetterOrDigit(after) || char.IsUpper(after) && !char.IsUpper(last) || char.IsDigit(after);
            if (leftOk && rightOk)
            {
                sb.Append(text, start, at - start).Append(replacement);
                local++;
            }
            else
            {
                sb.Append(text, start, end - start);
            }
            start = end;
        }
        if (local == 0) return text;
        sb.Append(text, start, text.Length - start);
        count += local;
        return sb.ToString();
    }

    private static bool IsGenericPhrase(string value) =>
        value.Split(' ', '.', '-', '_', '/').All(part => part.Length <= 2 || Generic.Contains(part) || part.All(char.IsDigit));

    // ================================================================== словари

    [GeneratedRegex(@"[A-Z]+(?=[A-Z][a-z])|[A-Z]?[a-z]+|[A-Z]+|\d+")]
    private static partial Regex Humps();

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9]*")]
    private static partial Regex Latin();

    /// <summary>Id правила: 2–6 заглавных букв и 3–4 цифры.</summary>
    [GeneratedRegex(@"^[A-Z]{2,6}\d{3,4}$")]
    private static partial Regex RuleId();

    [GeneratedRegex(@"\b(\d{1,3})\.(\d{1,3})\.(\d{1,3})\.(\d{1,3})\b")]
    private static partial Regex Ipv4();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")]
    private static partial Regex Guid();

    [GeneratedRegex(@"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}")]
    private static partial Regex Email();

    [GeneratedRegex(@"(?<scheme>[a-z][a-z0-9+.-]*)://[^/\s:@]+:[^/\s@]+@", RegexOptions.IgnoreCase)]
    private static partial Regex Credentials();

    [GeneratedRegex(@"\b(W|w)(\d{2,})(_)?")]
    private static partial Regex TokenPattern();

    /// <summary>Общие слова разработки и конфигурации: не несут сведений о предметной области — остаются как есть.</summary>
    internal static readonly HashSet<string> Generic = new(StringComparer.OrdinalIgnoreCase)
    {
        // слои и роли
        "api", "apis", "gateway", "gateways", "service", "services", "svc", "common", "core", "domain", "infrastructure", "infra",
        "application", "app", "apps", "contracts", "contract", "tests", "test", "unittests", "integrationtests", "unit", "integration",
        "functional", "e2e", "host", "hosts", "hosting", "worker", "workers", "web", "webapi", "client", "clients", "shared",
        "abstractions", "abstraction", "messages", "message", "messaging", "events", "event", "consumer", "consumers", "producer",
        "producers", "publisher", "publishers", "handler", "handlers", "command", "commands", "query", "queries", "request",
        "requests", "response", "responses", "dto", "dtos", "model", "models", "entity", "entities", "options", "settings", "config",
        "configs", "configuration", "context", "contexts", "data", "persistence", "repository", "repositories", "migrations",
        "migration", "grpc", "proxy", "admin", "bff", "frontend", "frontends", "backend", "internal", "external", "public", "private",
        "identity", "auth", "authentication", "authorization", "account", "accounts", "user", "users", "controller", "controllers",
        "endpoint", "endpoints", "extensions", "extension", "helpers", "helper", "utils", "util", "utilities", "tools", "tool", "sdk",
        "lib", "library", "libs", "libraries", "module", "modules", "feature", "features", "job", "jobs", "scheduler", "background",
        "cache", "caching", "storage", "search", "file", "files", "document", "documents", "report", "reports", "export", "import",
        "notification", "notifications", "sync", "async", "outbox", "inbox", "saga", "sagas", "workflow", "workflows", "state",
        "status", "health", "healthchecks", "metrics", "logging", "log", "logs", "telemetry", "tracing", "observability",
        "monitoring", "portal", "cabinet", "personal", "mobile", "desktop", "site", "landing", "dashboard", "console", "cli",
        "server", "runner", "agent", "daemon", "integrations", "adapter", "adapters", "connector", "connectors", "bus", "eventbus",
        "broker", "queue", "queues", "topic", "topics", "stream", "streams", "pipeline", "pipelines", "orchestrator", "registry",
        // глаголы и состояния событий
        "created", "updated", "deleted", "changed", "completed", "failed", "started", "finished", "cancelled", "canceled",
        "approved", "rejected", "requested", "received", "sent", "processed", "registered", "confirmed", "expired", "closed",
        "opened", "assigned", "added", "removed", "published", "submitted", "get", "post", "put", "patch", "delete", "head",
        "create", "update", "list", "details", "detail", "by", "id", "ids", "all", "new", "old", "main", "base", "default", "item",
        "items", "info", "summary", "search", "find", "send", "set", "add", "remove", "check", "validate", "process", "handle",
        // код и сборка
        "program", "startup", "appsettings", "development", "production", "staging", "local", "docker", "dockerfile", "compose",
        "k8s", "helm", "mock", "mocks", "fake", "fakes", "stub", "stubs", "abstract", "generated", "gen", "interface",
        "interfaces", "impl", "implementation", "factory", "builder", "provider", "providers", "manager", "managers", "processor",
        "validator", "validators", "mapper", "mappers", "mapping", "mappings", "profile", "profiles", "middleware", "filter",
        "filters", "attribute", "attributes", "exception", "exceptions", "error", "errors", "result", "results", "page", "pages",
        "component", "components", "view", "views", "store", "stores", "hooks", "hook", "router", "routes", "route", "routing",
        "layout", "layouts", "theme", "styles", "assets", "locales", "src", "dist", "packages", "package", "node", "modules",
        "react", "vue", "angular", "svelte", "next", "nest", "express", "fastify", "koa", "hono", "net", "dotnet", "aspnet",
        "aspnetcore", "microsoft", "system", "wolverine", "wolverinefx", "masstransit", "mediatr", "serilog", "swagger", "openapi",
        "yarp", "ocelot", "docs", "doc", "spec", "specs", "schema", "schemas", "types", "type", "enums", "enum", "constants",
        "resources", "resource", "cs", "csproj", "esproj", "slnx", "sln", "ts", "tsx", "js", "jsx", "json", "yaml", "yml", "md",
        "xml", "proto", "props", "targets", "editorconfig", "globalconfig", "readme", "index", "http", "https", "rest", "jwt",
        "token", "tokens", "oidc", "oauth", "oauth2", "openid", "saml", "sso", "login", "logout", "session", "sessions", "cookie",
        "cookies", "env", "environment", "variables", "secrets", "secret", "key", "keys", "value", "values", "version", "versions",
        // инфраструктура
        "postgres", "postgresql", "npgsql", "sql", "sqlserver", "mssql", "mysql", "oracle", "mongo", "mongodb", "redis", "kafka",
        "rabbit", "rabbitmq", "elastic", "elasticsearch", "opensearch", "kibana", "minio", "s3", "keycloak", "vault", "consul",
        "nginx", "envoy", "traefik", "clickhouse", "grafana", "prometheus", "jaeger", "zipkin", "seq", "sentry", "hangfire",
        "quartz", "efcore", "dapper", "linq", "entityframework", "entityframeworkcore", "dbcontext", "db", "database", "databases",
        "localhost", "example", "com", "org", "io", "ru", "by", "net", "www", "cdn", "dev", "prod", "stage", "test", "qa", "uat",
        // конфиг c4gen и его сообщения
        "elements", "owner", "uses", "match", "sections", "section", "types", "advanced", "naming", "strip", "prefixes", "prefix",
        "exclude", "projects", "project", "solutions", "solution", "analyzers", "analyzer", "quality", "rules", "rule", "ignore",
        "kind", "title", "technology", "description", "tags", "tag", "path", "folder", "scope", "perservice", "gatewaypattern",
        "container", "containers", "database", "actor", "inferred", "landscape", "relation", "relations", "via", "contracts",
        "provides", "requires", "units", "unit", "fragment", "fragments", "facts", "fact", "evidence", "uri", "url", "urls",
        "address", "addresses", "port", "ports", "cluster", "clusters", "upstream", "downstream", "catalog", "fetch", "axios",
        "orval", "nswag", "kiota", "refit", "httpclient", "typed", "named", "factory",
        // слова публичных API .NET и JS (NpgsqlDataSourceBuilder, IServiceCollection, IConnectionMultiplexer, PostgreSQL)
        "source", "sources", "collection", "collections", "connection", "connections", "multiplexer", "stack", "exchange",
        "postgre", "descriptor", "descriptors", "scope", "scoped", "singleton", "transient", "hosted", "configure", "use",
        "map", "minimal", "action", "actions", "func", "task", "tasks", "cancellation", "async", "await", "awaitable", "string",
        "int", "long", "bool", "guid", "date", "time", "datetime", "timestamp", "offset", "span", "memory", "buffer", "bytes",
        "byte", "array", "dictionary", "set", "pair", "tuple", "record", "class", "struct", "object", "dynamic", "generic",
        "client", "clients", "pool", "pooling", "retry", "timeout", "circuit", "breaker", "fallback",
        "serializer", "serialization", "json", "xml", "text", "encoding", "stream", "reader", "writer", "parser", "formatter",
        "converter", "converters", "binder", "binding", "model", "schema", "ef", "entity", "framework", "migrations", "seed",
        "seeding", "transaction", "transactions", "unit", "work", "outbox", "durable", "durability", "envelope", "envelopes",
        "listener", "listeners", "sender", "receiver", "subscription", "subscriptions", "subscriber", "subscribers", "partition",
        "partitions", "offset", "group", "groups", "cluster", "node", "nodes", "replica", "shard", "index", "indices", "mapping",
        "query", "filter", "sort", "paging", "page", "cursor", "lock", "locks", "semaphore", "mutex", "distributed", "local",
        "remote", "proxy", "reverse", "forwarder", "transform", "transforms", "destination", "destinations", "match",
        "health", "check", "checks", "probe", "ready", "readiness", "liveness", "startup", "shutdown", "lifetime", "environment",
        // служебные английские
        "the", "and", "of", "for", "to", "from", "in", "on", "with", "is", "at", "or", "not", "no", "yes", "true", "false",
        "null", "none", "any", "only", "other", "this", "that", "per", "via", "as", "if", "else", "when", "then",
    };

    /// <summary>Первые сегменты публичных пакетов NuGet — такие id не обезличиваются.</summary>
    private static readonly HashSet<string> PublicPackagePrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "System", "Npgsql", "WolverineFx", "Wolverine", "MassTransit", "Serilog", "OpenTelemetry", "Confluent",
        "StackExchange", "Polly", "FluentValidation", "MediatR", "AutoMapper", "Swashbuckle", "Grpc", "Google", "Yarp", "Ocelot",
        "Elastic", "Elasticsearch", "NEST", "Duende", "IdentityModel", "Hangfire", "Quartz", "Dapper", "Refit", "RestSharp",
        "Newtonsoft", "Mapster", "Scrutor", "Aspire", "Testcontainers", "xunit", "NUnit", "MSTest", "Moq", "NSubstitute", "Bogus",
        "SonarAnalyzer", "Roslynator", "StyleCop", "Meziantou", "Minio", "AWSSDK", "Azure", "Humanizer", "Marten", "Consul",
        "Steeltoe", "Hellang", "AspNetCore", "Pomelo", "Oracle", "MongoDB", "RabbitMQ", "NSwag", "coverlet", "FluentAssertions",
        "Shouldly", "AutoFixture", "Keycloak", "Ardalis", "CSharpFunctionalExtensions", "NodaTime", "CommunityToolkit",
        "MaterialDesignThemes", "Loretta", "BouncyCastle", "Portable", "JetBrains", "NuGet", "MailKit", "MimeKit", "Sentry",
        "prometheus", "App", "HealthChecks", "Rebus", "NServiceBus", "EFCore", "linq2db", "Z", "ClickHouse", "MySqlConnector",
        "Respawn", "WireMock", "Verify", "Riok", "Ulid", "Bunit", "Spectre", "CsvHelper", "ClosedXML", "EPPlus", "QuestPDF",
        "Swagger", "Asp", "Castle", "Autofac", "SimpleInjector", "Lamar", "JasperFx", "Weasel", "Polly.Contrib", "Medallion",
        "DistributedLock", "Nito", "Ben", "Scalar", "Mediator", "Carter", "FastEndpoints", "ErrorOr", "OneOf", "LanguageExt",
    };

    private static readonly HashSet<string> PublicNpmScopes = new(StringComparer.OrdinalIgnoreCase)
    {
        "angular", "tanstack", "mui", "reduxjs", "types", "emotion", "nestjs", "vue", "sveltejs", "hookform", "testing-library",
        "babel", "vitejs", "confluentinc", "clickhouse", "redis", "neondatabase", "hey-api", "openapitools", "microsoft", "azure",
        "aws-sdk", "apollo", "graphql-codegen", "radix-ui", "headlessui", "heroicons", "fortawesome", "fontsource", "storybook",
        "eslint", "typescript-eslint", "rollup", "swc", "esbuild", "playwright", "vitest", "jest", "nuxt", "remix-run", "next",
        "react-native", "react-navigation", "expo", "ant-design", "chakra-ui", "mantine", "tailwindcss", "trpc", "prisma",
        "sentry", "opentelemetry", "grpc", "bufbuild", "connectrpc", "keycloak", "react-keycloak", "fastify", "koa", "hono",
        "date-io", "floating-ui", "dnd-kit", "uiw", "codemirror", "monaco-editor", "likec4",
    };
}
