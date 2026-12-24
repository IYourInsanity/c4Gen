using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Tests;

/// <summary>Метаданные скрипта (v77): блок script читается по тексту, без выполнения.</summary>
public class ScriptHeaderTests
{
    private static ScriptHeaderResult Read(string code) => ScriptHeaderReader.Read("a.lua", code);

    private static ScriptProblem Problem(string code) => Assert.Single(Read(code).Problems);

    [Fact]
    public void All_fields_are_read()
    {
        var read = Read("""
            -- комментарий до блока
            --[[ и
                 многострочный ]]
            script {
              title = "Обработчик события", -- { в комментарии }
              ["type"] = 'check';
              enabled = false,
              run = { "generate", "analyze" },
              applies = { files = "src/**/*Handler.cs", except = { "**/obj/**", "**/Features/**" } },
              tags = { "wolverine", "события", },
            }
            error("не выполняется")
            """);

        Assert.True(read.Found);
        Assert.Empty(read.Problems);
        var header = read.Header;
        Assert.Equal("Обработчик события", header.Title);
        Assert.Equal(ScriptType.Check, header.Type);
        Assert.False(header.Enabled);
        Assert.Equal(ScriptRun.Generate | ScriptRun.Analyze, header.Run);
        Assert.Equal(new[] { "src/**/*Handler.cs" }, header.Applies!.Files);
        Assert.Equal(new[] { "**/obj/**", "**/Features/**" }, header.Applies.Except);
        Assert.Equal(new[] { "wolverine", "события" }, header.Tags);
    }

    [Theory]
    [InlineData("")]
    [InlineData("show(facts.all)")]
    [InlineData("local script = 1")]
    [InlineData("script = { enabled = false }")]
    [InlineData("scripts { enabled = false }")]
    public void File_without_the_block_is_an_enabled_model_script(string code)
    {
        var read = Read(code);
        Assert.False(read.Found);
        Assert.Empty(read.Problems);
        Assert.Equal((ScriptType.Model, true, ScriptRun.Generate), (read.Header.Type, read.Header.Enabled, read.Header.Run));
    }

    [Theory]
    [InlineData("-- Связи YARP\nshow(1)", "Связи YARP")]
    [InlineData("-- Связи YARP\r\nscript { }", "Связи YARP")]
    [InlineData("-- Комментарий\nscript { title = \"Название\" }", "Название")]
    [InlineData("--[[ длинный ]]\nscript { }", "")]
    public void Title_falls_back_to_the_first_comment(string code, string title) => Assert.Equal(title, Read(code).Header.Title);

    [Theory]
    [InlineData("model", ScriptRun.Generate)]
    [InlineData("check", ScriptRun.Analyze)]
    [InlineData("template", ScriptRun.Analyze)]
    [InlineData("library", ScriptRun.None)]
    public void Run_defaults_depend_on_the_type(string type, ScriptRun run) =>
        Assert.Equal(run, Read($"script {{ type = \"{type}\" }}").Header.Run);

    [Theory]
    [InlineData("script {\n  enbled = false,\n}", 2, "script.enbled")]
    [InlineData("script {\n  title = \"a\",\n  type = \"rule\",\n}", 3, "model, check, template, library")]
    [InlineData("script { enabled = \"false\" }", 1, "true или false")]
    [InlineData("script { run = \"build\" }", 1, "generate, analyze")]
    [InlineData("script { run = { \"analyze\" } }", 1, "для model допустимо generate")]
    [InlineData("script { type = \"template\", run = \"generate\" }", 1, "для template допустимо analyze")]
    [InlineData("script { type = \"library\", run = \"generate\" }", 1, "уберите run")]
    [InlineData("script { run = { } }", 1, "enabled = false")]
    [InlineData("script { applies = { files = \"*.cs\" } }", 1, "только для check и template")]
    [InlineData("script { type = \"check\", applies = { except = \"*.cs\" } }", 1, "applies.files")]
    [InlineData("script { type = \"check\", applies = { file = \"*.cs\", files = \"*.cs\" } }", 1, "applies.file:")]
    [InlineData("script { tags = { a = \"b\" } }", 1, "script.tags")]
    [InlineData("script { title = \"a\", title = \"b\" }", 1, "дважды")]
    [InlineData("script { \"a\" }", 1, "нет имени поля")]
    [InlineData("script {\n  title = \"a\" .. \"b\",\n}", 2, "без вычислений")]
    [InlineData("script {\n  title = name,\n}", 2, "допустимы только значения")]
    [InlineData("\nscript {\n  title = \"a\",", 2, "не закрыта")]
    [InlineData("script { title = \"a\n\" }", 1, "не закрыта строка")]
    public void Mistakes_are_reported_with_the_line(string code, int line, string text)
    {
        var problem = Problem(code);
        Assert.Equal(line, problem.Line);
        Assert.Contains(text, problem.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("script {\n  enabled = true, -- да\n  title = \"a\",\n}\nx()", false, "script {\n  enabled = false, -- да\n  title = \"a\",\n}\nx()")]
    [InlineData("script {\n    title = \"a\",\n}", false, "script {\n    enabled = false,\n    title = \"a\",\n}")]
    [InlineData("script {\r\n  title = \"a\",\r\n}", false, "script {\r\n  enabled = false,\r\n  title = \"a\",\r\n}")]
    [InlineData("script {\n}", false, "script {\n  enabled = false,\n}")]
    [InlineData("script { title = \"a\" }", false, "script { enabled = false, title = \"a\" }")]
    [InlineData("script { }", true, "script { enabled = true, }")]
    [InlineData("-- a\nx()", false, "-- a\nscript { enabled = false }\nx()")]
    [InlineData("-- a", false, "-- a\nscript { enabled = false }\n")]
    [InlineData("x()", false, "script { enabled = false }\nx()")]
    [InlineData("x()", true, "x()")]
    public void Switch_edits_only_the_enabled_field(string code, bool enabled, string expected)
    {
        var changed = ScriptHeaderWriter.SetEnabled(code, enabled);
        Assert.Equal(expected, changed);
        var read = Read(changed!);
        Assert.Empty(read.Problems);
        Assert.Equal(enabled, read.Header.Enabled);
    }

    [Fact]
    public void Broken_block_is_not_edited_blindly() => Assert.Null(ScriptHeaderWriter.SetEnabled("script { title = ", false));

    [Theory]
    [InlineData("script {\n  title = \"a\", -- имя\n  tags = { \"b\" },\n}\nx()", "script {\n  title = \"a\", -- имя\n  type = \"check\",\n  tags = { \"b\" },\n}\nx()")]
    [InlineData("script {\r\n  title = \"a\"\r\n}", "script {\r\n  title = \"a\",\r\n  type = \"check\",\r\n}")]
    [InlineData("script { title = \"a\" }", "script { title = \"a\", type = \"check\" }")]
    [InlineData("script { title = \"a\", tags = \"b\" }", "script { title = \"a\", type = \"check\", tags = \"b\" }")]
    [InlineData("script { type = \"chek\" }", "script { type = \"check\" }")]
    [InlineData("script {\n  type = \"model\",\n  run = { \"generate\" }, -- всегда\n  enabled = false,\n}", "script {\n  type = \"check\",\n  -- всегда\n  enabled = false,\n}")]
    [InlineData("script { }", "script { type = \"check\", }")]
    [InlineData("-- a\nx()", "-- a\nscript { type = \"check\" }\nx()")]
    public void Type_is_written_in_its_place(string code, string expected)
    {
        var changed = ScriptHeaderWriter.SetType(code, ScriptType.Check);
        Assert.Equal(expected, changed);
        var read = Read(changed!);
        Assert.Empty(read.Problems);
        Assert.Equal((ScriptType.Check, ScriptRun.Analyze), (read.Header.Type, read.Header.Run));
    }

    [Fact]
    public void Type_without_files_drops_applies()
    {
        const string code = "script {\n  type = \"check\",\n  run = { \"generate\", \"analyze\" },\n  applies = { files = \"*.cs\" },\n  tags = \"a\",\n}";
        Assert.Equal("script {\n  type = \"model\",\n  tags = \"a\",\n}", ScriptHeaderWriter.SetType(code, ScriptType.Model));
        Assert.Contains("applies", ScriptHeaderWriter.SetType(code, ScriptType.Template), StringComparison.Ordinal);
        Assert.Equal(code, ScriptHeaderWriter.SetType(code, ScriptType.Check));
        Assert.Equal("x()", ScriptHeaderWriter.SetType("x()", ScriptType.Model));
    }

    [Fact]
    public void Title_is_quoted_and_removed_when_empty()
    {
        const string title = "C:\\правила \"YARP\"\tодин";
        var changed = ScriptHeaderWriter.SetTitle("-- старое\nx()", title)!;
        Assert.Equal(title, Read(changed).Header.Title);
        Assert.Equal("-- старое\nscript { }\nx()", ScriptHeaderWriter.SetTitle(changed, "  "));
        Assert.Equal("x()", ScriptHeaderWriter.SetTitle("x()", ""));
    }

    [Fact]
    public void Tags_are_split_by_comma_and_removed_when_empty()
    {
        var tags = ScriptHeaderWriter.Split(" yarp, шлюзы,, YARP ,");
        Assert.Equal(new[] { "yarp", "шлюзы" }, tags);
        var changed = ScriptHeaderWriter.SetTags("script {\n  title = \"a\",\n}", tags)!;
        Assert.Equal("script {\n  title = \"a\",\n  tags = { \"yarp\", \"шлюзы\" },\n}", changed);
        Assert.Equal("script {\n  title = \"a\",\n}", ScriptHeaderWriter.SetTags(changed, []));
        Assert.Equal("script { title = \"a\", }", ScriptHeaderWriter.SetTags("script { title = \"a\", tags = \"b\" }", []));
    }

    [Fact]
    public void Masks_keep_the_exceptions()
    {
        const string code = "script { type = \"check\", applies = { files = \"*.cs\", --[[ кроме ]] except = \"**/obj/**\" } }";
        var two = ScriptHeaderWriter.SetFiles(code, new[] { "src/**/*.cs", "lib/*.cs" })!;
        Assert.Equal("script { type = \"check\", applies = { files = { \"src/**/*.cs\", \"lib/*.cs\" }, --[[ кроме ]] except = \"**/obj/**\" } }", two);
        // все файлы, кроме исключений
        Assert.Equal(new[] { "**/*" }, Read(ScriptHeaderWriter.SetFiles(code, [])!).Header.Applies!.Files);
        Assert.Equal("script { type = \"check\", applies = { files = \"*.ts\", except = \"a\" } }",
            ScriptHeaderWriter.SetFiles("script { type = \"check\", applies = { except = \"a\" } }", new[] { "*.ts" }));

        var added = ScriptHeaderWriter.SetFiles("script { type = \"check\" }", new[] { "*.cs" })!;
        Assert.Equal("script { type = \"check\", applies = { files = \"*.cs\" } }", added);
        Assert.Equal("script { type = \"check\", }", ScriptHeaderWriter.SetFiles(added, []));
        Assert.Equal(new[] { "~a{1,2}" }, ScriptHeaderWriter.SplitMasks("~a{1,2}"));
        Assert.Equal(new[] { "*.cs", "*.ts" }, ScriptHeaderWriter.SplitMasks("*.cs, *.ts"));
    }

    [Theory]
    [InlineData("script { type = \"check\" }", ScriptRun.Generate, true, ScriptRun.Generate | ScriptRun.Analyze)]
    [InlineData("script { type = \"check\", run = { \"generate\", \"analyze\" } }", ScriptRun.Analyze, true, ScriptRun.Generate)]
    [InlineData("script { type = \"check\" }", ScriptRun.Analyze, false, ScriptRun.Analyze)]
    [InlineData("script { type = \"check\", enabled = false }", ScriptRun.Generate, true, ScriptRun.Generate)]
    [InlineData("script { type = \"check\", enabled = false }", ScriptRun.Analyze, true, ScriptRun.Analyze)]
    [InlineData("x()", ScriptRun.Generate, false, ScriptRun.Generate)]
    public void Run_switches_one_moment(string code, ScriptRun click, bool enabled, ScriptRun run)
    {
        var read = Read(ScriptHeaderWriter.ToggleRun(code, click)!);
        Assert.Empty(read.Problems);
        Assert.Equal((enabled, run), (read.Header.Enabled, read.Header.Run));
    }

    [Fact]
    public void Broken_block_is_marked_and_no_field_is_edited()
    {
        const string code = "script { title = ";
        Assert.True(Read(code).Broken);
        Assert.Null(ScriptHeaderWriter.SetTitle(code, "a"));
        Assert.Null(ScriptHeaderWriter.SetType(code, ScriptType.Check));
        Assert.Null(ScriptHeaderWriter.SetTags(code, new[] { "a" }));
        Assert.Null(ScriptHeaderWriter.SetFiles(code, new[] { "a" }));
        Assert.Null(ScriptHeaderWriter.ToggleRun(code, ScriptRun.Generate));
        Assert.True(Read("script { type = \"chek\" }") is { UnknownType: true, Broken: false });
        Assert.False(Read("script { type = \"check\" }").UnknownType);
    }

    [Fact]
    public void Block_runs_as_a_no_op_and_must_be_first_and_single()
    {
        static RuleFileResult Run(string code) => RuleHost.Run(new RuleSnapshot(), new RuleFile("a.lua", code), TimeSpan.FromSeconds(5));

        var ok = Run("-- a\nscript { title = \"a\", tags = { \"b\" } }\nprint(\"да\")");
        Assert.Null(ok.Error);
        Assert.Equal("да", Assert.Single(ok.Output).Text);
        Assert.StartsWith("a.lua:2:", Run("print(1)\nscript { enabled = false }").Error, StringComparison.Ordinal);
        Assert.StartsWith("a.lua:2:", Run("script { }\nscript { }").Error, StringComparison.Ordinal);
        Assert.StartsWith("a.lua:2:", Run("script {\n  typo = 1,\n}").Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Only_enabled_model_scripts_take_part_in_generation()
    {
        using var dir = new TempDir();
        dir.Write(".c4gen/rules/a.lua", "-- без блока");
        dir.Write(".c4gen/rules/deep/er/b.lua", "script { type = \"model\" }");
        dir.Write(".c4gen/rules/off.lua", "script { enabled = false }");
        dir.Write(".c4gen/rules/check.lua", "script { type = \"check\", run = { \"generate\" } }");
        dir.Write(".c4gen/rules/template.lua", "script { type = \"template\" }");
        dir.Write(".c4gen/rules/lib/common.lua", "script { type = \"library\" }");
        dir.Write(".c4gen/rules/typo.lua", "script { tipe = \"check\" }");
        var config = new RulesConfig();

        Assert.Equal(7, RuleRunner.ListFiles(config, dir.Path, dir.Path).Count);
        // ошибка в метаданных не прячет файл: он попадёт в отчёт с ошибкой
        Assert.Equal(new[] { ".c4gen/rules/a.lua", ".c4gen/rules/deep/er/b.lua", ".c4gen/rules/typo.lua" },
            RuleRunner.FindFiles(config, dir.Path, dir.Path).Select(f => f.Name).ToArray());
        Assert.Empty(RuleRunner.FindFiles(config, dir.Path, dir.Path, only: "template"));
    }

    [Fact]
    public void Old_disabled_list_is_an_unknown_field()
    {
        var error = Assert.ThrowsAny<Exception>(() => C4GenConfig.Parse("""{ "rules": { "disabled": [ "grpc.lua" ] } }""", "/repo"));
        Assert.Contains("disabled", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Broken_metadata_is_reported_and_the_rest_still_runs_on_Acme()
    {
        using var copy = Fixture.Copy("Acme");
        copy.Write(".c4gen/rules/broken.lua", "script {\n  type = \"modle\",\n}\nelement { id = \"broken\", title = \"Broken\" }");
        copy.Write(".c4gen/rules/off.lua", "script { enabled = false }\nelement { id = \"off\", title = \"Off\" }");
        copy.Write(".c4gen/rules/crm/partner.lua", "script { title = \"CRM\" }\nelement { id = \"crm\", title = \"CRM партнёра\" }");
        RulesRun? run = null;
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true, RulesReport = r => run = r });

        Assert.StartsWith(".c4gen/rules/broken.lua:2:", Assert.Single(run!.Files, f => f.Error is not null).Error, StringComparison.Ordinal);
        var titles = result.Model.AllElements().Select(e => e.Title).ToList();
        Assert.Contains("CRM партнёра", titles);
        Assert.DoesNotContain("Off", titles);
        Assert.DoesNotContain("Broken", titles);
    }
}
