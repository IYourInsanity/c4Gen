using System.Text.Json;
using System.Text.Json.Nodes;
using Tools.C4Gen.Analysis;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Tests;

/// <summary>Способы поиска реестра v46: project, package (deep), code (deep), section (путь и маска значения). Без SDK.</summary>
public class RegistryFindTests
{
    private static string Registry(string find) => $$"""
        { "elements": [ { "type": "resource", "id": "x", "kind": "cache", "find": [ {{find}} ] } ] }
        """;

    [Theory]
    [InlineData("""{ "by": "address", "value": "redis:6379" }""", "section")]
    [InlineData("""{ "by": "route", "value": "ScoringApi" }""", "code")]
    [InlineData("""{ "by": "image", "value": "redis*" }""", "image")]
    [InlineData("""{ "by": "type", "value": "UseNpgsql" }""", "code")]
    [InlineData("""{ "by": "section", "value": "Redis*" }""", "path")]
    [InlineData("""{ "by": "code", "value": "AddRedis(", "path": "Redis" }""", "path")]
    [InlineData("""{ "by": "section", "path": "Redis", "deep": true }""", "deep")]
    [InlineData("""{ "by": "dockerfile", "value": "x" }""", "dockerfile")]
    public void Removed_and_wrong_methods_stop_loading_with_a_hint(string find, string hint)
    {
        var ex = Assert.ThrowsAny<JsonException>(() => C4GenConfig.Parse(Registry(find), "/x"));
        Assert.StartsWith("c4gen.json", ex.Message, StringComparison.Ordinal);
        Assert.Contains("elements[0].find[0]", ex.Message, StringComparison.Ordinal);
        Assert.Contains(hint, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void New_methods_load_and_deep_is_written_only_when_set()
    {
        var config = C4GenConfig.Parse("""
            { "elements": [ { "type": "resource", "id": "sso", "kind": "identity", "find": [
                { "by": "section", "path": "Configuration:Routes:*:Host", "value": "*keycloak.kuber*" },
                { "by": "section", "path": "Keycloak" },
                { "by": "code", "value": "AddKeycloakWebApi(", "deep": true },
                { "by": "package", "value": "Keycloak.AuthServices.*" } ] } ] }
            """, "/x");
        var finds = config.Elements.Single().Find;
        Assert.Equal(4, finds.Count);
        Assert.True(finds[2].Deep);
        Assert.False(finds[3].Deep);

        var saved = JsonNode.Parse(config.SerializeMinimal())!["elements"]![0]!["find"]!.AsArray();
        Assert.Equal(true, (bool?)saved[2]!["deep"]);
        Assert.Null(saved[3]!["deep"]);                                        // deep: false в файл не пишется
        Assert.Equal("Configuration:Routes:*:Host", (string?)saved[0]!["path"]);
    }

    [Theory]
    [InlineData("Configuration:Routes:*:Host", "Configuration:Routes:0:Host", true)]
    [InlineData("Configuration:Routes:*:Host", "Configuration:Routes:auth:Host", true)]
    [InlineData("Configuration:Routes:*:Host", "Configuration:Routes:0:Port", false)]
    [InlineData("Configuration:Routes:*:Host", "Configuration:Routes:0:Inner:Host", false)]
    [InlineData("Configuration:**:Host", "Configuration:Routes:0:Inner:Host", true)]
    [InlineData("**", "Anything:At:All", true)]
    [InlineData("**:Address", "ReverseProxy:Clusters:c:Destinations:d1:Address", true)]
    [InlineData("redis*", "Redis", true)]
    [InlineData("Redis", "Redis:Host", false)]
    public void Config_path_masks(string pattern, string path, bool expected) =>
        Assert.Equal(expected, ConfigPath.Matches(pattern, path));

    [Fact]
    public void Section_without_value_finds_the_node_with_its_children()
    {
        Assert.True(ConfigPath.MatchesNodeOrParent("Redis", "Redis:Host"));
        Assert.False(ConfigPath.MatchesNodeOrParent("Redis", "Cache:Redis"));
    }

    [Theory]
    [InlineData("AddKeycloakWebApi(", "services.AddKeycloakWebApi(builder.Configuration);", true)]
    [InlineData("services.AddKeycloakWebApi (", "services.AddKeycloakWebApi(cfg);", true)]        // пробел во фрагменте — любые пробелы, и ни одного
    [InlineData("UseNpgsql(*Payments*)", "o.UseNpgsql(cs.GetConnectionString(\"Payments\"))", true)]
    [InlineData("UseNpgsql(*Payments*)", "o.UseNpgsql(cs.GetConnectionString(\"History\"))", false)]
    [InlineData("AddRedis?ache(", "AddRedisCache(", true)]
    [InlineData("AddKeycloak*(", "// AddKeycloak\nfoo(", false)]                                 // * не переходит строку
    public void Code_snippets(string snippet, string code, bool expected)
    {
        var facts = new List<SourceFact>();
        CodeSnippets.Find(code, "Program.cs", [("k", snippet)], facts);
        Assert.Equal(expected, facts.Count == 1);
    }

    [Fact]
    public void Code_snippet_gives_the_line()
    {
        var facts = new List<SourceFact>();
        CodeSnippets.Find("using X;\n\nbuilder.Services.AddKeycloakWebApi(cfg);\n", "Program.cs", [("k", "AddKeycloakWebApi(")], facts);
        var fact = Assert.Single(facts);
        Assert.Equal((FactKind.CodeMatch, "k", 3), (fact.Kind, fact.Value, fact.Line));
    }

    [Fact]
    public void Config_scanner_finds_sections_by_path_and_value_and_keeps_only_matched_values()
    {
        using var dir = new TempDir();
        dir.Write("appsettings.json", """
            {
              "ConnectionStrings": { "Main": "Host=pg-main;Password=secret" },
              "Configuration": { "Routes": [ { "Host": "auth.keycloak.kuber.local" }, { "Host": "other.local" } ] },
              "Redis": { "Host": "cache:6379" }
            }
            """);
        var project = dir.Project("Acme.Payments.Api");
        var byValue = new ResourceFind { By = ResourceFind.Section, Path = "Configuration:Routes:*:Host", Value = "*keycloak.kuber*" };
        var byPath = new ResourceFind { By = ResourceFind.Section, Path = "Redis" };
        var inSkippedRoot = new ResourceFind { By = ResourceFind.Section, Path = "ConnectionStrings:*", Value = "*pg-main*" };
        AppSettingsScanner.Scan(project, ["appsettings*.json"], [], [byValue, byPath, inSkippedRoot]);

        var matches = project.Facts.Where(f => f.Kind == FactKind.ConfigMatch).ToList();
        var value = Assert.Single(matches, f => f.Value == byValue.Key);
        Assert.Equal(("Configuration:Routes:0:Host", "auth.keycloak.kuber.local"), (value.Detail, value.Extra));
        var path = Assert.Single(matches, f => f.Value == byPath.Key);
        Assert.Equal("Redis", path.Detail);
        Assert.Null(path.Extra);                                               // без маски значения значение не берётся
        Assert.Single(matches, f => f.Value == inSkippedRoot.Key);              // служебные секции — тоже, раз попросили
        Assert.DoesNotContain(matches, f => f.Extra == "other.local");
    }

    [Fact]
    public void Address_and_client_helpers()
    {
        var address = ResourceFind.ForAddress("scoring.local");
        Assert.Equal(("section", "**", "*scoring.local*"), (address.By, address.Path, address.Value));
        var finds = new List<ResourceFind>();
        Assert.True(ResourceFind.AddTo(finds, ResourceFind.ForClient("ScoringClient")));
        Assert.False(ResourceFind.AddTo(finds, ResourceFind.ForClient("scoringclient")));   // дубль без учёта регистра
        Assert.Equal("Код: ScoringClient", finds[0].Title);
        Assert.Equal("Секция конфига: ** = *scoring.local*", address.Title);
    }
}

/// <summary>Способы поиска на стенде Acme: глубина у кода и пакета, секция с маской значения, адрес сервиса. Нужен .NET SDK.</summary>
public class RegistryFindFixtureTests
{
    [Fact]
    public void Deep_section_and_service_address_on_acme()
    {
        var registry = Fixture.Json(Path.Combine(Fixture.Path("Acme"), "c4gen.json"))!.AsObject();
        var elements = registry["elements"]!.AsArray();
        JsonObject Res(string id, string kind, JsonObject find) =>
            new() { ["type"] = "resource", ["id"] = id, ["kind"] = kind, ["find"] = new JsonArray(find) };

        // код и пакет лежат в Acme.Payments.Application — библиотеке Платежей, не в проекте Acme.Payments.Api
        elements.Add(Res("code_shallow", "storage", new JsonObject { ["by"] = "code", ["value"] = "PublishAsync(new PaymentCreated" }));
        elements.Add(Res("code_deep", "storage", new JsonObject { ["by"] = "code", ["value"] = "PublishAsync(new PaymentCreated", ["deep"] = true }));
        elements.Add(Res("pkg_shallow", "storage", new JsonObject { ["by"] = "package", ["value"] = "Npgsql.EntityFrameworkCore.*" }));
        elements.Add(Res("pkg_deep", "storage", new JsonObject { ["by"] = "package", ["value"] = "Npgsql.EntityFrameworkCore.*", ["deep"] = true }));
        // секция с маской значения: адрес IdP в шаблоне ExternalHttp
        elements.Add(Res("sso", "identity", new JsonObject
            { ["by"] = "section", ["path"] = "ExternalHttp:Routes:*:Security:IdentityProviderAddress", ["value"] = "*keycloak.acme.local*" }));
        // адрес сервиса: значение в конфиге Платежей — вызов Истории
        elements.Add(new JsonObject { ["type"] = "service", ["find"] = new JsonArray(
            new JsonObject { ["by"] = "project", ["value"] = "Acme.History.Api" },
            new JsonObject { ["by"] = "section", ["path"] = "ExternalHttp:Routes:Legacy:Address" }) });

        using var copy = Fixture.Copy("Acme");
        File.WriteAllText(Path.Combine(copy.Path, "c4gen.json"), registry.ToJsonString());
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true });
        var model = result.Model;
        var payments = model.AllElements().Single(e => e.Kind == "container" && e.Title == "Payments").Fqn;
        var history = model.AllElements().Single(e => e.Kind == "container" && e.Title == "History").Fqn;
        bool Uses(string target) => model.Relations.Any(r => r.Source == payments && r.Target == target);

        var entries = result.Registry!.Entries;
        int Count(string label) => Assert.Single(entries.Single(e => e.Label == label).Hits!).Count;
        Assert.Equal(0, Count("code_shallow"));
        Assert.Equal(0, Count("pkg_shallow"));
        Assert.True(Count("code_deep") > 0);
        Assert.True(Count("pkg_deep") > 0);
        var service = entries.Single(e => e.Label == "Acme.History.Api");
        Assert.Equal(2, service.Hits!.Count);
        Assert.All(service.Hits, hit => Assert.True(hit.Count > 0));

        Assert.False(Uses("code_shallow"));                                     // без deep — только проект сервиса
        Assert.True(Uses("code_deep"));
        Assert.False(Uses("pkg_shallow"));
        Assert.True(Uses("pkg_deep"));
        Assert.True(Uses("sso"));
        Assert.True(Uses(history));
        Assert.NotNull(model.Relations.FirstOrDefault(r => r.Source == payments && r.Target == "scoring" && r.Kind == "http"));  // фикстура: section
    }
}
