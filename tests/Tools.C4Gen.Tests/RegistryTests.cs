using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Tests;

/// <summary>Реестр элементов: ресурсы и поправки для движка, сохранение — без SDK.</summary>
public class RegistryTests
{
    /// <summary>Реестр со всеми видами записей.</summary>
    private const string Registry = """
        {
          "name": "Acme",
          "elements": [
            { "type": "service", "id": "pay", "title": "Платежи", "tags": ["core"],
              "find": [ { "by": "project", "value": "Acme.Payments.Api" }, { "by": "section", "path": "**", "value": "*payments-svc*" } ] },
            { "type": "service", "role": "module", "find": [ { "by": "project", "value": "Acme.Reports" } ] },
            { "type": "service", "role": "gateway", "find": [ { "by": "project", "value": "Acme.Gw" } ] },
            { "type": "service", "enabled": false, "find": [ { "by": "project", "value": "Acme.Seeder" } ] },
            { "type": "library", "owner": "Acme.Payments.Api", "find": [ { "by": "project", "value": "Acme.Shared.Contracts" } ] },
            { "type": "frontend", "system": "external", "description": "Личный кабинет", "find": [ { "by": "project", "value": "acme-portal" } ] },
            { "type": "external", "id": "scoring", "title": "Скоринг", "find": [ { "by": "section", "path": "ExternalHttp:Routes:*:Address", "value": "*scoring.partner.example*" } ],
              "calls": [ { "to": "payments", "title": "callback" } ] },
            { "type": "resource", "id": "postgres", "enabled": false },
            { "type": "resource", "id": "pg_main", "kind": "database", "boundary": "external", "scope": "shared", "technology": "PostgreSQL 16",
              "tags": ["main"], "find": [ { "by": "section", "path": "ConnectionStrings:*", "value": "*pg-main*" } ] }
          ],
          "actors": [ { "id": "client", "title": "Клиент", "uses": [ { "to": "acme-portal", "title": "заходит" } ] } ]
        }
        """;

    private static string Signature(Resource r) => string.Join("|",
        r.Id, r.Kind, r.External, r.PerService, r.Title, r.Technology, r.Description, r.Enabled, r.KindId,
        string.Join(",", r.Uses.Select(u => u + "=" + r.UseTitle(u))),
        string.Join(",", r.Tags.Order(StringComparer.Ordinal)),
        string.Join(";", new[] { r.Match.Packages, r.Match.Types, r.Match.Sections, r.Match.Urls, r.Match.Hosts, r.Match.Routes, r.Match.Images, r.Match.Addresses }
            .Select(list => string.Join(",", list.Order(StringComparer.Ordinal)))));

    private static List<string> Catalog(IEnumerable<ResourceConfig> resources) =>
        ResourceCatalog.Build(resources, []).Select(r => Signature(r)).ToList();

    private static string Signature(ElementConfig e) => string.Join("|",
        e.Id, e.Title, e.Description, e.Kind, e.System, e.Owner, string.Join(",", e.Hints.Select(h => h.Value)), string.Join(",", e.Tags),
        string.Join(",", e.Calls.Select(c => c.To + "=" + c.Title)));

    [Fact]
    public void Registry_gives_the_engine_resources_and_overrides()
    {
        var config = C4GenConfig.Parse(Registry, "/x");
        Assert.Empty(config.LoadNotes);

        var overrides = config.ElementOverrides();
        Assert.Equal("pay|Платежи|||||*payments-svc*|core|", Signature(overrides["Acme.Payments.Api"]));
        Assert.Equal("module", overrides["Acme.Reports"].Kind);
        Assert.Equal("gateway", overrides["Acme.Gw"].Kind);
        Assert.Equal("ignore", overrides["Acme.Seeder"].Kind);           // выключенный сервис — как исключённый проект
        Assert.Equal("Acme.Payments.Api", overrides["Acme.Shared.Contracts"].Owner);
        Assert.Equal("external", overrides["acme-portal"].System);
        Assert.False(overrides.ContainsKey("scoring"));                    // ресурсы — не поправки

        var catalog = ResourceCatalog.Build(config.ResourceConfigs(), []);
        var scoring = catalog.Single(r => r.Id == "scoring");
        Assert.Equal(ResourceKind.External, scoring.Kind);
        Assert.Equal("callback", scoring.UseTitle("payments"));
        Assert.False(catalog.Single(r => r.Id == "postgres").Enabled);
        var pg = catalog.Single(r => r.Id == "pg_main");
        Assert.True(pg.External);                                          // boundary: external
        Assert.Contains(pg.Finds, f => f.By == ResourceFind.Section && f.Path == "ConnectionStrings:*" && f.Value == "*pg-main*");
        Assert.Empty(pg.Match.Addresses);                                  // способы поиска в match не раскладываются
        var client = catalog.Single(r => r.Id == "client");
        Assert.Equal(ResourceKind.Actor, client.Kind);
        Assert.Equal("заходит", client.UseTitle("acme-portal"));
    }

    [Fact]
    public void Registry_survives_saving_and_loading()
    {
        var config = C4GenConfig.Parse(Registry, "/x");
        var json = config.SerializeMinimal();

        var saved = JsonNode.Parse(json)!.AsObject();
        Assert.IsType<JsonArray>(saved["elements"]);
        Assert.DoesNotContain("\"enabled\": true", json);

        var again = C4GenConfig.Parse(json, "/x");
        Assert.Equal(Catalog(config.ResourceConfigs()), Catalog(again.ResourceConfigs()));
        Assert.Equal(config.ElementOverrides().Select(kv => kv.Key + "=" + Signature(kv.Value)).Order(StringComparer.Ordinal),
            again.ElementOverrides().Select(kv => kv.Key + "=" + Signature(kv.Value)).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Calls_and_actor_uses_keep_their_own_titles()
    {
        var config = C4GenConfig.Parse("""
            {
              "elements": [
                { "type": "external", "id": "bank", "calls": [ { "to": "payments", "title": "callback" }, { "to": "history" } ] }
              ],
              "actors": [ { "id": "operator", "uses": [ { "to": "backoffice", "title": "оформляет полисы" } ] } ]
            }
            """, "");
        var catalog = ResourceCatalog.Build(config.ResourceConfigs(), []);

        var bank = catalog.Single(r => r.Id == "bank");
        Assert.Equal(ResourceKind.External, bank.Kind);
        Assert.Equal("callback", bank.UseTitle("payments"));
        Assert.Equal("вызывает", bank.UseTitle("history"));
        Assert.Equal("elements[bank]", bank.ConfigLabel);

        var actor = catalog.Single(r => r.Id == "operator");
        Assert.Equal(ResourceKind.Actor, actor.Kind);
        Assert.Equal("оформляет полисы", actor.UseTitle("backoffice"));
        Assert.Equal("actors[operator]", actor.ConfigLabel);
    }

    [Fact]
    public void Service_and_frontend_calls_reach_the_engine_but_library_calls_do_not()
    {
        var config = C4GenConfig.Parse("""
            {
              "elements": [
                { "type": "service", "id": "pay", "find": [ { "by": "project", "value": "Acme.Payments.Api" } ],
                  "calls": [ { "to": "postgres", "title": "хранит платежи" }, { "to": "scoring" } ] },
                { "type": "frontend", "find": [ { "by": "project", "value": "acme-portal" } ], "calls": [ { "to": "scoring" } ] },
                { "type": "library", "find": [ { "by": "project", "value": "Acme.Shared" } ], "calls": [ { "to": "scoring" } ] },
                { "type": "resource", "id": "pg_main", "kind": "database", "calls": [ { "to": "scoring", "title": "репликация" } ] }
              ]
            }
            """, "");
        var overrides = config.ElementOverrides();

        var pay = overrides["Acme.Payments.Api"];
        Assert.Equal(new[] { "postgres=хранит платежи", "scoring=" }, pay.Calls.Select(c => c.To + "=" + c.Title).ToArray());
        Assert.Equal("scoring", Assert.Single(overrides["acme-portal"].Calls).To);
        Assert.Empty(overrides["Acme.Shared"].Calls);

        // ресурс — по-прежнему через каталог: подпись своя, пустая — «вызывает»
        var pg = ResourceCatalog.Build(config.ResourceConfigs(), []).Single(r => r.Id == "pg_main");
        Assert.Equal("репликация", pg.UseTitle("scoring"));
        Assert.Equal("вызывает", ResourceCatalog.Build(config.ResourceConfigs(), []).Single(r => r.Id == "pg_main").UseTitle("other"));
    }

    [Fact]
    public void Entry_without_type_is_a_resource_only_by_kind_or_builtin_id()
    {
        Assert.True(ElementRegistry.IsResource(new ElementEntry { Id = "redis", Enabled = false }));
        Assert.True(ElementRegistry.IsResource(new ElementEntry { Id = "my_store", Kind = "storage" }));
        Assert.False(ElementRegistry.IsResource(new ElementEntry { Id = "payments" }));
        Assert.False(ElementRegistry.IsResource(new ElementEntry
        {
            Id = "redis", Find = [new ResourceFind { By = ResourceFind.Project, Value = "Acme.Redis.Proxy" }],
        }));

        // без способа «проект» запись привязывается по id
        var config = C4GenConfig.Default("");
        config.Elements.Add(new ElementEntry { Id = "payments", Title = "Платежи" });
        Assert.Equal("Платежи", config.ElementOverrides()["payments"].Title);
        // способ «проект» в ресурс не попадает
        config.Elements.Add(new ElementEntry
        {
            Type = ElementEntry.Resource, Id = "files", Kind = "storage",
            Find = [new ResourceFind { By = ResourceFind.Project, Value = "x" }, ResourceFind.ForAddress("minio:9000")],
        });
        var files = config.ResourceConfigs().Single(r => r.Id == "files");
        var find = Assert.Single(files.Find);
        Assert.Equal(("section", "**", "*minio:9000*"), (find.By, find.Path, find.Value));
        Assert.Empty(files.EffectiveMatch().Addresses);
    }
}

/// <summary>Реестр на фикстуре Acme: закреплённые id, заголовки, хосты, роль, система, хозяин библиотеки. Нужен .NET SDK.</summary>
public class RegistryFixtureTests
{
    [Fact]
    public void Registry_pins_services_and_places_them()
    {
        var registry = Fixture.Json(Path.Combine(Fixture.Path("Acme"), "c4gen.json"))!.AsObject();
        var elements = registry["elements"]!.AsArray();
        JsonArray Project(string name, params string[] addresses)
        {
            var find = new JsonArray(new JsonObject { ["by"] = "project", ["value"] = name });
            foreach (var address in addresses) find.Add(new JsonObject { ["by"] = "section", ["path"] = "**", ["value"] = $"*{address}*" });
            return find;
        }
        elements.Add(new JsonObject { ["type"] = "service", ["id"] = "pay", ["title"] = "Платежи", ["technology"] = "ASP.NET Core 10",
            ["tags"] = new JsonArray("core"), ["find"] = Project("Acme.Payments.Api", "payments-host") });
        elements.Add(new JsonObject { ["type"] = "service", ["system"] = "external", ["find"] = Project("Acme.History.Api") });
        elements.Add(new JsonObject { ["type"] = "library", ["owner"] = "Acme.Payments.Api", ["find"] = Project("Acme.Shared.Contracts") });
        elements.Add(new JsonObject { ["type"] = "library", ["find"] = Project("Acme.InternalGateway") });   // тип расходится с найденным

        using var copy = Fixture.Copy("Acme");
        File.WriteAllText(Path.Combine(copy.Path, "c4gen.json"), registry.ToJsonString());
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true });

        var pay = Assert.Single(result.Model.AllElements(), e => e.Kind == "container" && e.Id == "pay");
        Assert.Equal("Платежи", pay.Title);
        Assert.Equal("ASP.NET Core 10", pay.Technology);
        Assert.Contains("core", pay.Tags);
        Assert.Equal("external", result.Model.AllElements().Single(e => e.Kind == "container" && e.Title == "History").Parent!.Id);
        Assert.Contains(result.Diagnostics.Warnings, w => w.Contains("в реестре library", StringComparison.Ordinal));
    }
    [Fact]
    public void Card_shows_only_fields_of_its_type()
    {
        static string[] Fields(string? type) => typeof(ElementEntry).GetProperties()
            .Where(p => p.GetCustomAttribute<System.Text.Json.Serialization.JsonIgnoreAttribute>() is null)
            .Where(p => ForTypesAttribute.Applies(p, type))
            .Select(p => p.Name).ToArray();

        var service = Fields(ElementEntry.Service);
        Assert.Contains("Role", service);
        Assert.Contains("Find", service);
        Assert.Contains("System", service);
        Assert.DoesNotContain("Kind", service);
        Assert.DoesNotContain("Boundary", service);
        Assert.DoesNotContain("Scope", service);
        Assert.DoesNotContain("Owner", service);
        Assert.Contains("Calls", service);
        Assert.Contains("Calls", Fields(ElementEntry.Frontend));

        Assert.Contains("Owner", Fields(ElementEntry.Library));
        Assert.DoesNotContain("Role", Fields(ElementEntry.Library));
        Assert.DoesNotContain("Calls", Fields(ElementEntry.Library));   // связи библиотеки строит анализ

        var resource = Fields(ElementEntry.Resource);
        Assert.Contains("Kind", resource);
        Assert.Contains("Boundary", resource);
        Assert.Contains("Scope", resource);
        Assert.Contains("Calls", resource);

        var external = Fields(ElementEntry.External);
        Assert.Contains("Calls", external);
        Assert.Contains("Kind", external);
        Assert.DoesNotContain("Scope", external);

        // без типа или с неизвестным типом — все поля
        Assert.Equal(Fields(null).Length, typeof(ElementEntry).GetProperties()
            .Count(p => p.GetCustomAttribute<System.Text.Json.Serialization.JsonIgnoreAttribute>() is null));
        Assert.Equal(Fields(null), Fields("queue"));
    }

    [Fact]
    public void Element_link_reads_as_target_and_title_in_a_table_cell()
    {
        Assert.Equal("acme-portal", new ElementLink { To = "acme-portal" }.ToString());
        Assert.Equal("acme-portal — работает через", new ElementLink { To = "acme-portal", Title = "работает через" }.ToString());
    }
}
