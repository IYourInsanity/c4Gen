using System.Text.Json;
using Tools.C4Gen.Config;

namespace Tools.C4Gen.Tests;

public class ConfigTests
{
    [Fact]
    public void Missing_sections_get_defaults()
    {
        using var dir = new TempDir();
        var path = dir.Write("c4gen.json", """
            // комментарии допустимы
            { "name": "Acme", "sources": null, "elements": [ { "title": "Платежи", "find": [ { "by": "project", "value": "Acme.Payments.Api" } ] } ], }
            """);
        var config = C4GenConfig.Load(path);

        Assert.Equal("Acme", config.Name);
        Assert.Contains("appsettings.*.json", config.Scan.ConfigFiles);
        Assert.Empty(config.Sources);
        // запись реестра со способом «проект»; ключи без учёта регистра
        Assert.Equal("Платежи", ElementRegistry.Find(config.Elements, "acme.payments.api")!.Title);
        Assert.Empty(config.LoadNotes);
        Assert.Equal(dir.Path, config.BaseDirectory);
    }

    [Fact]
    public void Fingerprint_changes_only_with_scan_settings()
    {
        var a = C4GenConfig.Default("/x");
        var b = C4GenConfig.Default("/x");
        b.Name = "Другое имя";
        Assert.Equal(a.ScanFingerprint(), b.ScanFingerprint());

        b.Scan.ConfigFiles.Add("settings/*.json");
        Assert.NotEqual(a.ScanFingerprint(), b.ScanFingerprint());
    }

    [Fact]
    public void SerializeMinimal_writes_only_differences()
    {
        var config = C4GenConfig.Default("/x");
        config.Name = "Acme";
        config.Systems.Add(new SystemConfig { Id = "internal", Title = "Внутренний" });
        var json = config.SerializeMinimal();

        using var doc = JsonDocument.Parse(json);
        var keys = doc.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        Assert.Equal(["name", "systems"], keys);
        Assert.DoesNotContain("tags", json); // пустые списки внутри систем убраны
    }

    [Fact]
    public void Schema_contains_descriptions_and_categories()
    {
        var schema = ConfigSchema.Generate();
        using var doc = JsonDocument.Parse(schema);
        var props = doc.RootElement.GetProperty("properties");
        Assert.True(props.TryGetProperty("elements", out _));
        Assert.True(props.TryGetProperty("actors", out _));
        Assert.True(props.TryGetProperty("views", out _));
        Assert.Contains("groupBySystems", schema);
        Assert.True(props.GetProperty("name").TryGetProperty("description", out _));
        Assert.Contains("x-category", schema);
    }
}

public class ResourceCatalogTests
{
    [Theory]
    [InlineData("Npgsql.EntityFrameworkCore.PostgreSQL", "Npgsql*", true)]
    [InlineData("npm:keycloak-js", "keycloak-js", true)]
    [InlineData("npm:@react-keycloak/web", "@react-keycloak/*", true)]
    [InlineData("WolverineFx.Kafka", "WolverineFx", true)]
    [InlineData("StackExchange.Redis.Extensions", "Redis", false)]
    public void PackageMatches(string package, string pattern, bool expected) =>
        Assert.Equal(expected, ResourceCatalog.PackageMatches(package, pattern));

    [Fact]
    public void User_entry_extends_builtin_by_id()
    {
        var warnings = new List<string>();
        var resources = ResourceCatalog.Build(
        [
            new ResourceConfig { Id = "keycloak", Title = "Keycloak (Acme)", Match = new MatchConfig { Hosts = ["sso.acme.local"] } },
            new ResourceConfig { Id = "scoring", Kind = "external", Match = new MatchConfig { Hosts = ["scoring.*"] } },
            new ResourceConfig { Id = "bad", Kind = "spaceship" },
        ], warnings);

        var keycloak = resources.Single(r => r.Id == "keycloak");
        Assert.Equal("Keycloak (Acme)", keycloak.Title);
        Assert.Contains("keycloak-js", keycloak.Match.Packages);  // встроенное сохранилось
        Assert.Contains("sso.acme.local", keycloak.Match.Hosts);  // пользовательское добавилось
        Assert.False(keycloak.External);

        var scoring = resources.Single(r => r.Id == "scoring");
        Assert.True(scoring.External);
        Assert.True(scoring.FromConfig);

        Assert.True(resources.Single(r => r.Id == "postgres").PerService);
        Assert.Single(warnings);
    }
}

/// <summary>Формат конфига один: старые поля не читаются и не переводятся (v40), а останавливают загрузку с путём к полю.</summary>
public class ConfigFormatTests
{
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
    [InlineData("""{ "nmae": "опечатка" }""", "nmae")]
    public void Unknown_or_old_fields_stop_loading_with_the_path(string json, string field)
    {
        var ex = Assert.ThrowsAny<JsonException>(() => C4GenConfig.Parse(json, "/x"));
        Assert.Contains(field, ex.Path + " " + ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("c4gen.json", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Current_format_loads_without_notes()
    {
        var config = C4GenConfig.Load(Path.Combine(Fixture.Path("Acme"), "c4gen.json"));
        Assert.Empty(config.LoadNotes);
        Assert.Equal(2, config.Sources.Count);
        Assert.Single(config.Actors);
    }

    [Fact]
    public void Excluded_projects_fall_back_to_defaults_without_source_exclusions()
    {
        var config = C4GenConfig.Default("/x");
        Assert.Equal(C4GenConfig.DefaultExcludedProjects, config.ExcludedProjects());
        config.Sources.Add(new SourceConfig { Analyzer = "dotnet", Path = "A.slnx", Exclude = ["*Tools*"] });
        Assert.Equal(new[] { "*Tools*" }, config.ExcludedProjects());
    }
}

/// <summary>Правки «Анализаторов» и «Правил» идут в модель конфига редактора (0.7.21) и переживают сохранение.</summary>
public class ConfigChangesTests
{
    [Fact]
    public void Rule_and_analyzer_switches_change_the_model_and_survive_saving()
    {
        var config = C4GenConfig.Parse("""
            { "rules": { "disabled": [ "old.lua" ] },
              "analyzers": { "node": { "settings": { "roots": [ "frontend" ], "weak": true } } } }
            """, "/repo");

        ConfigChanges.SetRuleEnabled(config, "grpc.lua", enable: false);
        ConfigChanges.SetRuleEnabled(config, "OLD.lua", enable: true);
        ConfigChanges.SetAnalyzerEnabled(config, "factorio", enable: false);
        // форма знает только weak: roots (массив вне формы) остаётся как был
        ConfigChanges.SetAnalyzerSettings(config, "node", new System.Text.Json.Nodes.JsonObject { ["weak"] = false }, new[] { "weak" });

        var saved = C4GenConfig.Parse(config.SerializeMinimal(), "/repo");
        Assert.Equal(new[] { "grpc.lua" }, saved.Rules.Disabled);
        Assert.False(saved.Analyzers["factorio"].Enabled);
        var node = saved.Analyzers["node"].Settings!;
        Assert.False(node["weak"]!.GetValue<bool>());
        Assert.Equal("frontend", node["roots"]![0]!.GetValue<string>());

        ConfigChanges.SetAnalyzerEnabled(config, "factorio", enable: true);
        Assert.True(config.Analyzers["factorio"].Enabled);
    }
}
