using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Tests;

public class RulePreviewTests
{
    [Theory]
    [InlineData("element { id='preview', title='Черновик', kind='external' }", "added")]
    [InlineData("show(facts.all:group('kind'))", "empty")]
    [InlineData("-- строка 1\nlocal = 42", "error")]
    [InlineData("override 'yarp'", "override")]
    public void Acme_draft_does_not_replace_generated_model_or_config(string code, string expected)
    {
        using var copy = Fixture.Copy("Acme");
        const string name = ".c4gen/rules/my rule.lua";
        var disk = copy.Write(name, "-- сохранено");
        var options = new EngineOptions { Inputs = [copy.Path] };
        var current = C4GenEngine.Run(options);
        var config = Path.Combine(copy.Path, "c4gen.json");
        var original = File.ReadAllBytes(config);
        var model = SnapshotStore.Create(current.Model, []);
        Dictionary<string, byte[]> Files() => Directory.EnumerateFiles(current.OutputDir, "*", SearchOption.AllDirectories)
            .Where(p => p.EndsWith(".c4") || p.Contains("snapshots") || p.EndsWith("last-run.json") || p.EndsWith("registry-state.json"))
            .ToDictionary(p => p, File.ReadAllBytes);
        var before = Files();
        Assert.NotEmpty(before);

        var preview = RulePreview.Check(options, new RuleFile(name, code), all: false);
        var file = Assert.Single(preview.Report!.Files);
        switch (expected)
        {
            case "added":
                Assert.Null(file.Error);
                Assert.Contains(preview.Diff!.Elements, e => e.Kind == ChangeKind.Added && e.Title == "Черновик");
                break;
            case "empty":
                Assert.Null(file.Error);
                Assert.NotEmpty(file.Output);
                Assert.True(preview.Diff!.IsEmpty);
                break;
            case "error":
                Assert.Contains(name + ":2", file.Error);
                Assert.Null(preview.Diff);
                break;
            case "override":
                Assert.True(file.EmptyOverride);
                Assert.NotNull(file.Error);
                Assert.Contains(preview.Diff!.Relations, r => r.Kind == ChangeKind.Removed && r.RelationKind == "proxy");
                break;
        }
        Assert.Equal("-- сохранено", File.ReadAllText(disk));
        Assert.Equal(original, File.ReadAllBytes(config));
        Assert.True(ModelDiff.Compare(model, SnapshotStore.Create(current.Model, [])).IsEmpty);
        var after = Files();
        Assert.Equal(before.Keys.Order(), after.Keys.Order());
        foreach (var (path, bytes) in before) Assert.Equal(bytes, after[path]);
    }

    [Fact]
    public void Names_respect_windows_and_rule_masks()
    {
        using var copy = new TempDir();
        copy.Write(".c4gen/rules/exists.lua", "");
        var config = new RulesConfig();
        var dir = RuleRunner.RulesDir(config, copy.Path);
        foreach (var bad in new[] { "", ".", "../other", "x.d", "NUL", "COM1", "x?", "exists" })
            Assert.NotNull(RuleNames.Problem(bad, dir, config, copy.Path));
        Assert.Null(RuleNames.Problem(RuleNames.Normalize(" моё правило.lua "), dir, config, copy.Path));
        Assert.NotNull(RuleNames.Problem("abc", copy.Path, config, copy.Path));
    }

    [Fact]
    public void Same_basename_keeps_other_rule_and_all_respects_disabled()
    {
        using var copy = Fixture.Copy("Acme");
        var path = Path.Combine(copy.Path, "c4gen.json");
        var json = Fixture.Json(path)!.AsObject();
        json["rules"] = System.Text.Json.Nodes.JsonNode.Parse("""{"files":[".c4gen/rules/**/*.lua"]}""");
        File.WriteAllText(path, json.ToJsonString());
        var draft = new RuleFile(".c4gen/rules/a/test.lua", "script { enabled = false }\nelement { id='draft', title='Draft' }");
        copy.Write(draft.Name, "script { enabled = false }\nerror('disk')");
        copy.Write(".c4gen/rules/b/test.lua", "element { id='other', title='Other' }");
        var options = new EngineOptions { Inputs = [copy.Path] };
        var one = RulePreview.Check(options, draft, all: false);
        Assert.Equal(2, one.Report!.Files.Count);
        Assert.Equal("Draft", Assert.Single(one.Diff!.Elements).Title);
        var all = RulePreview.Check(options, draft, all: true);
        Assert.Equal(".c4gen/rules/b/test.lua", Assert.Single(all.Report!.Files).Name);
        Assert.Null(all.Diff);
        var enabled = RulePreview.Check(options, new RuleFile(".c4gen/rules/b/test.lua", "print('draft')"), all: true);
        Assert.Contains("draft", Assert.Single(Assert.Single(enabled.Report!.Files).Output).Text);
        // включение в черновике действует до сохранения: на диске a/test.lua — error('disk')
        var switched = RulePreview.Check(options, draft with { Code = "script { enabled = true }\nprint('on')" }, all: true);
        Assert.Equal(2, switched.Report!.Files.Count);
        var check = draft with { Code = "script { type = \"check\" }" };
        var single = Assert.Single(RulePreview.Check(options, check, all: false).Report!.Files);
        Assert.Equal("Находок: 0", single.PreviewSummary);
    }

    [Fact]
    public void Only_selected_draft_uses_facts_and_unsaved_structure()
    {
        using var copy = Fixture.Copy("Acme");
        const string name = ".c4gen/rules/sample.lua";
        var disk = copy.Write(name, "-- model");
        copy.Write(".c4gen/rules/other.lua", "script { type='check', enabled=false }\nerror('other')");
        var options = new EngineOptions { Inputs = [copy.Path] };
        var check = new RuleFile(name, """
            script { type='check', enabled=false }
            for _, f in ipairs(facts.message_publish) do report(f, 'published') end
            """);
        var one = Assert.Single(RulePreview.Check(options, check, false).Report!.Files);
        Assert.Null(one.Error);
        Assert.Contains(one.PreviewFindings, s => s.Contains("CHK.sample · published", StringComparison.Ordinal));

        var template = new RuleFile(name, """
            script { type='template', applies={files='**/PaymentCreatedHandler.cs'} }
            template { text=file 'sample.cs.tpl' }
            """);
        var structure = new RuleFile("sample.cs.tpl", "class Different {}");
        var two = Assert.Single(RulePreview.Check(options, template, false, structure: structure).Report!.Files);
        Assert.Null(two.Error);
        Assert.Contains(two.PreviewFindings, s => s.Contains("PaymentCreatedHandler.cs:", StringComparison.Ordinal));
        Assert.False(File.Exists(Path.ChangeExtension(disk, "cs.tpl")));
        Assert.Equal("-- model", File.ReadAllText(disk));
    }

    [Theory]
    [InlineData("show('x')", "show", "x")]
    [InlineData("print('printed')", "print", "printed")]
    [InlineData("warn('warning')", "warn", "warning")]
    [InlineData("local = 1", "error", "")]
    public void Check_preserves_output_and_line_numbers(string code, string kind, string text)
    {
        using var copy = Fixture.Copy("Acme");
        const string name = ".c4gen/rules/debug.lua";
        copy.Write(name, "-- model");
        var draft = new RuleFile(name, "script { type='check' }\n" + code);
        var preview = RulePreview.Check(new EngineOptions { Inputs = [copy.Path] }, draft, false);
        var file = Assert.Single(preview.Report!.Files);
        if (kind == "error")
        {
            Assert.StartsWith(name + ":2:", file.Error);
            return;
        }
        Assert.Null(file.Error);
        var line = Assert.Single(file.Output);
        Assert.Equal(kind, line.Kind);
        Assert.Contains(text, line.Text);
        Assert.Empty(file.PreviewFindings);
    }

    [Fact]
    public void Library_is_compiled_without_execution()
    {
        using var copy = Fixture.Copy("Acme");
        const string name = ".c4gen/rules/lib.lua";
        copy.Write(name, "");
        var options = new EngineOptions { Inputs = [copy.Path] };
        RuleFileResult Preview(string code) => Assert.Single(RulePreview.Check(options,
            new RuleFile(name, "script { type='library' }\n" + code), false).Report!.Files);
        var ok = Preview("error('must not run')");
        Assert.Null(ok.Error);
        Assert.NotNull(ok.PreviewSummary);
        Assert.StartsWith(name + ":2:", Preview("local = 1").Error);
        Assert.Throws<C4GenException>(() => RulePreview.Check(options, new RuleFile("missing.lua", ""), false));
    }

    [Fact]
    public void Explicit_paths_are_protected()
    {
        using var copy = new TempDir();
        var path = copy.Write(".c4gen/rules/test.lua", "");
        var config = new RulesConfig();
        Assert.False(RuleNames.Protected(path, config, copy.Path));
        config.Files.Add(".c4gen/rules/test.lua");
        Assert.True(RuleNames.Protected(path, config, copy.Path));
    }

    [Fact]
    public void Tags_and_description_count_without_new_links()
    {
        var before = new Model.C4Model();
        var after = new Model.C4Model();
        before.AddRoot("a", "system", "A");
        var element = after.AddRoot("a", "system", "A");
        element.Tags.Add("new");
        element.Description = "Описание";
        var change = Assert.Single(RulePreview.Compare(before, after).Elements);
        Assert.Contains("Описание", change.Detail);
        Assert.Contains("+#new", change.Detail);
    }
}
