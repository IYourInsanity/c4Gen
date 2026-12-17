using System.Text.Json;
using System.Text.Json.Nodes;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Tests;

/// <summary>Внешние отчёты SARIF (quality.external): чтение 2.1/1.0, привязка к контейнерам, фильтры, отпечаток, база.</summary>
public class ExternalReportsTests : IDisposable
{
    private readonly TempDir dir = new();

    public void Dispose() => dir.Dispose();

    private readonly C4Model model = new();
    private readonly Dictionary<string, ProjectInfo> projects = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Сервис Payments (src/Payments) в контейнере и тестовый проект без контейнера.</summary>
    private (string Service, string Tests, string Generated) Layout()
    {
        var system = model.AddRoot("acme", "system", "Acme");
        var container = system.AddChild("payments", "container", "Payments");

        Add("Payments", "src/Payments/Payments.csproj", container);
        Add("Payments.Tests", "src/Payments.Tests/Payments.Tests.csproj", null);

        return (
            dir.Write("src/Payments/PaymentService.cs", "class PaymentService { }"),
            dir.Write("src/Payments.Tests/PaymentTests.cs", "class PaymentTests { }"),
            dir.Write("src/Payments/obj/Debug/Generated.g.cs", "class Generated { }"));
    }

    private void Add(string name, string relative, C4Element? container)
    {
        var path = dir.Write(relative, "<Project />");
        projects[path] = new ProjectInfo { Name = name, FullPath = path, Kind = ProjectKind.WebApi };
        if (container is not null) model.ContainerOfProject[path] = container;
    }

    private EngineResult Result(Action<QualityConfig>? configure = null)
    {
        var config = C4GenConfig.Default(dir.Path);
        config.Quality.External.Add(new ExternalReportConfig { Name = "sonar", Files = ["**/obj/*.sarif"], Rules = ["S*"] });
        configure?.Invoke(config.Quality);
        config.Quality.Normalize();
        return new EngineResult
        {
            RootDir = dir.Path,
            OutputDir = Path.Combine(dir.Path, "docs", "c4"),
            Config = config,
            Model = model,
            Diagnostics = new Diagnostics(),
            Projects = projects,
            Solutions = [],
            Changes = [],
        };
    }

    private static QualityReport Run(EngineResult result) => QualityAnalyzer.Run(result, new QualityOptions { AuditPackages = false });

    private static JsonObject Hit(string rule, string file, int line, string message, string? level = null, bool suppressed = false)
    {
        var result = new JsonObject
        {
            ["ruleId"] = rule,
            ["message"] = new JsonObject { ["text"] = message },
            ["locations"] = new JsonArray(new JsonObject
            {
                ["physicalLocation"] = new JsonObject
                {
                    ["artifactLocation"] = new JsonObject { ["uri"] = new Uri(file).AbsoluteUri },
                    ["region"] = new JsonObject { ["startLine"] = line, ["startColumn"] = 1 },
                },
            }),
        };
        if (level is not null) result["level"] = level;
        if (suppressed) result["suppressions"] = new JsonArray(new JsonObject { ["kind"] = "inSource" });
        return result;
    }

    /// <summary>Отчёт SARIF 2.1 так, как его пишет компилятор C# (ErrorLog): все правила — в driver.rules.</summary>
    private string Sarif(string relative, params JsonObject[] results)
    {
        var rules = new JsonArray(
            new JsonObject
            {
                ["id"] = "S1481",
                ["shortDescription"] = new JsonObject { ["text"] = "Unused local variables should be removed" },
                ["fullDescription"] = new JsonObject { ["text"] = "Remove unused locals." },
                ["helpUri"] = "https://rules.sonarsource.com/csharp/RSPEC-1481",
                ["properties"] = new JsonObject { ["category"] = "Minor Code Smell" },
            },
            new JsonObject
            {
                ["id"] = "S3776",
                ["shortDescription"] = new JsonObject { ["text"] = "Cognitive Complexity of methods should not be too high" },
                ["properties"] = new JsonObject { ["category"] = "Critical Code Smell" },
            },
            new JsonObject { ["id"] = "CS8602", ["shortDescription"] = new JsonObject { ["text"] = "Dereference of a possibly null reference." } });
        var sarif = new JsonObject
        {
            ["version"] = "2.1.0",
            ["runs"] = new JsonArray(new JsonObject
            {
                ["tool"] = new JsonObject { ["driver"] = new JsonObject { ["name"] = "Microsoft (R) Visual C# Compiler", ["rules"] = rules } },
                ["results"] = new JsonArray(results.Select(r => (JsonNode?)r).ToArray()),
            }),
        };
        return dir.Write(relative, sarif.ToJsonString());
    }

    [Fact]
    public void Findings_bind_to_containers_and_respect_filters()
    {
        var (service, tests, generated) = Layout();
        Sarif("src/Payments/obj/roslyn.sarif",
            Hit("S1481", service, 5, "Remove the unused local variable 'x'."),
            Hit("CS8602", service, 7, "Dereference of a possibly null reference."),          // не S* — не берём
            Hit("S1481", generated, 3, "Remove the unused local variable 'y'."),               // сгенерированный код
            Hit("S1481", service, 9, "Remove the unused local variable 'z'.", suppressed: true), // #pragma
            Hit("S3776", tests, 12, "Refactor this method to reduce its Cognitive Complexity from 22 to the 15 allowed."));
        // второй TargetFramework — та же находка в другом отчёте
        Sarif("src/Payments/obj/roslyn-net8.sarif",Hit("S1481", service, 5, "Remove the unused local variable 'x'."));

        var report = Run(Result());
        var external = report.Findings.Where(f => f.Source == "sonar").ToList();
        Assert.Equal(2, external.Count);

        var unused = Assert.Single(external, f => f.RuleId == "S1481");
        Assert.Equal("acme.payments", unused.Element);
        Assert.Equal("Payments", unused.Subject);
        Assert.Equal("src/Payments/PaymentService.cs", unused.File);
        Assert.Equal(5, unused.Line);
        Assert.Equal(Severity.Warning, unused.Severity); // level не указан — warning по спецификации
        Assert.Equal("Minor Code Smell", unused.Category);
        Assert.Equal("Unused local variables should be removed", unused.Title);
        Assert.Equal("https://rules.sonarsource.com/csharp/RSPEC-1481", unused.HelpUrl);
        Assert.Equal("sonar", unused.Analyzer);

        var complex = Assert.Single(external, f => f.RuleId == "S3776");
        Assert.Null(complex.Element); // тестовый проект — без контейнера
        Assert.Equal("Payments.Tests", complex.Subject);
        Assert.Contains(report.Notes, n => n.Contains("вне сервисов модели", StringComparison.Ordinal));
    }

    [Fact]
    public void Levels_ignore_masks_and_min_severity()
    {
        var (service, tests, _) = Layout();
        Sarif("src/Payments/obj/roslyn.sarif",
            Hit("S1481", service, 5, "Remove the unused local variable 'x'."),
            Hit("S3776", tests, 12, "Refactor this method.", level: "note"));

        var overridden = Run(Result(q =>
        {
            q.Rules["S1481"] = "error";
            q.Ignore.Add("S*:*.Tests");
        }));
        var single = Assert.Single(overridden.Findings, f => f.Source == "sonar");
        Assert.Equal(Severity.Error, single.Severity);

        var warningsOnly = Run(Result(q => q.External[0].MinSeverity = "warning"));
        Assert.Single(warningsOnly.Findings, f => f.Source == "sonar");

        var off = Run(Result(q => q.Rules["S1481"] = "off"));
        Assert.Equal("S3776", Assert.Single(off.Findings, f => f.Source == "sonar").RuleId);
    }

    [Fact]
    public void Fingerprint_survives_line_and_number_changes()
    {
        var (service, _, _) = Layout();
        var sarif = Sarif("src/Payments/obj/roslyn.sarif",
            Hit("S3776", service, 12, "Refactor this method to reduce its Cognitive Complexity from 22 to the 15 allowed."));
        var first = Assert.Single(Run(Result()).Findings, f => f.Source == "sonar");

        File.Delete(sarif);
        Sarif("src/Payments/obj/roslyn.sarif",
            Hit("S3776", service, 40, "Refactor this method to reduce its Cognitive Complexity from 23 to the 15 allowed."));
        var second = Assert.Single(Run(Result()).Findings, f => f.Source == "sonar");

        Assert.Equal(first.Fingerprint, second.Fingerprint);
    }

    [Fact]
    public void Same_message_twice_in_a_file_is_two_findings()
    {
        var (service, _, _) = Layout();
        Sarif("src/Payments/obj/roslyn.sarif",
            Hit("S1481", service, 5, "Remove the unused local variable 'x'."),
            Hit("S1481", service, 25, "Remove the unused local variable 'x'."));
        var found = Run(Result()).Findings.Where(f => f.Source == "sonar").ToList();
        Assert.Equal(2, found.Count);
        Assert.Equal(2, found.Select(f => f.Fingerprint).Distinct().Count());
    }

    [Fact]
    public void Missing_reports_are_not_fixed_and_stay_in_the_baseline()
    {
        var (service, _, _) = Layout();
        var sarif = Sarif("src/Payments/obj/roslyn.sarif", Hit("S1481", service, 5, "Remove the unused local variable 'x'."));
        var result = Result();
        var first = Run(result);
        QualityBaseline.Save(result.OutputDir, first);
        Assert.Contains(QualityBaseline.Load(result.OutputDir)!.Entries, e => e.Source == "sonar");

        File.Delete(sarif);
        var second = Run(Result());
        Assert.Contains("sonar", second.UnavailableSources);
        Assert.Equal(0, second.Fixed);
        Assert.Contains(second.Notes, n => n.Contains("«sonar»", StringComparison.Ordinal));

        // «Принять текущее» без отчётов не стирает записи источника
        QualityBaseline.Save(result.OutputDir, second);
        Assert.Contains(QualityBaseline.Load(result.OutputDir)!.Entries, e => e.Source == "sonar" && e.RuleId == "S1481");
    }

    [Fact]
    public void Stale_report_gets_a_note()
    {
        var (service, _, _) = Layout();
        Sarif("src/Payments/obj/roslyn.sarif", Hit("S1481", service, 5, "Remove the unused local variable 'x'."));
        File.SetLastWriteTimeUtc(service, DateTime.UtcNow.AddHours(1));

        var report = Run(Result());
        Assert.Contains(report.Notes, n => n.Contains("старше исходников", StringComparison.Ordinal));
    }

    [Fact]
    public void Sarif_v1_with_relative_uris()
    {
        Layout();
        var v1 = """
        {
          "version": "1.0.0",
          "runs": [{
            "tool": { "name": "Microsoft (R) Visual C# Compiler" },
            "results": [
              { "ruleId": "S1481", "level": "warning", "message": "Remove the unused local variable 'x'.",
                "locations": [{ "resultFile": { "uri": "src/Payments/PaymentService.cs", "region": { "startLine": 5 } } }] },
              { "ruleId": "S1481", "level": "warning", "message": "Suppressed",
                "suppressionStates": ["suppressedInSource"],
                "locations": [{ "resultFile": { "uri": "src/Payments/PaymentService.cs", "region": { "startLine": 9 } } }] }
            ],
            "rules": { "S1481": { "id": "S1481", "shortDescription": "Unused local variables should be removed", "properties": { "category": "Minor Code Smell" } } }
          }]
        }
        """;
        dir.Write("src/Payments/obj/roslyn.sarif", v1);

        var finding = Assert.Single(Run(Result()).Findings, f => f.Source == "sonar");
        Assert.Equal("acme.payments", finding.Element);
        Assert.Equal(5, finding.Line);
        Assert.Equal("Unused local variables should be removed", finding.Title);
    }

    [Fact]
    public void Broken_report_is_a_note_not_a_crash()
    {
        Layout();
        dir.Write("src/Payments/obj/roslyn.sarif", "{ not json");
        var report = Run(Result());
        Assert.DoesNotContain(report.Findings, f => f.Source == "sonar");
        Assert.Contains("sonar", report.UnavailableSources);
        Assert.Contains(report.Notes, n => n.Contains("не прочитан", StringComparison.Ordinal));
    }

    [Fact]
    public void Quality_sarif_describes_external_rules()
    {
        var (service, _, _) = Layout();
        Sarif("src/Payments/obj/roslyn.sarif", Hit("S1481", service, 5, "Remove the unused local variable 'x'."));
        var report = Run(Result());

        using var sarif = JsonDocument.Parse(QualityOutput.ToSarif(report));
        var rules = sarif.RootElement.GetProperty("runs")[0].GetProperty("tool").GetProperty("driver").GetProperty("rules");
        var rule = rules.EnumerateArray().Single(r => r.GetProperty("id").GetString() == "S1481");
        Assert.Equal("https://rules.sonarsource.com/csharp/RSPEC-1481", rule.GetProperty("helpUri").GetString());

        var markdown = QualityOutput.ToMarkdown(report);
        Assert.Contains("[описание правила](https://rules.sonarsource.com/csharp/RSPEC-1481)", markdown);
    }
}
