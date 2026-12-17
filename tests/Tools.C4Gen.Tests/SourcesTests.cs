using Tools.C4Gen.Config;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Tests;

/// <summary>Реестр источников: заготовки в манифестах, размещение по системам, включение анализатора.</summary>
public class SourcesTests
{
    [Theory]
    [InlineData("Tools.C4Gen.Analyzer.Dotnet", "solution", null)]
    [InlineData("Tools.C4Gen.Analyzer.Node", "package", "paths")]
    [InlineData("Tools.C4Gen.Analyzer.Factorio", "mods", "mods")]
    public void Every_shipped_analyzer_declares_source_presets(string project, string kind, string? setting)
    {
        var manifest = ProtocolJson.ReadManifestFile(Fixture.RepoPath("src", project, AnalyzerManifest.FileName));
        var preset = manifest.PresetFor(null);
        Assert.NotNull(preset);
        Assert.Equal(kind, preset!.Id);
        Assert.Equal(setting, preset.Setting);
        Assert.NotEmpty(preset.Find);
        Assert.Same(preset, manifest.PresetFor(kind));
        Assert.Null(manifest.PresetFor("нет-такого"));
        Assert.DoesNotContain(FragmentValidator.Validate(manifest), i => i.Path.StartsWith("sources", StringComparison.Ordinal));
    }

    [Fact]
    public void System_comes_from_the_source_of_the_unit()
    {
        var config = new C4GenConfig
        {
            Systems = [new SystemConfig { Id = "internal", Title = "Внутренний" }],
            Sources =
            [
                new SourceConfig { Analyzer = "dotnet", Path = "Acme.Internal.slnx", System = "internal" },
                new SourceConfig { Analyzer = "dotnet", Path = "tools/Tool/Tool.csproj", System = "tools" },
                new SourceConfig { Analyzer = "node", Path = "frontend/portal", System = "external" },
                new SourceConfig { Analyzer = "node", Path = "frontend/old-*", System = "legacy", Enabled = false },
            ],
        };

        var byGroup = SystemPlacement.Rule(config, new PlacementSubject("Acme.Payments.Api", ["Acme.Internal"]));
        Assert.Equal(("internal", "Внутренний"), (byGroup!.Id, byGroup.Title));      // система из systems[] — с заголовком

        Assert.Equal("tools", SystemPlacement.Rule(config, new PlacementSubject("Tool", []))!.Id);   // проект без солюшена — по имени
        Assert.Equal("external", SystemPlacement.Rule(config,
            new PlacementSubject("portal", ["shop"], IsFrontend: true, RelativePath: "frontend/portal"))!.Id);
        Assert.Equal("external", SystemPlacement.Rule(config,
            new PlacementSubject("ui-kit", [], RelativePath: "frontend/portal/packages/ui-kit"))!.Id);   // вложенный пакет
        Assert.Null(SystemPlacement.Rule(config, new PlacementSubject("old-admin", [], IsFrontend: true, RelativePath: "frontend/old-admin")));
        Assert.Null(SystemPlacement.Rule(config, new PlacementSubject("Other.Api", ["Acme.External"])));

        // явная система (запись реестра, C4System) главнее источника
        Assert.Equal("x", SystemPlacement.Rule(config, new PlacementSubject("Acme.Payments.Api", ["Acme.Internal"], Forced: "x"))!.Id);
    }

    [Fact]
    public void Sources_enable_an_analyzer_that_was_not_detected()
    {
        using var dir = new TempDir();
        var manifest = new AnalyzerManifest { Id = "demo", Name = "Демо", Detect = new DetectRule { Files = ["demo.marker"] } };
        var config = C4GenConfig.Default(dir.Path);
        config.DetectAnalyzers = false;

        var off = AnalyzerDiscovery.Detect(dir.Path, config, [dir.Path], [manifest]).Single(a => a.Id == "demo");
        Assert.False(off.Enabled);

        config.Sources.Add(new SourceConfig { Analyzer = "demo", Path = "apps/demo" });
        var on = AnalyzerDiscovery.Detect(dir.Path, config, [dir.Path], [manifest]).Single(a => a.Id == "demo");
        Assert.True(on.Enabled);
        Assert.Contains("apps/demo", on.Reason, StringComparison.Ordinal);

        config.Analyzers["demo"] = new AnalyzerConfig { Enabled = false };
        Assert.False(AnalyzerDiscovery.Detect(dir.Path, config, [dir.Path], [manifest]).Single(a => a.Id == "demo").Enabled);
    }

    [Fact]
    public void Single_path_setting_takes_the_first_source_and_warns_about_the_rest()
    {
        var manifest = new AnalyzerManifest
        {
            Id = "factorio",
            Sources = [new SourcePreset { Id = "mods", Title = "Папка модов", Setting = "mods", Multiple = false }],
        };
        var config = new C4GenConfig { BaseDirectory = "/repo" };
        config.Sources.Add(new SourceConfig { Analyzer = "factorio", Path = "mods" });
        config.Sources.Add(new SourceConfig { Analyzer = "factorio", Path = "other" });
        var warnings = new List<string>();

        var settings = Orchestrator.SettingsFor(manifest, null, config, warnings)!;
        Assert.Equal("/repo/mods", settings["mods"]!.GetValue<string>());
        Assert.Contains(warnings, w => w.Contains("/repo/other", StringComparison.Ordinal));

        // вид, которого нет в манифесте, не передаётся — с предупреждением
        config.Sources.Add(new SourceConfig { Analyzer = "factorio", Kind = "zip", Path = "x.zip" });
        warnings.Clear();
        Orchestrator.SettingsFor(manifest, null, config, warnings);
        Assert.Contains(warnings, w => w.Contains("zip", StringComparison.Ordinal));
    }
}
