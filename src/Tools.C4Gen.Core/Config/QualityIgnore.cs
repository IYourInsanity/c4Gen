using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tools.C4Gen.Config;

/// <summary>
/// Запись quality.ignore (v72, решение 19.12): строка «ID» / «ID:маска» или объект <c>{ "rule": "ID:маска", "reason": "почему" }</c>.
/// Пишется строкой, пока причины нет, и объектом — когда она есть: старые конфиги со строками остаются как были.
/// </summary>
[JsonConverter(typeof(QualityIgnoreConverter))]
public sealed class QualityIgnore
{
    [Description("Что не показывать: «ID» или «ID:маска» по объекту находки (сервис, проект, пакет). ID может быть маской: S*:*.Tests.")]
    public string Rule { get; set; } = "";

    [Description("Почему находка принята: видно в карточке находки и в отчёте ревью конфига. Пусто — запись пишется строкой.")]
    public string Reason { get; set; } = "";

    public QualityIgnore() { }

    public QualityIgnore(string rule, string? reason = null)
    {
        Rule = rule;
        Reason = reason ?? "";
    }

    public bool HasReason => !string.IsNullOrWhiteSpace(Reason);

    public static implicit operator QualityIgnore(string rule) => new(rule);

    public override string ToString() => HasReason ? $"{Rule} ({Reason})" : Rule;
}

/// <summary>Строка или объект с полями rule и reason; другое поле — ошибка (строгая загрузка конфига).</summary>
public sealed class QualityIgnoreConverter : JsonConverter<QualityIgnore>
{
    public override QualityIgnore Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String) return new QualityIgnore(reader.GetString() ?? "");
        if (reader.TokenType != JsonTokenType.StartObject)
            throw new JsonException("Запись quality.ignore — строка «ID:маска» или объект { \"rule\", \"reason\" }.");

        string? rule = null;
        string? reason = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                if (string.IsNullOrWhiteSpace(rule))
                    throw new JsonException("В записи quality.ignore нет поля «rule»: какую находку не показывать (ID или ID:маска).");
                return new QualityIgnore(rule, reason);
            }
            if (reader.TokenType != JsonTokenType.PropertyName) throw new JsonException("Ожидалось поле записи quality.ignore.");
            var name = reader.GetString() ?? "";
            reader.Read();
            if (string.Equals(name, "rule", StringComparison.OrdinalIgnoreCase)) rule = Text(ref reader, name);
            else if (string.Equals(name, "reason", StringComparison.OrdinalIgnoreCase)) reason = Text(ref reader, name);
            else throw new JsonException($"The JSON property '{name}' could not be mapped: у записи quality.ignore есть только rule и reason.");
        }
        throw new JsonException("Запись quality.ignore не закрыта.");
    }

    private static string? Text(ref Utf8JsonReader reader, string name) => reader.TokenType switch
    {
        JsonTokenType.String => reader.GetString(),
        JsonTokenType.Null => null,
        _ => throw new JsonException($"Поле «{name}» записи quality.ignore — строка."),
    };

    public override void Write(Utf8JsonWriter writer, QualityIgnore value, JsonSerializerOptions options)
    {
        if (!value.HasReason)
        {
            writer.WriteStringValue(value.Rule);
            return;
        }
        writer.WriteStartObject();
        writer.WriteString("rule", value.Rule);
        writer.WriteString("reason", value.Reason);
        writer.WriteEndObject();
    }
}
