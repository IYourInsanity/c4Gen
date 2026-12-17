using System.Text.Json;
using Tools.C4Gen.Config;

namespace Tools.C4Gen.Tests;

/// <summary>
/// Формат c4gen.json — все места сразу и замена по подсказкам (0.7.29). Загрузка остаётся строгой (первое место),
/// проверка находит все; замена меняет только выбранные места текста. Без SDK.
/// </summary>
public class ConfigCheckTests
{
    private const string OldConfig = """
        {
          "nmae": "Acme",
          "resources": [ { "id": "seq" } ],
          "systems": [ { "id": "internal", "solutions": [ "A.slnx" ] } ],
          "elements": [
            { "type": "service", "id": "payments", "find": [
              { "by": "address", "value": "payments-api" },
              { "by": "route", "value": "PaymentsApi" } ] },
            { "type": "resource", "id": "redis", "kind": "cache", "find": [
              { "by": "image", "value": "redis*" },
              { "by": "section", "value": "Redis*" } ] }
          ]
        }
        """;

    private static int LineOf(string text, string fragment) => text[..text.IndexOf(fragment, StringComparison.Ordinal)].Count(c => c == '\n') + 1;

    [Fact]
    public void All_places_are_listed_while_loading_stops_at_the_first()
    {
        Assert.ThrowsAny<JsonException>(() => C4GenConfig.Parse(OldConfig, "/x"));

        var check = ConfigFormat.Check(OldConfig, "/x");
        Assert.False(check.Ok);
        Assert.Equal(new[]
        {
            "$.nmae", "$.resources", "$.systems[0].solutions",
            "$.elements[0].find[0]", "$.elements[0].find[1]", "$.elements[1].find[0]", "$.elements[1].find[1]",
        }, check.Problems.Select(p => p.Path).ToArray());
        Assert.Equal(5, check.Fixable);                         // опечатка и четыре способа; старые разделы — только подсказка
        Assert.Null(check.Problems.Single(p => p.Path == "$.resources").Fix);
        Assert.Contains("elements[]", check.Problems.Single(p => p.Path == "$.resources").Hint);

        var address = check.Problems.Single(p => p.Group == "address");
        Assert.Equal(LineOf(OldConfig, "{ \"by\": \"address\""), address.Line);
        Assert.Equal("""{ "by": "address", "value": "payments-api" }""", address.Fix!.Before);
        Assert.Equal("""{ "by": "section", "path": "**", "value": "*payments-api*" }""", address.Fix.After);
        Assert.Equal("""{ "by": "code", "value": "PaymentsApi" }""", check.Problems.Single(p => p.Group == "route").Fix!.After);
        Assert.Equal(ConfigFixKind.Remove, check.Problems.Single(p => p.Group == "image").Fix!.Kind);
        Assert.Equal("""{ "by": "section", "path": "Redis*" }""", check.Problems.Single(p => p.Group == "section без path").Fix!.After);
        Assert.Equal("\"name\"", check.Problems.Single(p => p.Path == "$.nmae").Fix!.After);
    }

    [Fact]
    public void Chosen_fixes_change_only_their_places_and_keep_comments()
    {
        const string json = """
            {
              // рабочий конфиг
              "nmae": "Acme",
              "elements": [
                { "type": "service", "id": "payments", "find": [
                  { "by": "address", "value": "payments-api" }, // адрес в чужих конфигах
                  { "by": "route", "value": "PaymentsApi" } ] },
                { "type": "resource", "id": "redis", "kind": "cache", "find": [
                  { "by": "image", "value": "redis*" },
                  { "by": "section", "value": "Redis*" },
                  { "by": "type", "value": "UseRedis", "deep": true } ] }
              ],
              "actors": [ { "id": "client", "uses": [ "payments" ] } ]
            }
            """;
        var check = ConfigFormat.Check(json, "/x");
        Assert.Equal(7, check.Problems.Count);
        Assert.Equal(7, check.Fixable);

        var (fixedJson, applied) = ConfigFormat.Apply(json, check.Problems);
        Assert.Equal(7, applied);
        Assert.Contains("// рабочий конфиг", fixedJson);
        Assert.Contains("// адрес в чужих конфигах", fixedJson);
        Assert.DoesNotContain("image", fixedJson);

        var config = C4GenConfig.Parse(fixedJson, "/x");
        Assert.Equal("Acme", config.Name);
        var payments = config.Elements[0].Find;
        Assert.Equal((ResourceFind.Section, "**", "*payments-api*"), (payments[0].By, payments[0].Path, payments[0].Value));
        Assert.Equal((ResourceFind.Code, "PaymentsApi"), (payments[1].By, payments[1].Value));
        var redis = config.Elements[1].Find;
        Assert.Equal(2, redis.Count);
        Assert.Equal((ResourceFind.Section, "Redis*"), (redis[0].By, redis[0].Path));
        Assert.Equal((ResourceFind.Code, "UseRedis", true), (redis[1].By, redis[1].Value, redis[1].Deep));
        Assert.Equal("payments", config.Actors.Single().Uses.Single().To);
        Assert.True(ConfigFormat.Check(fixedJson, "/x").Ok);
    }

    [Fact]
    public void Unchosen_places_stay_as_they_were()
    {
        var check = ConfigFormat.Check(OldConfig, "/x");
        var (json, applied) = ConfigFormat.Apply(OldConfig, check.Problems.Where(p => p.Group == "address"));
        Assert.Equal(1, applied);
        Assert.Contains("\"route\"", json);
        Assert.Contains("\"nmae\"", json);
        var left = ConfigFormat.Check(json, "/x");
        Assert.Equal(check.Problems.Count - 1, left.Problems.Count);
        Assert.DoesNotContain(left.Problems, p => p.Group == "address");
    }

    [Fact]
    public void Acme_fixture_is_in_format_and_its_old_address_is_replaced_by_section()
    {
        var path = Path.Combine(Fixture.Path("Acme"), "c4gen.json");
        var text = File.ReadAllText(path);
        var check = ConfigFormat.Check(text, Fixture.Path("Acme"));
        Assert.True(check.Ok, check.ToText(path));
        Assert.Empty(check.Notes);

        var old = text.Replace("""{ "by": "section", "path": "ExternalHttp:Routes:*:Address", "value": "*scoring.partner.example*" }""",
            """{ "by": "address", "value": "scoring.partner.example" }""");
        Assert.NotEqual(text, old);
        var problem = Assert.Single(ConfigFormat.Check(old, Fixture.Path("Acme")).Problems);
        Assert.Equal("$.elements[1].find[0]", problem.Path);
        Assert.Equal(LineOf(old, "\"id\": \"scoring\""), problem.Line);
        Assert.StartsWith("c4gen.json не загрузился: elements[1].find[0] · строка", ConfigFormat.Check(old, Fixture.Path("Acme")).Summary());

        var (json, _) = ConfigFormat.Apply(old, [problem]);
        var scoring = C4GenConfig.Parse(json, Fixture.Path("Acme")).Elements.Single(e => e.Id == "scoring").Find.Single();
        Assert.Equal((ResourceFind.Section, "**", "*scoring.partner.example*"), (scoring.By, scoring.Path, scoring.Value));
    }

    [Theory]
    [InlineData("""{ "resources": [ { "id": "seq" } ] }""", "resources")]
    [InlineData("""{ "exclude": { "projects": ["*Seed*"] } }""", "exclude")]
    [InlineData("""{ "advanced": { "gatewayPattern": "*Gw*" } }""", "advanced")]
    [InlineData("""{ "httpConfigTemplates": [] }""", "httpConfigTemplates")]
    [InlineData("""{ "sources": { "solutions": ["A.slnx"] } }""", "sources")]
    [InlineData("""{ "elements": { "Acme.Payments.Api": { "title": "Платежи" } } }""", "elements")]
    [InlineData("""{ "systems": [ { "id": "internal", "solutions": ["A.slnx"] } ] }""", "solutions")]
    [InlineData("""{ "analyzers": { "dotnet": { "solutions": ["A.slnx"] } } }""", "solutions")]
    [InlineData("""{ "elements": [ { "id": "seq", "match": { "hosts": ["seq"] } } ] }""", "match")]
    [InlineData("""{ "actors": [ { "id": "client", "uses": ["acme-portal"] } ] }""", "uses")]
    [InlineData("""{ "sources": [ { "analyzer": "dotnet", "path": "A.slnx", "solution": "x" } ] }""", "solution")]
    [InlineData("""{ "quality": { "maxFanOut": "six" } }""", "maxFanOut")]
    public void Everything_strict_loading_rejects_is_listed_with_a_hint(string json, string field)
    {
        var problem = Assert.Single(ConfigFormat.Check(json, "/x").Problems);
        Assert.Contains(field, problem.Path, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(problem.Text));
    }

    [Fact]
    public void Analyzer_settings_are_free_form_and_not_checked()
    {
        Assert.True(ConfigFormat.Check("""{ "analyzers": { "node": { "settings": { "anything": [ 1, { "x": true } ] } } } }""", "/x").Ok);
    }

    [Fact]
    public void Broken_json_is_one_place_with_its_line()
    {
        var problem = Assert.Single(ConfigFormat.Check("{ \"name\": \"Acme\",\n  \"sources\": [ }", "/x").Problems);
        Assert.Equal("JSON", problem.Group);
        Assert.Equal(2, problem.Line);
    }

    [Fact]
    public void Summary_and_text_name_every_group_and_show_before_and_after()
    {
        const string json = """
            { "elements": [ { "type": "external", "id": "a", "find": [
                { "by": "address", "value": "a" }, { "by": "address", "value": "b" }, { "by": "address", "value": "c" },
                { "by": "route", "value": "R" } ] } ] }
            """;
        var check = ConfigFormat.Check(json, "/x");
        Assert.Equal("address 3, route 1", check.Groups);
        Assert.StartsWith("c4gen.json не загрузился: 4 места не в формате c4gen (address 3, route 1).", check.Summary());
        var text = check.ToText("c4gen.json");
        Assert.Contains("elements[0].find[3]", text);
        Assert.Contains("было:   { \"by\": \"route\", \"value\": \"R\" }", text);
        Assert.Contains("станет: { \"by\": \"code\", \"value\": \"R\" }", text);
    }
}
