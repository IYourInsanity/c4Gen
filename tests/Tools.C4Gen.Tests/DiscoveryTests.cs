using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Tests;

/// <summary>Профиль — папка: какие экосистемы в ней нашлись и кто участвует в сборке.</summary>
public class DiscoveryTests
{
    private static AnalyzerManifest FactorioManifest()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var file = Path.Combine(dir.FullName, "src", "Tools.C4Gen.Analyzer.Factorio", AnalyzerManifest.FileName);
            if (File.Exists(file)) return ProtocolJson.ReadManifestFile(file);
        }
        throw new FileNotFoundException("манифест factorio");
    }

    private static List<DetectedAnalyzer> Detect(string root, C4GenConfig? config = null) =>
        AnalyzerDiscovery.Detect(root, config ?? new C4GenConfig(), [root], [FactorioManifest()]);

    [Fact]
    public void Dotnet_repository_has_only_dotnet()
    {
        var found = Detect(Fixture.Path("Acme"));
        var dotnet = Assert.Single(found, a => a.Enabled);
        Assert.True(dotnet.IsDotnet);
        Assert.Contains("солюшен", dotnet.Reason);
        Assert.False(found.Single(a => a.Id == "factorio").Detected);
    }

    [Fact]
    public void Modpack_folder_has_only_factorio()
    {
        var found = Detect(Fixture.Path("FactorioMods"));
        Assert.False(found.Single(a => a.IsDotnet).Enabled);
        var factorio = Assert.Single(found, a => a.Enabled);
        Assert.Equal("factorio", factorio.Id);
        Assert.Contains("mod-list.json", factorio.Reason);
    }

    [Fact]
    public void Config_can_disable_found_and_enable_missing()
    {
        var config = new C4GenConfig();
        config.Analyzers["factorio"] = new AnalyzerConfig { Enabled = false };
        Assert.DoesNotContain(Detect(Fixture.Path("FactorioMods"), config), a => a.Enabled);

        config = new C4GenConfig();
        config.Analyzers["factorio"] = new AnalyzerConfig { Fragment = "mods.fragment.json" };
        Assert.Contains(Detect(Fixture.Path("Acme"), config), a => a.Id == "factorio" && a.Enabled && !a.Detected);

        config = new C4GenConfig { DetectAnalyzers = false };
        Assert.DoesNotContain(Detect(Fixture.Path("FactorioMods"), config), a => a.Enabled);
    }

    [Fact]
    public void Detection_does_not_dig_into_build_output()
    {
        using var temp = new TempDir();
        temp.Write("node_modules/some-pkg/mod-list.json", "{}");
        temp.Write("src/App/bin/Debug/info.json", "{}");
        Assert.DoesNotContain(Detect(temp.Path), a => a.Enabled);
    }

    [Fact]
    public void Empty_folder_explains_what_is_missing()
    {
        using var temp = new TempDir();
        temp.Write("README.md", "# пусто");
        var ex = Assert.Throws<C4GenException>(() => C4GenEngine.Run(new EngineOptions { Inputs = [temp.Path], Check = true }));
        Assert.Contains("не найдено ничего", ex.Message);
        Assert.Contains(".slnx", ex.Message);
    }

    [Fact]
    public void Dotnet_solutions_come_from_sources_first()
    {
        var root = Fixture.Path("Acme");
        var all = C4GenEngine.ResolveSolutions([root], new C4GenConfig(), root, []);
        Assert.True(all.Count > 1, "в Acme несколько солюшенов");

        var config = new C4GenConfig { BaseDirectory = root };
        config.Sources.Add(new SourceConfig { Analyzer = "dotnet", Path = Path.GetFileName(all[0]) });
        config.Sources.Add(new SourceConfig { Analyzer = "dotnet", Path = Path.GetFileName(all[1]), Enabled = false });
        Assert.Equal(new[] { all[0] }, C4GenEngine.ResolveSolutions([root], config, root, []));
    }

    [Fact]
    public void Projects_without_solution_are_dotnet_too()
    {
        using var temp = new TempDir();
        temp.Write("src/Filebase/Filebase.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");
        temp.Write("src/Filebase/bin/Debug/Old.csproj", "<Project />");          // сборка — не вход
        temp.Write("tests/Filebase.Tests/Filebase.Tests.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />");

        var inputs = C4GenEngine.ResolveSolutions([temp.Path], new C4GenConfig(), temp.Path, []);
        Assert.Equal(new[] { "Filebase.csproj", "Filebase.Tests.csproj" }, inputs.Select(f => Path.GetFileName(f)));

        var dotnet = Detect(temp.Path).Single(a => a.IsDotnet);
        Assert.True(dotnet.Enabled);
        Assert.Contains("без солюшена", dotnet.Reason);
    }

    [Fact]
    public void Landscape_is_named_from_config_or_Project_not_the_folder()
    {
        Assert.Equal("Acme", C4GenEngine.LandscapeName(new C4GenConfig { Name = "Acme" }, "/repo/x"));
        // без name — «Project» (решение v35), имя папки не берётся
        Assert.Equal(C4GenConfig.DefaultName, C4GenEngine.LandscapeName(new C4GenConfig(), Path.Combine(Path.GetTempPath(), "lease-core") + Path.DirectorySeparatorChar));
    }
}
