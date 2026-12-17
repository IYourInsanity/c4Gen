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
}
