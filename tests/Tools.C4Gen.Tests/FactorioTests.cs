using System.IO.Compression;
using System.Text.Json.Nodes;
using Tools.C4Gen.Analyzer.Factorio;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Tests;

/// <summary>Анализатор Factorio на стенде tests/fixtures/FactorioMods (5 модов, один выключен).</summary>
public class FactorioTests
{
    private static Fragment Analyze(string dir) =>
        FactorioAnalyzer.Analyze(dir, null, includeDisabled: false, title: "Тестовая сборка", "test", null, CancellationToken.None);

    private static string ManifestPath()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Tools.C4Gen.Analyzer.Factorio", AnalyzerManifest.FileName);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("c4gen-analyzer.json анализатора factorio не найден");
    }

    [Theory]
    [InlineData("base", "base", ModDependencyKind.Required, null)]
    [InlineData("? logistics-core >= 1.4", "logistics-core", ModDependencyKind.Optional, ">= 1.4")]
    [InlineData("(?) foo", "foo", ModDependencyKind.HiddenOptional, null)]
    [InlineData("! legacy-belts", "legacy-belts", ModDependencyKind.Incompatible, null)]
    [InlineData("~ bar = 2.0.1", "bar", ModDependencyKind.NoLoadOrder, "= 2.0.1")]
    [InlineData("Mod With Spaces >= 1.0", "Mod With Spaces", ModDependencyKind.Required, ">= 1.0")]
    public void Dependencies_are_parsed(string raw, string name, ModDependencyKind kind, string? constraint)
    {
        var dep = ModReader.ParseDependency(raw, 1)!;
        Assert.Equal(name, dep.Name);
        Assert.Equal(kind, dep.Kind);
        Assert.Equal(constraint, dep.Constraint);
    }

    [Fact]
    public void Lua_scanner_sees_api_but_not_comments()
    {
        var facts = LuaScanner.Scan("""
            --[[ data.raw["item"]["ghost"].x = 1 ]]
            -- remote.call("ghost", "fn")
            data:extend({
              { type = "recipe", name = "crate", ingredients = { { type = "item", name = "iron-plate", amount = 1 } } },
            })
            data.raw.item["iron-chest"].stack_size = 100
            remote.add_interface("api", {
              ping = function() local n = 1 return n end,
              pong = function() end,
            })
            if script.active_mods["other"] then remote.call("other", "go") end
            script.on_event({ defines.events.on_tick, defines.events.on_built_entity }, f)
            """);

        Assert.Equal(new[] { "recipe/crate" }, facts.Defines.Select(d => d.Prototype));
        Assert.Equal(new[] { "item/iron-chest" }, facts.RawAccess.Select(r => r.Prototype));
        Assert.Equal(6, facts.RawAccess[0].Line);
        var api = Assert.Single(facts.Interfaces);
        Assert.Equal(new[] { "ping", "pong" }, api.Functions);
        Assert.Equal(new[] { ("other", "go") }, facts.RemoteCalls.Select(c => (c.Interface, c.Function)));
        Assert.Contains("other", facts.ModGuards);
        Assert.Equal(new[] { "on_tick", "on_built_entity" }, facts.Events.Select(e => e.Event));
    }

    [Fact]
    public void Syntax_tree_resolves_constants_and_predeclared_tables()
    {
        var facts = LuaScanner.Scan("""
            local IFACE = "logistics"
            local names = { request = "request_items" }
            local PREFIX = "logistic-"

            local api = {
              status = function() return "ok" end,
              ["reset"] = function() end,
            }
            remote.add_interface("svc", api)

            local function later()
              local lib = require("__flib__/gui")
              remote.call(IFACE, names.request, {})
            end

            data.raw["item"][PREFIX .. "crate"].stack_size = 50
            if script.active_mods["space-age"] then end
            on_crate = script.generate_event_name()
            """);

        Assert.Equal(new[] { "__flib__/gui" }, facts.Requires.Select(r => r.Module));
        Assert.Equal(new[] { ("logistics", "request_items") }, facts.RemoteCalls.Select(c => (c.Interface, c.Function)));
        var svc = Assert.Single(facts.Interfaces);
        Assert.Equal(new[] { "status", "reset" }, svc.Functions);
        Assert.Equal(new[] { "item/logistic-crate" }, facts.RawAccess.Select(r => r.Prototype));
        Assert.Contains("space-age", facts.ModGuards);
        Assert.Equal(new[] { "on_crate" }, facts.CustomEvents.Select(e => e.Name));
    }

    [Fact]
    public void Regex_fallback_still_works()
    {
        var facts = LuaRegexScanner.Scan("remote.call(\"a\", \"b\")\n-- remote.call(\"x\", \"y\")");
        Assert.Equal(new[] { ("a", "b") }, facts.RemoteCalls.Select(c => (c.Interface, c.Function)));
    }

    [Fact]
    public void Modpack_becomes_elements_and_relations()
    {
        var fragment = Analyze(Fixture.Path("FactorioMods"));
        var issues = FragmentValidator.Validate(fragment, ProtocolJson.ReadManifestFile(ManifestPath()));
        Assert.DoesNotContain(issues, i => i.IsError);

        // выключенный old-mod не попал; игра — внешняя система
        Assert.Equal(new[] { "legacy-belts", "logistics-addon", "logistics-core", "ui-tweaks" }, fragment.Units.Select(u => u.Name).Order());
        Assert.Contains(fragment.Elements, e => e.Id == "factorio:base" && e.C4 == C4Levels.External);
        Assert.Contains(fragment.Elements, e => e.Id == "factorio:logistics-core.control" && e.Kind == "stage");

        bool Has(string from, string to, string kind, string? title = null) =>
            fragment.Relations.Any(r => r.From == from && r.To == to && r.Kind == kind && (title is null || r.Title!.Contains(title)));
        Assert.True(Has("factorio:ui-tweaks", "factorio:logistics-core", "patches", "recipe/logistic-crate"));
        Assert.True(Has("factorio:logistics-core", "factorio:base", "patches", "item/iron-chest"));
        Assert.True(Has("factorio:logistics-addon.control", "factorio:logistics-core", "remote", "logistics.request_items"));
        Assert.True(Has("factorio:logistics-addon", "factorio:logistics-core", "require", "shared/constants"));
        Assert.True(Has("factorio:logistics-addon", "factorio:logistics-core", "optional", ">= 1.4"));
        Assert.True(Has("factorio:logistics-addon", "factorio:legacy-belts", "incompatible"));
        Assert.True(Has("factorio:base", "factorio:logistics-core.control", "event", "on_built_entity"));
        // вложенные таблицы рецепта — не прототипы мода: iron-plate остаётся за игрой
        Assert.DoesNotContain(fragment.Provides, p => p.Contract.Key.Contains("iron-plate"));
        Assert.Contains(fragment.Provides, p => p.Contract.Key == "logistics.request_items");
    }

    [Fact]
    public void Rules_find_load_order_problems()
    {
        var findings = Analyze(Fixture.Path("FactorioMods")).Findings;

        Assert.Contains(findings, f => f.RuleId == "FAC001" && f.Subject == "ui-tweaks");
        Assert.Contains(findings, f => f.RuleId == "FAC002" && f.Subject == "legacy-belts");
        // ui-tweaks вызывает под remote.interfaces[…] — это безопасно
        Assert.DoesNotContain(findings, f => f.RuleId == "FAC002" && f.Subject == "ui-tweaks");
        Assert.Contains(findings, f => f.RuleId == "FAC003" && f.Subject == "logistics-addon");
        Assert.Contains(findings, f => f.RuleId == "FAC004" && f.Subject == "logistics-addon" && f.Severity == "Error");
        Assert.Equal(findings.Count, findings.Select(f => (f.RuleId, f.Key)).Distinct().Count());
    }

    [Fact]
    public void Zipped_mods_are_read()
    {
        using var temp = new TempDir();
        var source = Path.Combine(Fixture.Path("FactorioMods"), "logistics-core");
        using (var zip = ZipFile.Open(Path.Combine(temp.Path, "logistics-core_1.4.2.zip"), ZipArchiveMode.Create))
            foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
                zip.CreateEntryFromFile(file, "logistics-core_1.4.2/" + Path.GetRelativePath(source, file).Replace('\\', '/'));

        var fragment = Analyze(temp.Path);
        var unit = Assert.Single(fragment.Units);
        Assert.Equal("logistics-core_1.4.2.zip/logistics-core_1.4.2/info.json", unit.Path);
        Assert.Contains(fragment.Elements, e => e.Id == "factorio:logistics-core.data");
    }

    [Fact]
    public void Modpack_joins_the_dotnet_landscape()
    {
        using var copy = Fixture.Copy("Acme");
        var fragmentPath = Path.Combine(copy.Path, "factorio.fragment.json");
        ProtocolJson.WriteFile(fragmentPath, Analyze(Fixture.Path("FactorioMods")));
        var configPath = Path.Combine(copy.Path, "c4gen.json");
        var config = Fixture.Json(configPath)!.AsObject();
        config["analyzers"] = new JsonObject
        {
            ["factorio"] = new JsonObject { ["fragment"] = "factorio.fragment.json", ["manifest"] = ManifestPath() },
        };
        File.WriteAllText(configPath, config.ToJsonString());

        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true });
        Assert.Contains(result.Model.AllElements(), e => e.Fqn == "modpack.logistics_core" && e.Kind == "container");
        Assert.Contains("relationship patches {", Output.LikeC4Writer.Render(result.Model, result.Config, "Acme").Single(f => f.RelativePath == "_spec/spec.c4").Content);

        var quality = QualityAnalyzer.Run(result, new QualityOptions { AuditPackages = false });
        Assert.Contains(quality.Findings, f => f.RuleId == "FAC004" && f.Severity == Severity.Error);
    }

    [Fact]
    public void Scaffold_works_without_dotnet()
    {
        using var copy = Fixture.Copy("FactorioMods");
        ProtocolJson.WriteFile(Path.Combine(copy.Path, "mods.fragment.json"), Analyze(Fixture.Path("FactorioMods")));
        File.WriteAllText(Path.Combine(copy.Path, "c4gen.json"), """
            { "analyzers": { "factorio": { "fragment": "mods.fragment.json" } } }
            """);

        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true });
        var proposal = Engine.ConfigScaffolder.Propose(result);

        Assert.False(proposal.Config.Analyzers.ContainsKey("dotnet"));
        Assert.True(proposal.Config.Analyzers.ContainsKey("factorio"));
        var system = Assert.Single(proposal.Config.Systems);
        Assert.Equal("modpack", system.Id);                         // своя система анализатора — тем же id, её можно переименовать
        Assert.False(string.IsNullOrWhiteSpace(system.Title));
    }
}
