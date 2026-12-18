using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Tests;

public class ViewsTests
{
    private static C4Model Sample()
    {
        var model = new C4Model();
        var system = model.AddRoot("internal", "system", "Core");
        var api = system.AddChild("api", "container", "API");
        api.Tags.Add("payments");
        api.AddChild("feature", "component", "Feature");
        system.AddChild("db", "database", "DB").Tags.Add("legacy");
        model.AddRoot("bank", "external_system", "Bank").Tags.Add("payments");
        model.AddRoot("client", "actor", "Client");
        model.Relations.Add(new("internal.api", "internal.db", "writes"));
        model.Relations.Add(new("bank", "internal.api", "calls"));
        model.Relations.Add(new("bank", "internal.api", "calls"));
        model.Relations.Add(new("client", "bank", "calls"));
        return model;
    }

    [Fact]
    public void Domain_filters_and_neighbors_use_the_same_graph()
    {
        var filter = new ViewFilter(Sample());
        var v = new CustomView { Types = ["service", "external"], Tags = ["missing", "payments"], Systems = ["internal"] };
        Assert.Equal("internal.api", Assert.Single(filter.Select(v).Elements).Fqn);
        v.Neighbors = 1;
        v.Except.Tags.Add("legacy");
        var result = filter.Select(v);
        Assert.Equal(new[] { "bank", "internal.api" }, result.Elements.Select(e => e.Fqn));
        Assert.Equal("internal.db", Assert.Single(result.Excluded).Fqn);
        Assert.Single(result.Relations);
        v.Neighbors = 2;
        Assert.Equal(3, filter.Select(v).Elements.Count);
        v.Except.Elements.Add("bank");
        Assert.Single(filter.Select(v).Elements);
    }

    [Fact]
    public void Focus_handles_cycles_missing_ids_and_empty_models()
    {
        var model = Sample();
        var view = new CustomView { Focus = "api", Neighbors = int.MaxValue };
        Assert.Equal(4, ViewFilter.Select(model, view).Elements.Count);
        view.Focus = "missing";
        Assert.Empty(ViewFilter.Select(model, view).Elements);
        Assert.Empty(ViewFilter.Select(new C4Model(), new CustomView()).Relations);
    }

    [Theory]
    [InlineData("""{"auto":{"container":{"bad":true}}}""", "auto.container.bad")]
    [InlineData("""{"custom":[{"id":"a","title":"A","except":{"bad":true}}]}""", "custom[0].except.bad")]
    [InlineData("""{"custom":[{"id":"a","title":"A","neighbors":-1}]}""", "custom[0].neighbors")]
    [InlineData("""{"custom":[{"id":"a","title":"A"},{"id":"a","title":"B"}]}""", "custom[1].id")]
    [InlineData("""{"custom":[{"id":"bad id","title":"A"}]}""", "custom[0].id")]
    [InlineData("""{"custom":[{"id":"a","title":"A","focus":""}]}""", "custom[0].focus")]
    [InlineData("""{"custom":[{"id":"view","title":"A"}]}""", "custom[0].id")]
    [InlineData("""{"custom":[null]}""", "custom[0]")]
    public void Strict_format_reports_the_path(string views, string path)
    {
        var json = "{\"views\":" + views + "}";
        Assert.Contains(ConfigFormat.Check(json, ".").Problems, p => p.Path == "$.views." + path);
        Assert.Throws<System.Text.Json.JsonException>(() => C4GenConfig.Parse(json, "."));
    }

    [Fact]
    public void Jsonc_patch_preserves_comments_and_disabled_override()
    {
        const string text = """
            {
              // оставить
              "views": { "custom": [
                { "id": "index", "title": "Свой" }, // ссылка
                { "id": "v2", "title": "Второй" }
              ] }
            }
            """;
        var config = C4GenConfig.Parse(text, ".");
        config.Views.Custom[0].Enabled = false;
        var patch = ConfigFile.Render(text, config);
        Assert.True(patch.Ok, patch.Error);
        Assert.Contains("// оставить", patch.Text);
        Assert.Contains("// ссылка", patch.Text);
        var saved = C4GenConfig.Parse(patch.Text, ".");
        Assert.False(saved.Views.Custom[0].Enabled);
        var files = LikeC4Writer.Render(Sample(), saved, "Demo");
        Assert.DoesNotContain(files, f => f.Content.Contains("view index {"));
        Assert.Contains(files, f => f.Content.Contains("view v2 {"));
    }

    [Fact]
    public void Disabled_views_are_removed_but_manual_sources_survive()
    {
        using var temp = new TempDir();
        var config = new C4GenConfig();
        var view = new CustomView { Id = "system_internal", Title = "A", Focus = "internal.api" };
        config.Views.Custom.Add(view);
        var model = Sample();
        var files = LikeC4Writer.Render(model, config, "Demo");
        Assert.DoesNotContain(files, f => f.Content.Contains("view system_internal of"));
        LikeC4Writer.Sync(temp.Path, files, false);
        var manual = Path.Combine(temp.Path, "manual", "scenario.c4");
        Directory.CreateDirectory(Path.GetDirectoryName(manual)!);
        File.WriteAllText(manual, "// manual");
        var custom = Path.Combine(temp.Path, "views", "custom.c4");
        Assert.True(File.Exists(custom));
        view.Enabled = false;
        var next = LikeC4Writer.Render(model, config, "Demo");
        LikeC4Writer.Sync(temp.Path, next, true);
        Assert.True(File.Exists(custom));
        LikeC4Writer.Sync(temp.Path, next, false);
        Assert.False(File.Exists(custom));
        Assert.Equal("// manual", File.ReadAllText(manual));
    }

    [Fact]
    public void Acme_domain_and_automatic_rules()
    {
        using var copy = Fixture.Copy("Acme");
        var run = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path] });
        var config = C4GenConfig.Load(Path.Combine(copy.Path, "c4gen.json"));
        var domain = Assert.Single(config.Views.Custom);
        var path = Path.Combine(run.OutputDir, "views", "custom.c4");
        var dsl = File.ReadAllText(path);
        Assert.Contains("view domain_gateways {", dsl);
        Assert.Contains("include internal.internal_gateway", dsl);
        Assert.Contains("include external.external_gateway", dsl);
        Assert.Equal(2, ViewFilter.Select(run.Model, domain).Elements.Count);
        C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path] });
        Assert.Equal(dsl, File.ReadAllText(path));
        var plain = new C4GenConfig();
        var baseline = LikeC4Writer.Render(run.Model, plain, "Acme");
        Assert.DoesNotContain("views", plain.SerializeMinimal());
        Assert.Equal(baseline, LikeC4Writer.Render(run.Model, config, "Acme").Where(f => f.RelativePath != "views/custom.c4"));
        var all = string.Join("\n", baseline.Select(f => f.Content));
        Assert.Contains("view components_internal_payments ", all);
        config.Views.Auto.Container.Except.Add("payments");
        config.Views.Auto.System = false;
        config.Views.Auto.Landscape = false;
        domain.Id = "system_internal";
        domain.Technology = false;
        domain.GroupBySystems = false;
        domain.Neighbors = 1;
        var next = string.Join("\n", LikeC4Writer.Render(run.Model, config, "Acme").Select(f => f.Content));
        foreach (var prefix in new[] { "index ", "context_", "containers_", "components_internal_payments ", "system_external " })
            Assert.DoesNotContain("view " + prefix, next);
        Assert.Contains("view system_internal {", next);
        Assert.Contains("view libs_", next);
        Assert.Contains("technology ''", next);
        Assert.Contains("exclude internal", next);
    }
}
