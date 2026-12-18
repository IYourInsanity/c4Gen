using System.Text.Json.Nodes;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Orchestration;

namespace Tools.C4Gen.Tests;

/// <summary>Ресурсы: способы поиска, адрес с портом, выключение, заготовки, справочник видов, переезд настроек .NET.</summary>
public class ResourcesTests
{
    [Fact]
    public void Find_methods_replace_the_builtin_signs_and_old_match_still_merges()
    {
        var warnings = new List<string>();
        var resources = ResourceCatalog.Build(
        [
            new ResourceConfig { Id = "redis", Find = [new ResourceFind { By = "section", Path = "Redis:*", Value = "cache-*:6379" }] },
            new ResourceConfig { Id = "keycloak", Match = new MatchConfig { Hosts = ["sso.acme.local"] } },
        ], warnings);

        var redis = resources.Single(r => r.Id == "redis");
        Assert.Empty(redis.Match.Packages);                       // свои способы — встроенные признаки больше не действуют
        var find = Assert.Single(redis.Finds);                    // способы сопоставляет движок, в match они не раскладываются
        Assert.Equal(("section", "Redis:*", "cache-*:6379"), (find.By, find.Path, find.Value));
        Assert.Contains("keycloak-js", resources.Single(r => r.Id == "keycloak").Match.Packages);   // старый match — дополняет
        Assert.Empty(warnings);
    }

    [Theory]
    [InlineData("cache-1:6379", "cache-*:6379", true)]
    [InlineData("redis:6379", "cache-*:6379", false)]
    [InlineData("redis://cache-1:6379/0", "cache-*:6379", true)]
    [InlineData("redis://cache-1:6380/0", "cache-*:6379", false)]
    [InlineData("Host=10.0.0.5;Port=5432;Database=x", "10.0.0.5:5432", true)]
    [InlineData("Host=10.0.0.5;Port=5433;Database=x", "10.0.0.5:5432", false)]
    [InlineData("Server=tcp:sql-main,1433;Database=x", "sql-*:1433", true)]
    [InlineData("cache-2:6379,password=secret", "cache-*", true)]
    [InlineData("https://scoring.partner.example/api", "scoring.partner.example", true)]
    [InlineData("https://scoring.partner.example/api", "*.partner.example:443", true)]   // порта в адресе нет — сверяется хост
    public void Address_matches_host_and_port(string value, string mask, bool expected)
    {
        // адреса с портом — признак встроенного каталога (match), у записей реестра вместо них способ section
        var catalog = ResourceCatalog.Build(
            [new ResourceConfig { Id = "target", Kind = "cache", Match = new MatchConfig { Addresses = [mask] } }], []);
        var hit = ResourceElements.MatchAddress(catalog, value).Any(m => m.Resource.Id == "target");
        Assert.Equal(expected, hit);
    }

    [Fact]
    public void Find_methods_stay_out_of_match()
    {
        var resource = new ResourceConfig
        {
            Id = "x",
            Find =
            [
                new ResourceFind { By = "section", Path = "**", Value = "*/realms/*" },
                new ResourceFind { By = "package", Value = "Acme.Sso", Deep = true },
                new ResourceFind { By = "code", Value = "AddSso(" },
            ],
        };
        var match = resource.EffectiveMatch();
        Assert.Empty(match.Urls);
        Assert.Empty(match.Packages);
        Assert.Empty(match.Types);
        Assert.Empty(match.Sections);
        var catalog = ResourceCatalog.Build([resource], []);
        Assert.Equal(3, catalog.Single(r => r.Id == "x").Finds.Count);
    }

    [Fact]
    public void Registry_package_counts_for_other_analyzers()
    {
        // у фрагментов других экосистем (npm) пакет единицы — и есть пакет элемента: способ package работает без deep
        var catalog = ResourceCatalog.Build(
            [new ResourceConfig { Id = "sso", Kind = "identity", Find = [new ResourceFind { By = "package", Value = "npm:keycloak-js" }] }], []);
        var signal = new Tools.C4Gen.Protocol.ResourceSignal(Tools.C4Gen.Protocol.ResourceSignal.Package, "npm:keycloak-js");
        Assert.Contains(ResourceElements.Match(catalog, signal), m => m.Resource.Id == "sso");
    }

    [Fact]
    public void Disabled_resource_is_removed_with_its_relations()
    {
        var model = new C4Model { Title = "Acme" };
        var system = model.AddRoot("internal", "system", "Acme");
        var payments = system.AddChild("payments", "container", "Payments");
        var loki = model.AddRoot("loki", "external_system", "Loki");
        var db = payments.AddChild("payments_db", "database", "Payments DB");
        model.ResourceIds[loki.Fqn] = "loki";
        model.DatabaseResources[db.Fqn] = "postgres";
        model.Relations.Add(new C4Relation(payments.Fqn, loki.Fqn, "логи", Kind: "http"));
        model.Relations.Add(new C4Relation(payments.Fqn, db.Fqn, "данные", Kind: "uses"));

        var config = new C4GenConfig { Elements = [new ElementEntry { Type = ElementEntry.External, Id = "loki", Enabled = false }] };
        Assert.Equal(1, ResourceFilter.RemoveDisabled(model, config));
        Assert.DoesNotContain(model.Roots, r => r.Id == "loki");
        Assert.Single(model.Relations);

        config.Elements.Add(new ElementEntry { Id = "postgres", Enabled = false });   // без типа: id встроенного — ресурс
        Assert.Equal(1, ResourceFilter.RemoveDisabled(model, config));
        Assert.Empty(payments.Children);
        Assert.Empty(model.Relations);
    }

    [Fact]
    public void Own_kind_from_the_catalog_behaves_like_its_base_and_tags_the_element()
    {
        using var dir = new TempDir();
        var kinds = new List<ResourceKindDef>(ResourceKinds.BuiltIn)
        {
            new() { Id = "monitoring", Title = "Мониторинг", Base = "external" },
            new() { Id = "docstore", Title = "Документная БД", Base = "database" },
        };
        ResourceKinds.Save(dir.Path, kinds);
        var loaded = ResourceKinds.Load(dir.Path);
        Assert.Equal(new[] { "monitoring", "docstore" }, loaded.Where(k => !k.BuiltIn).Select(k => k.Id).ToArray());
        Assert.True(File.Exists(ResourceKinds.PathOf(dir.Path)));

        var warnings = new List<string>();
        var resources = ResourceCatalog.Build(
        [
            new ResourceConfig { Id = "grafana", Kind = "monitoring" },
            new ResourceConfig { Id = "couch", Kind = "docstore" },
        ], warnings, loaded);
        Assert.Empty(warnings);
        var grafana = resources.Single(r => r.Id == "grafana");
        Assert.Equal((ResourceKind.External, "monitoring"), (grafana.Kind, grafana.KindId));
        Assert.DoesNotContain("monitoring", grafana.Tags);
        Assert.Equal("monitoring", grafana.DiagramKind);
        Assert.True(resources.Single(r => r.Id == "couch").PerService);   // база данных — своя у сервиса

        // без справочника свой вид неизвестен — external с предупреждением
        ResourceCatalog.Build([new ResourceConfig { Id = "grafana", Kind = "monitoring" }], warnings);
        Assert.Single(warnings);

        ResourceKinds.Save(dir.Path, ResourceKinds.BuiltIn);   // своих нет — файл удаляется
        Assert.False(File.Exists(ResourceKinds.PathOf(dir.Path)));
    }

    [Fact]
    public void Templates_and_conventions_are_read_from_dotnet_settings()
    {
        var config = C4GenConfig.Parse("""
            {
              "analyzers": { "dotnet": { "settings": {
                "httpConfigTemplates": [ { "section": "ExternalHttp:Routes:*", "address": "Url" } ],
                "gatewayPattern": "*Gw*", "featureFolders": [ "Slices" ], "events": { "baseTypes": [ "Evt" ] }
              } } }
            }
            """, "/repo");

        Assert.Equal("ExternalHttp:Routes:*", Assert.Single(config.HttpConfigTemplates).Section);
        Assert.Equal("*Gw*", config.Advanced.GatewayPattern);
        Assert.Equal(new[] { "Slices" }, config.Advanced.FeatureFolders);
        Assert.Equal(new[] { "Evt" }, config.Advanced.Events.BaseTypes);
        Assert.Contains("AddHttpClient", config.Advanced.HttpClientMethods);   // не заданное — умолчание
        Assert.Empty(config.LoadNotes);

        // в файл — только в настройки .NET
        var json = JsonNode.Parse(config.SerializeMinimal())!.AsObject();
        Assert.False(json.ContainsKey("advanced"));
        Assert.False(json.ContainsKey("httpConfigTemplates"));
        Assert.Equal("*Gw*", json["analyzers"]!["dotnet"]!["settings"]!["gatewayPattern"]!.GetValue<string>());
    }

    [Fact]
    public void Source_candidates_come_from_presets_and_skip_taken_paths()
    {
        using var dir = new TempDir();
        dir.Write("Acme.Internal.slnx", "<Solution />");
        dir.Write("Acme.External.slnx", "<Solution />");
        dir.Write("frontend/portal/package.json", "{}");
        dir.Write("frontend/portal/node_modules/x/package.json", "{}");
        var manifests = new[]
        {
            new Protocol.AnalyzerManifest { Id = "dotnet", Name = ".NET", Sources = [new Protocol.SourcePreset { Id = "solution", Title = "Солюшен", Find = ["**/*.slnx"], Exclude = ["*Seed*"] }] },
            new Protocol.AnalyzerManifest { Id = "node", Name = "Node.js", Sources = [new Protocol.SourcePreset { Id = "package", Title = "Пакет", Find = ["**/package.json"], Target = "folder" }] },
        };

        var all = SourceCandidates.Find(manifests, dir.Path, dir.Path);
        Assert.Equal(new[] { "Acme.External.slnx", "Acme.Internal.slnx", "frontend/portal" }, all.Select(c => c.Path).Order(StringComparer.Ordinal).ToArray());
        var source = all.Single(c => c.Path == "Acme.Internal.slnx").ToSource();
        Assert.Equal(("dotnet", "solution"), (source.Analyzer, source.Kind!));
        Assert.Equal(new[] { "*Seed*" }, source.Exclude);

        var rest = SourceCandidates.Find(manifests, dir.Path, dir.Path, [new SourceConfig { Analyzer = "dotnet", Path = "Acme.Internal.slnx" }]);
        Assert.DoesNotContain(rest, c => c.Path == "Acme.Internal.slnx");
    }
}
