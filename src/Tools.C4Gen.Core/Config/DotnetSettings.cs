using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tools.C4Gen.Config;

/// <summary>
/// Настройки анализатора .NET в analyzers.dotnet.settings:
/// шаблоны HTTP-конфигов (httpConfigTemplates) и технические соглашения (advanced: events, httpClientMethods,
/// apiClientConfigs, featureFolders, gatewayPattern, crossServiceDetail, apiCatalog). Ядро хранит их разобранными
/// (<see cref="C4GenConfig.HttpConfigTemplates"/>, <see cref="C4GenConfig.Advanced"/>), в файл они пишутся только сюда.
/// </summary>
public static class DotnetSettings
{
    public const string Templates = "httpConfigTemplates";

    /// <summary>Ключи технических соглашений в настройках .NET (разбираются в <see cref="C4GenConfig.Advanced"/>).</summary>
    public static readonly string[] AdvancedKeys =
        ["events", "httpClientMethods", "apiClientConfigs", "featureFolders", "gatewayPattern", "crossServiceDetail", "apiCatalog"];

    /// <summary>analyzers.dotnet.settings → разобранные шаблоны и соглашения (чего нет в настройках — остаётся как было).</summary>
    public static void Read(JsonObject? settings, C4GenConfig config)
    {
        if (settings is null) return;
        try
        {
            if (settings[Templates] is JsonArray templates)
                config.HttpConfigTemplates = (templates.Deserialize<List<HttpConfigTemplate>>(C4GenConfig.JsonOptions) ?? new List<HttpConfigTemplate>())
                    .Where(t => t is not null && !string.IsNullOrWhiteSpace(t.Section)).ToList();

            var advanced = new JsonObject();
            foreach (var key in AdvancedKeys)
                if (settings[key] is { } value) advanced[key] = value.DeepClone();
            if (advanced.Count == 0) return;

            // поля, которых нет в настройках, — из текущих значений
            var current = JsonSerializer.SerializeToNode(config.Advanced, C4GenConfig.JsonOptions) as JsonObject ?? new JsonObject();
            foreach (var (key, value) in advanced.ToList())
            {
                advanced.Remove(key);
                current[key] = value;
            }
            config.Advanced = current.Deserialize<AdvancedConfig>(C4GenConfig.JsonOptions) ?? new AdvancedConfig();
            config.Advanced.Normalize();
        }
        catch (JsonException ex)
        {
            config.LoadNotes.Add($"analyzers.dotnet.settings: не разобрано ({ex.Message}) — взяты умолчания.");
        }
    }

    /// <summary>Отличия шаблонов и соглашений от умолчаний → analyzers.dotnet.settings (для миграции v1).</summary>
    public static void Write(C4GenConfig config, JsonObject settings)
    {
        if (config.HttpConfigTemplates.Count > 0)
            settings[Templates] = JsonSerializer.SerializeToNode(config.HttpConfigTemplates, C4GenConfig.JsonOptions);
        var current = JsonSerializer.SerializeToNode(config.Advanced, C4GenConfig.JsonOptions) as JsonObject;
        var defaults = JsonSerializer.SerializeToNode(new AdvancedConfig(), C4GenConfig.JsonOptions) as JsonObject;
        if (current is null || defaults is null) return;
        foreach (var key in AdvancedKeys)
            if (current[key] is { } value && !JsonNode.DeepEquals(value, defaults[key]))
                settings[key] = value.DeepClone();
    }
}
