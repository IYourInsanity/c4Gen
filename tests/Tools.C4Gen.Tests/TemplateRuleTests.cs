using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Quality;
using Tools.C4Gen.Rules;
using Tools.C4Gen.Templates;

namespace Tools.C4Gen.Tests;

public class TemplateRuleTests : IDisposable
{
    private readonly TempDir dir = new();
    private const string Folder = ".c4gen/rules/";
    private readonly C4GenConfig config;
    public void Dispose() => dir.Dispose();

    public TemplateRuleTests()
    {
        config = C4GenConfig.Default(dir.Path);
        dir.Write(Folder + "handler.cs.tpl", "class {{event}}Handler { {{...body}} }");
        dir.Write("src/Event.cs", "class PaidHandler {\n string x = \"Save(\"; // Save(\n db.Save /* ok */ ( );\n}");
    }

    private void Script(string rules, string before = "") => dir.Write(Folder + "handler.lua",
        "script { type='template', applies={files='src/*.cs'} }\n" + before +
        "\ntemplate { text=file 'handler.cs.tpl', rules={" + rules + "} }");

    private QualityReport Run() => QualityAnalyzer.CheckTemplates(config, dir.Path, dir.Path);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Preview_collects_facts_only_for_callbacks_and_keeps_both_drafts(bool callback)
    {
        const string name = Folder + "handler.lua";
        dir.Write(name, "-- saved model script");
        var rule = callback ? "{id='draft',check=function(f) return 'hit' end}" : "";
        var draft = new RuleFile(name, "script {type='template', applies={files='src/*.cs'}}\n" +
            "template {text=file 'draft.cs.tpl', rules={" + rule + "}}");
        var header = ScriptHeaderReader.Read(name, draft.Code);
        var file = new RuleRunner.RuleFileInfo(name, Path.Combine(dir.Path, name), header.Header, header.Problems);
        var result = new RuleFileResult { Name = name };
        int calls = 0;
        TemplateQuality.Preview(config, dir.Path, file, draft, new RuleFile("draft.cs.tpl", "{{...all}}"),
            () => { calls++; return new RuleSnapshot(); }, result, default);
        Assert.Null(result.Error);
        Assert.Equal(callback ? 1 : 0, calls);
        if (callback) Assert.Contains("TPL.handler.draft · hit", Assert.Single(result.PreviewFindings));
        else Assert.Empty(result.PreviewFindings);
    }

    [Fact]
    public void Sequences_are_scoped_and_ignore_comments_strings_and_longer_names()
    {
        Script("""
            {id='save', forbid='Save(', in_part='body', message='transaction'},
            {id='required', require='Publish(', in_part='body'},
            {id='outside', forbid='class', in_part='body'},
            {id='ok', require='class PaidHandler'}
            """);
        var report = Run();
        Assert.Empty(report.Notes);
        Assert.Equal(2, report.Findings.Count);
        Assert.Equal(3, Assert.Single(report.Findings, f => f.RuleId == "TPL.handler.save").Line);
        Assert.Equal(2, Assert.Single(report.Findings, f => f.RuleId == "TPL.handler.required").Line);
        dir.Write("src/Event.cs", "class PaidHandler { Publish(); TrySave(); /*Save(*/ string s=\"Save(\"; }");
        Assert.Empty(Run().Findings);
        Assert.Contains(QualityRules.ForProfile(config, dir.Path), r => r.Id == "TPL.handler.required");
    }

    [Theory]
    [InlineData("{id='x',forbid='a',in_part='missing'}")]
    [InlineData("{id='x',forbid='a',require='b'}")]
    [InlineData("{id='x',require='a'},{id='X',require='b'}")]
    [InlineData("{id='x',require='// comment'}")]
    public void Invalid_rules_report_script_location_without_sources(string rules)
    {
        Script(rules);
        File.Delete(Path.Combine(dir.Path, "src/Event.cs"));
        Assert.Contains("handler.lua:3", Assert.Single(Run().Notes));
    }

    [Fact]
    public void Lua_sees_parts_and_names_errors_do_not_stop_the_next_check()
    {
        Script("""
            {id='broken',check=function(f) error("bad") end},
            {id='fine',check=function(f) return nil end},
            {id='issue',check=function(f)
              assert(require == nil and read == nil and f.path == 'src/Event.cs')
              assert(f.text:find('class') and f.parts.body:find('db'))
              if facts.message_publish:where{value=f.event}:count()==0 then return f.event end
            end}
            """);
        var report = Run();
        Assert.Contains("handler.lua:3", Assert.Single(report.Notes));
        Assert.Equal("Paid", Assert.Single(report.Findings).Message);
        Assert.Contains("TPL.handler.broken", report.UnavailableSources);
    }

    [Theory]
    [InlineData("await store.SaveAsync(message, cancellationToken); return \"a  b\";")]
    [InlineData("await store\r\n    .SaveAsync( message,   // сохраняем\r\n        cancellationToken );\r\n\treturn /* ; */ \"a  b\" ;")]
    public void Lua_gets_the_same_code_for_any_formatting(string body)
    {
        dir.Write("src/Event.cs", "class PaidHandler {\n" + body + "\n}");
        Script("{id='code',check=function(f) return f.code.body end}");
        var report = Run();
        Assert.Empty(report.Notes);
        Assert.Equal("await store.SaveAsync(message,cancellationToken);return\"a  b\";", Assert.Single(report.Findings).Message);
    }

    [Fact]
    public void Lua_code_keeps_source_parts_and_empty_places()
    {
        dir.Write(Folder + "handler.cs.tpl", "class {{event}}Handler { {{...before}} void Run() { {{...body}} } }");
        dir.Write("src/Event.cs", "class PaidHandler { void Run() { a ( ); // note\n } }");
        Script("""
            {id='code',check=function(f)
              assert(f.code.before == '' and f.code.missing == nil)
              assert(f.parts.body == 'a ( );' and f.text:find('// note', 1, true))
              return f.code.body
            end}
            """);
        var report = Run();
        Assert.Empty(report.Notes);
        Assert.Equal("a();", Assert.Single(report.Findings).Message);
    }

    [Theory]
    [InlineData("    if ok:\n        save(a, b)\n    return x\n")]
    [InlineData("  if ok: # note\r\n\r\n     save(\r\n         a,\r\n       b)\r\n  # note\r\n  return  x\r\n")]
    public void Lua_code_keeps_statements_when_indentation_matters(string body)
    {
        dir.Write(Folder + "x.py.tpl", "def {{name}}():\n    {{...body}}");
        dir.Write("src/test.py", "def run():\n" + body);
        dir.Write(Folder + "handler.lua", """
            script{type='template',applies={files='src/*.py'}}
            language{id='py',strings={'"'},comment='#',indent=true}
            template{text=file 'x.py.tpl',rules={{id='code',check=function(f) return f.code.body end}}}
            """);
        var report = Run();
        Assert.Empty(report.Notes);
        Assert.Equal("if ok:\n\tsave(a,b)\nreturn x", Assert.Single(report.Findings).Message);
    }

    [Fact]
    public void Timeout_does_not_stop_later_rules()
    {
        config.Rules.TimeoutSeconds = 1;
        Script("{id='loop',check=function(f) while true do end end},{id='after',check=function(f) return 'ok' end}");
        var report = Run();
        Assert.Contains("rules.timeoutSeconds", Assert.Single(report.Notes));
        Assert.Equal("ok", Assert.Single(report.Findings).Message);
    }

    [Fact]
    public void Lexical_rules_do_not_launch_analysis_and_failed_rules_keep_the_baseline()
    {
        Script("{id='save',forbid='Save('}");
        var report = QualityAnalyzer.CheckTemplates(config, dir.Path, dir.Path, analyze: () => throw new InvalidOperationException());
        Assert.Single(report.Findings);
        QualityBaseline.Save(dir.Path, report);
        Script("{id='save',check=function(f) error('bad') end}");
        var failed = Run();
        Assert.Equal(0, failed.Fixed);
        QualityBaseline.Save(dir.Path, failed);
        Script("{id='save',forbid='Save('}");
        Assert.False(Assert.Single(Run().Findings).IsNew);
    }

    [Fact]
    public void Libraries_load_once_and_cycles_are_diagnosed()
    {
        dir.Write(Folder+"nested/common.lua", "script{type='library'}\nn=(n or 0)+1; function title() return 'n='..n end");
        Script("{id='lib',check=function(f) return title() end}", "use 'common'; use 'common'");
        var report = Run();
        Assert.Empty(report.Notes);
        Assert.Equal("n=1", Assert.Single(report.Findings).Message);
        dir.Write(Folder+"nested/common.lua", "script{type='library'}\nuse 'common'");
        Assert.Contains("цикл", Assert.Single(Run().Notes));
        dir.Write(Folder+"nested/common.lua", "script{type='library',enabled=false}");
        Assert.Contains("библиотек", Assert.Single(Run().Notes));
    }

    [Fact]
    public void Language_extensions_are_local()
    {
        dir.Write(Folder + "x.py.tpl", "def {{name}}():\n    {{...body}}");
        dir.Write("src/test.py", "def ok():\n    # ignore\n    save()");
        const string header = "script{type='template',applies={files='src/*.py'}}\n";
        const string body = "template{text=file 'x.py.tpl',rules={{id='save',forbid='save('}}}";
        dir.Write(Folder+"python.lua",header+"language{id='python',extensions={'py'},strings={'\"'},comment='#',indent=true}\n"+body);
        dir.Write(Folder+"other.lua",header+body);
        var report = Run();
        Assert.Contains("other.lua", Assert.Single(report.Notes));
        Assert.Equal(3, Assert.Single(report.Findings).Line);
    }

    [Theory]
    [InlineData("__emit('element', {id='forbidden'})", false)]
    [InlineData("provide_http('system:demo', '/api/test')", true)]
    public void Check_cannot_emit_model_changes(string call, bool throughPrelude)
    {
        var file = new RuleFile("check.lua", "script { type='check' }\n" + call);
        var result = RuleHost.RunTemplate(file, new RuleLimits(), default, _ => { });
        Assert.NotNull(result.Error);
        if (throughPrelude) Assert.Contains("запрещён __emit вида «provide»", result.Error);
        Assert.False(result.Produced);
        Assert.Empty(result.Output);
        Assert.Empty(result.Links);
    }

    [Theory]
    [InlineData(AnalyzerMode.InProcess)]
    [InlineData(AnalyzerMode.Legacy)]
    public void Acme_without_model_scripts_provides_facts_to_both_kinds_of_checks(AnalyzerMode mode)
    {
        using var acme = Fixture.Copy("Acme");
        var folder = Path.Combine(acme.Path, Folder);
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        acme.Write(Folder + "events.lua", """
            script { type='check' }
            show('checking events')
            for _, f in ipairs(facts.message_publish) do report(f, f.value) end
            report({path='src/a.cs',line=42}, 'manual')
            """);
        acme.Write(Folder+"handler.lua", """
            script {type='template',applies={files='**/PaymentCreatedHandler.cs'}}
            template {text=file 'handler.cs.tpl', rules={{id='facts',check=function(f)
              if facts.message_publish:count()>0 then return 'published' end
            end}}}
            """);
        acme.Write(Folder+"handler.cs.tpl","{{...all}}");
        var engine = C4GenEngine.Run(new EngineOptions { Inputs = [acme.Path], Check = true, Analyzers = mode });
        var report = QualityAnalyzer.Run(engine, new QualityOptions { AuditPackages=false });
        Assert.DoesNotContain("CHK.events", report.UnavailableSources);
        Assert.Contains(report.Findings, f => f.RuleId=="CHK.events" && f.Line==42);
        Assert.Contains(report.Findings, f => f.RuleId=="CHK.events" && f.Message!="manual" && f.Line>0);
        Assert.Contains(report.Findings, f => f.RuleId=="TPL.handler.facts");
        var partial = QualityAnalyzer.CheckTemplates(engine.Config, acme.Path, engine.OutputDir, analyze: () => engine);
        Assert.Equal("published", Assert.Single(partial.Findings).Message);
    }
}
