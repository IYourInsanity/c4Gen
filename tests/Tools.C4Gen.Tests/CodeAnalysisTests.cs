using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Tests;

/// <summary>
/// Проверка кода сторонними анализаторами (c4gen sonar): настройки, .targets, выбор DLL из пакета, источник «roslyn».
/// Саму сборку (dotnet build) тесты не запускают — её проверяет ручной прогон на реальном репозитории.
/// </summary>
public class CodeAnalysisTests : IDisposable
{
    private readonly TempDir dir = new();

    public void Dispose() => dir.Dispose();

    private readonly C4Model model = new();
    private readonly Dictionary<string, ProjectInfo> projects = new(StringComparer.OrdinalIgnoreCase);

    private string Service()
    {
        var system = model.AddRoot("acme", "system", "Acme");
        var container = system.AddChild("payments", "container", "Payments");
        var path = dir.Write("src/Payments/Payments.csproj", "<Project />");
        projects[path] = new ProjectInfo { Name = "Payments", FullPath = path, Kind = ProjectKind.WebApi };
        model.ContainerOfProject[path] = container;
        return dir.Write("src/Payments/PaymentService.cs", "class PaymentService { }");
    }

    private EngineResult Result(JsonObject? dotnetSettings = null, IReadOnlyList<string>? solutions = null)
    {
        var config = C4GenConfig.Default(dir.Path);
        if (dotnetSettings is not null) config.Analyzers["dotnet"] = new AnalyzerConfig { Settings = dotnetSettings };
        return new EngineResult
        {
            RootDir = dir.Path,
            OutputDir = Path.Combine(dir.Path, "docs", "c4"),
            Config = config,
            Model = model,
            Diagnostics = new Diagnostics(),
            Projects = projects,
            Solutions = solutions ?? Array.Empty<string>(),
            Changes = [],
        };
    }

    /// <summary>Как после c4gen sonar: run.json и отчёты в &lt;out&gt;/.c4gen/roslyn.</summary>
    private void Reports(EngineResult r, params (string Rule, string File, int Line, string Message)[] hits)
    {
        var reportDir = CodeAnalysis.DirOf(r.OutputDir);
        Directory.CreateDirectory(reportDir);
        File.WriteAllText(Path.Combine(reportDir, CodeAnalysis.RunFile), JsonSerializer.Serialize(new CodeAnalysisRun
        {
            StartedAt = DateTimeOffset.Now.AddMinutes(-3),
            FinishedAt = DateTimeOffset.Now,
            Analyzers = ["SonarAnalyzer.CSharp 10.4.0"],
            Targets = [new CodeAnalysisTarget { Path = "Acme.slnx", Succeeded = true, Seconds = 180 }],
            Reports = hits.Length > 0 ? 1 : 0,
        }, C4GenConfig.JsonOptions));
        if (hits.Length == 0) return;

        var results = new JsonArray(hits.Select(h => (JsonNode?)new JsonObject
        {
            ["ruleId"] = h.Rule,
            ["message"] = new JsonObject { ["text"] = h.Message },
            ["locations"] = new JsonArray(new JsonObject
            {
                ["physicalLocation"] = new JsonObject
                {
                    ["artifactLocation"] = new JsonObject { ["uri"] = new Uri(h.File).AbsoluteUri },
                    ["region"] = new JsonObject { ["startLine"] = h.Line },
                },
            }),
        }).ToArray());
        var sarif = new JsonObject
        {
            ["version"] = "2.1.0",
            ["runs"] = new JsonArray(new JsonObject
            {
                ["tool"] = new JsonObject { ["driver"] = new JsonObject { ["name"] = "Microsoft (R) Visual C# Compiler", ["rules"] = new JsonArray() } },
                ["results"] = results,
            }),
        };
        File.WriteAllText(Path.Combine(reportDir, "Payments-123-net10.0.sarif"), sarif.ToJsonString());
    }

    private static QualityReport Run(EngineResult r) => QualityAnalyzer.Run(r, new QualityOptions { AuditPackages = false });

    [Fact]
    public void Settings_accept_strings_arrays_and_defaults()
    {
        var defaults = CodeAnalysisSettings.From(C4GenConfig.Default(dir.Path));
        Assert.Equal(new[] { "SonarAnalyzer.CSharp" }, defaults.Packages);
        Assert.Contains("CS*", defaults.ExcludeRules);
        Assert.Equal(30, defaults.TimeoutMinutes);

        var config = C4GenConfig.Default(dir.Path);
        config.Analyzers["dotnet"] = new AnalyzerConfig
        {
            Settings = new JsonObject
            {
                ["codeAnalyzers"] = "SonarAnalyzer.CSharp@10.4.0, Roslynator.Analyzers",
                ["codeAnalysisRules"] = new JsonArray("S*", "RCS1*"),
                ["codeAnalysisExclude"] = "",
                ["codeAnalysisConfig"] = "sonar.globalconfig",
                ["codeAnalysisTimeout"] = 45,
            },
        };
        var s = CodeAnalysisSettings.From(config);
        Assert.Equal(new[] { "SonarAnalyzer.CSharp@10.4.0", "Roslynator.Analyzers" }, s.Packages);
        Assert.Equal(new[] { "S*", "RCS1*" }, s.Rules);
        Assert.Empty(s.ExcludeRules);
        Assert.Equal(Path.GetFullPath(Path.Combine(dir.Path, "sonar.globalconfig")), s.GlobalConfig);
        Assert.Equal(45, s.TimeoutMinutes);

        Assert.Equal(("SonarAnalyzer.CSharp", "10.4.0"), CodeAnalysis.ParseSpec("SonarAnalyzer.CSharp@10.4.0"));
        Assert.Equal(("Roslynator.Analyzers", (string?)null), CodeAnalysis.ParseSpec(" Roslynator.Analyzers "));
    }

    [Fact]
    public void Targets_add_analyzers_and_error_log_before_compile()
    {
        var targets = CodeAnalysis.Targets(new[] { @"C:\nuget\sonar\analyzers\SonarAnalyzer.CSharp.dll" }, @"C:\out\.c4gen\roslyn", @"C:\repo\sonar.globalconfig");
        var xml = XDocument.Parse(targets);
        var target = Assert.Single(xml.Root!.Elements("Target"));
        Assert.Equal("CoreCompile", target.Attribute("BeforeTargets")?.Value);
        Assert.Contains("'$(Language)' == 'C#'", target.Attribute("Condition")?.Value);
        Assert.Contains(",version=2.1", target.Descendants("ErrorLog").Single().Value);
        Assert.Equal("", target.Descendants("WarningsAsErrors").Single().Value);
        Assert.Equal(@"C:\nuget\sonar\analyzers\SonarAnalyzer.CSharp.dll", target.Descendants("Analyzer").Single().Attribute("Include")?.Value);
        Assert.Equal(@"C:\repo\sonar.globalconfig", target.Descendants("EditorConfigFiles").Single().Attribute("Include")?.Value);

        var args = CodeAnalysis.BuildArguments(@"C:\repo\Acme.slnx", @"C:\out\.c4gen\roslyn\c4gen-roslyn.targets");
        Assert.Contains("--no-incremental", args);
        Assert.Contains(@"""-p:CustomAfterMicrosoftCommonTargets=C:\out\.c4gen\roslyn\c4gen-roslyn.targets""", args);
        Assert.Contains("-p:TreatWarningsAsErrors=false", args);

        var restore = XDocument.Parse(CodeAnalysis.RestoreProject(new (string, string?)[] { ("SonarAnalyzer.CSharp", null), ("Roslynator.Analyzers", "4.12.0") }));
        var references = restore.Descendants("PackageReference").ToList();
        Assert.Equal("*", references[0].Attribute("Version")?.Value);
        Assert.Equal("4.12.0", references[1].Attribute("Version")?.Value);
    }

    [Fact]
    public void Package_dlls_for_csharp_and_newest_roslyn()
    {
        var cache = Path.Combine(dir.Path, "nuget");
        var package = Path.Combine(cache, "roslynator.analyzers", "4.12.0");
        dir.Write("nuget/roslynator.analyzers/4.12.0/analyzers/dotnet/roslyn4.3/cs/Roslynator.dll", "x");
        dir.Write("nuget/roslynator.analyzers/4.12.0/analyzers/dotnet/roslyn4.8/cs/Roslynator.dll", "x");
        dir.Write("nuget/roslynator.analyzers/4.12.0/analyzers/dotnet/roslyn4.8/cs/ru/Roslynator.resources.dll", "x");
        dir.Write("nuget/roslynator.analyzers/4.12.0/analyzers/dotnet/vb/Roslynator.VisualBasic.dll", "x");
        dir.Write("nuget/sonaranalyzer.csharp/10.4.0/analyzers/SonarAnalyzer.CSharp.dll", "x");
        dir.Write("nuget/sonaranalyzer.csharp/10.4.0/analyzers/SonarAnalyzer.dll", "x");

        var assets = new JsonObject
        {
            ["version"] = 3,
            ["libraries"] = new JsonObject
            {
                ["Roslynator.Analyzers/4.12.0"] = new JsonObject { ["type"] = "package", ["path"] = "roslynator.analyzers/4.12.0" },
                ["SonarAnalyzer.CSharp/10.4.0"] = new JsonObject { ["type"] = "package", ["path"] = "sonaranalyzer.csharp/10.4.0" },
            },
            ["packageFolders"] = new JsonObject { [cache + Path.DirectorySeparatorChar] = new JsonObject() },
        };
        var notes = new List<string>();
        var packages = CodeAnalysis.FromAssets(assets.ToJsonString(), new[] { "SonarAnalyzer.CSharp", "Roslynator.Analyzers", "Missing.Analyzers" }, notes);

        Assert.Equal(2, packages.Count);
        var sonar = packages.Single(p => p.Id == "SonarAnalyzer.CSharp");
        Assert.Equal("10.4.0", sonar.Version);
        Assert.Equal(2, sonar.Dlls.Count);
        var roslynator = Assert.Single(packages.Single(p => p.Id == "Roslynator.Analyzers").Dlls);
        Assert.Equal(Path.Combine(package, "analyzers", "dotnet", "roslyn4.8", "cs", "Roslynator.dll"), roslynator);
        Assert.Contains(notes, n => n.Contains("Missing.Analyzers", StringComparison.Ordinal));
    }

    [Fact]
    public void Reports_of_the_last_run_become_the_roslyn_source()
    {
        var service = Service();
        var r = Result();
        Reports(r,
            ("S1481", service, 5, "Remove the unused local variable 'x'."),
            ("CS8602", service, 7, "Dereference of a possibly null reference."), // исключено по умолчанию
            ("CA2007", service, 9, "Consider calling ConfigureAwait."));        // исключено по умолчанию

        var report = Run(r);
        var finding = Assert.Single(report.Findings, f => f.Source == CodeAnalysis.SourceName);
        Assert.Equal("S1481", finding.RuleId);
        Assert.Equal("acme.payments", finding.Element);
        Assert.Equal(CodeAnalysis.SourceName, finding.Analyzer);
        Assert.NotNull(report.CodeAnalysis);
        Assert.Equal("SonarAnalyzer.CSharp 10.4.0", Assert.Single(report.CodeAnalysis!.Analyzers));
    }

    [Fact]
    public void Rules_from_dotnet_settings_filter_the_roslyn_source()
    {
        var service = Service();
        var r = Result(new JsonObject { ["codeAnalysisRules"] = "S3776" });
        Reports(r,
            ("S1481", service, 5, "Remove the unused local variable 'x'."),
            ("S3776", service, 12, "Refactor this method to reduce its Cognitive Complexity from 22 to the 15 allowed."));

        Assert.Equal("S3776", Assert.Single(Run(r).Findings, f => f.Source == CodeAnalysis.SourceName).RuleId);
    }

    [Fact]
    public void No_run_no_source_and_run_without_reports_is_unavailable()
    {
        Service();
        var never = Run(Result());
        Assert.DoesNotContain(never.Findings, f => f.Source == CodeAnalysis.SourceName);
        Assert.Empty(never.UnavailableSources);
        Assert.Null(never.CodeAnalysis);

        var r = Result();
        Reports(r);
        var failed = Run(r);
        Assert.Contains(CodeAnalysis.SourceName, failed.UnavailableSources);
        Assert.Contains(failed.Notes, n => n.Contains("Проверка кода", StringComparison.Ordinal));
    }

    [Fact]
    public void Explicit_source_with_the_same_name_wins()
    {
        var service = Service();
        var r = Result();
        Reports(r, ("S1481", service, 5, "Remove the unused local variable 'x'."));
        r.Config.Quality.External.Add(new ExternalReportConfig { Name = "roslyn", Files = ["nothing/*.sarif"] });

        var report = Run(r);
        Assert.DoesNotContain(report.Findings, f => f.Source == CodeAnalysis.SourceName);
        Assert.Contains(CodeAnalysis.SourceName, report.UnavailableSources);
    }

    [Fact]
    public void Build_targets_are_solutions_or_projects()
    {
        Service();
        var solution = dir.Write("Acme.slnx", "<Solution />");
        Assert.Equal(new[] { solution }, CodeAnalysis.BuildTargets(Result(solutions: new[] { solution })));
        Assert.Single(CodeAnalysis.BuildTargets(Result()), p => p.EndsWith("Payments.csproj", StringComparison.Ordinal));
    }
}
