using System.Text.Json.Nodes;
using Tools.C4Gen.Analyzer.Node;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Tests;

/// <summary>
/// Анализатор node на стенде tests/fixtures/NodeApps (рабочая область: два фронта, BFF на Express, каталог на NestJS,
/// две библиотеки, тема Keycloak) и на Acme — там он забирает фронт у dotnet, а модель должна остаться прежней.
/// </summary>
public class NodeAnalyzerTests
{
    private static readonly Lazy<Fragment> Shop = new(() => NodeAnalyzer.Analyze(Fixture.Path("NodeApps")));

    internal static string ManifestPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Tools.C4Gen.Analyzer.Node", AnalyzerManifest.FileName);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("c4gen-analyzer.json анализатора node не найден");
    }

    private static List<string> Keys(IEnumerable<ContractRequire> requires, string element) =>
        requires.Where(r => r.Element == element).Select(r => r.Contract.Key).Order(StringComparer.Ordinal).ToList();

    private static bool IsWeak(ContractRequire r) => r.Contract.Attribute(ContractAttributes.Weak) == "true";

    private static List<string> Keys(IEnumerable<ContractProvide> provides, string element) =>
        provides.Where(p => p.Element == element).Select(p => p.Contract.Key).Order(StringComparer.Ordinal).ToList();

    [Fact]
    public void Fragment_is_valid_for_its_manifest()
    {
        var manifest = ProtocolJson.ReadManifestFile(ManifestPath());
        Assert.Empty(FragmentValidator.Validate(manifest));
        Assert.Contains("frontend", manifest.ReplacedSources("dotnet"));

        var issues = FragmentValidator.Validate(Shop.Value, manifest);
        Assert.DoesNotContain(issues, i => i.IsError);
        Assert.DoesNotContain(issues, i => i.Message.Contains("не объявлен", StringComparison.Ordinal));
    }

    [Fact]
    public void Apps_and_services_become_containers()
    {
        var f = Shop.Value;
        Assert.Equal(new[] { "node:admin", "node:bff", "node:catalog", "node:web" }, f.Elements.Select(e => e.Id).Order(StringComparer.Ordinal).ToArray());

        var web = f.Elements.Single(e => e.Id == "node:web");
        Assert.Equal("spa", web.Kind);
        Assert.Equal("web", web.Title);
        Assert.Contains("frontend", web.Tags);
        Assert.Equal("React, Vite, TypeScript", web.Technology);
        Assert.Equal("apps/web", web.Metadata["path"]);
        Assert.Equal("@shop/web", web.Metadata["package"]);

        var bff = f.Elements.Single(e => e.Id == "node:bff");
        Assert.Equal("node-service", bff.Kind);
        Assert.DoesNotContain("frontend", bff.Tags);
        Assert.Contains("Express", bff.Technology);
        Assert.Contains("NestJS", f.Elements.Single(e => e.Id == "node:catalog").Technology);

        // библиотеки и корень рабочей области — единицы без элементов; тема Keycloak — не приложение
        Assert.Equal("library", f.Units.Single(u => u.Id == "node:ui").Kind);
        Assert.Equal("library", f.Units.Single(u => u.Id == "node:db").Kind);
        Assert.Equal("workspace", f.Units.Single(u => u.Name == "shop").Kind);
        Assert.Contains(f.Diagnostics, d => d.Message.Contains("keycloakify", StringComparison.Ordinal));
        Assert.DoesNotContain(f.Elements, e => e.Title == "theme");

        // группа — рабочая область: по ней systems[].solutions
        Assert.Equal("shop", f.Units.Single(u => u.Id == "node:web").Group);
        Assert.Contains(f.Units.Single(u => u.Id == "node:web").DependsOn, d => d.Unit == "node:ui" && d.Kind == DependencyKinds.Reference);
    }

    [Fact]
    public void Calls_come_from_catalog_code_and_specs()
    {
        var f = Shop.Value;
        // каталог даёт «* путь», код — метод; комментарии, тесты и Map.get — не вызовы
        var web = f.Requires.Where(r => r.Element == "node:web").ToList();
        Assert.Equal(new[] { "GET /api/orders/{}", "HEAD /api/health", "POST /api/orders" }, Keys(web.Where(r => !IsWeak(r)), "node:web").ToArray());
        // строка, похожая на путь API (Map.get), — только слабое требование: сопоставится лишь с OpenAPI и маршрутами сервисов
        Assert.Equal(new[] { "* /api/not-a-call" }, Keys(web.Where(IsWeak), "node:web").ToArray());
        Assert.Equal("orders", f.Requires.Single(r => r.Contract.Key == "POST /api/orders").Title);
        Assert.Equal("order", f.Requires.Single(r => r.Contract.Key == "GET /api/orders/{}").Title);
        Assert.All(f.Requires, r => Assert.Equal("http", r.Relation));

        // клиент по OpenAPI (orval → openapi/catalog.yaml): каждый метод спеки
        Assert.Equal(
            new[] { "DELETE /api/catalog/items/{}", "GET /api/catalog/items", "GET /api/catalog/items/{}", "POST /api/catalog/items" },
            Keys(f.Requires, "node:admin").ToArray());
        var spec = f.Requires.First(r => r.Element == "node:admin");
        Assert.Equal("Catalog API", spec.Title);
        Assert.Equal("apps/admin/openapi/catalog.yaml", spec.Contract.Attribute("spec"));
        Assert.Contains(spec.Evidence, e => e.File == "apps/admin/orval.config.ts");
    }

    [Fact]
    public void Service_routes_include_mount_prefixes()
    {
        var f = Shop.Value;
        Assert.Equal(new[] { "GET /api/health", "GET /api/orders", "GET /api/orders/{}", "POST /api/orders" }, Keys(f.Provides, "node:bff").ToArray());
        Assert.Equal(
            new[] { "DELETE /api/catalog/items/{}", "GET /api/catalog/items", "GET /api/catalog/items/{}", "POST /api/catalog/items" },
            Keys(f.Provides, "node:catalog").ToArray());
        // маршрутизатор Express (api.get('/health')) — не вызов клиента
        Assert.Empty(Keys(f.Requires, "node:bff"));
    }

    [Fact]
    public void Resources_come_from_packages_and_addresses()
    {
        var f = Shop.Value;
        List<string> Signals(string element) => f.Resources.Where(r => r.Element == element).Select(r => r.Signal.Value).ToList();

        Assert.Contains("npm:keycloak-js", Signals("node:web"));
        Assert.Contains("npm:clsx", Signals("node:web"));                         // через библиотеку @shop/ui
        Assert.Contains("npm:pg", Signals("node:bff"));                           // через @shop/db
        Assert.Contains("npm:ioredis", Signals("node:bff"));
        Assert.DoesNotContain("npm:@shop/ui", Signals("node:web"));               // своя библиотека — не ресурс
        Assert.Contains(f.Resources, r => r.Element == "node:web" && r.Signal.Kind == ResourceSignal.Url && r.Signal.Value.Contains("partner.example.com"));
        Assert.Contains(f.Resources, r => r.Element == "node:bff" && r.Signal.Kind == ResourceSignal.Url && r.Signal.Value.Contains("catalog-api"));
    }

    [Fact]
    public void Rules_find_addresses_locks_secrets_and_versions()
    {
        var findings = Shop.Value.Findings;
        Assert.Contains(findings, x => x.RuleId == "NODE001" && x.Element == "node:web" && x.Message.Contains("partner.example.com"));
        Assert.DoesNotContain(findings, x => x.RuleId == "NODE001" && x.Element == "node:bff");   // сервису адрес из конфигурации — норма
        Assert.Contains(findings, x => x.RuleId == "NODE003" && x.Key == "locks|.");
        var secret = Assert.Single(findings, x => x.RuleId == "NODE004");
        Assert.Equal("@shop/web|VITE_CLIENT_SECRET", secret.Key);
        Assert.Equal("apps/web/.env", secret.File);
        Assert.DoesNotContain("s3cr3t", secret.Message);
        Assert.Contains(findings, x => x.RuleId == "NODE005" && x.Subject == "react");
        Assert.DoesNotContain(findings, x => x.RuleId == "NODE002");                             // lock-файл в корне рабочей области
    }

    [Fact]
    public void Frontends_find_node_services_by_contracts()
    {
        var manifest = ProtocolJson.ReadManifestFile(ManifestPath());
        var links = ContractMatcher.Match([Shop.Value], [manifest]).Merged().ToList();

        Assert.Contains(links, l => l.From == "node:web" && l.To == "node:bff");
        Assert.Contains(links, l => l.From == "node:admin" && l.To == "node:catalog");
    }

    [Theory]
    [InlineData("/api/orders", "/api/orders")]
    [InlineData("${API}/api/payments/${id}", "/api/payments/{x}")]
    [InlineData("/api/x?page=1", "/api/x")]
    [InlineData("/api/x/", "/api/x")]
    [InlineData("https://partner.example.com/v1", "https://partner.example.com/v1")]
    [InlineData("/assets/logo.svg", null)]
    [InlineData("./relative", null)]
    [InlineData("//cdn.example.com/x", null)]
    [InlineData("/", null)]
    [InlineData("not a path", null)]
    public void Api_paths_are_normalized(string raw, string? expected) => Assert.Equal(expected, ApiPath.Normalize(raw));

    [Fact]
    public void Comments_are_masked_but_strings_stay()
    {
        var js = JsText.FromCode("const a = 'x // y'; // fetch('/gone')\nconst b = `t ${'q'} // n`; /* fetch('/also') */ go();");
        Assert.Contains("'x // y'", js.Text);
        Assert.Contains("`t ${'q'} // n`", js.Text);
        Assert.DoesNotContain("/gone", js.Text);
        Assert.DoesNotContain("/also", js.Text);
        Assert.Equal(2, js.LineOf(js.Text.IndexOf("go()", StringComparison.Ordinal)));
    }

    [Fact]
    public void Yaml_spec_is_read_by_indentation()
    {
        var spec = SpecClients.ParseYaml("openapi: 3.0.1\ninfo:\n  title: Orders | v2\npaths:\n  /orders:\n    get:\n      operationId: list\n  '/orders/{id}':\n    delete: {}\ncomponents: {}\n");
        Assert.NotNull(spec);
        Assert.Equal("Orders | v2", spec!.Title);
        Assert.Equal(new[] { "DELETE /orders/{id}", "GET /orders" }, spec.Endpoints.Select(e => $"{e.Method} {e.Path}").Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void Pnpm_workspace_packages_are_read()
    {
        var list = PackageScanner.PnpmWorkspaces("packages:\n  - 'apps/*'\n  - \"libs/**\"\n  - '!**/test/**'\ncatalog:\n  react: ^19\n").ToList();
        Assert.Equal(new[] { "apps/*", "libs/**" }, list.ToArray());
    }

    // ------------------------------------------------------------------ Acme: фронт уходит от dotnet к node, модель та же

    /// <summary>Acme с фрагментом node (как готовый файл; манифест — из исходников, по нему оркестратор узнаёт replaces).</summary>
    private static EngineResult AcmeWithNode(TempDir copy)
    {
        ProtocolJson.WriteFile(Path.Combine(copy.Path, "node.fragment.json"), NodeAnalyzer.Analyze(copy.Path));
        var configPath = Path.Combine(copy.Path, "c4gen.json");
        var config = Fixture.Json(configPath)!.AsObject();
        config["analyzers"] = new JsonObject
        {
            ["node"] = new JsonObject { ["fragment"] = "node.fragment.json", ["manifest"] = ManifestPath() },
        };
        File.WriteAllText(configPath, config.ToJsonString());
        return C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true });
    }

    [Fact]
    public void Acme_frontend_moves_to_node_with_the_same_relations()
    {
        using var copy = Fixture.Copy("Acme");
        var result = AcmeWithNode(copy);
        var model = result.Model;
        Model.C4Element ByTitle(string title) => model.AllElements().Single(e => e.Kind == "container" && e.Title == title);
        Model.C4Relation? Relation(string source, string target, string? kind) =>
            model.Relations.FirstOrDefault(r => r.Source == source && r.Target == target && r.Kind == kind);

        // фронт один — от node, в системе из записи реестра, с тем же id
        var front = Assert.Single(model.AllElements(), e => e.Tags.Contains("frontend"));
        Assert.Contains("node", front.Tags);
        Assert.Equal("external", front.Parent!.Id);
        Assert.Equal("acme_portal", front.Id);

        // каталог endpoints → маршрут внешнего шлюза (через via — подпись сервиса)
        var toGateway = Relation(front.Fqn, ByTitle("ExternalGateway").Fqn, "http");
        Assert.NotNull(toGateway);
        Assert.False(toGateway!.Inferred);
        Assert.Contains("Payments", toGateway.Title);

        // копия спеки History у фронта (orval): внешний шлюз History не пропускает — напрямую, как у .NET
        Assert.NotNull(Relation(front.Fqn, ByTitle("History").Fqn, "http"));
        Assert.Null(Relation(front.Fqn, ByTitle("InternalGateway").Fqn, "http"));

        var keycloak = Assert.Single(model.ResourceIds, x => x.Value == "keycloak").Key;
        var login = Relation(front.Fqn, keycloak, "uses");
        Assert.NotNull(login);
        Assert.Equal("вход пользователя", login!.Title);

        // actors.client.uses → фронт другого анализатора; предупреждение .NET снято
        Assert.Contains(model.Relations, r => r.Source == "client" && r.Target == front.Fqn);
        Assert.DoesNotContain(result.Diagnostics.Warnings, w => w.Contains("actors[client].uses", StringComparison.Ordinal));
        // фронт в солюшене бэка своей системы — виден во вью уровня 2
        Assert.True(front.InSolution("Acme.External"));

        // вызов без адресата — та же находка API001
        Assert.Contains("/api/reports/monthly", result.Diagnostics.UnmatchedFrontendCalls["acme-portal"]);
        var quality = QualityAnalyzer.Run(result, new QualityOptions { AuditPackages = false });
        Assert.Contains(quality.Findings, x => x.RuleId == "API001" && x.Message.Contains("/api/reports/monthly"));
        Assert.Contains(quality.Findings, x => x.RuleId == "NODE002" && x.Analyzer == "node");
    }

    [Fact]
    public void Without_node_dotnet_still_finds_the_frontend()
    {
        using var copy = Fixture.Copy("Acme");
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true });
        var front = Assert.Single(result.Model.AllElements(), e => e.Tags.Contains("frontend"));
        Assert.DoesNotContain("node", front.Tags);
    }

    [Fact]
    public void Dotnet_offers_gateway_routes_as_contracts()
    {
        using var copy = Fixture.Copy("Acme");
        var fragment = DotnetAnalyzer.Analyze(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true, HandedOver = ["frontend"] },
            null, "test", CancellationToken.None);

        var route = Assert.Single(fragment.Provides, p => p.Contract.Kind == WellKnownContracts.HttpRoute && p.Contract.Key == "* /api/payments/**");
        Assert.Equal("dotnet:payments", route.Contract.Attribute("via"));
        Assert.Contains(fragment.Provides, p => p.Contract.Key == "* /api/history/**" && p.Contract.Attribute("via") == "dotnet:history");
        // фронт отдан node: ни единицы фронта, ни его вызовов
        Assert.DoesNotContain(fragment.Units, u => u.Kind == "frontend");
        Assert.DoesNotContain(fragment.Requires, r => r.Contract.Kind == WellKnownContracts.HttpRoute);
    }

    [Fact]
    public void Node_sources_are_passed_to_the_analyzer_as_paths_and_exclude()
    {
        var manifest = ProtocolJson.ReadManifestFile(ManifestPath());
        var config = new Config.C4GenConfig { BaseDirectory = "/repo" };
        config.Sources.Add(new Config.SourceConfig { Analyzer = "node", Path = "frontend/*", Exclude = ["@acme/storybook"] });
        config.Sources.Add(new Config.SourceConfig { Analyzer = "node", Path = "apps/admin", Enabled = false });
        config.Sources.Add(new Config.SourceConfig { Analyzer = "dotnet", Path = "Acme.slnx" });
        var warnings = new List<string>();

        var settings = Orchestrator.SettingsFor(manifest, null, config, warnings)!;
        Assert.Equal(new[] { "/repo/frontend/*" }, settings["paths"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal("@acme/storybook", settings["exclude"]![0]!.GetValue<string>());
        Assert.Empty(warnings);

        // свои настройки анализатора дополняются, а не заменяются
        var own = new JsonObject { ["paths"] = new JsonArray("/other"), ["endpointFiles"] = new JsonArray("src/api.ts") };
        var merged = Orchestrator.SettingsFor(manifest, own, config)!;
        Assert.Equal(new[] { "/other", "/repo/frontend/*" }, merged["paths"]!.AsArray().Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal("src/api.ts", merged["endpointFiles"]![0]!.GetValue<string>());
        Assert.Single(own["paths"]!.AsArray());   // исходные настройки не тронуты

        // без источников — настройки как есть
        Assert.Null(Orchestrator.SettingsFor(manifest, null, new Config.C4GenConfig()));
    }
}
