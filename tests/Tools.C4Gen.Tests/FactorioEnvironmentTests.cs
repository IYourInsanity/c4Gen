using Tools.C4Gen.Analyzer.Factorio;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Tests;

/// <summary>Окружение основного мода: репозиторий мода + зависимости и зависящие из папки модов.</summary>
public class FactorioEnvironmentTests : IDisposable
{
    private readonly TempDir dir = new();

    public void Dispose() => dir.Dispose();

    private static string Info(string name, string version, params string[] dependencies) =>
        $$"""{ "name": "{{name}}", "version": "{{version}}", "title": "{{name}}", "factorio_version": "2.0", "dependencies": [{{string.Join(", ", dependencies.Select(d => $"\"{d}\""))}}] }""";

    [Theory]
    [InlineData("1.2.0", ">= 1.1", true)]
    [InlineData("1.0.9", ">= 1.1", false)]
    [InlineData("2.0.0", "< 2.0", false)]
    [InlineData("1.1", "= 1.1.0", true)]
    [InlineData("0.1.0", null, true)]
    public void Version_constraints(string version, string? constraint, bool expected) =>
        Assert.Equal(expected, ModReader.Satisfies(version, constraint));

    [Fact]
    public void Main_mod_takes_dependencies_and_dependents_from_the_mods_folder()
    {
        var main = Path.Combine(dir.Path, "repo");
        dir.Write("repo/info.json", Info("my-mod", "0.3.0", "base >= 2.0", "lib >= 1.1", "? opt", "ghost", "! enemy"));
        dir.Write("repo/data.lua", """
            data:extend({
              { type = "recipe", name = "my-gear", ingredients = { { type = "item", name = "lib-plate", amount = 2 } }, results = { { type = "item", name = "my-gear", amount = 1 } } },
              { type = "technology", name = "my-tech", prerequisites = { "lib-tech" }, effects = { { type = "unlock-recipe", recipe = "my-gear" } } },
            })
            """);
        dir.Write("repo/.git/hooks/x.lua", "garbage(");                      // папки разработки — не код мода

        var mods = Path.Combine(dir.Path, "mods");
        dir.Write("mods/lib_1.0.0/info.json", Info("lib", "1.0.0"));
        dir.Write("mods/lib_1.2.0/info.json", Info("lib", "1.2.0", "deep"));
        dir.Write("mods/lib_1.2.0/data.lua", """data:extend({ { type = "item", name = "lib-plate" }, { type = "technology", name = "lib-tech" } })""");
        dir.Write("mods/deep/info.json", Info("deep", "1.0.0"));
        dir.Write("mods/opt/info.json", Info("opt", "1.0.0", "? opt-of-opt"));
        dir.Write("mods/opt-of-opt/info.json", Info("opt-of-opt", "1.0.0"));
        dir.Write("mods/addon/info.json", Info("addon", "1.0.0", "my-mod"));
        dir.Write("mods/unrelated/info.json", Info("unrelated", "1.0.0"));
        dir.Write("mods/enemy/info.json", Info("enemy", "1.0.0"));

        var fragment = FactorioAnalyzer.Analyze(mods, null, false, null, "test", null, CancellationToken.None,
            mainDir: main, environment: new EnvironmentOptions());

        var ids = fragment.Elements.Where(e => e.Kind == "mod").ToDictionary(e => e.Id);
        Assert.Contains("focus", ids["factorio:my-mod"].Tags);
        Assert.Equal("1.2.0", ids["factorio:lib"].Metadata["version"]);         // новейшая подходящая
        Assert.Contains("dependency", ids["factorio:deep"].Tags);              // обязательные — на всю глубину
        Assert.Contains("factorio:opt", ids.Keys);                             // необязательные — первый уровень
        Assert.DoesNotContain("factorio:opt-of-opt", ids.Keys);
        Assert.Contains("dependent", ids["factorio:addon"].Tags);
        Assert.Contains("conflict", ids["factorio:enemy"].Tags);
        Assert.DoesNotContain("factorio:unrelated", ids.Keys);

        Assert.Contains(fragment.Diagnostics, d => d.Message.Contains("ghost", StringComparison.Ordinal) && d.Message.Contains("не найдена", StringComparison.Ordinal));
        var complements = Assert.Single(fragment.Relations, r => r.Kind == "complements");
        Assert.Equal(("factorio:my-mod", "factorio:lib"), (complements.From, complements.To));
        Assert.Contains("lib-plate", complements.Title);
        Assert.Contains("lib-tech", complements.Title);
        Assert.Contains(fragment.Relations, r => r.Kind == "incompatible" && r.To == "factorio:enemy");

        // свой мод — пути от профиля, моды игры — полные пути
        Assert.Equal(main.Replace('\\', '/'), fragment.Root);
        Assert.Equal("info.json", fragment.Units.Single(u => u.Name == "my-mod").Path);
        Assert.True(Path.IsPathRooted(fragment.Units.Single(u => u.Name == "lib").Path));
        Assert.DoesNotContain(fragment.Findings, f => f.Subject != "my-mod");           // код окружения не проверяется
    }

    [Fact]
    public void Without_mods_folder_main_mod_is_analyzed_alone()
    {
        var main = Path.Combine(dir.Path, "repo");
        dir.Write("repo/info.json", Info("my-mod", "0.3.0", "lib"));
        var fragment = FactorioAnalyzer.Analyze(null, null, false, null, "test", null, CancellationToken.None, mainDir: main);

        Assert.Single(fragment.Elements, e => e.Kind == "mod");
        Assert.Contains(fragment.Diagnostics, d => d.Message.Contains("Папка модов не найдена", StringComparison.Ordinal));
    }

    [Fact]
    public void Pinned_version_wins()
    {
        var versions = new List<Mod>
        {
            new() { Name = "lib", Version = "1.0.0", Title = "lib", Location = "a" },
            new() { Name = "lib", Version = "1.2.0", Title = "lib", Location = "b" },
        };
        Assert.Equal("1.0.0", ModReader.PickVersion(versions, "1.0.0", null, out _).Version);
        Assert.Equal("1.2.0", ModReader.PickVersion(versions, null, ">= 1.0", out _).Version);
        var fallback = ModReader.PickVersion(versions, null, ">= 3.0", out var note);
        Assert.Equal("1.2.0", fallback.Version);
        Assert.Contains(">= 3.0", note);
    }
}
