using Tools.C4Gen.Util;

namespace Tools.C4Gen.Config;

public enum ResourceKind
{
    Database,
    Cache,
    Queue,
    Search,
    Storage,
    Identity,
    External,
    Actor,
}

/// <summary>Ресурс после слияния встроенного каталога и c4gen.json — с разобранными перечислениями.</summary>
public sealed class Resource
{
    public required string Id { get; init; }
    public required ResourceKind Kind { get; init; }
    public required bool External { get; init; }
    public required bool PerService { get; init; }
    public required string Title { get; init; }
    public string? Description { get; init; }
    public string? Technology { get; init; }
    public required MatchConfig Match { get; init; }

    /// <summary>
    /// Способы поиска записи реестра (пакет, код, секция; без «проект»). Сопоставляет движок по контейнеру: пакет и код — в проекте
    /// сервиса или с deep во всех подключённых; секция — по фактам разбора конфигов. Встроенный ресурс — пусто (признаки в <see cref="Match"/>).
    /// </summary>
    public IReadOnlyList<ResourceFind> Finds { get; init; } = [];

    public IReadOnlyList<string> Uses { get; init; } = [];

    /// <summary>Подпись связи из uses к элементу: своя подпись ссылки, иначе по умолчанию (актор — «работает через», иначе «вызывает»).</summary>
    public string UseTitle(string reference) =>
        UseTitles.TryGetValue(reference, out var title) && !string.IsNullOrWhiteSpace(title) ? title
        : Kind == ResourceKind.Actor ? "работает через" : "вызывает";

    /// <summary>Как ресурс называется в сообщениях: actors[id] у актора, elements[id] у остальных.</summary>
    public string ConfigLabel => (Kind == ResourceKind.Actor ? "actors" : "elements") + $"[{Id}]";
    /// <summary>Подписи отдельных связей из <see cref="Uses"/> (по ссылке).</summary>
    public IReadOnlyDictionary<string, string> UseTitles { get; init; } = new Dictionary<string, string>();
    public IReadOnlyList<string> Tags { get; init; } = [];
    /// <summary>Задан пользователем (не только встроенный каталог).</summary>
    public bool FromConfig { get; init; }
    /// <summary>Выключенный ресурс узнаётся, но на схему не попадает вместе со своими связями.</summary>
    public bool Enabled { get; init; } = true;
    /// <summary>Вид из справочника, как записан в конфиге (свой вид — его id; поведение — по <see cref="Kind"/>).</summary>
    public string? KindId { get; init; }
    public string? DiagramKind { get; init; }

    /// <summary>Вид элемента LikeC4.</summary>
    public string ElementKind => Kind switch
    {
        ResourceKind.Database => "database",
        ResourceKind.Cache => "cache",
        ResourceKind.Queue => "queue",
        ResourceKind.Search => "database",
        ResourceKind.Storage => "storage",
        ResourceKind.Identity => "identity",
        ResourceKind.Actor => "actor",
        _ => "external_system",
    };
}

/// <summary>
/// Встроенный каталог ресурсов (в том же формате, что и c4gen.json) + слияние с пользовательскими записями.
/// Запись с тем же id дополняет встроенную: match объединяется, остальные поля перекрываются.
/// </summary>
public static class ResourceCatalog
{
    public static IReadOnlyList<ResourceConfig> Defaults =>
    [
        R("postgres", "database", "PostgreSQL",
            packages: ["Npgsql*", "npm:pg", "npm:postgres", "npm:pg-promise", "npm:@neondatabase/serverless"],
            types: ["NpgsqlConnection", "NpgsqlDataSource", "NpgsqlDataSourceBuilder", "UseNpgsql", "AddNpgsqlDataSource"],
            sections: ["Postgres*", "Npgsql*"],
            images: ["postgres*", "*/postgres*"]),
        R("sqlserver", "database", "MS SQL Server",
            packages: ["Microsoft.EntityFrameworkCore.SqlServer", "Microsoft.Data.SqlClient", "System.Data.SqlClient", "npm:mssql", "npm:tedious"],
            types: ["SqlConnection", "UseSqlServer"],
            images: ["mcr.microsoft.com/mssql*"]),
        R("oracle", "database", "Oracle", packages: ["Oracle.ManagedDataAccess*", "Oracle.EntityFrameworkCore", "npm:oracledb"]),
        R("mysql", "database", "MySQL", packages: ["Pomelo.EntityFrameworkCore.MySql", "MySqlConnector", "npm:mysql2", "npm:mysql"], images: ["mysql*", "mariadb*"]),
        R("mongodb", "database", "MongoDB", packages: ["MongoDB.Driver", "MongoDB.EntityFrameworkCore", "npm:mongodb", "npm:mongoose"], types: ["MongoClient", "IMongoDatabase"], images: ["mongo*"]),
        R("clickhouse", "database", "ClickHouse", packages: ["ClickHouse*", "npm:@clickhouse/client"], images: ["clickhouse*", "*/clickhouse*"]),
        R("redis", "cache", "Redis",
            packages: ["StackExchange.Redis", "Microsoft.Extensions.Caching.StackExchangeRedis", "npm:ioredis", "npm:redis", "npm:@redis/client"],
            types: ["ConnectionMultiplexer", "IConnectionMultiplexer", "AddStackExchangeRedisCache"],
            sections: ["Redis*"],
            images: ["redis*", "*/redis*"]),
        R("kafka", "queue", "Kafka",
            packages: ["WolverineFx.Kafka", "MassTransit.Kafka", "Confluent.Kafka", "npm:kafkajs", "npm:@confluentinc/kafka-javascript"],
            sections: ["Kafka*"],
            images: ["*kafka*"]),
        R("rabbitmq", "queue", "RabbitMQ",
            packages: ["WolverineFx.RabbitMQ", "MassTransit.RabbitMQ", "RabbitMQ.Client", "npm:amqplib", "npm:amqp-connection-manager"],
            sections: ["Rabbit*"],
            images: ["rabbitmq*"]),
        R("azure_service_bus", "queue", "Azure Service Bus",
            packages: ["WolverineFx.AzureServiceBus", "MassTransit.Azure.ServiceBus.Core", "Azure.Messaging.ServiceBus", "npm:@azure/service-bus"]),
        R("elasticsearch", "search", "Elasticsearch",
            packages: ["Elastic.Clients.Elasticsearch", "NEST", "npm:@elastic/elasticsearch"],
            types: ["ElasticsearchClient", "ElasticsearchClientSettings", "IElasticClient", "ElasticClient"],
            sections: ["Elastic*"],
            routes: ["Elastic*"],
            images: ["*elasticsearch*"]),
        R("opensearch", "search", "OpenSearch", packages: ["OpenSearch.Client", "npm:@opensearch-project/opensearch"], types: ["IOpenSearchClient"], sections: ["OpenSearch*"], images: ["*opensearch*"]),
        R("keycloak", "identity", "Keycloak",
            packages: ["Keycloak.AuthServices*", "Keycloak.Net*", "FS.Keycloak.RestApiClient", "keycloak-js", "@react-keycloak/*", "npm:keycloak-connect", "npm:@keycloak/keycloak-admin-client"],
            types: ["AddKeycloakWebApiAuthentication", "AddKeycloakWebApi", "AddKeycloakAuthorization", "AddKeycloakWebAppAuthentication"],
            sections: ["Keycloak*"],
            urls: ["*/realms/*"],
            routes: ["Keycloak*"],
            images: ["*keycloak*"]),
        R("oidc", "identity", "OIDC provider", packages: ["oidc-client-ts", "react-oidc-context", "npm:openid-client", "npm:oidc-client", "npm:angular-auth-oidc-client"]),
        R("minio", "storage", "MinIO", packages: ["Minio", "npm:minio"], types: ["IMinioClient"], sections: ["Minio*"], images: ["minio*", "*/minio*"]),
        R("s3", "storage", "S3", packages: ["AWSSDK.S3", "npm:@aws-sdk/client-s3"], types: ["IAmazonS3"]),
    ];

    private static ResourceConfig R(string id, string kind, string title,
        List<string>? packages = null, List<string>? types = null, List<string>? sections = null,
        List<string>? urls = null, List<string>? routes = null, List<string>? images = null) => new()
    {
        Id = id,
        Kind = kind,
        Title = title,
        Technology = title,
        Match = new MatchConfig
        {
            Packages = packages ?? [],
            Types = types ?? [],
            Sections = sections ?? [],
            Urls = urls ?? [],
            Routes = routes ?? [],
            Images = images ?? [],
        },
    };

    /// <summary>Встроенный каталог + записи пользователя. Ошибки значений — в warnings.</summary>
    /// <summary>Встроенный ресурс той же технологии, что и пользовательский (по технологии, заголовку, id без _resource) и того же вида.</summary>
    internal static string? SameAsDefault(ResourceConfig u, Dictionary<string, (ResourceConfig Config, bool FromConfig)> merged,
        HashSet<string> userIds)
    {
        static string Key(string? value) => new((value ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        var stem = u.Id.EndsWith("_resource", StringComparison.OrdinalIgnoreCase) ? u.Id[..^9] : u.Id;
        var keys = new[] { Key(stem), Key(u.Title), Key(u.Technology) }.Where(k => k.Length >= 2).Distinct().ToList();
        var defaults = merged.Values.Where(x => !x.FromConfig && !userIds.Contains(x.Config.Id))
            .Where(x => u.Kind is null || string.Equals(u.Kind, x.Config.Kind, StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Config)
            .ToList();
        foreach (var key in keys)
        {
            var exact = defaults.FirstOrDefault(d => Key(d.Id) == key || Key(d.Title) == key);
            if (exact is not null) return exact.Id;
        }
        foreach (var key in keys.Where(k => k.Length >= 4))
        {
            var prefix = defaults.Where(d => Key(d.Id).StartsWith(key, StringComparison.Ordinal) || Key(d.Title).StartsWith(key, StringComparison.Ordinal)).ToList();
            if (prefix.Count == 1) return prefix[0].Id;
        }
        return null;
    }

    /// <summary>Поля пользователя поверх встроенных (match уже объединён в b).</summary>
    private static ResourceConfig Overlay(ResourceConfig b, ResourceConfig u, string id) => new()
    {
        Id = id,
        Enabled = u.Enabled,
        Kind = u.Kind ?? b.Kind,
        Owner = u.Owner ?? b.Owner,
        Scope = u.Scope ?? b.Scope,
        Title = u.Title ?? b.Title,
        Description = u.Description ?? b.Description,
        Technology = u.Technology ?? b.Technology,
        Match = b.Match,
        Find = u.Find,
        Uses = u.Uses.Count > 0 ? u.Uses : b.Uses,
        UseTitles = u.Uses.Count > 0 ? u.UseTitles : b.UseTitles,
        Tags = b.Tags.Union(u.Tags, StringComparer.OrdinalIgnoreCase).ToList(),
    };

    /// <param name="kinds">Справочник видов (встроенные + свои); null — только встроенные.</param>
    public static List<Resource> Build(IEnumerable<ResourceConfig> user, List<string> warnings, IReadOnlyList<ResourceKindDef>? kinds = null)
    {
        var merged = new Dictionary<string, (ResourceConfig Config, bool FromConfig)>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in Defaults) merged[d.Id] = (d, false);

        // признаки пользователя: старый match + способы поиска; если способы заданы, у встроенного они заменяют его признаки
        static void Apply(ResourceConfig builtIn, ResourceConfig u)
        {
            var match = u.EffectiveMatch();
            if (u.Find.Count > 0) builtIn.Match = match;
            else builtIn.Match.MergeFrom(match);
        }

        var userList = user.Select(u =>
        {
            // способы поиска разложены в match один раз — дальше движок видит только match
            if (u.Find.Count == 0) return u;
            return new ResourceConfig
            {
                Id = u.Id, Enabled = u.Enabled, Kind = u.Kind, Owner = u.Owner, Scope = u.Scope, Title = u.Title, Description = u.Description,
                Technology = u.Technology, Find = u.Find, Match = u.EffectiveMatch(), Uses = u.Uses, UseTitles = u.UseTitles, Tags = u.Tags,
            };
        }).ToList();
        var userIds = new HashSet<string>(userList.Select(u => u.Id), StringComparer.OrdinalIgnoreCase);
        foreach (var u in userList)
        {
            // своя запись под другим id для той же технологии (redis_resource ↔ redis): встроенная вливается в неё,
            // иначе на схеме два Redis, а адресаты вызовов неоднозначны
            if (!merged.ContainsKey(u.Id) && SameAsDefault(u, merged, userIds) is { } twin)
            {
                var d = merged[twin].Config;
                merged.Remove(twin);
                Apply(d, u);
                merged[u.Id] = (Overlay(d, u, u.Id), true);
                warnings.Add($"elements[{u.Id}] объединён со встроенным ресурсом {twin} (та же технология): признаки каталога теперь ведут к нему.");
                continue;
            }
            if (!merged.TryGetValue(u.Id, out var existing))
            {
                merged[u.Id] = (u, true);
                continue;
            }

            var b = existing.Config;
            Apply(b, u);
            merged[u.Id] = (new ResourceConfig
            {
                Id = b.Id,
                Enabled = u.Enabled,
                Kind = u.Kind ?? b.Kind,
                Owner = u.Owner ?? b.Owner,
                Scope = u.Scope ?? b.Scope,
                Title = u.Title ?? b.Title,
                Description = u.Description ?? b.Description,
                Technology = u.Technology ?? b.Technology,
                Match = b.Match,
                Find = u.Find,
                Uses = u.Uses.Count > 0 ? u.Uses : b.Uses,
                UseTitles = u.Uses.Count > 0 ? u.UseTitles : b.UseTitles,
                Tags = b.Tags.Union(u.Tags, StringComparer.OrdinalIgnoreCase).ToList(),
            }, true);
        }

        var result = new List<Resource>();
        foreach (var (config, fromConfig) in merged.Values)
        {
            // свой вид из справочника → встроенный, на который он опирается
            var definition = (kinds ?? ResourceKinds.BuiltIn).FirstOrDefault(x =>
                string.Equals(x.Id, config.Kind?.Trim(), StringComparison.OrdinalIgnoreCase));
            var baseKind = definition?.Base ?? config.Kind;
            if (!TryParseKind(baseKind, out var kind))
            {
                warnings.Add($"elements[{config.Id}]: неизвестный kind '{config.Kind}' (нет в справочнике «Виды ресурсов»), считаю external.");
                kind = ResourceKind.External;
            }


            var external = config.Owner?.Trim().ToLowerInvariant() switch
            {
                "external" => true,
                "internal" => false,
                null or "" => kind is ResourceKind.External or ResourceKind.Actor,
                var other => Warn(warnings, $"elements[{config.Id}]: boundary '{other}' — ожидается internal или external.", kind == ResourceKind.External),
            };

            var perService = config.Scope?.Trim().ToLowerInvariant() switch
            {
                "perservice" => true,
                "shared" => false,
                null or "" => kind == ResourceKind.Database,
                var other => Warn(warnings, $"elements[{config.Id}]: scope '{other}' — ожидается shared или perService.", kind == ResourceKind.Database),
            };

            result.Add(new Resource
            {
                Id = config.Id,
                Kind = kind,
                External = external,
                PerService = perService,
                Title = config.Title ?? config.Id,
                Description = config.Description,
                Technology = config.Technology,
                Match = config.Match,
                Finds = config.Find.Where(f => f.By != ResourceFind.Project).ToList(),
                Uses = config.Uses,
                UseTitles = config.UseTitles ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                // свой вид — тегом на схеме: его видно и по нему можно стилизовать
                Tags = config.Tags,
                DiagramKind = definition is { BuiltIn: false } ? Ids.ToId(definition.Id) : null,
                FromConfig = fromConfig,
                Enabled = config.Enabled,
                KindId = config.Kind,
            });
        }
        return result.OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
    }

    private static bool Warn(List<string> warnings, string message, bool fallback)
    {
        warnings.Add(message);
        return fallback;
    }

    public static bool TryParseKind(string? value, out ResourceKind kind)
    {
        kind = ResourceKind.External;
        if (string.IsNullOrWhiteSpace(value)) return true;
        // Enum.TryParse принимает и числа («3») — их видом не считаем
        return !value.Trim().All(char.IsDigit) && Enum.TryParse(value.Trim(), ignoreCase: true, out kind);
    }

    /// <summary>Пакет: точно, префикс через точку (Npgsql → Npgsql.EntityFrameworkCore…) или маска.</summary>
    /// <remarks>«npm:pg» — только npm-пакет (у NuGet может быть пакет с тем же именем); без префикса — любой.</remarks>
    public static bool PackageMatches(string package, string pattern)
    {
        var isNpm = package.StartsWith("npm:", StringComparison.Ordinal);
        if (pattern.StartsWith("npm:", StringComparison.Ordinal))
        {
            if (!isNpm) return false;
            pattern = pattern[4..];
        }
        var name = isNpm ? package[4..] : package;
        return pattern.Contains('*') || pattern.Contains('?')
            ? Glob.IsMatch(name, pattern)
            : name.Equals(pattern, StringComparison.OrdinalIgnoreCase) || name.StartsWith(pattern + ".", StringComparison.OrdinalIgnoreCase);
    }
}
