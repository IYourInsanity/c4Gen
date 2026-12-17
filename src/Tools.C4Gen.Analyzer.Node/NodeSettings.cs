using System.Text.Json.Nodes;

namespace Tools.C4Gen.Analyzer.Node;

/// <summary>Настройки анализатора (analyzers.node.settings, схема — node.config.schema.json).</summary>
internal sealed record NodeSettings
{
    /// <summary>Каталоги endpoints по умолчанию: endpoints*.ts|js в любой папке приложения (не только src) и всё в src/api.</summary>
    public static readonly string[] DefaultEndpointFiles = ["**/endpoints*.ts", "**/endpoints*.js", "src/api/**/*.ts", "src/api/**/*.js"];

    /// <summary>Где искать package.json (маски от корня профиля или абсолютные пути). Пусто — весь профиль.</summary>
    public IReadOnlyList<string> Paths { get; init; } = [];
    /// <summary>Пропустить папки (маски путей от корня) или пакеты (маски имён).</summary>
    public IReadOnlyList<string> Exclude { get; init; } = [];
    /// <summary>Каталоги endpoints относительно папки приложения.</summary>
    public IReadOnlyList<string> EndpointFiles { get; init; } = DefaultEndpointFiles;
    /// <summary>Искать вызовы fetch/axios/HttpClient во всём коде приложения.</summary>
    public bool ScanCode { get; init; } = true;
    /// <summary>Имена HTTP-клиентов (маски): последний сегмент перед .get(…).</summary>
    public IReadOnlyList<string> Clients { get; init; } = CallScanner.DefaultClients;
    /// <summary>Конфиги генераторов клиентов по OpenAPI (маски имён файлов).</summary>
    public IReadOnlyList<string> ApiClientConfigs { get; init; } = SpecClients.DefaultConfigs;
    /// <summary>Node-сервисы (Express, NestJS…) — контейнеры с маршрутами. Нет — только фронты.</summary>
    public bool Services { get; init; } = true;

    public static NodeSettings From(JsonObject? json)
    {
        if (json is null) return new NodeSettings();
        var defaults = new NodeSettings();
        return new NodeSettings
        {
            Paths = Strings(json["paths"]) ?? defaults.Paths,
            Exclude = Strings(json["exclude"]) ?? defaults.Exclude,
            EndpointFiles = Strings(json["endpointFiles"]) ?? defaults.EndpointFiles,
            ScanCode = Bool(json["scanCode"]) ?? defaults.ScanCode,
            Clients = Strings(json["clients"]) ?? defaults.Clients,
            ApiClientConfigs = Strings(json["apiClientConfigs"]) ?? defaults.ApiClientConfigs,
            Services = Bool(json["services"]) ?? defaults.Services,
        };
    }

    private static List<string>? Strings(JsonNode? node) => node is JsonArray array
        ? array.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null).OfType<string>().Where(s => s.Length > 0).ToList()
        : null;

    private static bool? Bool(JsonNode? node) => node is JsonValue value && value.TryGetValue<bool>(out var b) ? b : null;
}
