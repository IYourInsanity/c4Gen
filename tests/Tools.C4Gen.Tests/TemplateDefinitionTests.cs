using Tools.C4Gen.Config;
using Tools.C4Gen.Rules;
using Tools.C4Gen.Templates;

namespace Tools.C4Gen.Tests;

public class TemplateDefinitionTests : IDisposable
{
    private readonly TempDir dir = new();
    public void Dispose() => dir.Dispose();

    private TemplateDefinition Load(string code)
    {
        dir.Write(".c4gen/rules/nested/payment.lua", "script { type = 'template' }\n" + code);
        var file = Assert.Single(RuleRunner.ListFiles(new RulesConfig(), dir.Path, dir.Path));
        return TemplateDefinition.Load(file, new RuleLimits { Timeout = TimeSpan.FromSeconds(1) }, default);
    }

    [Fact]
    public void Reads_only_the_neighbor_in_the_template_sandbox()
    {
        dir.Write(".c4gen/rules/nested/p.cs.tpl", "class {{x}} {}");
        var definition = Load("""
            assert(read == nil and io == nil and os == nil and require == nil and link == nil)
            template { text = file "p.cs.tpl", path = "{{project_dir}}/{{x}}.cs" }
            """);
        Assert.Same(LanguageProfile.CSharp, definition.Language);
        Assert.Equal("class {{x}} {}", definition.Text);
    }

    [Theory]
    [InlineData("../p.cs.tpl")]
    [InlineData(@"..\p.cs.tpl")]
    [InlineData("/tmp/p.cs.tpl")]
    [InlineData("C:/tmp/p.cs.tpl")]
    [InlineData("other/p.cs.tpl")]
    [InlineData("missing.cs.tpl")]
    [InlineData("p.unknown.tpl")]
    public void Invalid_reference_has_script_location(string path)
    {
        dir.Write(".c4gen/rules/p.cs.tpl", "outside");
        var error = Assert.Throws<FormatException>(() => Load("template { text = file [[" + path + "]] }"));
        Assert.Contains("payment.lua:2", error.Message);
    }

    [Fact]
    public void File_link_cannot_leave_the_folder()
    {
        var outside = dir.Write("outside.cs.tpl", "outside");
        var script = dir.Write(".c4gen/rules/nested/payment.lua", "");
        try { File.CreateSymbolicLink(Path.Combine(Path.GetDirectoryName(script)!, "alias.cs.tpl"), outside); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        Assert.Contains("ссылка", Assert.Throws<FormatException>(() => Load("template { text = file 'alias.cs.tpl' }")).Message);
    }

    [Fact]
    public void Linked_folder_cannot_import_a_template_from_outside()
    {
        using var outside = new TempDir();
        outside.Write("other.lua", "script { type='template', applies={ files='*.cs' } }");
        var folder = Directory.CreateDirectory(Path.Combine(dir.Path, ".c4gen", "rules"));
        try { Directory.CreateSymbolicLink(Path.Combine(folder.FullName, "nested"), outside.Path); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        Assert.Throws<Engine.C4GenException>(() => TemplateDefinition.Active(C4GenConfig.Default(dir.Path), dir.Path).ToList());
    }

    [Fact]
    public void Header_selects_only_enabled_analyze_templates()
    {
        var config = C4GenConfig.Default(dir.Path);
        dir.Write(".c4gen/rules/model.lua", "error('skip')");
        dir.Write(".c4gen/rules/disable.lua", "script { type='template', enabled=false }");
        dir.Write(".c4gen/rules/check.lua", "script { type='check' }");
        dir.Write(".c4gen/rules/nested/payment.lua", "script { type='template', run={'analyze'} }");
        Assert.EndsWith("nested/payment.lua", Assert.Single(TemplateDefinition.Active(config, dir.Path)).Name);
        config.Rules.Enabled = false;
        Assert.Empty(TemplateDefinition.Active(config, dir.Path));
    }

    [Fact]
    public void Lua_and_matcher_compare_the_real_acme_handler()
    {
        dir.Write(".c4gen/rules/nested/payment.cs.tpl", """
            {{...usings}}
            namespace {{...namespace}};
            public sealed class {{event}}Handler {
                public async Task Handle({{event}} message{{...deps}}) { {{...body}} }
            }
            """);
        var template = Load("template { text = file 'payment.cs.tpl' }");
        string source = File.ReadAllText(Path.Combine(Fixture.Path("Acme"),
            "src/Services/History/Acme.History.Api/PaymentCreatedHandler.cs"));
        Assert.Equal(new TemplateMismatch(5, "sealed", "static"), template.Check(source, default));
        Assert.Null(template.Check("namespace Test; public sealed class OrderHandler { public async Task Handle(Order message) {} }", default));
        Assert.Throws<OperationCanceledException>(() => template.Check(source, new CancellationToken(true)));
    }

    [Theory]
    [InlineData("template {}")]
    [InlineData("template { text = 'no file' }")]
    [InlineData("file 'p.cs.tpl'")]
    [InlineData("template { text = file 'p.cs.tpl' } template {}")]
    [InlineData("local value = file 'p.cs.tpl'; template { text = value .. 'other' }")]
    public void Invalid_template_is_an_error(string code)
    {
        dir.Write(".c4gen/rules/nested/p.cs.tpl", "class X {}");
        Assert.Contains("payment.lua", Assert.Throws<FormatException>(() => Load(code)).Message);
    }

    [Fact]
    public void Skips_missing_scope_and_isolates_broken_templates()
    {
        const string header = "script { type='template', applies={files='src/**/*.ts', except='**/test/**'} }";
        dir.Write(".c4gen/rules/one.lua", header + "\ntemplate { text = file 'one.ts.tpl' }");
        dir.Write(".c4gen/rules/one.ts.tpl", "use{{entity}}(get{{entity}}())");
        dir.Write(".c4gen/rules/two.lua", header + "\ntemplate { text = file 'missing.ts.tpl' }");
        dir.Write(".c4gen/rules/skip.lua", "script { type='template' }\nerror('must not execute')");
        dir.Write("src/valid.ts", "useA(getA())");
        dir.Write("src/invalid.ts", "usePayment(\ngetHistory())");
        dir.Write("src/test/invalid.ts", "skip");
        var notes = new List<string>();
        var scripts = TemplateDefinition.Active(C4GenConfig.Default(dir.Path), dir.Path);
        var issue = Assert.Single(TemplateCheck.Run(dir.Path, scripts, new RuleLimits(), notes, default));
        Assert.Equal("src/invalid.ts", issue.Path);
        Assert.Equal(new TemplateMismatch(2, "getPayment", "getHistory"), issue.Mismatch);
        Assert.Equal(2, notes.Count);
        Assert.Contains(notes, note => note.Contains("missing.ts.tpl"));
        Assert.Contains(notes, note => note.Contains("applies"));
    }

    [Fact]
    public void Only_included_sources_are_selected()
    {
        foreach (var folder in new[] { "bin", "obj", ".git", "node_modules", "Features", "Services" })
            dir.Write($"src/{folder}/PaymentHandler.cs", "");
        dir.Write("src/Services/Different.cs", "");
        var scope = new ScriptApplies(["src/**/*Handler.cs"], ["**/Features/**"]);
        var files = TemplateFiles.Enumerate(dir.Path, default).ToList();
        Assert.Equal(3, files.Count);
        Assert.Equal("src/Services/PaymentHandler.cs", Assert.Single(files, f => TemplateFiles.Matches(scope, f)));
    }
}
