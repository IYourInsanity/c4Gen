using System.Text.Json.Nodes;
using Tools.C4Gen.Building;
using Tools.C4Gen.Config;
using Tools.C4Gen.Diagnose;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Tests;

public class LibraryDiagnosticsTests
{
    private const string Shared = "Acme.Shared.Contracts";
    private const string Application = "Acme.Payments.Application";
    private const string Probe = "src/Shared/Acme.Shared.Contracts/Probe.cs";

    [Fact]
    public void Acme_distinguishes_transitive_consumers_from_the_home()
    {
        using var copy = Fixture.Copy("Acme");
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path] });
        var shared = result.Diagnostics.LibraryHomes.Single(h => h.Library == Shared);
        Assert.Equal(3, shared.UsedBy.Split(", ").Length);
        Assert.Null(shared.Home);
        Assert.Null(shared.FactRecipient);
        Assert.Equal(LibraryHomeReason.None, shared.Reason);
        var app = result.Diagnostics.LibraryHomes.Single(h => h.Library == Application);
        Assert.Equal(LibraryHomeReason.Name, app.Reason);
        Assert.NotNull(app.Home);
        Assert.Equal(app.Home, app.FactRecipient);
        Assert.Equal(2, app.UsedBy.Split(", ").Length);
        Assert.Contains("## Связи общих библиотек", File.ReadAllText(Path.Combine(result.OutputDir, "c4gen-report.md")));
    }

    [Fact]
    public void Unassigned_facts_survive_cache_and_diagnose_without_creating_relations()
    {
        using var copy = Fixture.Copy("Acme");
        var options = new EngineOptions { Inputs = [copy.Path] };
        var baseline = C4GenEngine.Run(options);
        copy.Write(Probe, """
            public class PrivateLedger : DbContext { }
            public class Handler(PrivateVault.PrivateVaultClient client) { }
            """);
        var first = C4GenEngine.Run(options);
        var shared = first.Diagnostics.LibraryHomes.Single(h => h.Library == Shared);
        Assert.Equal(1, shared.Facts.GrpcClients);
        Assert.Equal(1, shared.Facts.DbContexts);
        Assert.Null(shared.FactRecipient);
        Assert.Equal(Edges(baseline), Edges(first));
        var again = C4GenEngine.Run(options with { Check = true });
        Assert.True(again.CacheHits > 0);
        Assert.Equal(shared, again.Diagnostics.LibraryHomes.Single(h => h.Library == Shared));
        Assert.Equal(Edges(first), Edges(again));

        var report = DiagnosticReport.Create(first);
        var issue = Assert.Single(report.Suspects, s => s.Code == "DIAG003" && s.Subject == Shared);
        Assert.Contains($"фактов связей без хозяина: {shared.Facts.Total}", issue.Details);
        var markdown = File.ReadAllText(Path.Combine(report.PreviewDir, "diagnostics.md"));
        var json = File.ReadAllText(Path.Combine(report.PreviewDir, "model.json"));
        Assert.Contains("## Связи общих библиотек", markdown);
        Assert.Contains("никому", markdown);
        Assert.DoesNotContain(Shared, markdown + json);
        Assert.DoesNotContain("PrivateVault", markdown + json);
        var rows = JsonNode.Parse(json)!["diagnostics"]!["libraryHomes"]!.AsArray();
        var row = rows.Single(h => h!["reason"]!.GetValue<string>() == "None")!;
        Assert.Null(row["factRecipient"]);
        Assert.Equal(1, row["facts"]!["grpcClients"]!.GetValue<int>());
        Assert.Equal(1, row["facts"]!["dbContexts"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("Acme.History.Api", true)]
    [InlineData("Acme.InternalGateway", false)]
    public void Explicit_home_only_receives_facts_if_it_references_the_library(string owner, bool receives)
    {
        using var copy = Fixture.Copy("Acme");
        copy.Write(Probe, "public class Ledger : DbContext { }");
        var config = Fixture.Json(Path.Combine(copy.Path, "c4gen.json"))!.AsObject();
        config["elements"]!.AsArray().Add(new JsonObject
        {
            ["type"] = "library", ["owner"] = owner,
            ["find"] = new JsonArray(new JsonObject { ["by"] = "project", ["value"] = Shared }),
        });
        copy.Write("c4gen.json", config.ToJsonString());
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path] });
        var shared = result.Diagnostics.LibraryHomes.Single(h => h.Library == Shared);
        Assert.Equal(LibraryHomeReason.Owner, shared.Reason);
        Assert.NotNull(shared.Home);
        Assert.Equal(receives ? shared.Home : null, shared.FactRecipient);
    }

    [Theory]
    [InlineData(false, LibraryHomeReason.Single)]
    [InlineData(true, LibraryHomeReason.Folder)]
    public void Missing_owner_warns_then_falls_back_to_actual_consumers(bool shared, LibraryHomeReason expected)
    {
        using var root = new TempDir();
        ProjectInfo Project(string area, string name, ProjectKind kind) => new()
        {
            Name = name, Kind = kind, InSolution = true,
            FullPath = Path.Combine(root.Path, area, name, name + ".csproj"),
        };
        var first = Project("North", "Billing.Api", ProjectKind.WebApi);
        var other = Project("South", "History.Api", ProjectKind.WebApi);
        var library = Project("North", "Adapters", ProjectKind.Library);
        library.C4Properties["C4Owner"] = "Missing.Api";
        first.ProjectReferences.Add(library.FullPath);
        if (shared) other.ProjectReferences.Add(library.FullPath);
        library.Facts.Add(new SourceFact(FactKind.HttpClient, "Orders", "Client.cs"));
        library.Facts.Add(new SourceFact(FactKind.HttpClient, "Ledger", "appsettings.json", "grpc:Ledger"));
        library.Facts.Add(new SourceFact(FactKind.Consumes, "PaymentReceived", "Handler.cs"));
        var diag = new Diagnostics();
        var projects = new[] { first, other, library }.ToDictionary(p => p.FullPath);
        var model = new ModelBuilder(C4GenConfig.Default(root.Path), [], diag).Build(projects, "Acme");
        var home = Assert.Single(diag.LibraryHomes);
        Assert.Equal(expected, home.Reason);
        Assert.Equal(new LibraryFacts(1, 1, 1, 0), home.Facts);
        Assert.Equal(model.ContainerOfProject[first.FullPath].Title, home.FactRecipient);
        Assert.Contains(diag.Warnings, warning => warning.Contains("Missing.Api", StringComparison.Ordinal));
    }

    private static string[] Edges(EngineResult result) => result.Model.Relations
        .Select(r => $"{r.Source}|{r.Kind}|{r.Target}").Order(StringComparer.Ordinal).ToArray();
}
