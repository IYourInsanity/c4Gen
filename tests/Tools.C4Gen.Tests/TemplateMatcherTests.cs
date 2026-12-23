using Tools.C4Gen.Templates;

namespace Tools.C4Gen.Tests;

public class TemplateMatcherTests
{
    private const string Handler = """
        {{...usings}}
        namespace {{...namespace}};
        public sealed class {{event}}Handler
        {
            {{...members}}
            public async Task Handle({{event}} message{{...deps}})
            {
                {{...body}}
            }
        }
        """;

    private const string Source = """
        using Acme.Shared.Contracts;
        namespace Acme.History.Api;
        public /*comment*/ sealed class PaymentCreatedHandler {
            public async Task Handle(
                PaymentCreated message, ILogger log) { log.Write("}"); }
        }
        """;

    private static TemplateMatch Match(string template, string source) =>
        TemplateMatcher.Match(template, source, LanguageProfile.CSharp);

    [Fact]
    public void Acme_reports_static_at_line_five()
    {
        var path = Path.Combine(Fixture.Path("Acme"), "src/Services/History/Acme.History.Api/PaymentCreatedHandler.cs");
        Assert.Equal(new TemplateMismatch(5, "sealed", "static"), Match(Handler, File.ReadAllText(path)).Mismatch);
    }

    [Fact]
    public void Captures_original_offsets_with_crlf_and_empty_members()
    {
        var source = Source.ReplaceLineEndings("\r\n");
        var result = Match(Handler, source);
        Assert.Null(result.Mismatch);
        Assert.Equal("PaymentCreated", result.Names["event"]);
        Assert.Equal(0, result.Parts["members"].Length);
        string Part(string key) => source.Substring(result.Parts[key].Start, result.Parts[key].Length);
        Assert.Equal("Acme.History.Api", Part("namespace"));
        Assert.Equal(", ILogger log", Part("deps"));
        Assert.Equal("log.Write(\"}\");", Part("body"));
        Assert.Equal(5, result.Parts["body"].Line);
    }

    [Fact]
    public void Failure_after_backtracking_keeps_bound_name()
    {
        var result = Match(Handler, Source.Replace("PaymentCreated message", "paymentCreated message"));
        Assert.Equal(new TemplateMismatch(5, "PaymentCreated", "paymentCreated"), result.Mismatch);
    }

    [Fact]
    public void Names_bind_inside_literals_and_across_words()
    {
        const string mask = "\"/api/{{entity}}/{{id}}\" get{{entity}}({{id}})";
        var result = Match(mask, "\"/api/Счёт/42\" getСчёт(42)");
        Assert.Null(result.Mismatch);
        Assert.Equal("Счёт", result.Names["entity"]);
        Assert.Equal("42", result.Names["id"]);
        Assert.NotNull(Match(mask, "\"/api/a/b/42\" geta(42)").Mismatch);
        Assert.NotNull(Match("{{x}}Handler", "Handler").Mismatch);
    }

    [Fact]
    public void Shortest_balanced_part_wins()
    {
        var result = Match("{{...first}} end {{...second}}", "f(end) end end");
        Assert.Null(result.Mismatch);
        Assert.Equal(new TextSpan(0, 6, 1), result.Parts["first"]);
        Assert.Equal(new TextSpan(11, 3, 1), result.Parts["second"]);
    }

    [Theory]
    [InlineData("{ } next { }")]
    [InlineData("{ ([)] }")]
    [InlineData("{ ( }")]
    public void Gap_cannot_escape_its_block(string source) =>
        Assert.NotNull(Match("{ {{...part}} }", source).Mismatch);

    [Theory]
    [InlineData("var s = @\"a\"\"}\"; // )\n")]
    [InlineData("var s = $\"{Text(\"}\")}\"; /* ( */")]
    [InlineData("var s = \"\"\"\n ( ] }\n \"\"\";")]
    [InlineData("var s = $$\"\"\"{{name}} }\"\"\";")]
    public void Literals_are_atomic(string body) =>
        Assert.Null(Match("{ {{...body}} }", "{" + body + "}").Mismatch);

    [Fact]
    public void Ts_checks_name_and_skips_regex_and_template_literal()
    {
        var result = TemplateMatcher.Match("use{{name}}() { {{...before}} return get{{name}}(); }",
            "usePayment() { const re = /[})/]/g; const s = `}`; return getHistory(); }", LanguageProfile.TypeScript);
        Assert.Equal(new TemplateMismatch(1, "getPayment", "getHistory"), result.Mismatch);
    }

    [Fact]
    public void Tsx_text_with_apostrophe_does_not_start_a_string() =>
        Assert.Null(TemplateMatcher.Match("<div>Don't {{verb}}</div>", "<div>Don't stop</div>", LanguageProfile.Tsx).Mismatch);

    [Fact]
    public void Indent_compares_levels_not_width()
    {
        var py = new LanguageProfile("python", [".py"], "#", "\"'", Indent: true);
        const string mask = "def f():\n  if ok:\n    run()\n  done()";
        Assert.Null(TemplateMatcher.Match(mask, "def f():\n    # comment\n    if ok:\n        run()\n    done()", py).Mismatch);
        Assert.NotNull(TemplateMatcher.Match(mask, "def f():\n  if ok:\n  run()\n  done()", py).Mismatch);
    }

    [Fact]
    public void Looks_up_extension_before_tpl()
    {
        Assert.Same(LanguageProfile.CSharp, LanguageProfile.ForTemplate("handler.CS.tpl"));
        Assert.Same(LanguageProfile.TypeScript, LanguageProfile.ForTemplate("a.ts.tpl"));
        Assert.Same(LanguageProfile.Tsx, LanguageProfile.ForTemplate("folder/x.tsx.tpl"));
        Assert.Null(LanguageProfile.ForTemplate("file.tpl"));
        Assert.Null(LanguageProfile.ForTemplate("file.cs"));
    }

    [Fact]
    public void Empty_input_and_invalid_marker()
    {
        Assert.Null(Match("", "// empty").Mismatch);
        Assert.Equal(0, Match("{{...x}}", "").Parts["x"].Length);
        Assert.Equal(2, Match("a b", "a\n").Mismatch!.Line);
        Assert.Throws<FormatException>(() => Match("{{...}}", ""));
        Assert.Throws<FormatException>(() => Match("{{x", "a"));
    }

    [Fact]
    public void Ambiguous_bindings_are_retried_and_bounded()
    {
        var match = Match("{{a}}{{b}} {{a}}", "abc ab");
        Assert.Null(match.Mismatch);
        Assert.Equal("ab", match.Names["a"]);
        Assert.Equal("c", match.Names["b"]);
        Assert.Throws<InvalidOperationException>(() => Match("{{a}}{{b}} z", new string('a', 100_000)));
    }

    [Fact]
    public void Farthest_matching_anchor_wins()
    {
        var match = Match("{{...before}} start stop", "start wrong\nstart later");
        Assert.Equal(new TemplateMismatch(2, "stop", "later"), match.Mismatch);
    }

    [Fact]
    public void Long_failed_search_is_bounded_and_cancellable()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        string input = string.Concat(Enumerable.Repeat("x(a[1]); ", 20000));
        const string mask = "{{...a}} x {{...b}} x {{...c}} missing";
        Assert.NotNull(TemplateMatcher.Match(mask, input, LanguageProfile.CSharp, limit.Token).Mismatch);
        limit.Cancel();
        Assert.Throws<OperationCanceledException>(() => TemplateMatcher.Match(mask, input, LanguageProfile.CSharp, limit.Token));
    }
}
