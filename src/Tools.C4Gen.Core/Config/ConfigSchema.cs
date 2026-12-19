using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Schema;
using System.Text.Json.Serialization.Metadata;

namespace Tools.C4Gen.Config;

/// <summary>
/// JSON Schema для c4gen.json из самих классов конфига: [Description] → description, [Category] → x-category
/// (по нему Desktop группирует поля). Редактор (VS Code, Rider) даёт подсказки по "$schema": "./c4gen.schema.json".
/// </summary>
public static class ConfigSchema
{
    public static string Generate()
    {
        var options = new JsonSerializerOptions(C4GenConfig.JsonOptions) { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
        var exporter = new JsonSchemaExporterOptions
        {
            TreatNullObliviousAsNonNullable = true,
            TransformSchemaNode = (context, schema) =>
            {
                if (context.TypeInfo.Type == typeof(QualityIgnore) && context.PropertyInfo is null) return QualityIgnoreSchema();
                if (schema is not JsonObject obj) return schema;
                // тип со своим конвертером экспортёр описывает как «что угодно» — записи quality.ignore описываются здесь
                if (context.PropertyInfo is { DeclaringType: var owner, Name: "ignore" } && owner == typeof(QualityConfig))
                    obj["items"] = QualityIgnoreSchema();
                ICustomAttributeProvider? provider = context.PropertyInfo is not null
                    ? context.PropertyInfo.AttributeProvider
                    : context.TypeInfo.Type;
                var description = provider?.GetCustomAttributes(typeof(DescriptionAttribute), inherit: false)
                    .OfType<DescriptionAttribute>().FirstOrDefault()?.Description;
                var category = provider?.GetCustomAttributes(typeof(CategoryAttribute), inherit: false)
                    .OfType<CategoryAttribute>().FirstOrDefault()?.Category;
                if (!string.IsNullOrWhiteSpace(description) && !obj.ContainsKey("description")) obj["description"] = description;
                if (!string.IsNullOrWhiteSpace(category)) obj["x-category"] = category;
                return obj;
            },
        };

        var node = JsonSchemaExporter.GetJsonSchemaAsNode(options, typeof(C4GenConfig), exporter);
        if (node is JsonObject root)
        {
            var ordered = new JsonObject
            {
                ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
                ["title"] = "c4gen.json",
            };
            foreach (var (key, value) in root.ToList())
            {
                root.Remove(key);
                ordered[key] = value;
            }
            node = ordered;
        }
        return node.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = C4GenConfig.JsonOptions.Encoder });
    }

    /// <summary>Запись quality.ignore пишется своим конвертером: строка или { rule, reason } — экспортёр сам этого не видит.</summary>
    private static JsonObject QualityIgnoreSchema() => new()
    {
        ["description"] = "«ID» или «ID:маска»; с причиной — { \"rule\", \"reason\" }.",
        ["oneOf"] = new JsonArray(
            new JsonObject { ["type"] = "string" },
            new JsonObject
            {
                ["type"] = "object",
                ["properties"] = new JsonObject
                {
                    ["rule"] = new JsonObject { ["type"] = "string", ["description"] = "ID или ID:маска по объекту находки." },
                    ["reason"] = new JsonObject { ["type"] = "string", ["description"] = "Почему находка принята." },
                },
                ["required"] = new JsonArray("rule"),
                ["additionalProperties"] = false,
            }),
    };
}
