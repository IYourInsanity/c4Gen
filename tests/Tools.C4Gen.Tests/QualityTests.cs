using System.Text.Json;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Tests;

/// <summary>Правила качества на синтетической модели (без MSBuild): циклы, цепочки, веер, слои, общий DbContext.</summary>
public class QualityRuleTests : IDisposable
{
    private readonly TempDir dir = new();

    public void Dispose() => dir.Dispose();

    private EngineResult Result(C4Model model, Dictionary<string, ProjectInfo>? projects = null, Diagnostics? diag = null, Action<QualityConfig>? configure = null)
    {
        var config = C4GenConfig.Default(dir.Path);
        configure?.Invoke(config.Quality);
        return new EngineResult
        {
            RootDir = dir.Path,
            OutputDir = System.IO.Path.Combine(dir.Path, "docs", "c4"),
            Config = config,
            Model = model,
            Diagnostics = diag ?? new Diagnostics(),
            Projects = projects ?? new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase),
            Solutions = [],
            Changes = [],
        };
    }

    private static (C4Model Model, Dictionary<string, C4Element> Services) Services(params string[] names)
    {
        var model = new C4Model();
        var system = model.AddRoot("acme", "system", "Acme");
        var services = names.ToDictionary(n => n, n => system.AddChild(n.ToLowerInvariant(), "container", n));
        return (model, services);
    }

    private static void Http(C4Model model, C4Element from, C4Element to) =>
        model.Relations.Add(new C4Relation(from.Fqn, to.Fqn, "GET /x", Kind: "http", Evidence: [$"{from.Title}.cs:10 — HttpClient"]));

    [Fact]
    public void Sync_cycle_is_one_finding_with_the_loop()
    {
        var (model, s) = Services("A", "B", "C", "D");
        Http(model, s["A"], s["B"]);
        Http(model, s["B"], s["C"]);
        Http(model, s["C"], s["A"]);
        Http(model, s["C"], s["D"]);

        var report = QualityAnalyzer.Run(Result(model), new QualityOptions { AuditPackages = false });

        var cycle = Assert.Single(report.Findings, f => f.RuleId == "ARCH001");
        Assert.Equal("Цикл синхронных вызовов: A → B → C → A.", cycle.Message);
        Assert.Equal(3, cycle.Evidence.Count);
    }

    [Fact]
    public void Long_chain_and_fan_out_use_thresholds()
    {
        var (model, s) = Services("A", "B", "C", "D", "E", "F", "G", "H");
        Http(model, s["A"], s["B"]);
        Http(model, s["B"], s["C"]);
        Http(model, s["C"], s["D"]);
        Http(model, s["D"], s["E"]);
        foreach (var target in new[] { "B", "C", "D", "E", "F", "G", "H" }) Http(model, s["A"], s[target]);

        var report = QualityAnalyzer.Run(Result(model), new QualityOptions { AuditPackages = false });

        var chain = Assert.Single(report.Findings, f => f.RuleId == "ARCH002");
        Assert.Contains("A → B → C → D → E", chain.Message);
        var fan = Assert.Single(report.Findings, f => f.RuleId == "ARCH003");
        Assert.Equal("A", fan.Subject);

        var relaxed = QualityAnalyzer.Run(Result(model, configure: q =>
        {
            q.MaxSyncChain = 4;
            q.MaxFanOut = 10;
        }), new QualityOptions { AuditPackages = false });
        Assert.DoesNotContain(relaxed.Findings, f => f.RuleId is "ARCH002" or "ARCH003");
    }

    [Fact]
    public void Frontends_and_gateways_are_not_part_of_sync_cycles()
    {
        var (model, s) = Services("Portal", "Gateway", "A");
        s["Portal"].Tags.Add("frontend");
        s["Gateway"].Tags.Add("gateway");
        Http(model, s["Portal"], s["Gateway"]);
        Http(model, s["A"], s["Gateway"]);
        Http(model, s["Gateway"], s["A"]);

        var report = QualityAnalyzer.Run(Result(model), new QualityOptions { AuditPackages = false });
        Assert.DoesNotContain(report.Findings, f => f.RuleId == "ARCH001");
    }

    [Fact]
    public void Layers_and_domain_packages()
    {
        var (model, _) = Services("Payments");
        var domain = dir.Project("Acme.Payments.Domain", ProjectKind.Library);
        var infra = dir.Project("Acme.Payments.Infrastructure", ProjectKind.Library);
        domain.ProjectReferences.Add(infra.FullPath);
        domain.Packages.Add("Microsoft.EntityFrameworkCore");
        domain.Packages.Add("MediatR");
        var projects = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase) { [domain.FullPath] = domain, [infra.FullPath] = infra };

        var report = QualityAnalyzer.Run(Result(model, projects), new QualityOptions { AuditPackages = false });

        var layer = Assert.Single(report.Findings, f => f.RuleId == "ARCH006");
        Assert.Contains("Acme.Payments.Domain (Domain) ссылается на Acme.Payments.Infrastructure (Infrastructure)", layer.Message);
        var package = Assert.Single(report.Findings, f => f.RuleId == "ARCH007");
        Assert.Contains("Microsoft.EntityFrameworkCore", package.Message);
    }

    [Fact]
    public void Shared_db_context_across_services()
    {
        var (model, s) = Services("Orders", "Billing");
        var orders = dir.Project("Acme.Orders.Api");
        var billing = dir.Project("Acme.Billing.Api");
        orders.Facts.Add(new SourceFact(FactKind.DbContext, "ShopDbContext", dir.Write("Orders.cs", "x"), Line: 3));
        billing.Facts.Add(new SourceFact(FactKind.DbContext, "ShopDbContext", dir.Write("Billing.cs", "x"), Line: 7));
        model.FactProjectsOf[s["Orders"].Fqn] = [orders.FullPath];
        model.FactProjectsOf[s["Billing"].Fqn] = [billing.FullPath];
        var projects = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase) { [orders.FullPath] = orders, [billing.FullPath] = billing };

        var report = QualityAnalyzer.Run(Result(model, projects), new QualityOptions { AuditPackages = false });

        var shared = Assert.Single(report.Findings, f => f.RuleId == "DATA001");
        Assert.Equal("ShopDbContext", shared.Subject);
        Assert.Equal(2, shared.Evidence.Count);
    }

    [Fact]
    public void Outbox_marker_silences_the_rule()
    {
        var (model, s) = Services("Orders");
        var source = dir.Write("Handler.cs", "class H { void Handle() { bus.Publish(new OrderPlaced()); } }");
        var orders = dir.Project("Acme.Orders.Api", ProjectKind.WebApi, source);
        orders.Facts.Add(new SourceFact(FactKind.DbContext, "OrdersDbContext", source));
        orders.Facts.Add(new SourceFact(FactKind.Publishes, "OrderPlaced", source, Line: 1));
        model.FactProjectsOf[s["Orders"].Fqn] = [orders.FullPath];
        model.ResourceProjectsOf[s["Orders"].Fqn] = [orders.FullPath];
        var projects = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase) { [orders.FullPath] = orders };

        var before = QualityAnalyzer.Run(Result(model, projects), new QualityOptions { AuditPackages = false });
        Assert.Single(before.Findings, f => f.RuleId == "MSG001");

        var program = dir.Write("Program.cs", "opts.Policies.UseEntityFrameworkCoreTransactions();");
        orders.SourceFiles.Add(program);
        var after = QualityAnalyzer.Run(Result(model, projects), new QualityOptions { AuditPackages = false });
        Assert.DoesNotContain(after.Findings, f => f.RuleId == "MSG001");
    }

    [Fact]
    public void Severity_overrides_ignore_and_baseline()
    {
        var (model, s) = Services("A", "B");
        Http(model, s["A"], s["B"]);
        Http(model, s["B"], s["A"]);

        var error = QualityAnalyzer.Run(Result(model, configure: q => q.Rules["ARCH001"] = "error"), new QualityOptions { AuditPackages = false });
        Assert.Equal(Severity.Error, Assert.Single(error.Findings).Severity);

        var off = QualityAnalyzer.Run(Result(model, configure: q => q.Rules["arch001"] = "off"), new QualityOptions { AuditPackages = false });
        Assert.Empty(off.Findings);

        var ignored = QualityAnalyzer.Run(Result(model, configure: q => q.Ignore.Add("ARCH001:A*")), new QualityOptions { AuditPackages = false });
        Assert.Empty(ignored.Findings);

        var withReason = QualityAnalyzer.Run(Result(model, configure: q => q.Ignore.Add(new QualityIgnore("ARCH001:A*", "цикл известен"))),
            new QualityOptions { AuditPackages = false });
        Assert.Empty(withReason.Findings);

        var result = Result(model);
        var first = QualityAnalyzer.Run(result, new QualityOptions { AuditPackages = false });
        Assert.False(first.HasBaseline);
        Assert.True(first.Fails(Severity.Warning, onlyNew: true));

        QualityBaseline.Save(result.OutputDir, first);
        var second = QualityAnalyzer.Run(result, new QualityOptions { AuditPackages = false });
        Assert.True(second.HasBaseline);
        Assert.All(second.Findings, f => Assert.False(f.IsNew));
        Assert.False(second.Fails(Severity.Warning, onlyNew: true));

        model.Relations.Clear();
        var fixedRun = QualityAnalyzer.Run(result, new QualityOptions { AuditPackages = false });
        Assert.Equal(1, fixedRun.Fixed);
    }

    [Fact]
    public void Fingerprint_ignores_line_numbers()
    {
        var a = new Finding { RuleId = "X", Category = "c", Title = "t", Message = "m", Subject = "s", Key = "k", Line = 10 };
        var b = a with { Line = 42, Message = "другой текст" };
        Assert.Equal(a.Fingerprint, b.Fingerprint);
    }

    [Fact]
    public void Sarif_and_markdown()
    {
        var (model, s) = Services("A", "B");
        Http(model, s["A"], s["B"]);
        Http(model, s["B"], s["A"]);
        var report = QualityAnalyzer.Run(Result(model), new QualityOptions { AuditPackages = false });

        using var sarif = JsonDocument.Parse(QualityOutput.ToSarif(report));
        var run = sarif.RootElement.GetProperty("runs")[0];
        Assert.Equal("ARCH001", run.GetProperty("results")[0].GetProperty("ruleId").GetString());
        Assert.Equal(QualityRules.All.Count, run.GetProperty("tool").GetProperty("driver").GetProperty("rules").GetArrayLength());

        var markdown = QualityOutput.ToMarkdown(report);
        Assert.Contains("| 🟠 | ARCH001 |", markdown);
        Assert.Contains("## Как исправить", markdown);
    }
}

/// <summary>Правила на стенде Acme: шлюз тянет Payments.Application, Payments публикует события без Outbox.</summary>
public class AcmeQualityTests : IDisposable
{
    private readonly TempDir copy = Fixture.Copy("Acme");

    public void Dispose() => copy.Dispose();

    [Fact]
    public void Foreign_internals_and_outbox()
    {
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true });
        var report = QualityAnalyzer.Run(result, new QualityOptions { AuditPackages = false });

        var internals = Assert.Single(report.Findings, f => f.RuleId == "ARCH004");
        Assert.Equal("ExternalGateway", internals.Subject);
        Assert.Contains("Acme.Payments.Application", internals.Message);
        Assert.EndsWith("Acme.ExternalGateway.csproj", internals.File);
        Assert.True(internals.Line > 0);

        var outbox = Assert.Single(report.Findings, f => f.RuleId == "MSG001");
        Assert.Equal("Payments", outbox.Subject);
    }
}
