using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Tests;

/// <summary>
/// Сквозной прогон на стенде tests/fixtures/Acme (два солюшена, YARP и Ocelot, Kafka-события, Postgres,
/// внешний HTTP по шаблону с Keycloak, React-фронт с каталогом endpoints, openapi-спека).
/// Нужен установленный .NET SDK (MSBuild берётся из него).
/// </summary>
public class AcmeFixtureTests : IDisposable
{
    private readonly TempDir copy = Fixture.Copy("Acme");
    private readonly Lazy<EngineResult> result;

    public AcmeFixtureTests() => result = new(() => C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path] }));

    public void Dispose() => copy.Dispose();

    private C4Model Model => result.Value.Model;

    private C4Element Element(string title) =>
        Model.AllElements().Single(e => e.Kind == "container" && e.Title == title);

    private C4Relation? Relation(string from, string to, string? kind) =>
        Model.Relations.FirstOrDefault(r => r.Source == from && r.Target == to && r.Kind == kind);

    [Fact]
    public void Snapshot_tracks_environment_even_when_generated_files_are_unchanged()
    {
        var first = result.Value;
        Assert.Null(first.Config.Scan.Environment);
        Assert.Equal("", SnapshotStore.Load(first.OutputDir, first.SnapshotId!)!.Environment);

        var path = Path.Combine(copy.Path, "c4gen.json");
        var json = Fixture.Json(path)!;
        json["analyzers"]!["dotnet"]!["settings"]!["environment"] = "Staging";
        File.WriteAllText(path, json.ToJsonString());
        var options = new EngineOptions { Inputs = [copy.Path] };
        var second = C4GenEngine.Run(options);
        Assert.Equal("Staging", second.Config.Scan.Environment);
        Assert.NotEqual(first.SnapshotId, second.SnapshotId);
        Assert.Equal("Staging", SnapshotStore.Load(second.OutputDir, second.SnapshotId!)!.Environment);
        Assert.Equal(second.SnapshotId, C4GenEngine.Run(options).SnapshotId);
        Assert.Equal(new[] { "Staging", "" }, SnapshotStore.List(first.OutputDir).Select(s => s.Environment));
    }

    [Fact]
    public void Snapshot_environment_matches_the_route_selected_by_the_analyzer()
    {
        var gateway = Path.Combine(copy.Path, "src", "Gateways", "Acme.InternalGateway");
        var staging = File.ReadAllText(Path.Combine(gateway, "appsettings.json"))
            .Replace("history-cluster", "payments-cluster").Replace("acme-history-api", "acme-payments-api");
        File.WriteAllText(Path.Combine(gateway, "appsettings.Staging.json"), staging);
        var path = Path.Combine(copy.Path, "c4gen.json");
        var json = Fixture.Json(path)!;
        json["analyzers"]!["dotnet"]!["settings"]!["environment"] = "Staging";
        File.WriteAllText(path, json.ToJsonString());

        var run = result.Value;
        var snapshot = SnapshotStore.Load(run.OutputDir, run.SnapshotId!)!;
        Assert.Equal("Staging", snapshot.Environment);
        var routes = snapshot.Relations.Where(r => r.Source == Element("InternalGateway").Fqn && r.Kind == "proxy");
        Assert.Equal(Element("Payments").Fqn, Assert.Single(routes).Target);
        Assert.NotNull(Relation(Element("InternalGateway").Fqn, Element("Payments").Fqn, "proxy"));
    }

    [Fact]
    public void Containers_and_systems()
    {
        Assert.Equal(["ExternalGateway", "History", "InternalGateway", "Payments", "acme-portal"],
            Model.AllElements().Where(e => e.Kind == "container").Select(e => e.Title).Order(StringComparer.Ordinal));
        Assert.Equal("internal", Element("Payments").Parent!.Id);
        Assert.Equal("external", Element("ExternalGateway").Parent!.Id);
        Assert.Equal("external", Element("acme-portal").Parent!.Id);
        Assert.Contains("gateway", Element("InternalGateway").Tags);
        Assert.Contains("frontend", Element("acme-portal").Tags);
    }

    [Fact]
    public void Gateways_proxy_to_services()
    {
        var yarp = Relation(Element("InternalGateway").Fqn, Element("History").Fqn, "proxy");
        Assert.NotNull(yarp);
        Assert.False(yarp!.Inferred); // хост acme-history-api → History

        var ocelot = Relation(Element("ExternalGateway").Fqn, Element("Payments").Fqn, "proxy");
        Assert.NotNull(ocelot); // ServiceName payments
    }

    [Fact]
    public void Events_resources_and_external_http()
    {
        var payments = Element("Payments").Fqn;

        var events = Relation(payments, Element("History").Fqn, "async");
        Assert.NotNull(events);
        Assert.Contains("PaymentCreated", events!.Title);
        Assert.Contains(events.Evidence!, e => e.Contains("CreatePaymentHandler.cs"));

        Assert.NotNull(Relation(payments, payments + "_db", "uses"));        // своя БД (Npgsql + DbContext)
        Assert.NotNull(Relation(payments, "scoring", "http"));               // шаблон ExternalHttp → resources.scoring
        Assert.NotNull(Relation(payments, "keycloak", "uses"));              // IdentityProviderAddress
        Assert.DoesNotContain(Model.AllElements(), e => e.Title.Contains("legacy", StringComparison.OrdinalIgnoreCase)); // IsDisabled
        Assert.DoesNotContain(Model.Relations, r => r.Target.Contains("kafka")); // события сопоставлены — брокер не нужен

        // библиотека Payments.Application подключена и к шлюзу, но её дом — Payments: шлюз событий не публикует
        Assert.Null(Relation(Element("ExternalGateway").Fqn, Element("History").Fqn, "async"));
        Assert.Contains(result.Value.Diagnostics.LibraryHomes, h => h.Library == "Acme.Payments.Application" && h.Home == "Payments");
    }

    [Fact]
    public void Frontend_goes_through_gateway_by_endpoint_catalog()
    {
        var front = Element("acme-portal").Fqn;
        var toGateway = Relation(front, Element("ExternalGateway").Fqn, "http");
        Assert.NotNull(toGateway);
        Assert.False(toGateway!.Inferred);
        Assert.Contains("Payments", toGateway.Title);

        Assert.NotNull(Relation(front, "keycloak", "uses"));       // keycloak-js

        // копия спеки у фронта (orval → src/clients/history/openapi.json, title «Acme.History.Api | v1»);
        // внешний шлюз History не проксирует — связь напрямую
        Assert.NotNull(Relation(front, Element("History").Fqn, "http"));
        Assert.DoesNotContain(result.Value.Diagnostics.Warnings, w => w.Contains("openapi.json"));
        Assert.Contains(Model.Relations, r => r.Source == "client" && r.Target == front);  // resources.client.uses
        Assert.Contains("/api/reports/monthly", result.Value.Diagnostics.UnmatchedFrontendCalls["acme-portal"]);
    }

    [Fact]
    public void Writes_model_report_and_cache_then_is_up_to_date()
    {
        var first = result.Value;
        Assert.True(File.Exists(Path.Combine(first.OutputDir, "_spec", "spec.c4")));
        Assert.True(File.Exists(Path.Combine(first.OutputDir, "c4gen-report.md")));
        Assert.True(File.Exists(Path.Combine(first.OutputDir, ".c4gen", "cache.json")));

        var second = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true });
        Assert.True(second.UpToDate, string.Join(", ", second.Changes));
        Assert.Equal(0, second.CacheMisses);

        // снимок модели сохранён и стал базой
        Assert.NotNull(first.SnapshotId);
        Assert.Single(SnapshotStore.List(first.OutputDir));
        Assert.Equal(first.SnapshotId, SnapshotStore.GetBase(first.OutputDir));

        var explain = Explainer.Explain(second, "Acme.Payments.Api");
        Assert.Contains("-[async]->", explain);
    }

    [Fact]
    public void Scaffold_proposes_sources_and_leaves_elements_to_the_registry()
    {
        var proposal = ConfigScaffolder.Propose(result.Value);
        Assert.Empty(proposal.Config.Elements);                                  // реестр пополняется через «найдено N новых»
        Assert.Equal(2, proposal.Config.SourcesOf("dotnet").Count());
        Assert.Contains(proposal.Notes, n => n.Contains("найдено новых", StringComparison.Ordinal));

        var existing = C4GenConfig.Load(Path.Combine(copy.Path, "c4gen.json"));
        var elements = existing.Elements.Count;
        var changes = new List<string>();
        var merged = ConfigScaffolder.Merge(existing, proposal.Config, changes);
        Assert.Equal(elements, merged.Elements.Count);                           // реестр не тронут
        Assert.Equal(2, merged.Systems.Count);                                   // свои systems не заменены
    }

    [Fact]
    public void Registry_fills_from_generation_and_then_has_nothing_new()
    {
        // пустой реестр: всё найденное — «новое»
        var path = Path.Combine(copy.Path, "c4gen.json");
        var config = C4GenConfig.Load(path);
        config.Elements.Clear();
        File.WriteAllText(path, config.SerializeMinimal());

        var first = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path] });
        var state = first.Registry!;
        Assert.Empty(state.Entries);
        var payments = Assert.Single(state.New, c => c.Entry.ProjectKeys.Contains("Acme.Payments.Api"));
        Assert.Equal(ElementEntry.Service, payments.Entry.Type);
        Assert.Equal("payments", payments.Entry.Id);
        Assert.True(payments.Suggested);
        Assert.Contains(state.New, c => c.Entry.Type == ElementEntry.Frontend && c.Entry.ProjectKeys.Contains("acme-portal"));
        Assert.Contains(state.New, c => c.Entry.Type == ElementEntry.Resource && c.Entry.Id == "postgres");
        Assert.All(state.New.Where(c => c.Entry.Type == ElementEntry.Library), c => Assert.False(c.Suggested));
        // состояние — рядом с кэшем, не в c4gen.json
        Assert.Equal(state.New.Count, RegistryState.Read(first.OutputDir)!.New.Count);
        Assert.Empty(C4GenConfig.Load(path).Elements);

        // одна кнопка: всё (с библиотеками) → реестр
        config = C4GenConfig.Load(path);
        var changes = new List<string>();
        Assert.Equal(state.New.Count, RegistryState.Apply(config, state.New.Select(c => c.Entry), changes));
        File.WriteAllText(path, config.SerializeMinimal());

        var second = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path] });
        Assert.Empty(second.Registry!.New);                                      // «новых нет»
        Assert.All(second.Registry.Entries, e => Assert.Equal(RegistryEntryState.Found, e.Status));
        Assert.Equal(
            first.Model.AllElements().Where(e => e.Kind == "container").Select(e => e.Fqn).Order(StringComparer.Ordinal),
            second.Model.AllElements().Where(e => e.Kind == "container").Select(e => e.Fqn).Order(StringComparer.Ordinal));
    }

    // ------------------------------------------------------------------ связи из реестра (v74)

    /// <summary>Поправить elements в копии Acme до запуска.</summary>
    private void Elements(Action<System.Text.Json.Nodes.JsonArray> change)
    {
        var path = Path.Combine(copy.Path, "c4gen.json");
        var json = Fixture.Json(path)!;
        change(json["elements"]!.AsArray());
        File.WriteAllText(path, json.ToJsonString());
    }

    private static System.Text.Json.Nodes.JsonObject Entry(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void Frontend_call_from_registry_is_drawn_with_its_title()
    {
        // фикстура: acme_portal → scoring «виджет скоринга»; анализ этой связи не находит
        var front = Element("acme-portal").Fqn;
        var call = Assert.Single(Model.Relations, r => r.Source == front && r.Target == "scoring");
        Assert.Equal("виджет скоринга", call.Title);
        Assert.Equal("http", call.Kind);
        Assert.Contains("c4gen.json", call.Evidence!);
    }

    [Fact]
    public void Call_that_analysis_already_found_only_gets_the_title()
    {
        Elements(elements =>
        {
            var front = elements[0]!.AsObject();
            front["calls"]!.AsArray().Add(Entry("""{ "to": "Acme.History.Api", "title": "история платежей" }"""));
            // у сервиса: найденная связь без подписи в записи — без изменений, новая — «вызывает»
            elements.Add(Entry("""
                { "type": "service", "find": [ { "by": "project", "value": "Acme.Payments.Api" } ],
                  "calls": [ { "to": "scoring" }, { "to": "acme_portal" }, { "to": "nowhere" } ] }
                """));
        });

        var front = Element("acme-portal").Fqn;
        var history = Element("History").Fqn;
        var toHistory = Assert.Single(Model.Relations, r => r.Source == front && r.Target == history);   // одна стрелка, не две
        Assert.Equal("история платежей", toHistory.Title);
        Assert.Equal("http", toHistory.Kind);
        Assert.Contains("c4gen.json", toHistory.Evidence!);

        var payments = Element("Payments").Fqn;
        var toScoring = Assert.Single(Model.Relations, r => r.Source == payments && r.Target == "scoring");
        Assert.NotEqual("вызывает", toScoring.Title);                                                      // подпись анализа осталась
        var toFront = Assert.Single(Model.Relations, r => r.Source == payments && r.Target == front);
        Assert.Equal("вызывает", toFront.Title);
        Assert.Contains(result.Value.Diagnostics.Warnings, w => w.Contains("calls: 'nowhere' не найден"));
    }

    [Fact]
    public void Call_to_a_per_service_database_titles_the_own_database()
    {
        // postgres — scope perService: у Payments своя payments_db, связь uses с ней уже найдена
        Elements(elements => elements.Add(Entry("""
            { "type": "service", "find": [ { "by": "project", "value": "Acme.Payments.Api" } ],
              "calls": [ { "to": "postgres", "title": "хранит платежи" } ] }
            """)));

        var payments = Element("Payments").Fqn;
        var toDb = Assert.Single(Model.Relations, r => r.Source == payments && r.Target == payments + "_db");
        Assert.Equal("uses", toDb.Kind);
        Assert.Equal("хранит платежи", toDb.Title);
        Assert.DoesNotContain(Model.Roots, r => r.Id == "postgres");                       // лишней общей БД нет
        Assert.DoesNotContain(Model.Relations, r => r.Source == payments && r.Target == "postgres");
        Assert.DoesNotContain(result.Value.Diagnostics.Warnings, w => w.Contains("calls: 'postgres' не найден", StringComparison.Ordinal));
    }

    [Fact]
    public void Calls_of_a_per_service_database_go_from_every_copy()
    {
        // решение 22.12: у БД perService связь от каждой копии, общей БД postgres нет
        Elements(elements => elements.Add(Entry("""{ "type": "resource", "id": "postgres", "calls": [ { "to": "scoring", "title": "выгрузка" } ] }""")));

        var copies = result.Value.Model.DatabaseResources.Where(x => x.Value == "postgres").Select(x => x.Key).ToList();
        Assert.Contains(Element("Payments").Fqn + "_db", copies);
        foreach (var db in copies)
            Assert.Equal("выгрузка", Assert.Single(Model.Relations, r => r.Source == db && r.Target == "scoring").Title);
        Assert.DoesNotContain(Model.Roots, r => r.Id == "postgres");
        Assert.DoesNotContain(Model.Relations, r => r.Source == "postgres");
    }

    [Fact]
    public void Resource_calls_and_library_calls()
    {
        Elements(elements =>
        {
            elements.Add(Entry("""{ "type": "resource", "id": "keycloak", "calls": [ { "to": "scoring", "title": "федерация" } ] }"""));
            // у библиотеки calls — ошибка проверки, генерация его не проводит
            elements.Add(Entry("""
                { "type": "library", "find": [ { "by": "project", "value": "Acme.Payments.Application" } ],
                  "calls": [ { "to": "scoring", "title": "из библиотеки" } ] }
                """));
        });

        var federation = Assert.Single(Model.Relations, r => r.Source == "keycloak" && r.Target == "scoring");
        Assert.Equal("федерация", federation.Title);
        Assert.DoesNotContain(Model.Relations, r => r.Title == "из библиотеки");
    }

    [Fact]
    public void Calls_survive_a_rerun_from_cache()
    {
        var first = result.Value;
        var front = Element("acme-portal").Fqn;
        Assert.Contains(first.Model.Relations, r => r.Source == front && r.Target == "scoring" && r.Title == "виджет скоринга");

        var second = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path] });
        Assert.True(second.CacheHits > 0);
        Assert.Single(second.Model.Relations, r => r.Source == front && r.Target == "scoring" && r.Title == "виджет скоринга");
    }
}
