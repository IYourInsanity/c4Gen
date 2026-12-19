using System.Text.Json;
using Tools.C4Gen.Config;
using Xunit;

namespace Tools.C4Gen.Tests;

/// <summary>
/// quality.ignore с причиной (v72, решение 19.12): запись — строка или { "rule", "reason" }; без причины пишется строкой,
/// старые конфиги со строками читаются как были; лишнее поле объекта — ошибка с путём.
/// </summary>
public sealed class QualityIgnoreTests
{
    private static readonly string Dir = Fixture.Path("Acme");

    private static C4GenConfig Parse(string quality) =>
        C4GenConfig.Parse($$"""{ "name": "Acme", "quality": {{quality}} }""", Dir);

    [Fact]
    public void Strings_and_objects_are_read_side_by_side()
    {
        var config = Parse("""
            { "ignore": [
                "MSG002:*Audit*",
                { "rule": "ARCH001:Payments", "reason": "цикл уйдёт с переходом на события" },  // объект с причиной
                { "rule": "S*:*.Tests" }
            ] }
            """);

        var ignore = config.Quality.Ignore;
        Assert.Equal(3, ignore.Count);
        Assert.Equal("MSG002:*Audit*", ignore[0].Rule);
        Assert.False(ignore[0].HasReason);
        Assert.Equal("ARCH001:Payments", ignore[1].Rule);
        Assert.Equal("цикл уйдёт с переходом на события", ignore[1].Reason);
        Assert.Equal("S*:*.Tests", ignore[2].Rule);
        Assert.False(ignore[2].HasReason);
    }

    [Fact]
    public void Entry_without_reason_is_written_as_a_string()
    {
        var config = C4GenConfig.Default(Dir);
        config.Quality.Ignore.Add("MSG002:*Audit*");
        config.Quality.Ignore.Add(new QualityIgnore("ARCH001:Payments", "цикл уйдёт"));
        config.Quality.Ignore.Add(new QualityIgnore("S*:*.Tests", "  "));

        using var doc = JsonDocument.Parse(config.SerializeMinimal());
        var ignore = doc.RootElement.GetProperty("quality").GetProperty("ignore");
        Assert.Equal(JsonValueKind.String, ignore[0].ValueKind);
        Assert.Equal("MSG002:*Audit*", ignore[0].GetString());
        Assert.Equal(JsonValueKind.Object, ignore[1].ValueKind);
        Assert.Equal("ARCH001:Payments", ignore[1].GetProperty("rule").GetString());
        Assert.Equal("цикл уйдёт", ignore[1].GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.String, ignore[2].ValueKind);

        // и читается обратно тем же
        var back = C4GenConfig.Parse(config.SerializeMinimal(), Dir).Quality.Ignore;
        Assert.Equal(new[] { "MSG002:*Audit*", "ARCH001:Payments", "S*:*.Tests" }, back.Select(x => x.Rule).ToArray());
        Assert.Equal("цикл уйдёт", back[1].Reason);
    }

    [Fact]
    public void Unknown_field_of_an_entry_is_an_error_with_path()
    {
        var ex = Assert.Throws<JsonException>(() => Parse("""{ "ignore": [ "MSG002", { "rule": "ARCH001", "why": "x" } ] }"""));
        Assert.Contains("why", ex.Message);
        Assert.StartsWith("$.quality.ignore[1]", ex.Path);
    }

    [Fact]
    public void Entry_without_rule_or_of_wrong_type_is_an_error()
    {
        var noRule = Assert.Throws<JsonException>(() => Parse("""{ "ignore": [ { "reason": "x" } ] }"""));
        Assert.Contains("rule", noRule.Message);
        Assert.StartsWith("$.quality.ignore[0]", noRule.Path);

        var number = Assert.Throws<JsonException>(() => Parse("""{ "ignore": [ 42 ] }"""));
        Assert.Contains("quality.ignore", number.Message);
    }

    [Fact]
    public void Adding_a_reason_saves_jsonc_in_place()
    {
        const string text = """
            {
              "name": "Acme",
              // качество
              "quality": {
                "ignore": ["MSG002:*Audit*"]   // аудит — отдельная БД
              }
            }

            """;
        var config = C4GenConfig.Parse(text, Dir);
        config.Quality.Ignore.Add(new QualityIgnore("ARCH001:Payments", "цикл уйдёт"));
        config.Normalize(Dir);
        var result = ConfigFile.Render(text, config);

        Assert.True(result.Ok, result.Error);
        Assert.Contains("// качество", result.Text);
        Assert.Contains("// аудит — отдельная БД", result.Text);
        Assert.Contains("\"MSG002:*Audit*\"", result.Text);
        Assert.Contains("{ \"rule\": \"ARCH001:Payments\", \"reason\": \"цикл уйдёт\" }", result.Text);
        var back = C4GenConfig.Parse(result.Text, Dir).Quality.Ignore;
        Assert.Equal(2, back.Count);
        Assert.Equal("цикл уйдёт", back[1].Reason);
    }

    [Fact]
    public void Schema_describes_string_or_object()
    {
        using var doc = JsonDocument.Parse(ConfigSchema.Generate());
        var text = doc.RootElement.ToString();
        Assert.Contains("\"oneOf\"", text);
        Assert.Contains("\"reason\"", text);
    }
}
