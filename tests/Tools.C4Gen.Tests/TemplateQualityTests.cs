using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Tests;

public class TemplateQualityTests : IDisposable
{
    private readonly TempDir dir = new();
    private const string Id = "TPL.integration-handler";
    private const string Folder = ".c4gen/rules/messaging/";
    private const string Script = """
        script {
          title = "Обработчик события",
          type = "template", run = { "analyze" },
          applies = { files = "src/**/*Handler.cs", except = "**/Features/**" }
        }
        template { text = file "handler.cs.tpl" }
        """;
    private const string Mask = """
        {{...usings}} namespace {{...namespace}};
        public sealed class {{event}}Handler {
            public async Task Handle({{event}} message{{...deps}}) { {{...body}} }
        }
        """;
    private const string FileName = "src/PaymentCreatedHandler.cs";
    private const string Bad = "namespace Acme;\npublic static class PaymentCreatedHandler {}";
    private string OutDir => Path.Combine(dir.Path, "docs", "c4");
    private readonly C4GenConfig config;

    public TemplateQualityTests()
    {
        config = C4GenConfig.Default(dir.Path);
        dir.Write(Folder + "integration-handler.lua", Script);
        dir.Write(Folder + "handler.cs.tpl", Mask);
        dir.Write(FileName, Bad);
    }

    public void Dispose() => dir.Dispose();

    private QualityReport Check(string? name = null) =>
        QualityAnalyzer.CheckTemplates(config, dir.Path, OutDir, name);

    [Fact]
    public void Acme_analyze_includes_location_in_markdown_sarif_and_baseline()
    {
        using var acme = Fixture.Copy("Acme");
        acme.Write(Folder + "integration-handler.lua", Script);
        acme.Write(Folder + "handler.cs.tpl", Mask);
        var engine = C4GenEngine.Run(new EngineOptions { Inputs = [acme.Path], Check = true });
        QualityReport Run() => QualityAnalyzer.Run(engine, new QualityOptions { AuditPackages = false });
        var report = Run();
        var finding = Assert.Single(report.Findings, f => f.RuleId == Id);
        Assert.Equal(5, finding.Line);
        Assert.Equal("src/Services/History/Acme.History.Api/PaymentCreatedHandler.cs", finding.File);
        Assert.Equal(finding.File, finding.Subject);
        Assert.Equal(Severity.Warning, finding.Severity);
        Assert.Contains("sealed", finding.Message);
        Assert.Contains("static", finding.Message);
        Assert.Contains("PaymentCreatedHandler.cs:5", QualityOutput.ToMarkdown(report));
        using var json = JsonDocument.Parse(QualityOutput.ToSarif(report));
        var run = json.RootElement.GetProperty("runs")[0];
        Assert.Contains(run.GetProperty("tool").GetProperty("driver").GetProperty("rules").EnumerateArray(),
            rule => rule.GetProperty("id").GetString() == Id);
        var result = Assert.Single(run.GetProperty("results").EnumerateArray(), r => r.GetProperty("ruleId").GetString() == Id);
        var location = result.GetProperty("locations")[0].GetProperty("physicalLocation");
        Assert.Equal(5, location.GetProperty("region").GetProperty("startLine").GetInt32());
        Assert.Equal(finding.File, location.GetProperty("artifactLocation").GetProperty("uri").GetString());
        QualityBaseline.Save(engine.OutputDir, report);
        Assert.False(Assert.Single(Run().Findings, f => f.RuleId == Id).IsNew);
        engine.Config.Quality.Ignore.Add(Id + ":*PaymentCreatedHandler.cs");
        Assert.DoesNotContain(Run().Findings, f => f.RuleId == Id);
    }

    [Fact]
    public void Profile_catalog_is_local_and_levels_and_masks_are_shared()
    {
        Assert.Contains(QualityRules.ForProfile(config, dir.Path), r => r.Id == Id && r.Title == "Обработчик события");
        Assert.Null(QualityRules.Find(Id));
        config.Quality.Rules[Id] = "error";
        Assert.Equal(Severity.Error, Assert.Single(Check().Findings).Severity);
        config.Quality.Ignore.Add("TPL.*:src/*");
        Assert.Empty(Check().Findings);
        config.Quality.Ignore.Clear();
        config.Quality.Rules[Id] = "off";
        Assert.Empty(Check().Findings);
    }

    [Fact]
    public void Selected_check_ignores_other_baseline_entries_and_line_shifts()
    {
        dir.Write(Folder + "other.lua", Script);
        var report = Check();
        Assert.Equal(2, report.Findings.Count);
        QualityBaseline.Save(OutDir, report);
        dir.Write(FileName, "\n\n" + Bad);
        var selected = Check("integration-handler");
        var issue = Assert.Single(selected.Findings);
        Assert.False(issue.IsNew);
        Assert.Equal(4, issue.Line);
        Assert.Equal(0, selected.Fixed);
        dir.Write(FileName, "namespace Acme; public sealed class AHandler { public async Task Handle(A message) {} }");
        Assert.Equal(1, Check("integration-handler").Fixed);
    }

    [Fact]
    public void Unreadable_template_does_not_count_as_fixed_or_drop_the_baseline()
    {
        QualityBaseline.Save(OutDir, Check());
        File.Delete(Path.Combine(dir.Path, Folder, "handler.cs.tpl"));
        var report = Check();
        Assert.NotEmpty(report.Notes);
        Assert.Equal(0, report.Fixed);
        Assert.Single(QualityBaseline.Save(OutDir, report).Entries);
    }

    [Fact]
    public void Duplicate_reports_both_paths_and_unknown_name_fails()
    {
        Assert.Throws<C4GenException>(() => Check("absent"));
        dir.Write(".c4gen/rules/other/Integration-Handler.lua", Script);
        var duplicate = Assert.Throws<C4GenException>(() => Check());
        Assert.Contains("other/Integration-Handler.lua", duplicate.Message);
        Assert.Contains("messaging/integration-handler.lua", duplicate.Message);
    }

    [Fact]
    public async Task Cli_uses_analyze_thresholds_without_generating_a_model_or_replacing_the_baseline()
    {
        var list = await Cli(0, "analyze", "--rules");
        Assert.Contains("ARCH001", list);
        Assert.Contains(Id, list);
        var text = await Cli(4, "template", "check", "integration-handler", "-o", "result.sarif");
        Assert.Contains(FileName + ":2", text);
        Assert.Contains(Id, File.ReadAllText(Path.Combine(dir.Path, "result.sarif")));
        await Cli(0, "template", "check", "--min-severity", "error");
        await Cli(0, "template", "check", "--fail-on", "none");
        Assert.False(Directory.Exists(OutDir));
        QualityBaseline.Save(OutDir, Check());
        var baseline = QualityBaseline.PathOf(OutDir);
        var before = File.ReadAllText(baseline);
        await Cli(0, "template", "check");
        await Cli(4, "template", "check", "--fail-on", "any");
        await Cli(1, "template", "check", "--accept");
        await Cli(1, "template", "check", "unknown");
        Assert.Equal(before, File.ReadAllText(baseline));
    }

    [Fact]
    public async Task Desktop_worker_returns_template_catalog_and_findings_on_acme()
    {
        using var acme = Fixture.Copy("Acme");
        acme.Write(Folder + "integration-handler.lua", Script);
        acme.Write(Folder + "handler.cs.tpl", Mask);
        await using var worker = new WorkerClient(() => CliPath);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var profile = new Profile { Root = acme.Path };
        var first = await worker.AnalyzeAsync(profile, false, null, timeout.Token);
        Assert.Contains(first.Rules, rule => rule.Id == Id);
        Assert.Equal(5, Assert.Single(first.Findings, f => f.RuleId == Id).Line);
        await worker.AcceptQualityAsync(profile, first.Findings, false, first.UnavailableSources);
        var second = await worker.AnalyzeAsync(profile, false, null, timeout.Token);
        Assert.False(Assert.Single(second.Findings, f => f.RuleId == Id).IsNew);
    }

    [Fact]
    public async Task Template_new_dry_run_and_write_match_and_never_overwrite()
    {
        dir.Write(Folder + "integration-handler.lua", Script.Replace("text =", "path='src/{{event}}Handler.cs', text ="));
        var args = new[] { "template", "new", "integration-handler", "--event", "Refunded", "--namespace", "Acme" };
        var file = Path.Combine(dir.Path, "src", "RefundedHandler.cs");
        var preview = await Cli(0, [.. args, "--dry-run"]);
        Assert.False(File.Exists(file));
        await Cli(1, [.. args, "--force"]);
        await Cli(1, [.. args, "--typo", "x"]);
        Assert.False(File.Exists(file));
        await Cli(0, args);
        var text = File.ReadAllText(file);
        Assert.Contains("namespace Acme;", text);
        Assert.Contains("RefundedHandler", text);
        Assert.EndsWith(text, preview);
        await Cli(1, args);
        Assert.Equal(text, File.ReadAllText(file));
        Assert.Single(Check().Findings, f => f.RuleId == Id);
    }

    [Fact]
    public async Task Worker_lists_plans_and_writes_on_acme_without_trusting_client_paths()
    {
        using var acme = Fixture.Copy("Acme");
        acme.Write(Folder + "integration-handler.lua", Script.Replace("text =",
            "path='{{project_dir}}/{{event}}Handler.cs', rules={{id='todo',require='Publish('}}, text ="));
        acme.Write(Folder + "handler.cs.tpl", Mask);
        using var process = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { CliPath, "worker" }, RedirectStandardInput = true, RedirectStandardOutput = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false), StandardOutputEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false
        })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        async Task<JsonElement> Request(string mode)
        {
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new
            {
                id = "83", cmd = "template", mode, inputs = new[] { acme.Path }, name = "integration-handler",
                values = new { @event = "Refunded", project = "Acme.History.Api", @namespace = "Acme" },
                path = "other.cs", text = "other"
            }));
            var line = await process.StandardOutput.ReadLineAsync(timeout.Token);
            var result = JsonSerializer.Deserialize<JsonElement>(line!);
            Assert.True(result.GetProperty("type").GetString() == "template", line);
            return result;
        }
        try
        {
            await process.StandardOutput.ReadLineAsync(timeout.Token);
            var list = await Request("list");
            Assert.Contains(list.GetProperty("templates").EnumerateArray(), t => t.GetProperty("name").GetString() == "integration-handler");
            var plan = await Request("plan");
            Assert.Empty(plan.GetProperty("problems").EnumerateArray());
            const string relative = "src/Services/History/Acme.History.Api/RefundedHandler.cs";
            Assert.Equal(relative, plan.GetProperty("path").GetString());
            var target = Path.Combine(acme.Path, relative);
            Assert.False(File.Exists(target));
            Assert.True((await Request("write")).GetProperty("written").GetBoolean());
            Assert.Equal(plan.GetProperty("text").GetString(), File.ReadAllText(target));
            Assert.False(File.Exists(Path.Combine(acme.Path, "other.cs")));
            Assert.False((await Request("write")).GetProperty("written").GetBoolean());
        }
        finally
        {
            process.StandardInput.Close();
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }

    private static string CliPath => Fixture.RepoPath("src", "Tools.C4Gen.Cli", "bin",
        typeof(TemplateQualityTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration,
        "net10.0", "c4gen.dll");

    private async Task<string> Cli(int expected, params string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = dir.Path, UseShellExecute = false, ArgumentList = { CliPath },
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        var output = await stdout + await stderr;
        Assert.True(process.ExitCode == expected, $"Ожидался код {expected}, получен {process.ExitCode}: {output}");
        return output;
    }
}
