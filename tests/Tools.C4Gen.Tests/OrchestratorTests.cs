using System.Text.Json.Nodes;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Output;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Tests;

/// <summary>
/// Этап 1 выделения анализатора dotnet: модель, собранная из фрагмента (JSON туда и обратно), должна совпадать
/// с моделью движка v2 — тот же LikeC4, тот же отчёт, те же находки. Это критерий приёмки из ADR.
/// </summary>
public class OrchestratorTests : IDisposable
{
    private readonly TempDir copy = Fixture.Copy("Acme");

    public void Dispose() => copy.Dispose();

    private EngineResult Run(AnalyzerMode mode) =>
        C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true, Analyzers = mode });

    [Fact]
    public void Model_from_fragment_matches_v2()
    {
        var v2 = Run(AnalyzerMode.Legacy);
        var v3 = Run(AnalyzerMode.InProcess);

        var expected = LikeC4Writer.Render(v2.Model, v2.Config, "Acme").Select(f => (f.RelativePath, f.Content)).ToList();
        var actual = LikeC4Writer.Render(v3.Model, v3.Config, "Acme").Select(f => (f.RelativePath, f.Content)).ToList();
        Assert.Equal(expected.Select(f => f.RelativePath), actual.Select(f => f.RelativePath));
        foreach (var (file, content) in expected)
            Assert.Equal(content, actual.Single(f => f.RelativePath == file).Content);

        Assert.Equal(v2.Changes, v3.Changes);
        Assert.Equal(
            ReportWriter.Render(v2.Model, v2.Diagnostics, "Acme", v2.Projects.Count),
            ReportWriter.Render(v3.Model, v3.Diagnostics, "Acme", v3.Projects.Count));
    }

    [Fact]
    public void Findings_survive_the_fragment()
    {
        var v2 = QualityAnalyzer.Run(Run(AnalyzerMode.Legacy), new QualityOptions { AuditPackages = false });
        var v3 = QualityAnalyzer.Run(Run(AnalyzerMode.InProcess), new QualityOptions { AuditPackages = false });

        Assert.NotEmpty(v2.Findings);
        Assert.Equal(v2.Findings.Select(f => f.Fingerprint).Order(), v3.Findings.Select(f => f.Fingerprint).Order());
        Assert.Equal(v2.Findings.Select(f => f.Message).Order(), v3.Findings.Select(f => f.Message).Order());
    }

    [Fact]
    public void Grpc_address_in_config_gives_grpc_relation_in_both_engines()
    {
        var settings = Path.Combine(copy.Path, "src", "Services", "Payments", "Acme.Payments.Api", "appsettings.json");
        var json = Fixture.Json(settings)!.AsObject();
        json["Grpc"] = new JsonObject { ["History"] = new JsonObject { ["Address"] = "http://acme-history-api:5001" } };
        File.WriteAllText(settings, json.ToJsonString());

        foreach (var mode in new[] { AnalyzerMode.Legacy, AnalyzerMode.InProcess })
        {
            var model = Run(mode).Model;
            string Fqn(string title) => model.AllElements().Single(e => e.Kind == "container" && e.Title == title).Fqn;
            var payments = Fqn("Payments");
            var history = Fqn("History");
            var grpc = Assert.Single(model.Relations, r => r.Source == payments && r.Target == history && r.Kind == "grpc");
            Assert.Equal("gRPC", grpc.Technology);
            Assert.DoesNotContain(model.Relations, r => r.Source == payments && r.Target == history && r.Kind == "http");
        }
    }

    [Fact]
    public void Fragment_is_valid_for_its_manifest()
    {
        var fragment = AcmeFragment();
        var manifest = ProtocolJson.ReadManifestFile(ManifestPath());

        Assert.Empty(FragmentValidator.Validate(manifest));
        var issues = FragmentValidator.Validate(fragment, manifest);
        Assert.DoesNotContain(issues, i => i.IsError);
        Assert.Contains(fragment.Units, u => u.Name == "Acme.Payments.Api" && u.Kind == "service");
        // факты — в общих полях протокола, своего формата у .NET нет; dotnet.run — только отчёт о прогоне
        Assert.False(fragment.Extensions.ContainsKey("dotnet.projects"));
        Assert.True(fragment.Extensions.ContainsKey(FragmentBridge.RunExtension));
        Assert.Contains(fragment.Units, u => u.Facts.Any(f => f.Kind == FactKinds.MessagePublish));
        Assert.Contains(fragment.Units, u => u.Facts.Any(f => f.Kind == FactKinds.SourceFile));
        Assert.All(fragment.Units, u => Assert.True(u.Metadata.ContainsKey("dotnet.kind")));
    }

    [Fact]
    public void Model_without_run_report_is_the_same()
    {
        // отчёт о прогоне (dotnet.run) необязателен: модель строится только по полям протокола
        var fragment = AcmeFragment();
        var withRun = FragmentBridge.Import(fragment, Config.C4GenConfig.Load(Path.Combine(copy.Path, "c4gen.json")), null, copy.Path, Path.Combine(copy.Path, "out"));
        fragment.Extensions.Remove(FragmentBridge.RunExtension);
        var withoutRun = FragmentBridge.Import(fragment, Config.C4GenConfig.Load(Path.Combine(copy.Path, "c4gen.json")), null, copy.Path, Path.Combine(copy.Path, "out"));

        Assert.Equal(withRun.Model.AllElements().Select(e => e.Fqn), withoutRun.Model.AllElements().Select(e => e.Fqn));
        Assert.Equal(withRun.Model.Relations.Select(r => $"{r.Source}|{r.Target}|{r.Kind}|{r.Title}"),
            withoutRun.Model.Relations.Select(r => $"{r.Source}|{r.Target}|{r.Kind}|{r.Title}"));
    }

    [Fact]
    public void Projects_round_trip_through_units()
    {
        var scan = C4GenEngine.Scan(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true });
        var facts = FragmentBridge.Capture(scan);
        var fragment = new Fragment { Analyzer = new AnalyzerRef { Id = "dotnet", Version = "test" }, Root = scan.RootDir, Units = facts.Units };
        var back = DotnetFacts.ToProjects(fragment, scan.RootDir);

        Assert.Equal(scan.Projects.Keys, back.Keys);
        foreach (var (path, original) in scan.Projects)
        {
            var restored = back[path];
            Assert.Equal(original.Kind, restored.Kind);
            Assert.Equal(original.Solutions, restored.Solutions);
            Assert.Equal(original.ProjectReferences, restored.ProjectReferences);
            Assert.Equal(original.Packages, restored.Packages);
            Assert.Equal(original.Facts, restored.Facts);
            Assert.Equal(original.SourceFiles, restored.SourceFiles);
            Assert.Equal(original.GatewayRoutes, restored.GatewayRoutes);
            Assert.Equal(original.GatewayFiles, restored.GatewayFiles);
            Assert.Equal(original.ApiReferences, restored.ApiReferences);
            Assert.Equal(original.OpenApiDocs.Select(d => (d.File, d.Title, d.Endpoints.Count)), restored.OpenApiDocs.Select(d => (d.File, d.Title, d.Endpoints.Count)));
            Assert.Equal(original.C4Properties.OrderBy(x => x.Key), restored.C4Properties.OrderBy(x => x.Key));
        }
    }

    // ------------------------------------------------------------------ анализатор отдаёт факты, модель — у оркестратора

    private Fragment AcmeFragment() =>
        DotnetAnalyzer.Analyze(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true }, null, "test", CancellationToken.None);

    [Fact]
    public void Dotnet_fragment_carries_facts_not_a_model()
    {
        var fragment = AcmeFragment();

        // ни систем, ни ресурсов каталога, ни стрелок: это решения оркестратора
        Assert.DoesNotContain(fragment.Elements, e => e.Kind is "system" or "actor");
        Assert.Empty(fragment.Relations);
        Assert.All(fragment.Elements.Where(e => e.Kind == "container"), c => Assert.Null(c.Parent));
        // контракты — чтобы другие экосистемы нашли .NET-сервисы
        Assert.Contains(fragment.Provides, p => p.Contract.Kind == WellKnownContracts.MessageTopic);
        Assert.Contains(fragment.Requires, r => r.Contract.Kind == WellKnownContracts.MessageTopic && r.Relation == "async");
    }

    [Fact]
    public void Orchestrator_builds_the_model_by_its_own_config()
    {
        var fragment = AcmeFragment();
        var (config, configPath) = C4GenEngine.LoadConfig(null, copy.Path);
        var outDir = C4GenEngine.ResolveOutputDir(new EngineOptions { Inputs = [copy.Path] });

        config.Elements.Add(new Config.ElementEntry
        {
            System = "elsewhere",
            Find = [new Config.ResourceFind { By = Config.ResourceFind.Project, Value = "Acme.Payments.Api" }],
        });
        var model = FragmentBridge.Import(fragment, config, configPath, copy.Path, outDir).Model;

        var elsewhere = Assert.Single(model.Roots, r => r.Id == "elsewhere");
        Assert.Contains(elsewhere.Children, c => c.Kind == "container");
    }

    [Fact]
    public void Contracts_link_dotnet_with_other_ecosystems()
    {
        var topic = AcmeFragment().Provides.First(p => p.Contract.Kind == WellKnownContracts.MessageTopic).Contract.Key;
        File.WriteAllText(Path.Combine(copy.Path, "node.fragment.json"), $$"""
            {
              "protocol": "1",
              "analyzer": { "id": "node", "version": "test" },
              "root": ".",
              "elements": [ { "id": "node:notifier", "c4": "container", "title": "Notifier", "technology": "Node.js" } ],
              "requires": [ { "element": "node:notifier", "contract": { "kind": "message.topic", "key": "{{topic}}" }, "relation": "async", "title": "{{topic}}" } ]
            }
            """);
        var configPath = Path.Combine(copy.Path, "c4gen.json");
        var config = Fixture.Json(configPath)!.AsObject();
        config["analyzers"] = new JsonObject { ["node"] = new JsonObject { ["fragment"] = "node.fragment.json" } };
        File.WriteAllText(configPath, config.ToJsonString());

        var result = Run(AnalyzerMode.Legacy);

        // издатель .NET → подписчик Node
        Assert.Contains(result.Model.Relations, r => r.Target == "node.notifier" && r.Kind == "async" && r.Title!.Contains(topic, StringComparison.Ordinal));
        Assert.DoesNotContain(result.Diagnostics.Warnings, w => w.Contains("нет пары", StringComparison.Ordinal) && w.Contains(topic, StringComparison.Ordinal));
    }

    [Fact]
    public void Call_to_a_declared_external_system_works_without_dotnet()
    {
        // .NET выключен: модель начинается пустой, scoring нет ни во фрагменте, ни в модели — только в реестре и в calls
        File.WriteAllText(Path.Combine(copy.Path, "node.fragment.json"), """
            {
              "protocol": "1",
              "analyzer": { "id": "node", "version": "test" },
              "root": ".",
              "elements": [ { "id": "node:bff", "c4": "container", "title": "BFF", "technology": "Node.js" } ]
            }
            """);
        var configPath = Path.Combine(copy.Path, "c4gen.json");
        var config = Fixture.Json(configPath)!.AsObject();
        config["analyzers"] = new JsonObject
        {
            ["dotnet"] = new JsonObject { ["enabled"] = false },
            ["node"] = new JsonObject { ["fragment"] = "node.fragment.json" },
        };
        config["elements"] = JsonNode.Parse("""
            [
              { "type": "service", "find": [ { "by": "project", "value": "node:bff" } ], "calls": [ { "to": "scoring", "title": "проверка партнёра" } ] },
              { "type": "external", "id": "scoring", "title": "Скоринг партнёра" }
            ]
            """);
        config.Remove("actors");
        File.WriteAllText(configPath, config.ToJsonString());

        var result = Run(AnalyzerMode.InProcess);
        var model = result.Model;
        var scoring = Assert.Single(model.AllElements(), e => e.Id == "scoring" || e.Id.StartsWith("scoring_", StringComparison.Ordinal));
        var bff = Assert.Single(model.AllElements(), e => e.Title == "BFF");
        var call = Assert.Single(model.Relations, r => r.Source == bff.Fqn && r.Target == scoring.Fqn);
        Assert.Equal("проверка партнёра", call.Title);
        Assert.DoesNotContain(result.Diagnostics.Warnings, w => w.Contains("calls: 'scoring' не найден", StringComparison.Ordinal));
    }

    [Fact]
    public void Configured_call_titles_a_found_relation_instead_of_adding_a_second_one()
    {
        var model = new Model.C4Model();
        var a = model.AddRoot("a", "container", "A");
        var b = model.AddRoot("b", "container", "B");
        var c = model.AddRoot("c", "container", "C");
        model.Relations.Add(new Model.C4Relation("a", "b", "GET /x", Kind: "http", Evidence: ["a.cs:1 — x"]));

        Building.ConfiguredCalls.Apply(model.Relations, a, b, new Config.ElementLink { To = "b", Title = "отчёты" });
        Building.ConfiguredCalls.Apply(model.Relations, a, b, new Config.ElementLink { To = "b" });   // без подписи — найденная не меняется
        Building.ConfiguredCalls.Apply(model.Relations, a, c, new Config.ElementLink { To = "c" });
        Building.ConfiguredCalls.Apply(model.Relations, a, a, new Config.ElementLink { To = "a" });   // сама на себя — нельзя в LikeC4

        Assert.Equal(2, model.Relations.Count);
        var found = model.Relations.Single(r => r.Target == "b");
        Assert.Equal("отчёты", found.Title);
        Assert.Equal(new[] { "a.cs:1 — x", "c4gen.json" }, found.Evidence!.ToArray());
        var added = model.Relations.Single(r => r.Target == "c");
        Assert.Equal("вызывает", added.Title);
        Assert.Equal("http", added.Kind);
    }

    [Fact]
    public void Relations_of_one_pair_and_kind_merge()
    {
        var model = new Model.C4Model();
        NativeImporter.AddOrMerge(model, new Model.C4Relation("a", "b", "remote.call", Kind: "remote", Evidence: ["a.lua:1 — x"], Inferred: true));
        NativeImporter.AddOrMerge(model, new Model.C4Relation("a", "b", "logistics.request", Kind: "remote", Evidence: ["a.lua:9 — y"]));
        NativeImporter.AddOrMerge(model, new Model.C4Relation("a", "b", null, Kind: "patches"));

        Assert.Equal(2, model.Relations.Count);
        var remote = model.Relations.Single(r => r.Kind == "remote");
        Assert.Equal("remote.call, logistics.request", remote.Title);
        Assert.Equal(2, remote.Evidence!.Count);
        Assert.False(remote.Inferred);
    }

    [Fact]
    public void Evidence_of_other_roots_is_rewritten_from_the_profile()
    {
        using var profile = new TempDir();
        var inside = Path.Combine(profile.Path, "mods");
        var outside = Path.Combine(Path.GetTempPath(), "c4gen-mods-" + Guid.NewGuid().ToString("N"));
        Fragment Make(string root) => new()
        {
            Analyzer = new AnalyzerRef { Id = "factorio", Version = "test" },
            Root = root,
            Relations = { new FragmentRelation { From = "factorio:a", To = "factorio:b", Kind = "require", Evidence = [new EvidenceRef("a/control.lua", 3, "require")] } },
            Findings = { new FragmentFinding { RuleId = "FAC101", Message = "m", Key = "k", File = "a.zip/a/control.lua", Line = 1 } },
        };

        var local = Make(inside);
        Orchestrator.Localize(local, profile.Path);
        Assert.Equal("mods/a/control.lua", local.Relations[0].Evidence[0].File);
        Assert.Equal("mods/a.zip/a/control.lua", local.Findings[0].File);

        var remote = Make(outside);
        Orchestrator.Localize(remote, profile.Path);
        Assert.True(Path.IsPathRooted(remote.Relations[0].Evidence[0].File));
        Assert.EndsWith("a/control.lua", remote.Relations[0].Evidence[0].File);

        var relative = Make(".");
        Orchestrator.Localize(relative, profile.Path);
        Assert.Equal("a/control.lua", relative.Relations[0].Evidence[0].File);
    }

    [Theory]
    [InlineData("src/A.cs:12 — PublishAsync(X)")]
    [InlineData("appsettings.json — ExternalHttp:Routes:Scoring")]
    [InlineData("шлюз своей системы")]
    [InlineData("a — b — c")]
    public void Evidence_round_trip(string text) =>
        Assert.Equal(text, FragmentBridge.FormatEvidence(FragmentBridge.ParseEvidence(text)));

    // ------------------------------------------------------------------ этап 2: несколько анализаторов

    /// <summary>Подключает в c4gen.json копии фикстуры анализатор factorio готовым фрагментом из docs/protocol/examples.</summary>
    private void AddFactorio(bool dotnet = true, string? intoSystem = null)
    {
        var examples = Path.Combine(RepoRoot(), "docs", "protocol", "examples");
        var configPath = Path.Combine(copy.Path, "c4gen.json");
        var config = Fixture.Json(configPath)!.AsObject();
        // настройки dotnet из фикстуры (шаблоны HTTP с IdP) остаются: добавляется только factorio и флажок dotnet
        if (config["analyzers"] is not JsonObject analyzers) config["analyzers"] = analyzers = new JsonObject();
        if (analyzers["dotnet"] is not JsonObject dotnetConfig) analyzers["dotnet"] = dotnetConfig = new JsonObject();
        dotnetConfig["enabled"] = dotnet;
        analyzers["factorio"] = new JsonObject
        {
            ["fragment"] = Path.Combine(examples, "factorio", "modpack.fragment.json"),
            ["manifest"] = Path.Combine(examples, "manifests", "factorio.c4gen-analyzer.json"),
        };
        // своя система модпака → в систему из systems[]: явная система записи реестра (ключ — id элемента во фрагменте)
        if (intoSystem is not null)
        {
            if (config["elements"] is not JsonArray elements) config["elements"] = elements = new JsonArray();
            elements.Add(new JsonObject
            {
                ["system"] = intoSystem,
                ["find"] = new JsonArray(new JsonObject { ["by"] = "project", ["value"] = "factorio:modpack" }),
            });
        }
        File.WriteAllText(configPath, config.ToJsonString());
    }

    [Fact]
    public void Systems_rules_place_elements_of_any_analyzer()
    {
        var v2 = Run(AnalyzerMode.Legacy);
        AddFactorio(intoSystem: "internal");
        var mixed = Run(AnalyzerMode.Legacy);

        // своя система модпака растворилась в «internal», моды — её контейнеры, но файлы — в папке factorio
        Assert.DoesNotContain(mixed.Model.Roots, r => r.Id == "modpack");
        var mod = mixed.Model.AllElements().Single(e => e.Fqn == "internal.logistics_core");
        Assert.Equal("factorio", mod.OwningSolution);
        Assert.Contains(mixed.Model.AllElements(), e => e.Fqn == "internal.logistics_core.data");
        Assert.Contains(mixed.Model.Roots, r => r.Id == "base" && r.Kind == "external_system");

        var files = LikeC4Writer.Render(mixed.Model, mixed.Config, "Acme").ToDictionary(f => f.RelativePath, f => f.Content);
        Assert.Contains("extend internal {", files["factorio/2-containers/model.c4"]);
        Assert.Contains("factorio/3-components/logistics_core.c4", files.Keys);
        // .NET-часть та же
        foreach (var f in LikeC4Writer.Render(v2.Model, v2.Config, "Acme").Where(f => !f.RelativePath.StartsWith("_", StringComparison.Ordinal)))
            Assert.Equal(f.Content, files[f.RelativePath]);
    }

    [Fact]
    public void Placement_policy_is_shared()
    {
        var config = new Config.C4GenConfig
        {
            Systems = [new Config.SystemConfig { Id = "internal" }, new Config.SystemConfig { Id = "external" }],
            Sources =
            [
                new Config.SourceConfig { Analyzer = "dotnet", Path = "Acme.Internal*.slnx", System = "internal" },
                new Config.SourceConfig { Analyzer = "node", Path = "frontend/acme-portal", System = "external" },
            ],
        };
        Assert.Equal("internal", SystemPlacement.Rule(config, new PlacementSubject("Acme.Payments.Api", ["Acme.Internal"]))?.Id);
        Assert.Equal("external", SystemPlacement.Rule(config, new PlacementSubject("portal", [], IsFrontend: true, RelativePath: "frontend/acme-portal"))?.Id);
        // элемент любого анализатора — по явной системе (запись реестра или metadata.system фрагмента)
        Assert.Equal("internal", SystemPlacement.Rule(config, new PlacementSubject("logistics-core", [], Forced: "internal"))?.Id);
        Assert.Equal("other", SystemPlacement.Rule(config, new PlacementSubject("Acme.Payments.Api", ["Acme.Internal"], Forced: "other"))?.Id);
        Assert.Null(SystemPlacement.Rule(config, new PlacementSubject("Tool", ["Tools"])));
    }

    [Fact]
    public void Second_analyzer_adds_its_own_area()
    {
        var v2 = Run(AnalyzerMode.Legacy);
        AddFactorio();
        var mixed = Run(AnalyzerMode.Legacy); // других анализаторов в конфиге достаточно — оркестратор включается сам

        var files = LikeC4Writer.Render(mixed.Model, mixed.Config, "Acme").ToDictionary(f => f.RelativePath, f => f.Content);
        // .NET-часть не изменилась
        foreach (var f in LikeC4Writer.Render(v2.Model, v2.Config, "Acme").Where(f => !f.RelativePath.StartsWith("_", StringComparison.Ordinal)))
            Assert.Equal(f.Content, files[f.RelativePath]);

        // factorio — своя папка с уровнями, моды — контейнеры, стадии — компоненты
        Assert.Contains("factorio/2-containers/model.c4", files.Keys);
        Assert.Contains(files.Keys, k => k.StartsWith("factorio/3-components/", StringComparison.Ordinal));
        var mod = mixed.Model.AllElements().Single(e => e.Fqn == "modpack.logistics_core");
        Assert.Equal("container", mod.Kind);
        Assert.Contains("mod", mod.Tags);
        Assert.Contains(mixed.Model.AllElements(), e => e.Fqn == "modpack.logistics_core.data" && e.Kind == "component");
        Assert.Contains(mixed.Model.Roots, r => r.Id == "base" && r.Kind == "external_system");

        // виды связей из манифеста — в specification со стилем
        Assert.Contains(mixed.Model.Relations, r => r.Kind == "patches" && r.Source == "modpack.ui_tweaks");
        Assert.Contains("relationship patches {", files["_spec/spec.c4"]);
        Assert.Contains("color amber", files["_spec/spec.c4"]);
    }

    [Fact]
    public void Findings_of_other_analyzers_reach_quality()
    {
        AddFactorio();
        var report = QualityAnalyzer.Run(Run(AnalyzerMode.InProcess), new QualityOptions { AuditPackages = false });

        Assert.Contains(report.Findings, f => f.RuleId.StartsWith("ARCH", StringComparison.Ordinal));
        var fac = report.Findings.Where(f => f.RuleId.StartsWith("FAC", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(fac);
        Assert.All(fac, f => Assert.StartsWith("factorio|", f.Key));
    }

    [Fact]
    public void Without_dotnet_only_the_other_analyzer_remains()
    {
        AddFactorio(dotnet: false);
        var result = Run(AnalyzerMode.Legacy);

        Assert.DoesNotContain(result.Model.AllElements(), e => e.Kind == "container" && !e.Tags.Contains("factorio"));
        Assert.Contains(result.Model.Solutions, s => s.Solution == "factorio");
        Assert.Contains(result.Diagnostics.Warnings, w => w.Contains("нет подписчиков", StringComparison.Ordinal));
    }

    [Fact]
    public void Resource_signals_of_other_analyzers_use_the_same_catalog()
    {
        var path = Path.Combine(copy.Path, "node.fragment.json");
        File.WriteAllText(path, """
            {
              "protocol": "1",
              "analyzer": { "id": "node", "version": "test" },
              "root": ".",
              "elements": [ { "id": "node:bff", "c4": "container", "title": "Portal BFF", "technology": "Node.js" } ],
              "resources": [
                { "element": "node:bff", "signal": { "kind": "section", "value": "Redis:Connection" }, "evidence": [ { "file": "bff/config.ts", "line": 3, "what": "Redis:Connection" } ] },
                { "element": "node:bff", "signal": { "kind": "connectionString", "value": "Host=pg.internal;Port=5432" } }
              ]
            }
            """);
        var configPath = Path.Combine(copy.Path, "c4gen.json");
        var config = Fixture.Json(configPath)!.AsObject();
        config["analyzers"] = new JsonObject { ["node"] = new JsonObject { ["fragment"] = "node.fragment.json" } };
        File.WriteAllText(configPath, config.ToJsonString());

        var result = Run(AnalyzerMode.Legacy);

        var redis = Assert.Single(result.Model.ResourceIds, x => x.Value == "redis").Key;
        Assert.Contains(result.Model.Relations, r => r.Source == "node.bff" && r.Target == redis && r.Kind == "uses");
        // адрес без совпадения в каталоге — предупреждение, а не выдуманный ресурс
        Assert.Contains(result.Diagnostics.Warnings, w => w.Contains("pg.internal", StringComparison.Ordinal));
    }

    [Fact]
    public void Resource_overrides_from_elements_apply_in_both_engines()
    {
        var configPath = Path.Combine(copy.Path, "c4gen.json");
        var config = Fixture.Json(configPath)!.AsObject();
        // поправка найденного элемента по ключу (бывший словарь elements) поверх записи ресурса scoring
        config["elements"]!.AsArray().Add(new JsonObject
        {
            ["find"] = new JsonArray(new JsonObject { ["by"] = "project", ["value"] = "scoring" }),
            ["title"] = "Партнёр: скоринг",
            ["tags"] = new JsonArray("partner"),
        });
        File.WriteAllText(configPath, config.ToJsonString());

        foreach (var mode in new[] { AnalyzerMode.Legacy, AnalyzerMode.InProcess })
        {
            var scoring = Run(mode).Model.Roots.Single(r => r.Id == "scoring");
            Assert.Equal("Партнёр: скоринг", scoring.Title);
            Assert.Contains("partner", scoring.Tags);
        }
    }

    // ------------------------------------------------------------------ события и ресурсы — по конфигу оркестратора

    [Fact]
    public void Orchestrator_matches_messages_by_its_own_config()
    {
        var v2 = Run(AnalyzerMode.Legacy);
        var async2 = v2.Model.Relations.Where(r => r.Kind == "async").ToList();
        Assert.NotEmpty(async2);

        var v3 = Run(AnalyzerMode.InProcess);
        Assert.Equal(async2.Select(r => $"{r.Source}|{r.Target}|{r.Title}|{r.Technology}|{r.Description}"),
            v3.Model.Relations.Where(r => r.Kind == "async").Select(r => $"{r.Source}|{r.Target}|{r.Title}|{r.Technology}|{r.Description}"));
        Assert.Equal(v2.Diagnostics.UnconsumedMessages.Keys, v3.Diagnostics.UnconsumedMessages.Keys);
        Assert.Equal(v2.Diagnostics.UnpublishedMessages.Keys, v3.Diagnostics.UnpublishedMessages.Keys);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Tools.C4Gen.slnx"))) return dir.FullName;
        throw new DirectoryNotFoundException("корень репозитория (Tools.C4Gen.slnx) не найден");
    }

    private static string ManifestPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Tools.C4Gen.Analyzer.Dotnet", AnalyzerManifest.FileName);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("c4gen-analyzer.json анализатора dotnet не найден");
    }
}
