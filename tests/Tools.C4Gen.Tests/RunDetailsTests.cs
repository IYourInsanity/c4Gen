using System.Text.Json;
using System.Text.Json.Nodes;
using Tools.C4Gen.Analysis;
using Tools.C4Gen.Analyzer.Node;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Tests;

public class RunDetailsTests
{
    [Fact]
    public void Acme_run_persists_sources_gateways_and_hits_and_restores_the_same_details()
    {
        using var copy = Fixture.Copy("Acme");
        var config = Fixture.Json(Path.Combine(copy.Path, "c4gen.json"))!.AsObject();
        var sources = config["sources"]!.AsArray();
        sources.Add(new JsonObject { ["analyzer"] = "dotnet", ["path"] = "legacy/**/*.slnx" });
        sources.Add(new JsonObject { ["analyzer"] = "node", ["path"] = "frontend/*" });
        config["analyzers"]!["node"] = new JsonObject { ["enabled"] = false };
        config["elements"]![1]!["find"]!.AsArray().Add(new JsonObject { ["by"] = "section", ["path"] = "Missing:Key" });
        copy.Write("c4gen.json", config.ToJsonString());
        var options = new EngineOptions { Inputs = [copy.Path] };
        var first = C4GenEngine.Run(options);
        var log = Assert.IsType<RunLog>(RunLog.Read(first.OutputDir));
        var state = Assert.IsType<RegistryState>(RegistryState.Read(first.OutputDir));
        Assert.Equal("mask", log.Sources.Single(s => s.Index == 2).Nothing);
        Assert.Equal("disabled", log.Sources.Single(s => s.Index == 3).Nothing);
        Assert.All(log.Sources.Where(s => s.Index >= 0), s => Assert.False(string.IsNullOrEmpty(s.Fingerprint)));
        Assert.All(log.Sources.Where(s => s.Index == -1), s => Assert.Null(s.Fingerprint));
        foreach (var index in new[] { 0, 1 })
        {
            var source = log.Sources.Single(s => s.Index == index);
            Assert.Null(source.Nothing);
            Assert.Contains(source.UnitsList, u => u.Name == "Acme.Payments.Api" && u.Element is not null);
        }
        Assert.Contains(log.Sources, s => s.Index == -1 && s.UnitsList.Any(u => u.Path.Contains("acme-portal")));
        var scoring = state.Entries.Single(e => e.Label == "scoring");
        Assert.Equal(2, scoring.Hits!.Count);
        Assert.True(scoring.Hits[0].Count > 0);
        Assert.Contains("appsettings.json", scoring.Hits[0].Where!);
        Assert.Equal(0, scoring.Hits[1].Count);
        Assert.Null(scoring.Hits[1].Where);
        var gateway = log.Gateways.Single(g => g.Routes.Any(r => r.Route == "history-route"));
        Assert.Contains(gateway.Files, f => f.Section == "ReverseProxy" && f.Routes == 1 && f.Clusters == 1);
        Assert.Contains("history-route", Explainer.Explain(first, gateway.Gateway));
        var report = File.ReadAllText(Path.Combine(first.OutputDir, "c4gen-report.md"));
        Assert.Contains("## Что нашли источники", report);
        Assert.Contains("## Шлюзы: что прочитано", report);
        Assert.Contains("ExternalHttp:Routes:Scoring:Address", report);
        var second = C4GenEngine.Run(options with { Check = true });
        Assert.True(second.CacheHits > 0);
        Assert.Equal(0, second.CacheMisses);
        Assert.Equal(JsonSerializer.Serialize(log.Gateways), JsonSerializer.Serialize(second.Diagnostics.GatewayRuns));
        Assert.Equal(JsonSerializer.Serialize(log.Sources), JsonSerializer.Serialize(second.Diagnostics.SourceRuns));
        Assert.Equal(JsonSerializer.Serialize(state.Entries), JsonSerializer.Serialize(second.Registry!.Entries));
    }

    [Fact]
    public void Library_only_input_is_distinct_from_an_exclusion()
    {
        using var copy = Fixture.Copy("Acme");
        var config = Fixture.Json(Path.Combine(copy.Path, "c4gen.json"))!.AsObject();
        var sources = config["sources"]!.AsArray();
        sources.Add(new JsonObject { ["analyzer"] = "dotnet", ["kind"] = "project",
            ["path"] = "src/Shared/Acme.Shared.Contracts/Acme.Shared.Contracts.csproj" });
        sources.Add(new JsonObject { ["analyzer"] = "dotnet", ["kind"] = "project",
            ["path"] = "src/Gateways/Acme.InternalGateway/Acme.InternalGateway.csproj",
            ["exclude"] = new JsonArray("Acme.InternalGateway") });
        copy.Write("c4gen.json", config.ToJsonString());
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true });
        var library = result.Diagnostics.SourceRuns.Single(s => s.Index == 2);
        Assert.Equal("no-deployable", library.Nothing);
        Assert.Equal(1, library.Libraries);
        var excluded = result.Diagnostics.SourceRuns.Single(s => s.Index == 3);
        Assert.Equal("excluded", excluded.Nothing);
        Assert.Equal(1, excluded.Excluded);
    }

    [Fact]
    public void Gateway_distinguishes_external_destination_from_no_target()
    {
        using var copy = Fixture.Copy("Acme");
        const string file = "src/Gateways/Acme.InternalGateway/appsettings.json";
        var config = Fixture.Json(Path.Combine(copy.Path, file))!;
        var proxy = config["ReverseProxy"]!;
        proxy["Routes"]!["quartz"] = JsonNode.Parse("""{"ClusterId":"quartz","Match":{"Path":"/quartz/{**rest}"}}""");
        proxy["Clusters"]!["quartz"] = JsonNode.Parse("""{"Destinations":{"one":{"Address":"https://quartz.invalid:8443/path?token=hidden"}}}""");
        proxy["Routes"]!["zzzz"] = JsonNode.Parse("""{"ClusterId":"zzzz","Match":{"Path":"/zzzz/{**rest}"}}""");
        proxy["Clusters"]!["zzzz"] = JsonNode.Parse("""{"Destinations":{"one":{"Address":"http://192.0.2.12:8080"}}}""");
        copy.Write(file, config.ToJsonString());
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true });
        var gateway = result.Diagnostics.GatewayRuns.Single(g => g.Routes.Any(r => r.Route == "history-route"));
        Assert.Equal(3, gateway.Routes.Count);
        var external = gateway.Routes.Single(r => r.Route == "quartz");
        Assert.Equal("external", external.How);
        Assert.NotNull(external.Target);
        Assert.Contains("quartz.invalid", external.Address!);
        Assert.DoesNotContain("hidden", external.Address!);
        var unresolved = gateway.Routes.Single(r => r.Route == "zzzz");
        Assert.Equal("none", unresolved.How);
        Assert.Null(unresolved.Target);
        Assert.Contains("192.0.2.12", unresolved.Address!);
    }

    [Fact]
    public void Gateway_records_empty_malformed_and_unrecognized_files()
    {
        using var dir = new TempDir();
        dir.Write("a.json", "{}");
        dir.Write("b.json", "{");
        dir.Write("c.json", """{"ReverseProxyConfiguration":{"Clusters":{"only":{}}}}""");
        var project = dir.Project("InternalGateway");
        GatewayConfigScanner.Scan(project, new[] { "*.json" });
        Assert.Empty(project.GatewayRoutes);
        Assert.Equal(3, project.GatewayFiles.Count);
        Assert.Contains(project.GatewayFiles, f => f.Note == "ошибка JSON");
        Assert.Contains(project.GatewayFiles, f => f.Note == "маршрутов нет");
        Assert.Contains(project.GatewayFiles, f => f.Section == "ReverseProxyConfiguration" && f.Note!.Contains("Routes + Clusters"));
    }

    [Fact]
    public void Hits_follow_the_method_not_the_position_and_old_state_still_works()
    {
        var entry = new ElementEntry { Type = "service", Find =
        [
            new ResourceFind { By = "section", Path = "Http:Host" },
            new ResourceFind { By = "project", Value = "Acme.Api" },
        ] };
        var hits = new[] { new RegistryFindHit(entry.Find[1].Key, 0, null), new RegistryFindHit(entry.Find[0].Key, 3, "one.json") };
        var hit = RegistryRows.HitOf(entry, 0, RegistryRowState.Found, hits);
        Assert.Equal(FindHitState.Hit, hit.State);
        Assert.Contains("ещё 2", hit.Text);
        Assert.Equal(FindHitState.Miss, RegistryRows.HitOf(entry, 1, RegistryRowState.Found, hits).State);
        entry.Find[0].Path = "Other";
        Assert.Equal(FindHitState.Unknown, RegistryRows.HitOf(entry, 0, RegistryRowState.Found, hits).State);
        Assert.Equal(FindHitState.Hit, RegistryRows.HitOf(entry, 1, RegistryRowState.Found, null).State);
        Assert.Equal(FindHitState.Unknown, RegistryRows.HitOf(entry, 1, RegistryRowState.Disabled, hits).State);
        var code = new ResourceFind { By = ResourceFind.Code, Value = "UseStore(", Deep = true };
        entry.Find.Add(code);
        var shallow = new[] { new RegistryFindHit(code.Key, 1, "test.cs") };
        Assert.Equal(FindHitState.Unknown, RegistryRows.HitOf(entry, 2, RegistryRowState.Found, shallow).State);
    }

    [Fact]
    public void Code_locations_are_distinct_lines()
    {
        var facts = new List<SourceFact>();
        CodeSnippets.Find("Hit(); Hit();\n\nHit();", "test.cs", [("k", "Hit(")], facts);
        Assert.Equal(new[] { 1, 3 }, facts.Select(f => f.Line).ToArray());
    }

    [Fact]
    public void Native_package_has_a_location_and_implicit_source()
    {
        using var copy = Fixture.Copy("Acme");
        ProtocolJson.WriteFile(Path.Combine(copy.Path, "node.fragment.json"), NodeAnalyzer.Analyze(copy.Path));
        var config = Fixture.Json(Path.Combine(copy.Path, "c4gen.json"))!.AsObject();
        config["analyzers"]!["node"] = new JsonObject { ["fragment"] = "node.fragment.json", ["manifest"] = NodeAnalyzerTests.ManifestPath() };
        config["elements"]!.AsArray().Add(JsonNode.Parse("""
            { "type":"resource", "kind":"storage", "id":"react_store", "find":[{"by":"package","value":"npm:react"}] }
            """));
        copy.Write("c4gen.json", config.ToJsonString());
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true });
        var row = result.Diagnostics.SourceRuns.Single(s => s.Analyzer == "node" && s.Index == -1);
        Assert.Contains(row.UnitsList, u => u.Name == "acme-portal" && u.Kind == "container");
        var hit = Assert.Single(result.Registry!.Entries.Single(e => e.Label == "react_store").Hits!);
        Assert.Contains("package.json", hit.Where!);
    }

    [Fact]
    public void Report_hides_secret_masks()
    {
        var secret = new ResourceFind { By = ResourceFind.Section, Path = "ConnectionStrings:Payments", Value = "private-value" };
        Assert.DoesNotContain(secret.Value, RegistryRows.ForReport(secret));
        Assert.Contains(SecretPaths.Mask, RegistryRows.ForReport(secret));
    }

    [Fact]
    public void Node_exclusions_survive_the_fragment_without_creating_containers()
    {
        using var copy = Fixture.Copy("Acme");
        var node = NodeAnalyzer.Analyze(copy.Path, new NodeSettings { Exclude = new[] { "acme-portal" } },
            "test", null, CancellationToken.None);
        ProtocolJson.WriteFile(Path.Combine(copy.Path, "node.fragment.json"), node);
        var config = Fixture.Json(Path.Combine(copy.Path, "c4gen.json"))!.AsObject();
        config["analyzers"]!["node"] = new JsonObject { ["fragment"] = "node.fragment.json", ["manifest"] = NodeAnalyzerTests.ManifestPath() };
        config["sources"]!.AsArray().Add(new JsonObject { ["analyzer"] = "node", ["path"] = "frontend/*" });
        copy.Write("c4gen.json", config.ToJsonString());
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true });
        var row = result.Diagnostics.SourceRuns.Single(s => s.Index == 2);
        Assert.Equal("excluded", row.Nothing);
        Assert.Equal("acme-portal", Assert.Single(row.UnitsList).Name);
        Assert.Equal(0, row.Containers);
    }
}
