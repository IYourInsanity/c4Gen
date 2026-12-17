using Tools.C4Gen.Analyzer.Factorio;

namespace Tools.C4Gen.Tests;

/// <summary>Правила кода модов, этап 1: рассинхронизация и жизненный цикл (FAC101–FAC106).</summary>
public class FactorioLintTests
{
    private static List<LintFinding> Lint(string control, string? version = "2.0", params (string File, string Text)[] more)
    {
        var mod = new Mod { Name = "test-mod", Version = "1.0.0", Title = "Test", Location = "test-mod", FactorioVersion = version };
        mod.LuaFiles["control.lua"] = control;
        foreach (var (file, text) in more) mod.LuaFiles[file] = text;
        return ModLinter.Check(mod);
    }

    [Fact]
    public void State_outside_storage_is_reported_but_caches_from_storage_are_not()
    {
        var findings = Lint("""
            local built = {}
            local players            -- кэш: заполняется из storage
            counter = 0              -- глобальная мода

            script.on_load(function() players = storage.players end)
            local function refresh() players = storage.players end

            script.on_event(defines.events.on_built_entity, function(e)
              built[e.entity.unit_number] = true
              counter = counter + 1
              storage.total = (storage.total or 0) + 1
              local temp = {}
              temp.x = 1
            end)
            """);

        var state = findings.Where(f => f.Rule == "FAC101").ToList();
        Assert.Equal(2, state.Count);
        Assert.Contains(state, f => f.Message.Contains("«built»"));
        Assert.Contains(state, f => f.Message.Contains("«counter»"));
        Assert.DoesNotContain(state, f => f.Message.Contains("«players»") || f.Message.Contains("«temp»"));
    }

    [Fact]
    public void On_load_must_not_touch_game_state()
    {
        var findings = Lint("""
            local function on_load()
              storage.version = 2
              game.print("loaded")
            end
            script.on_load(on_load)
            """);
        Assert.Equal(2, findings.Count(f => f.Rule == "FAC102" && f.Severity == "Error"));
    }

    [Fact]
    public void Conditional_registration_needs_on_load()
    {
        const string code = """
            script.on_init(function() storage.enabled = true end)
            script.on_configuration_changed(function()
              if storage.enabled then script.on_nth_tick(60, function() end) end
            end)
            """;
        Assert.Contains(Lint(code), f => f.Rule == "FAC103");
        Assert.DoesNotContain(Lint(code + "\nscript.on_load(function() if storage.enabled then script.on_nth_tick(60, function() end) end end)"),
            f => f.Rule == "FAC103");
    }

    [Fact]
    public void Missing_libraries_version_tables_and_top_level_game()
    {
        var findings = Lint("""
            local started = os.time()
            math.randomseed(42)
            game.print("hello")
            script.on_init(function() global.x = 1 end)
            """);
        Assert.Contains(findings, f => f.Rule == "FAC104" && f.Severity == "Error");
        Assert.Contains(findings, f => f.Rule == "FAC104" && f.Severity == "Warning");
        Assert.Contains(findings, f => f.Rule == "FAC106");
        Assert.Contains(findings, f => f.Rule == "FAC105" && f.Message.Contains("storage"));

        Assert.Contains(Lint("script.on_init(function() storage.x = 1 end)", "1.1"), f => f.Rule == "FAC105");
        Assert.DoesNotContain(Lint("script.on_init(function() global.x = 1 end)", "1.1"), f => f.Rule == "FAC105");
    }

    [Fact]
    public void Control_stage_follows_require_and_skips_data_stage()
    {
        const string mutating = """
            local seen = {}
            script.on_event(defines.events.on_tick, function() seen[#seen + 1] = 1 end)
            """;
        var findings = Lint("require(\"scripts.state\")", "2.0", ("scripts/state.lua", mutating), ("data.lua", mutating));
        var state = Assert.Single(findings, f => f.Rule == "FAC101");
        Assert.Contains("scripts/state.lua", state.File);
    }

    [Fact]
    public void Fixture_modpack_is_clean_of_desync_rules()
    {
        var fragment = FactorioAnalyzer.Analyze(Fixture.Path("FactorioMods"), null, false, null, "test", null, CancellationToken.None);
        Assert.DoesNotContain(fragment.Findings, f => f.RuleId.StartsWith("FAC1", StringComparison.Ordinal) && f.RuleId != "FAC106");
    }
}

/// <summary>Этап 2: сверка с официальным API (FAC201–FAC213) на маленьком описании API из tests/fixtures/FactorioApi.</summary>
public class FactorioApiTests
{
    private static readonly FactorioApi Api = FactorioApi.Load(Fixture.Path("FactorioApi"));

    private static List<LintFinding> Lint(string file, string code)
    {
        var mod = new Mod { Name = "test-mod", Version = "1.0.0", Title = "Test", Location = "test-mod", FactorioVersion = "2.0" };
        mod.LuaFiles[file] = code;
        return ApiLinter.Check(mod, Api);
    }

    [Fact]
    public void Api_description_is_loaded()
    {
        Assert.Equal("2.0.72", Api.Version);
        Assert.Contains("defines.events.on_tick", Api.Defines);
        Assert.True(Api.HasMember("LuaGameScript", "print"));
        Assert.True(Api.HasProperty("ItemPrototype", "localised_name")); // от родителя
        Assert.Equal("ItemPrototype", Api.PrototypeTypes["item"]);
    }

    [Fact]
    public void Runtime_code_is_checked_against_the_api()
    {
        var findings = Lint("control.lua", """
            script.on_event(defines.events.on_built_entity, function(event)
              local e = event.entity          -- есть
              local old = event.created_entity -- в 2.0 нет
              game.print(event.player_index)
            end)
            script.on_event(defines.events.on_bulit_entity, function(e) end)   -- опечатка
            local chest = defines.inventory.chest
            game.write_file("x.txt", "y")      -- в 2.0 переехало в helpers
            game:print("ok")
            helpers.table_to_json({})
            """);

        Assert.Contains(findings, f => f.Rule == "FAC203" && f.Message.Contains("created_entity"));
        Assert.DoesNotContain(findings, f => f.Rule == "FAC203" && (f.Message.Contains("event.entity:") || f.Message.Contains("player_index:")));
        Assert.Contains(findings, f => f.Rule == "FAC201" && f.Message.Contains("on_bulit_entity"));
        Assert.DoesNotContain(findings, f => f.Rule == "FAC201" && f.Message.Contains("inventory"));
        Assert.Contains(findings, f => f.Rule == "FAC202" && f.Message.Contains("write_file"));
        Assert.DoesNotContain(findings, f => f.Rule == "FAC202" && (f.Message.Contains("print") || f.Message.Contains("table_to_json")));
    }

    [Fact]
    public void Prototypes_are_checked_against_the_api()
    {
        var findings = Lint("data.lua", """
            data:extend({
              { type = "item", name = "crate", stack_size = 50, icon = "__m__/i.png", stak_size = 10 },
              { type = "recipee", name = "crate" },
              { type = "old-belt", name = "belt" },
            })
            data.raw["transport-belt"]["x"].speed = 1
            data.raw["transport-bellt"]["x"].speed = 1
            """);

        Assert.Contains(findings, f => f.Rule == "FAC212" && f.Message.Contains("stak_size"));
        Assert.DoesNotContain(findings, f => f.Rule == "FAC212" && (f.Message.Contains("item.stack_size") || f.Message.Contains("item.icon")));
        Assert.Contains(findings, f => f.Rule == "FAC211" && f.Message.Contains("recipee"));
        Assert.Contains(findings, f => f.Rule == "FAC211" && f.Message.Contains("transport-bellt"));
        Assert.DoesNotContain(findings, f => f.Rule == "FAC211" && f.Message.Contains("\"transport-belt\""));
        Assert.Contains(findings, f => f.Rule == "FAC213" && f.Message.Contains("old-belt"));
    }
}

/// <summary>Этап 3: стадия данных (FAC301–FAC306) — по всей сборке сразу.</summary>
public class FactorioDataStageTests
{
    private static Mod Mod(string name, params (string File, string Text)[] files)
    {
        var mod = new Mod { Name = name, Version = "1.0.0", Title = name, Location = name, FactorioVersion = "2.0" };
        foreach (var (file, text) in files)
        {
            if (file.EndsWith(".cfg", StringComparison.Ordinal)) mod.LocaleFiles[file] = text;
            else mod.LuaFiles[file] = text;
        }
        return mod;
    }

    [Fact]
    public void Foreign_prototypes_replacement_and_copies()
    {
        var core = Mod("logistics-core",
            ("data.lua", """data:extend({ { type = "item", name = "crate", stack_size = 50 } })"""),
            ("locale/en/core.cfg", "[item-name]\ncrate=Ящик\n"));
        var addon = Mod("addon",
            ("data.lua", """
                data.raw.item["crate"].stack_size = 100          -- чужое в data.lua
                data.raw["item"]["iron-plate"] = { type = "item" } -- замена целиком
                data.raw["recipe"]["old"] = nil                   -- удаление — можно
                local copy = data.raw.item["crate"]
                copy.name = "big-crate"
                data:extend({ copy })
                local good = table.deepcopy(data.raw.item["crate"])
                good.name = "good-crate"
                data:extend({ good })
                """),
            ("data-updates.lua", """data.raw.item["crate"].stack_size = 200"""));

        var findings = DataLinter.CheckAll([core, addon]);
        var a = findings[addon];
        Assert.Single(a, f => f.Rule == "FAC301");                      // только data.lua, не data-updates
        Assert.Contains(a, f => f.Rule == "FAC302" && f.Message.Contains("iron-plate"));
        Assert.DoesNotContain(a, f => f.Rule == "FAC302" && f.Message.Contains("\"old\""));
        var copy = Assert.Single(a, f => f.Rule == "FAC303");
        Assert.Contains("«copy»", copy.Message);
        Assert.DoesNotContain(findings[core], f => f.Rule == "FAC306"); // перевод есть
    }

    [Fact]
    public void Name_collisions_setting_prefixes_and_locale()
    {
        var one = Mod("belts-plus",
            ("data.lua", """data:extend({ { type = "item", name = "fast-crate" }, { type = "fluid", name = "oil-x", localised_name = "Oil" } })"""),
            ("settings.lua", """
                data:extend({
                  { type = "bool-setting", name = "enable-fast", setting_type = "startup" },
                  { type = "bool-setting", name = "bp-enable-slow", setting_type = "startup" },
                  { type = "int-setting", name = "belts-plus-speed", setting_type = "startup" },
                })
                """));
        var two = Mod("crates", ("data.lua", """data:extend({ { type = "item", name = "fast-crate" } })"""));

        var findings = DataLinter.CheckAll([one, two]);
        Assert.Contains(findings[two], f => f.Rule == "FAC304" && f.Message.Contains("belts-plus"));
        Assert.DoesNotContain(findings[one], f => f.Rule == "FAC304");
        var settings = findings[one].Where(f => f.Rule == "FAC305").ToList();
        Assert.Single(settings);
        Assert.Contains("enable-fast", settings[0].Message);
        var locale = Assert.Single(findings[one], f => f.Rule == "FAC306");
        Assert.Contains("item-name.fast-crate", locale.Message);
        Assert.DoesNotContain("oil-x", locale.Message);                 // есть localised_name
    }

    [Theory]
    [InlineData("logistics-core", "logistics-core-speed", true)]
    [InlineData("logistics-core", "lc-speed", true)]
    [InlineData("logistics-core", "logistics_speed", true)]
    [InlineData("logistics-core", "speed", false)]
    public void Mod_prefix(string mod, string name, bool expected) => Assert.Equal(expected, DataLinter.HasModPrefix(mod, name));
}

/// <summary>Этап 4: качество Lua и производительность (FAC401–FAC406).</summary>
public class FactorioQualityTests
{
    private static List<LintFinding> Check(params (string File, string Text)[] files)
    {
        var mod = new Mod { Name = "quality", Version = "1.0.0", Title = "quality", Location = "quality", FactorioVersion = "2.0" };
        foreach (var (file, text) in files) mod.LuaFiles[file] = text;
        return QualityLinter.Check(mod);
    }

    [Fact]
    public void Globals_unused_and_shadowing()
    {
        var findings = Check(
            ("data.lua", """
                helper_count = 1                     -- глобальная без local
                function make_item(name) return { type = "item", name = name } end
                local unused_thing = 5
                local _ignored = 6
                local value = 1
                local function f(value)              -- параметр перекрывает внешнюю
                  return value + helper_count + make_item("x").name + utill.round(1)
                end
                data:extend({ f(value) })
                """));

        var globals = Assert.Single(findings, f => f.Rule == "FAC401");
        Assert.Contains("helper_count", globals.Message);
        Assert.Contains("make_item", globals.Message);
        var unknown = Assert.Single(findings, f => f.Rule == "FAC402");
        Assert.Contains("utill", unknown.Message);
        var unused = Assert.Single(findings, f => f.Rule == "FAC403");
        Assert.Contains("unused_thing", unused.Message);
        Assert.DoesNotContain("_ignored", unused.Message);
        Assert.Contains(findings, f => f.Rule == "FAC404" && f.Message.Contains("value"));
    }

    [Fact]
    public void On_tick_and_valid()
    {
        var findings = Check(
            ("control.lua", """
                script.on_event(defines.events.on_tick, function(event)
                  local found = game.surfaces[1].find_entities_filtered({ type = "assembling-machine" })
                  for _, data in pairs(storage.machines) do
                    data.entity.active = #found > 0
                  end
                end)
                script.on_event(defines.events.on_tick, function(event)
                  if event.tick % 60 ~= 0 then return end
                  game.surfaces[1].count_entities_filtered({ type = "inserter" })
                end)
                script.on_nth_tick(60, function()
                  for _, entity in pairs(storage.lamps) do
                    if entity.valid then entity.active = true end
                  end
                end)
                """));

        Assert.Single(findings, f => f.Rule == "FAC405");                // второй обработчик прорежен по тикам
        var valid = Assert.Single(findings, f => f.Rule == "FAC406");
        Assert.Contains("storage.machines", valid.Message);
        Assert.DoesNotContain(findings, f => f.Rule is "FAC401" or "FAC402");
    }
}
