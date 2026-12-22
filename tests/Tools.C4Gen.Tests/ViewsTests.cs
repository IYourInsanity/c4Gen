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

    /// <summary>A — B, A — C, B — C, у B и C общий с A redis, у B своя база, у базы архив.</summary>
    private static C4Model Neighbors()
    {
        var model = new C4Model();
        var system = model.AddRoot("s", "system", "S");
        foreach (var id in new[] { "a", "b", "c" }) system.AddChild(id, "container", id.ToUpperInvariant());
        foreach (var id in new[] { "redis", "b_db", "archive" }) system.AddChild(id, "database", id);
        foreach (var (from, to) in new[] { ("a", "b"), ("c", "a"), ("c", "b"), ("a", "redis"), ("b", "redis"), ("b", "b_db"), ("b", "archive"), ("b_db", "archive") })
            model.Relations.Add(new("s." + from, "s." + to, "связь"));
        return model;
    }

    private static string[] Links(ViewSelection selection) =>
        selection.Relations.Select(r => $"{r.Source[2..]}>{r.Target[2..]}").Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public void One_step_shows_only_links_of_the_focus()
    {
        var filter = new ViewFilter(Neighbors());
        var view = new CustomView { Focus = "a", Neighbors = 1 };
        var one = filter.Select(view);
        Assert.Equal(new[] { "s.a", "s.b", "s.c", "s.redis" }, one.Elements.Select(e => e.Fqn));
        Assert.Equal(new[] { "a>b", "a>redis", "c>a" }, Links(one));
        Assert.Equal(new[] { ("s.b", "s.redis"), ("s.c", "s.b") }, one.Hidden);
        Assert.Empty(one.Restored);

        // второй шаг: все связи соседей, но не связь b_db — archive между крайними элементами
        view.Neighbors = 2;
        var two = filter.Select(view);
        Assert.Equal(new[] { "a>b", "a>redis", "b>archive", "b>b_db", "b>redis", "c>a", "c>b" }, Links(two));
        Assert.Equal(new[] { ("s.b_db", "s.archive") }, two.Hidden);

        view.Neighbors = 3;
        Assert.Empty(filter.Select(view).Hidden);
        view.Neighbors = 0;
        Assert.Empty(filter.Select(view).Relations);
    }

    [Fact]
    public void Domain_keeps_inner_links_and_hides_links_between_neighbors()
    {
        var model = Neighbors();
        model.Find("s.b")!.Tags.Add("core");
        model.Find("s.c")!.Tags.Add("core");
        var filter = new ViewFilter(model);
        var view = new CustomView { Tags = ["core"] };
        Assert.Equal(new[] { "c>b" }, Links(filter.Select(view)));
        view.Neighbors = 1;
        var result = filter.Select(view);
        Assert.Equal(new[] { "a>b", "b>archive", "b>b_db", "b>redis", "c>a", "c>b" }, Links(result));
        Assert.Equal(new[] { ("s.a", "s.redis"), ("s.b_db", "s.archive") }, result.Hidden);
    }

    [Fact]
    public void Nested_links_of_neighbors_are_hidden_on_the_diagram()
    {
        // связь компонента соседа LikeC4 поднял бы до самого соседа
        var model = Neighbors();
        model.Find("s.c")!.AddChild("api", "component", "Api");
        model.Relations.Add(new("s.c.api", "s.redis", "кэш"));
        var result = ViewFilter.Select(model, new CustomView { Focus = "a", Neighbors = 1 });
        Assert.Contains(("s.c", "s.redis"), result.Hidden);
        Assert.Equal(3, result.Relations.Count);
    }

    [Fact]
    public void Exclusion_of_an_owner_restores_the_link_of_its_nested_element()
    {
        // p → host.core → y: core в одном шаге, host и y — в двух. exclude host -> y убрал бы и нужную связь core -> y
        var model = new C4Model();
        model.AddRoot("host", "container", "Host").AddChild("core", "component", "Core");
        foreach (var id in new[] { "p", "x", "y" }) model.AddRoot(id, "container", id);
        foreach (var (from, to) in new[] { ("p", "host.core"), ("p", "x"), ("x", "host"), ("host.core", "y"), ("host", "y") })
            model.Relations.Add(new(from, to, "связь"));
        var config = new C4GenConfig();
        var view = new CustomView { Id = "near", Title = "Рядом", Focus = "p", Neighbors = 2, Technology = false };
        config.Views.Custom.Add(view);
        var selection = ViewFilter.Select(model, view);
        Assert.Equal(new[] { ("host", "y") }, selection.Hidden);
        Assert.Equal(new[] { ("host.core", "y") }, selection.Restored);

        var dsl = LikeC4Writer.Render(model, config, "Demo").Single(f => f.RelativePath == "views/custom.c4").Content;
        var lines = dsl.Split('\n').Select(l => l.Trim()).ToList();
        int At(string line)
        {
            Assert.Contains(line, lines);
            return lines.IndexOf(line);
        }
        Assert.True(At("include y") < At("exclude host -> y"));
        Assert.True(At("exclude host -> y") < At("include host.core -> y"));
        Assert.True(At("include host.core -> y") < At("include host.core -> y with { technology '' }"));
    }

    /// <summary>
    /// a — сервис из двух проектов: на bus ссылается его компонент; b — из одного, на bus и logs ссылается сам.
    /// bus → contracts → types. c с a и b не связан, только с bus.
    /// </summary>
    private static ViewFilter Libraries()
    {
        var model = new C4Model();
        var system = model.AddRoot("s", "system", "S");
        foreach (var id in new[] { "a", "b", "c" }) system.AddChild(id, "container", id);
        model.Find("s.a")!.AddChild("domain", "component", "Domain");
        var libs = model.AddRoot("l", "libraries", "Shared libraries");
        foreach (var id in new[] { "bus", "contracts", "types", "logs" }) libs.AddChild(id, "library", id);
        foreach (var (from, to) in new[] { ("s.a", "s.b"), ("s.a.domain", "l.bus"), ("s.b", "l.bus"), ("s.b", "l.logs"), ("s.c", "l.bus"), ("l.bus", "l.contracts"), ("l.contracts", "l.types") })
            model.Relations.Add(new(from, to, "зависит от"));
        return new ViewFilter(model);
    }

    [Fact]
    public void Libraries_of_the_focus_are_shown_with_the_whole_chain()
    {
        var filter = Libraries();
        var view = new CustomView { Focus = "a", Neighbors = 1 };
        var one = filter.Select(view);
        Assert.Equal(new[] { "l.bus", "l.contracts", "l.types", "s.a", "s.b" }, one.Elements.Select(e => e.Fqn));
        Assert.Equal(new[] { "a>b", "a>bus", "bus>contracts", "contracts>types" }, Links(one));
        Assert.Equal(new[] { ("s.b", "l.bus") }, one.Hidden);

        // без соседей библиотеки остаются
        view.Neighbors = 0;
        Assert.Equal(new[] { "a>bus", "bus>contracts", "contracts>types" }, Links(filter.Select(view)));

        // второй шаг: библиотеки соседа, но не другие потребители bus
        view.Neighbors = 2;
        var two = filter.Select(view);
        Assert.Equal(new[] { "a>b", "a>bus", "b>bus", "b>logs", "bus>contracts", "contracts>types" }, Links(two));
        Assert.DoesNotContain(two.Elements, e => e.Fqn == "s.c");

        // исключённая библиотека обрывает цепочку
        view.Neighbors = 1;
        view.Except.Elements.Add("contracts");
        Assert.Equal(new[] { "a>b", "a>bus" }, Links(filter.Select(view)));
    }

    [Fact]
    public void Libraries_do_not_depend_on_the_number_of_projects_in_the_service()
    {
        var filter = Libraries();
        Assert.Contains("a>bus", Links(filter.Select(new CustomView { Focus = "a" })));   // ссылка компонента
        Assert.Contains("b>bus", Links(filter.Select(new CustomView { Focus = "b" })));   // ссылка самого сервиса
    }

    [Fact]
    public void Libraries_can_be_turned_off()
    {
        var filter = Libraries();
        var view = new CustomView { Focus = "a", Neighbors = 3, Libraries = false };
        var result = filter.Select(view);
        Assert.Equal(new[] { "s.a", "s.b" }, result.Elements.Select(e => e.Fqn));
        Assert.Equal(new[] { "a>b" }, Links(result));
        Assert.Empty(result.Excluded);
        // домен по всем элементам
        Assert.DoesNotContain(filter.Select(new CustomView { Libraries = false }).Elements, e => e.IsSharedLibrary);
        Assert.Contains(filter.Select(new CustomView()).Elements, e => e.Fqn == "l.types");
    }

    [Fact]
    public void Focus_on_a_library_shows_who_uses_it()
    {
        var filter = Libraries();
        var view = new CustomView { Focus = "l.bus", Neighbors = 1 };
        Assert.Equal(new[] { "a.domain>bus", "b>bus", "bus>contracts", "c>bus", "contracts>types" }, Links(filter.Select(view)));
        view.Libraries = false;
        Assert.Equal(new[] { "a.domain>bus", "b>bus", "c>bus" }, Links(filter.Select(view)));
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
        config.Views.Custom[0].Libraries = false;
        var patch = ConfigFile.Render(text, config);
        Assert.True(patch.Ok, patch.Error);
        Assert.Contains("// оставить", patch.Text);
        Assert.Contains("// ссылка", patch.Text);
        var saved = C4GenConfig.Parse(patch.Text, ".");
        Assert.False(saved.Views.Custom[0].Enabled);
        Assert.False(saved.Views.Custom[0].Libraries);
        Assert.True(saved.Views.Custom[1].Libraries);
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
        // шлюзы и соседи на шаг: связи соседей между собой (фронт и Payments с History) не рисуются
        var near = new CustomView { Id = "near", Title = "Рядом", Tags = ["gateway"], Neighbors = 1 };
        var step = ViewFilter.Select(run.Model, near);
        Assert.NotEmpty(step.Relations);
        Assert.All(step.Relations, r => Assert.True(r.Source.EndsWith("_gateway", StringComparison.Ordinal) || r.Target.EndsWith("_gateway", StringComparison.Ordinal)));
        Assert.Contains(("external.acme_portal", "internal.history"), step.Hidden);
        Assert.Contains(("internal.payments", "internal.history"), step.Hidden);
        // Payments подключает Shared.Contracts из внутреннего проекта Application
        var payments = new CustomView { Id = "pay", Title = "Платежи", Focus = "internal.payments", Neighbors = 1 };
        var withLibraries = ViewFilter.Select(run.Model, payments);
        Assert.Contains(withLibraries.Relations, r => r is { Source: "internal.payments", Target: "shared_libs.shared_contracts" });
        Assert.Equal(6, withLibraries.Relations.Count);
        payments.Libraries = false;
        Assert.Equal(5, ViewFilter.Select(run.Model, payments).Relations.Count);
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
