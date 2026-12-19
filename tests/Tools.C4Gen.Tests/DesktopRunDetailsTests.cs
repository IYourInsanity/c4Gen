using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Editor;
using Tools.C4Gen.Model;
using Tools.C4Gen.Orchestration;

namespace Tools.C4Gen.Tests;

public sealed class DesktopRunDetailsTests
{
    private static SourceConfig Source() => new()
    {
        Analyzer = "dotnet", Kind = "solution", Path = "Acme.slnx", System = "internal", Id = "main",
    };

    private static SourceRun Row(SourceConfig source) =>
        new SourceRun(0, source.Analyzer, source.Path, source.Kind, 1, 2, 1, 0, 1, null,
            [new("Api", "Api.csproj", "container", "internal.api", null),
             new("Seed", "Seed.csproj", "excluded", null, "*.Seed")])
        { Fingerprint = SourceRun.FingerprintOf(source) };

    [Fact]
    public void Reordering_keeps_the_result_but_editing_any_field_invalidates_it()
    {
        var source = Source();
        var log = new RunLog { Sources = [Row(source)] };
        var moved = SourceDetails.For(log, source, 1);
        Assert.Contains("internal.api", moved.Units);
        Assert.Contains("*.Seed", moved.Units);
        Action<SourceConfig>[] edits =
        [
            s => s.Id = "new", s => s.Path = "other", s => s.Kind = "project", s => s.System = "external",
            s => s.Analyzer = "other", s => s.Enabled = false, s => s.Exclude.Add("*Seed"),
        ];
        foreach (var edit in edits)
        {
            var changed = Source();
            edit(changed);
            var result = SourceDetails.For(log, changed, 0);
            Assert.True(result.Stale);
            Assert.Null(result.Units);
        }
        source.Exclude.Add("*");
        source.Exclude.Clear();
        Assert.Equal(moved, SourceDetails.For(log, source, 0));
    }

    [Fact]
    public void Disabled_source_and_disabled_analyzer_have_different_actions()
    {
        var source = Source();
        var log = new RunLog { Sources = [Row(source) with { Nothing = "disabled" }] };
        Assert.True(SourceDetails.For(log, source, 0).ShowAnalyzers);
        source.Enabled = false;
        Assert.True(SourceDetails.For(log, source, 0).Stale);
        log.Sources = [Row(source) with { Nothing = "disabled" }];
        Assert.False(SourceDetails.For(log, source, 0).ShowAnalyzers);
    }

    [Theory]
    [InlineData("mask", true, false)]
    [InlineData("disabled", false, true)]
    [InlineData("analyzer-error", false, true)]
    [InlineData("excluded", false, false)]
    [InlineData("no-deployable", false, false)]
    public void Reason_controls_action(string reason, bool mask, bool analyzer)
    {
        var row = Row(Source()) with { Nothing = reason };
        var view = SourceDetails.From(row);
        Assert.NotEqual(reason, view.Summary);
        Assert.Equal(mask, view.ShowMask);
        Assert.Equal(analyzer, view.ShowAnalyzers);
        Assert.False(SourceDetails.From(row with { Index = -1 }).ShowMask);
    }

    [Fact]
    public void Old_missing_and_automatic_rows_do_not_confirm_current_settings()
    {
        var source = Source();
        Assert.Null(SourceDetails.For(null, source, 0).Units);
        var row = Row(source) with { Fingerprint = null };
        var log = new RunLog { Sources = [row] };
        Assert.Contains("Старый журнал", SourceDetails.For(log, source, 0).Summary);
        source.Path = "legacy";
        Assert.True(SourceDetails.For(log, source, 0).Stale);
        log.Sources = [row with { Index = -1 }];
        Assert.Null(SourceDetails.For(log, source, 0).Units);
    }

    [Fact]
    public void Gateway_uses_full_name_and_keeps_unresolved_addresses_and_file_notes()
    {
        var log = new RunLog { Gateways =
        [
            new("internal.gw", [new("a.json", "Proxy", 0, 0, "ошибка JSON")], 2,
                [new("ext", "/e", "outside", "external", "host"), new("lost", "/l", null, "none", "10.0.0.1")]),
            new("other.gw", [], 0, []),
        ] };
        Assert.Null(GatewayDetails.For(null, "internal.gw"));
        Assert.Null(GatewayDetails.For(log, "gw"));
        var result = Assert.IsType<GatewayDetails>(GatewayDetails.For(log, "internal.gw"));
        Assert.Contains("ошибка JSON", result.Files);
        Assert.Contains("из кода 2", result.Files);
        Assert.StartsWith("lost /l → нет цели [none] · 10.0.0.1", result.Routes);
        Assert.Contains("outside [external]", result.Routes);
        Assert.Equal("Маршруты не найдены", GatewayDetails.For(log, "other.gw")!.Routes);
    }

    // ------------------------------------------------------------ UI-01: строки «Авто»

    private static RunLog Conventions(params SourceUnit[] units) => new()
    {
        Sources =
        [
            Row(Source()),
            new SourceRun(-1, "factorio", "По соглашениям", null, units.Length, units.Length, 0, 0, 0, null, units.ToList()),
        ],
    };

    [Fact]
    public void Auto_rows_need_a_generation()
    {
        Assert.Empty(AutoElement.From(null, null));
        Assert.Empty(AutoElement.From(new RunLog(), null));
    }

    [Fact]
    public void Auto_rows_are_convention_containers_with_system_and_id_from_the_model()
    {
        var log = Conventions(
            new("Rail", "mods/rail/info.json", "container", "factorio.rail_mod", null),
            new("Rail data", "mods/rail/data.lua", "container", "factorio.rail_mod", null),
            new("Belts", "mods/belts/info.json", "container", "mods.belts", null),
            new("Lib", "mods/lib/info.json", "library", null, null),
            new("Other", "mods/other", "other", null, null),
            new("Skipped", "mods/skip", "excluded", null, "исключено маской"));
        var rows = AutoElement.From(log, null);
        // явный источник (Index 0) — не строка «Авто»; агрегат анализатора — тоже; один элемент — одна строка
        Assert.Equal(new[] { "factorio.rail_mod", "mods.belts" }, rows.Select(r => r.Fqn).ToArray());
        var rail = rows[0];
        Assert.Equal(("rail_mod", "factorio", "factorio", "Rail"), (rail.Id, rail.SystemId, rail.Analyzer, rail.Title));
        Assert.Null(rail.Type);
        Assert.Equal(2, rail.Units.Count);
        Assert.Contains("mods/rail/data.lua", rail.UnitsText);
        Assert.Equal("по соглашениям · factorio · система factorio", rail.FindText);
        Assert.Equal("mods", rows[1].SystemId);
    }

    [Fact]
    public void Auto_rows_take_type_and_title_from_registry_and_skip_bound_elements()
    {
        var log = Conventions(
            new("Rail", "mods/rail/info.json", "container", "factorio.rail_mod", null),
            new("Belts", "mods/belts/info.json", "container", "factorio.belts", null));
        var registry = new Tools.C4Gen.Engine.RegistryState
        {
            Entries = [new() { Index = 0, Label = "belts", Element = "factorio.belts" }],
            New = [new() { Fqn = "factorio.rail_mod", Entry = new ElementEntry { Type = "service", Id = "rail", Title = "Rail Mod" } }],
        };
        var row = Assert.Single(AutoElement.From(log, registry));
        Assert.Equal(("rail", "service", "Rail Mod", "factorio"), (row.Id, row.Type, row.Title, row.SystemId));
    }

    [Fact]
    public void Explicit_entry_with_the_same_id_hides_the_auto_row()
    {
        var rows = AutoElement.From(Conventions(
            new("Rail", "mods/rail/info.json", "container", "factorio.rail", null),
            new("Belts", "mods/belts/info.json", "container", "factorio.belts", null)), null);
        Assert.Same(rows, AutoElement.Visible(rows, new string?[] { null, "" }));
        Assert.Equal(new[] { "belts" }, AutoElement.Visible(rows, new[] { "RAIL" }).Select(r => r.Id).ToArray());
    }
}
