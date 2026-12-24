using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Tests;

/// <summary>Правила проекта на Lua, этап 2.1: выборки, link, users, песочница, лимиты, ошибки с файл:строка.</summary>
public class RulesTests
{
    private const string Payments = "dotnet:internal.payments";
    private const string History = "dotnet:internal.history";
    private const string Gateway = "dotnet:internal.gateway";

    /// <summary>
    /// Payments и Gateway подключают Audit.Sdk (у SDK нет своего контейнера); gRPC-клиенты в Payments (один — в obj),
    /// клиент в SDK, серверы в History.
    /// </summary>
    private static RuleSnapshot Snapshot()
    {
        var s = new RuleSnapshot { RootDir = "/repo" };
        s.AddElement(new RuleElement { Ref = Payments, Id = "payments", Fqn = "internal.payments", Title = "Payments", Kind = "container", Analyzer = "dotnet", Tags = ["webapi"], System = "internal", Units = ["u:payments"] }, "u:payments");
        s.AddElement(new RuleElement { Ref = History, Id = "history", Fqn = "internal.history", Title = "History", Kind = "container", Analyzer = "dotnet", Tags = ["webapi"], System = "internal", Units = ["u:history"] }, "u:history");
        s.AddElement(new RuleElement { Ref = Gateway, Id = "gateway", Fqn = "internal.gateway", Title = "Internal Gateway", Kind = "container", Analyzer = "dotnet", Tags = ["gateway"], System = "internal", Units = ["u:gateway"] }, "u:gateway");
        s.AddElement(new RuleElement { Ref = "dotnet:internal", Id = "internal", Fqn = "internal", Title = "Acme internal", Kind = "system", Analyzer = "dotnet" });

        s.AddUnit(new RuleUnit { Id = "u:payments", Name = "Acme.Payments.Api", Path = "src/Payments/Acme.Payments.Api.csproj", Kind = "service", Analyzer = "dotnet", Owner = Payments, Refs = ["u:sdk"] });
        s.AddUnit(new RuleUnit { Id = "u:history", Name = "Acme.History.Api", Path = "src/History/Acme.History.Api.csproj", Kind = "service", Analyzer = "dotnet", Owner = History });
        s.AddUnit(new RuleUnit { Id = "u:gateway", Name = "Acme.Gateway", Path = "src/Gateway/Acme.Gateway.csproj", Kind = "gateway", Analyzer = "dotnet", Owner = Gateway, Refs = ["u:sdk"] });
        s.AddUnit(new RuleUnit { Id = "u:sdk", Name = "Acme.Audit.Sdk", Path = "src/Sdk/Acme.Audit.Sdk.csproj", Kind = "library", Analyzer = "dotnet" });

        s.Facts.Add(Fact("grpc.client", "HistoryService", "src/Payments/HistoryCaller.cs", 10, "u:payments", Payments));
        s.Facts.Add(Fact("grpc.client", "HistoryService", "src/Payments/obj/Generated.cs", 3, "u:payments", Payments));
        s.Facts.Add(Fact("grpc.client", "AuditServiceClient", "src/Sdk/AuditClient.cs", 5, "u:sdk", null));
        s.Facts.Add(Fact("grpc.server", "HistoryService", "src/History/HistoryGrpc.cs", 7, "u:history", History));
        s.Facts.Add(Fact("grpc.server", "AuditService", "src/History/AuditGrpc.cs", 2, "u:history", History));
        s.Facts.Add(Fact("grpc.server", "Orphan", "src/History/Orphan.cs", 1, "u:history", History));
        s.Relations.Add(new RuleRelation(Gateway, Payments, "http", "payments", false));
        return s;
    }

    private static RuleFact Fact(string kind, string value, string file, int line, string unit, string? owner) =>
        new() { Kind = kind, Value = value, File = file, Line = line, Unit = unit, Analyzer = "dotnet", Owner = owner };

    private static RuleFileResult Run(string code, RuleSnapshot? snapshot = null, string name = "rule.lua", double seconds = 10) =>
        RuleHost.Run(snapshot ?? Snapshot(), new RuleFile(name, code), TimeSpan.FromSeconds(seconds));

    // ------------------------------------------------------------------ link и выборки

    [Fact]
    public void Link_connects_owners_by_key_and_reports_keys_without_pair()
    {
        var result = Run("""
            local generated = { "**/obj/**", "**/*.Dto/**" }
            link {
              from  = facts.grpc_client:where { file_not = generated },
              to    = facts.grpc_server:where { file_not = generated },
              on    = "value",
              kind  = "grpc",
              title = "{value}",
            }
            """);

        Assert.Null(result.Error);
        var relation = Assert.Single(result.Relations);
        Assert.Equal((Payments, History, "grpc", "HistoryService"), (relation.From, relation.To, relation.Kind, relation.Title));
        Assert.Equal("gRPC", relation.Technology);
        Assert.False(relation.Inferred);
        Assert.Equal("rule.lua:2", relation.At);
        Assert.Contains(relation.Evidence, e => e.File == "src/Payments/HistoryCaller.cs" && e.Line == 10);
        Assert.Contains(relation.Evidence, e => e.File == "src/History/HistoryGrpc.cs" && e.Line == 7);
        Assert.DoesNotContain(relation.Evidence, e => e.File.Contains("/obj/", StringComparison.Ordinal));

        var link = Assert.Single(result.Links);
        Assert.Equal(1, link.Linked);
        Assert.Equal(new[] { "AuditServiceClient" }, link.UnmatchedFrom);
        Assert.Equal(new[] { "AuditService", "Orphan" }, link.UnmatchedTo);
    }

    [Fact]
    public void Library_fact_goes_to_every_user_of_the_library()
    {
        var result = Run("""
            local r = link {
              from = facts.grpc_client:where { project = "*.Sdk" }:key(function(f) return f.value:gsub("Client$", "") end):users(),
              to   = facts.grpc_server,
              kind = "grpc",
              inferred = true,
            }
            expect(r.linked == 2, "ожидались две связи, есть " .. r.linked)
            """);

        Assert.Null(result.Error);
        Assert.Equal(new[] { (Gateway, History), (Payments, History) },
            result.Relations.Select(r => (r.From, r.To)).Order().ToArray());
        Assert.All(result.Relations, r => Assert.True(r.Inferred));
        Assert.All(result.Relations, r => Assert.Equal("AuditService", r.Title));
    }

    [Fact]
    public void Facts_without_owner_and_self_links_are_counted_not_linked()
    {
        var result = Run("""
            local r = link { from = facts.grpc_client:key(function(f) return "x" end), to = facts.grpc_client:key(function(f) return "x" end) }
            print(r.linked, r.no_owner, r.self)
            """);

        Assert.Null(result.Error);
        Assert.Empty(result.Relations);
        Assert.Equal("0\t3\t4", Assert.Single(result.Output).Text);
    }

    [Fact]
    public void Selections_filter_group_and_find_elements()
    {
        var result = Run("""
            expect(#els { kind = "gateway" } == 1, "els по тегу")
            expect(el("Pay*").ref == "dotnet:internal.payments", "el по маске")
            expect(#els { system = "internal" } == 3, "els по системе")
            expect(facts.grpc_server:where { value = "~^(History|Audit)" }:count() == 2, "регулярное выражение")
            expect(facts.grpc_client:group("value")["HistoryService"]:count() == 2, "group")
            expect(#facts.grpc_server:unique("value") == 3, "unique")
            expect(facts.grpc_client:where(function(f) return f.line > 4 end):count() == 2, "where(fn)")
            expect(projects("*.Sdk"):first().name == "Acme.Audit.Sdk", "projects")
            expect(#projects("*.Sdk"):first():users() == 2, "users проекта")
            expect(relations { kind = "http" }:first().from.title == "Internal Gateway", "relations")
            expect(el("History"):facts("grpc_server"):count() == 3, "факты элемента")
            expect(facts.all:count() == 6, "facts.all")
            """);

        Assert.Null(result.Error);
    }

    [Fact]
    public void Relate_takes_elements_masks_and_resources()
    {
        var result = Run("""
            relate("Internal Gateway", "History", { kind = "grpc", title = "старая архитектура" })
            relate(el("Payments"), "resource:postgres", "хранит")
            """);

        Assert.Null(result.Error);
        Assert.Equal(2, result.Relations.Count);
        Assert.Equal((Gateway, History, "grpc", "старая архитектура", "rule.lua:1"),
            (result.Relations[0].From, result.Relations[0].To, result.Relations[0].Kind, result.Relations[0].Title, result.Relations[0].At));
        Assert.Equal((Payments, "resource:postgres", "uses", "хранит"),
            (result.Relations[1].From, result.Relations[1].To, result.Relations[1].Kind, result.Relations[1].Title));
    }

    [Fact]
    public void Show_and_print_write_to_the_test_output_with_location()
    {
        var result = Run("show(facts.grpc_client, 2)\nprint(\"ключей\", 3)\nshow(facts.grpc_server:group(\"value\"))\nwarn(\"проверить\")");

        Assert.Null(result.Error);
        Assert.Equal(new[] { ("show", "rule.lua:1"), ("print", "rule.lua:2"), ("show", "rule.lua:3"), ("warn", "rule.lua:4") },
            result.Output.Select(o => (o.Kind, o.At)).ToArray());
        Assert.Contains("показано 2", result.Output[0].Text, StringComparison.Ordinal);
        Assert.Contains("HistoryCaller.cs:10", result.Output[0].Text, StringComparison.Ordinal);
        Assert.Equal("ключей\t3", result.Output[1].Text);
        Assert.Contains("Orphan", result.Output[2].Text, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ ошибки, песочница, лимиты

    [Fact]
    public void Api_errors_point_to_the_rule_line_with_candidates()
    {
        var missing = Run("local a = 1\n\nrelate(\"Nope\", \"History\")");
        Assert.NotNull(missing.Error);
        Assert.StartsWith("rule.lua:3:", missing.Error);
        Assert.Contains("не найден", missing.Error, StringComparison.Ordinal);

        var ambiguous = Run("el(\"*a*\")");
        Assert.StartsWith("rule.lua:1:", ambiguous.Error);
        Assert.Contains("неоднозначен", ambiguous.Error, StringComparison.Ordinal);

        var typo = Run("\nlocal x = facts.grpc_clent");
        Assert.StartsWith("rule.lua:2:", typo.Error);
        Assert.Contains("grpc.client", typo.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Runtime_error_and_failed_expect_keep_the_line_and_drop_the_file_results()
    {
        var runtime = Run("relate(\"Payments\", \"History\")\nlocal t = nil\nprint(t.field)");
        Assert.NotNull(runtime.Error);
        Assert.Contains("rule.lua:3", runtime.Error, StringComparison.Ordinal);
        Assert.Empty(runtime.Relations);

        var expectation = Run("relate(\"Payments\", \"History\")\nexpect(false, \"gRPC ничего не связал\")");
        Assert.Equal("rule.lua:2: gRPC ничего не связал", expectation.Error);
        Assert.Empty(expectation.Relations);
    }

    [Fact]
    public void Sandbox_has_no_io_os_debug_or_loading()
    {
        var result = Run("""
            expect(io == nil and os == nil and debug == nil, "io/os/debug")
            expect(load == nil and loadstring == nil and loadfile == nil and dofile == nil and require == nil, "load*")
            expect(__facts == nil and __emit == nil and __glob == nil, "служебные функции скрыты")
            expect(string.format("%d", 7) == "7" and math.max(1, 2) == 2 and #table.concat({ "a", "b" }) == 2, "string/math/table есть")
            """);

        Assert.Null(result.Error);
    }

    [Fact]
    public void Infinite_loop_is_stopped_by_the_time_limit()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var result = Run("local i = 0\nwhile true do\n  i = i + 1\nend", seconds: 0.5);

        Assert.NotNull(result.Error);
        Assert.Contains("лимит времени", result.Error, StringComparison.Ordinal);
        Assert.StartsWith("rule.lua:", result.Error);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Broken_file_does_not_stop_other_rules()
    {
        var run = RuleRunner.Run(Snapshot(),
        [
            new RuleFile("bad.lua", "relate(\"Payments\", \"History\")\nerror(\"сломано\")"),
            new RuleFile("good.lua", "\nrelate(\"Internal Gateway\", \"History\", { kind = \"grpc\" })"),
        ], TimeSpan.FromSeconds(10));

        Assert.True(run.HasErrors);
        Assert.NotNull(run.Files[0].Error);
        Assert.Null(run.Files[1].Error);
        Assert.Contains(run.Warnings(), w => w.StartsWith("Правило bad.lua не применено", StringComparison.Ordinal));

        var fragment = run.ToFragment("test");
        Assert.Equal(RuleRunner.AnalyzerId, fragment.Analyzer.Id);
        var relation = Assert.Single(fragment.Relations);
        Assert.Equal((Gateway, History, "grpc"), (relation.From, relation.To, relation.Kind));
        Assert.Equal(new EvidenceRef("good.lua", 2, "правило"), relation.Evidence[0]);
        Assert.Equal("good.lua:2", relation.Metadata["rule"]);
        Assert.Contains("good.lua", run.Render(), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ маски, конфиг, контракты

    [Theory]
    [InlineData("src/Payments/obj/Gen.cs", "**/obj/**", true)]
    [InlineData("obj/Gen.cs", "**/obj/**", true)]
    [InlineData("src/Payments/Acme.Dto/X.cs", "**/*.Dto/**", true)]
    [InlineData("Acme.Payments.Sdk", "*.Sdk", true)]
    [InlineData("src/a/b.cs", "*.cs", false)]
    [InlineData("src/a/b.cs", "**/*.cs", true)]
    [InlineData("PolicyService", "~^policy", true)]
    [InlineData("Service.Policy.V1", "Service.*.V1", true)]
    public void Masks_are_path_aware_globs_or_regex(string text, string mask, bool expected) =>
        Assert.Equal(expected, RuleGlob.IsMatch(text, mask));

    [Fact]
    public void Rule_files_are_found_by_config_masks_in_name_order()
    {
        using var dir = new TempDir();
        dir.Write(".c4gen/rules/b.lua", "-- b");
        dir.Write(".c4gen/rules/a.lua", "-- a");
        dir.Write(".c4gen/rules/readme.md", "-");
        var config = new RulesConfig();

        var files = RuleRunner.FindFiles(config, dir.Path, dir.Path);
        Assert.Equal(new[] { ".c4gen/rules/a.lua", ".c4gen/rules/b.lua" }, files.Select(f => f.Name).ToArray());
        Assert.Equal(".c4gen/rules/b.lua", Assert.Single(RuleRunner.FindFiles(config, dir.Path, dir.Path, only: "b")).Name);
    }

    [Fact]
    public void Contract_links_know_the_analyzers_of_both_sides()
    {
        var dotnet = new Fragment { Analyzer = new AnalyzerRef { Id = "dotnet" } };
        dotnet.Provides.Add(new ContractProvide { Element = "dotnet:history", Contract = new Contract(WellKnownContracts.GrpcMethod, "History") });
        var rules = new Fragment { Analyzer = new AnalyzerRef { Id = RuleRunner.AnalyzerId } };
        rules.Requires.Add(new ContractRequire { Element = "dotnet:payments", Contract = new Contract(WellKnownContracts.GrpcMethod, "History"), Relation = "grpc" });

        var link = Assert.Single(ContractMatcher.Match([dotnet, rules]).Links);
        Assert.Equal((RuleRunner.AnalyzerId, "dotnet"), (link.RequiredIn, link.ProvidedIn));
    }
}

/// <summary>Правило на фикстуре Acme: связь, которую встроенные эвристики не находят (имена клиента и сервера разные).</summary>
public class RulesAcmeTests : IDisposable
{
    private readonly TempDir copy = Fixture.Copy("Acme");

    public void Dispose() => copy.Dispose();

    [Fact]
    public void Grpc_rule_links_services_on_Acme()
    {
        copy.Write("src/Services/History/Acme.History.Api/HistoryGrpc.cs",
            "namespace Acme.History.Api;\n\npublic class HistoryGrpcService : History.HistoryBase\n{\n}\n");
        copy.Write("src/Services/Payments/Acme.Payments.Api/HistoryCaller.cs",
            "namespace Acme.Payments.Api;\n\npublic class HistoryCaller\n{\n    private readonly HistoryApi.HistoryApiClient client = null!;\n}\n");
        copy.Write(".c4gen/rules/grpc.lua", """
            -- клиент HistoryApi, сервер History: ключ — имя клиента без Api
            local generated = { "**/obj/**" }
            local r = link {
              from  = facts.grpc_client:where { file_not = generated }:key(function(f) return (f.value:gsub("Api$", "")) end),
              to    = facts.grpc_server:where { file_not = generated },
              kind  = "grpc",
              title = "{key}",
            }
            expect(r.linked == 1, "ожидалась одна связь, есть " .. r.linked)
            """);

        RulesRun? run = null;
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true, RulesReport = r => run = r });

        Assert.NotNull(run);
        Assert.False(run!.HasErrors, run.Render());
        string Fqn(string title) => result.Model.AllElements().Single(e => e.Kind == "container" && e.Title == title).Fqn;
        var grpc = Assert.Single(result.Model.Relations, r => r.Source == Fqn("Payments") && r.Target == Fqn("History") && r.Kind == "grpc");
        Assert.Contains(grpc.Evidence ?? [], e => e.StartsWith(".c4gen/rules/grpc.lua:3", StringComparison.Ordinal));
        Assert.Contains("History", grpc.Title ?? "", StringComparison.Ordinal);
    }

    [Fact]
    public void Disabled_rules_are_not_run()
    {
        copy.Write(".c4gen/rules/broken.lua", "error('не должно выполняться')");
        var config = Path.Combine(copy.Path, "c4gen.json");
        var json = Fixture.Json(config)!.AsObject();
        json["rules"] = new System.Text.Json.Nodes.JsonObject { ["enabled"] = false };
        File.WriteAllText(config, json.ToJsonString());

        RulesRun? run = null;
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true, RulesReport = r => run = r });

        Assert.Null(run);
        Assert.DoesNotContain(result.Diagnostics.Warnings, w => w.Contains("broken.lua", StringComparison.Ordinal));
    }
}

/// <summary>Этап 2.2: файлы, контракты, элементы, поправки, объявления.</summary>
public class RulesStage2Tests
{
    private static RuleFileResult Run(string code, RuleSnapshot snapshot, bool declare = false) =>
        RuleHost.Run(snapshot, new RuleFile("rule.lua", code), new RuleLimits(), declare);

    private static RuleSnapshot Snap(string root = "")
    {
        var s = new RuleSnapshot { RootDir = root };
        s.AddElement(new RuleElement { Ref = "dotnet:internal", Id = "internal", Fqn = "internal", Title = "Acme internal", Kind = "system", Analyzer = "dotnet" });
        s.AddElement(new RuleElement { Ref = "dotnet:internal.gateway", Id = "gateway", Fqn = "internal.gateway", Title = "InternalGateway", Kind = "container", Analyzer = "dotnet", Tags = ["gateway"], System = "internal", Units = ["u:gw"] }, "u:gw");
        s.AddElement(new RuleElement { Ref = "dotnet:internal.history", Id = "history", Fqn = "internal.history", Title = "History", Kind = "container", Analyzer = "dotnet", System = "internal", Units = ["u:history"] }, "u:history");
        s.AddElement(new RuleElement { Ref = "dotnet:external.portal", Id = "portal", Fqn = "external.portal", Title = "acme-portal", Kind = "container", Analyzer = "dotnet", Tags = ["frontend"], Units = ["u:portal"] }, "u:portal");
        s.AddUnit(new RuleUnit { Id = "u:gw", Name = "Acme.InternalGateway", Path = "src/Gw/Acme.InternalGateway.csproj", Kind = "gateway", Analyzer = "dotnet", Owner = "dotnet:internal.gateway" });
        s.AddUnit(new RuleUnit { Id = "u:history", Name = "Acme.History.Api", Path = "src/History/Acme.History.Api.csproj", Kind = "service", Analyzer = "dotnet", Owner = "dotnet:internal.history" });
        s.AddUnit(new RuleUnit { Id = "u:portal", Name = "acme-portal", Path = "frontend/portal/package.json", Kind = "frontend", Analyzer = "dotnet", Owner = "dotnet:external.portal" });
        s.HostKeys["history"] = ["dotnet:internal.history"];
        s.PrefixTokens.Add("acme");
        return s;
    }

    [Fact]
    public void Declarations_are_collected_before_data_and_stop_the_first_pass()
    {
        var code = "override \"grpc\"\nclassify_messages { domain = { \"*DomainEvent\" }, integration = \"Order*\" }\nlocal x = facts.grpc_client\nrelate(\"History\", \"InternalGateway\")";
        var declared = Run(code, new RuleSnapshot(), declare: true);
        Assert.Null(declared.Error);
        Assert.Equal(("grpc", "rule.lua:1"), Assert.Single(declared.Overrides));
        Assert.Equal(new[] { "*DomainEvent" }, declared.DomainMessages);
        Assert.Equal(new[] { "Order*" }, declared.IntegrationMessages);
        Assert.Empty(declared.Relations);

        var directives = new RuleDirectives();
        RuleRunner.Declare([new RuleFile("rule.lua", code)], directives, new RuleLimits());
        Assert.True(directives.Off(RuleDirectives.Grpc));
        Assert.True(directives.IsDomain("PaymentDomainEvent"));
        Assert.False(directives.IsDomain("OrderDomainEvent"));
        Assert.False(directives.IsDomain("PaymentCreated"));

        // второй проход: объявления в начале — ничего не делают, связи строятся
        var run = Run(code, Snap());
        Assert.Null(run.Error);
        Assert.Single(run.Relations);
    }

    [Fact]
    public void Declarations_after_data_or_unknown_switch_are_errors()
    {
        var late = Run("local x = els()\noverride \"grpc\"", Snap());
        Assert.StartsWith("rule.lua:2:", late.Error);
        Assert.Contains("в начале файла", late.Error, StringComparison.Ordinal);

        var unknown = Run("override \"grcp\"", Snap());
        Assert.Contains("grpc", unknown.Error, StringComparison.Ordinal);
        Assert.Contains("frontend-literals", unknown.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Override_without_result_is_an_error_and_the_switch_stays_off()
    {
        // связка grpc выключена, а правило не дало ни связей, ни контрактов (только тег) — с ним схема хуже, чем без него
        var files = new List<RuleFile> { new("empty.lua", "override \"grpc\"\ntag(\"History\", \"legacy\")") };
        var directives = new RuleDirectives();
        var declared = RuleRunner.Declare(files, directives, new RuleLimits());
        var run = RuleRunner.Run(Snap(), files, new RuleLimits(), declared);

        var file = Assert.Single(run.Files);
        Assert.True(file.EmptyOverride);
        Assert.True(run.HasErrors);
        Assert.StartsWith("empty.lua:1:", file.Error);
        Assert.Contains("override grpc", file.Error, StringComparison.Ordinal);
        Assert.Contains("0 связей", file.Error, StringComparison.Ordinal);
        Assert.Empty(file.Corrections);                         // файл с ошибкой не применяется
        Assert.True(directives.Off(RuleDirectives.Grpc));       // а связка остаётся выключенной — об этом и ошибка
        Assert.Contains(run.Warnings(), w => w.StartsWith("Правило empty.lua:1:", StringComparison.Ordinal));
        Assert.Contains("override без результата", run.Render(), StringComparison.Ordinal);
        Assert.Empty(run.Empty());

        // то же правило со связью — не ошибка
        var replacing = new List<RuleFile> { new("grpc.lua", "override \"grpc\"\nrelate(\"History\", \"InternalGateway\", { kind = \"grpc\" })") };
        var ok = RuleRunner.Run(Snap(), replacing, new RuleLimits(), RuleRunner.Declare(replacing, new RuleDirectives(), new RuleLimits()));
        Assert.False(ok.HasErrors, ok.Render());
        Assert.False(Assert.Single(ok.Files).EmptyOverride);
    }

    [Fact]
    public void Overrides_are_read_from_the_text_without_running()
    {
        Assert.Equal(new[] { "yarp" }, RuleRunner.OverridesIn("-- override \"grpc\" выключено\noverride \"yarp\"\nlocal x = 1"));
        Assert.Equal(new[] { "grpc", "http-config" }, RuleRunner.OverridesIn("  override { \"grpc\", 'http-config' }\noverride(\"grpc\")"));
        Assert.Empty(RuleRunner.OverridesIn("relate(a, b) -- без override"));
    }

    [Fact]
    public void Contracts_go_to_the_fragment_with_normalized_keys()
    {
        var result = Run("""
            need_http(el "acme-portal", "* policy/list/{id}", { weak = true })
            provide_http(el "InternalGateway", "/api/history/**", { via = el "History" })
            need_grpc("InternalGateway", "HistoryService")
            """, Snap());
        Assert.Null(result.Error);

        var fragment = new RulesRun(Snap()) { Files = { result } }.ToFragment("test");
        var http = Assert.Single(fragment.Requires, r => r.Contract.Kind == WellKnownContracts.HttpRoute);
        Assert.Equal("* /policy/list/{}", http.Contract.Key);
        Assert.Equal("true", http.Contract.Attribute(ContractAttributes.Weak));
        Assert.Equal("http", http.Relation);
        Assert.Equal(new EvidenceRef("rule.lua", 1, "правило"), http.Evidence[0]);
        var route = Assert.Single(fragment.Provides);
        Assert.Equal(("* /api/history/**", "dotnet:internal.history"), (route.Contract.Key, route.Contract.Attribute("via")));
        Assert.Equal("grpc", Assert.Single(fragment.Requires, r => r.Contract.Kind == WellKnownContracts.GrpcMethod).Relation);
    }

    [Fact]
    public void Element_is_usable_at_once_and_goes_to_the_fragment()
    {
        var result = Run("""
            local crm = element { id = "crm", title = "CRM" }
            relate("History", crm, "клиенты")
            local legacy = element { id = "legacy", kind = "container", title = "Legacy", system = "internal" }
            relate(el "Legacy", "History")
            """, Snap());
        Assert.Null(result.Error);
        Assert.Equal(new (string, string, string?)[] { ("crm", "external", null), ("legacy", "container", "dotnet:internal") },
            result.Elements.Select(e => (e.Id, e.C4, e.Parent)).ToArray());
        Assert.Equal(new[] { ("dotnet:internal.history", "rules:crm"), ("rules:legacy", "dotnet:internal.history") },
            result.Relations.Select(r => (r.From, r.To)).ToArray());

        var orphan = Run("element { id = \"x\", kind = \"container\" }", Snap());
        Assert.Contains("нужен system или parent", orphan.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Host_finds_the_element_by_address_or_fails_with_a_hint()
    {
        var found = Run("expect(host(\"http://acme-history-api:8080\").title == \"History\", \"host\")", Snap());
        Assert.Null(found.Error);
        var missing = Run("\nhost(\"http://billing:80\")", Snap());
        Assert.StartsWith("rule.lua:2:", missing.Error);
        Assert.Contains("не найден", missing.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Files_json_and_grep_read_inside_the_profile_only()
    {
        using var dir = new TempDir();
        dir.Write("src/Gw/appsettings.json", """
            {
              // комментарий
              "ReverseProxyConfiguration": { "Clusters": { "history": { "Destinations": { "d1": { "Address": "http://acme-history-api:8080" } } } } },
            }
            """);
        dir.Write("src/Gw/obj/appsettings.json", "{}");
        dir.Write("frontend/portal/src/api-routes.ts", "export const routes = {\n  list: 'policy/list',\n  one: `history/${id}`,\n};\n");

        var result = Run("""
            for _, gw in ipairs(els { kind = "gateway" }) do
              for _, file in ipairs(gw:files "appsettings*.json") do
                local proxy = json(file).ReverseProxyConfiguration
                for name, cluster in pairs(proxy.Clusters) do
                  for _, dest in pairs(cluster.Destinations) do
                    relate(gw, host(dest.Address), { kind = "proxy", title = name })
                  end
                end
              end
            end
            expect(#files("**/appsettings.json") == 1, "obj не в счёт")
            expect(read("frontend/portal/src/api-routes.ts"):find("policy/list") ~= nil, "read")
            for _, m in ipairs(grep("**/api-routes.ts", [=[['"`]([A-Za-z/][\w\-/{}$]+)['"`]]=])) do
              need_http(m, "* " .. ensure_slash(m[1]), { weak = true })
            end
            """, Snap(dir.Path));

        Assert.Null(result.Error);
        var proxy = Assert.Single(result.Relations);
        Assert.Equal(("dotnet:internal.gateway", "dotnet:internal.history", "proxy", "history"), (proxy.From, proxy.To, proxy.Kind, proxy.Title));
        Assert.Equal(new[] { "* /policy/list", "* /history/${id}" }, result.Contracts.Select(c => c.Key).ToArray());
        Assert.All(result.Contracts, c => Assert.Equal("dotnet:external.portal", c.Element));
        Assert.Equal(new EvidenceRef("frontend/portal/src/api-routes.ts", 2, "'policy/list'"), result.Contracts[0].Evidence[0]);

        var outside = Run("read(\"../secret.txt\")", Snap(dir.Path));
        Assert.Contains("вне папки профиля", outside.Error, StringComparison.Ordinal);
    }

    [Fact]
    public void Element_files_skip_nested_projects_of_other_elements()
    {
        using var dir = new TempDir();
        dir.Write("src/Gw/appsettings.json", "{}");
        dir.Write("src/Gw/Config/appsettings.Staging.json", "{}");
        dir.Write("src/Gw/Billing/appsettings.json", "{}");
        dir.Write("src/Gw/Billing/Config/appsettings.Staging.json", "{}");

        var snapshot = Snap(dir.Path);
        snapshot.AddElement(new RuleElement { Ref = "dotnet:internal.billing", Id = "billing", Fqn = "internal.billing", Title = "Billing", Kind = "container", Analyzer = "dotnet", System = "internal", Units = ["u:billing"] }, "u:billing");
        snapshot.AddUnit(new RuleUnit { Id = "u:billing", Name = "Acme.Billing.Api", Path = "src/Gw/Billing/Acme.Billing.Api.csproj", Kind = "service", Analyzer = "dotnet", Owner = "dotnet:internal.billing" });

        Assert.Equal(new[] { "src/Gw/Config/appsettings.Staging.json", "src/Gw/appsettings.json" },
            snapshot.ElementFiles("dotnet:internal.gateway", "**/appsettings*.json").Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "src/Gw/Billing/Config/appsettings.Staging.json", "src/Gw/Billing/appsettings.json" },
            snapshot.ElementFiles("dotnet:internal.billing", "**/appsettings*.json").Order(StringComparer.Ordinal).ToArray());

        var result = Run("""
            expect(#el("InternalGateway"):files("**/appsettings*.json") == 2, "только свои файлы шлюза")
            expect(#el("Billing"):files("**/appsettings*.json") == 2, "вложенный проект видит свои")
            expect(#files("**/appsettings*.json") == 4, "files() от корня — все")
            """, snapshot);
        Assert.Null(result.Error);
    }

    [Fact]
    public void User_functions_without_return_give_nil_not_void()
    {
        var snapshot = Snap();
        snapshot.Facts.Add(new RuleFact { Kind = "grpc.client", Value = "HistoryService", File = "src/Gw/HistoryClient.cs", Line = 3, Unit = "u:gw", Analyzer = "dotnet", Owner = "dotnet:internal.gateway" });
        snapshot.Facts.Add(new RuleFact { Kind = "grpc.server", Value = "HistoryService", File = "src/History/HistoryGrpc.cs", Line = 7, Unit = "u:history", Analyzer = "dotnet", Owner = "dotnet:internal.history" });

        var result = Run("""
            local keyed = facts.grpc_client:key(function(f) end)
            expect(type(keyed[1].key) == "nil", "key без return — nil")
            expect(keyed:map(function(f) end):count() == 0, "map без return — пусто")
            expect(facts.grpc_client:map(function(f) local x = f.value end):count() == 0, "map с телом без return")
            expect(facts.grpc_client:where(function(f) end):count() == 0, "where(fn) без return — ложь")
            expect(next(facts.grpc_client:group(function(f) end)) == nil, "group без return — пусто")
            expect(#facts.grpc_client:unique(function(f) end) == 0, "unique без return — пусто")
            local r = link { from = facts.grpc_client, to = facts.grpc_server, on = function(f) end }
            expect(r.linked == 0, "link.on без return — без связей")
            r = link { from = facts.grpc_client, to = facts.grpc_server, on_from = function(f) end, on_to = "value" }
            expect(r.linked == 0 and #r.unmatched_to == 1, "on_from без return")
            show(keyed)
            """, snapshot);

        Assert.Null(result.Error);
        Assert.Empty(result.Relations);
    }

    [Fact]
    public void Corrections_apply_to_the_final_model_and_report_empty_unrelate()
    {
        var model = new Tools.C4Gen.Model.C4Model { Title = "Acme" };
        var system = model.AddRoot("internal", "system", "Acme internal");
        var gateway = system.AddChild("gateway", "container", "InternalGateway");
        var history = system.AddChild("history", "container", "History");
        var db = model.AddRoot("postgres", "database", "PostgreSQL");
        model.ResourceIds[db.Fqn] = "postgres";
        model.Relations.Add(new Tools.C4Gen.Model.C4Relation(gateway.Fqn, db.Fqn, "PostgreSQL", Kind: "uses"));
        model.Relations.Add(new Tools.C4Gen.Model.C4Relation(gateway.Fqn, history.Fqn, "proxy", Kind: "proxy"));

        var result = Run("""
            unrelate { from = "*Gateway*", to = "resource:postgres" }
            unrelate { from = "History", to = "*" }
            tag(els "History", "legacy")
            describe("History", "история изменений")
            """, Snap());
        Assert.Null(result.Error);
        var run = new RulesRun(Snap()) { Files = { result } };
        run.ApplyCorrections(model, null);

        var left = Assert.Single(model.Relations);
        Assert.Equal("proxy", left.Kind);
        Assert.Contains("legacy", history.Tags);
        Assert.Equal("история изменений", history.Description);
        Assert.Equal(1, result.Removed["rule.lua:1"]);
        Assert.Contains(run.Warnings(), w => w.Contains("rule.lua:2: unrelate ничего не убрал", StringComparison.Ordinal));
        Assert.Contains("убрано 1", run.Render(), StringComparison.Ordinal);
    }

    [Fact]
    public void Directives_remove_switched_off_contracts_of_other_analyzers()
    {
        var dotnet = new Fragment { Analyzer = new AnalyzerRef { Id = "dotnet" } };
        dotnet.Provides.Add(new ContractProvide { Element = "dotnet:h", Contract = new Contract(WellKnownContracts.GrpcMethod, "History") });
        dotnet.Provides.Add(new ContractProvide { Element = "dotnet:gw", Contract = new Contract(WellKnownContracts.HttpRoute, "* /api/h/**") { Attributes = { ["via"] = "dotnet:h" } } });
        dotnet.Provides.Add(new ContractProvide { Element = "dotnet:p", Contract = new Contract(WellKnownContracts.MessageTopic, "PaymentDomainEvent") });
        dotnet.Provides.Add(new ContractProvide { Element = "dotnet:p", Contract = new Contract(WellKnownContracts.MessageTopic, "PaymentCreated") });
        var node = new Fragment { Analyzer = new AnalyzerRef { Id = "node" } };
        node.Elements.Add(new FragmentElement { Id = "node:portal", Tags = ["frontend"] });
        node.Requires.Add(new ContractRequire { Element = "node:portal", Contract = new Contract(WellKnownContracts.HttpRoute, "GET /api/x") });
        node.Requires.Add(new ContractRequire { Element = "node:portal", Contract = new Contract(WellKnownContracts.HttpRoute, "GET /api/y") { Attributes = { ["spec"] = "x.json" } } });
        var rules = new Fragment { Analyzer = new AnalyzerRef { Id = RuleRunner.AnalyzerId } };
        rules.Requires.Add(new ContractRequire { Element = "dotnet:p", Contract = new Contract(WellKnownContracts.GrpcMethod, "History") });

        var d = new RuleDirectives();
        d.Overrides.UnionWith([RuleDirectives.Grpc, RuleDirectives.Yarp, RuleDirectives.FrontendLiterals]);
        d.DomainMessages.Add("*DomainEvent");
        RuleRunner.ApplyDirectives(d, [dotnet, node, rules]);

        Assert.Equal(new[] { "PaymentCreated" }, dotnet.Provides.Select(p => p.Contract.Key).ToArray());
        Assert.Equal(new[] { "GET /api/y" }, node.Requires.Select(r => r.Contract.Key).ToArray());
        Assert.Single(rules.Requires);
    }

    [Fact]
    public void Facts_query_is_a_valid_rule()
    {
        var snapshot = Snap();
        snapshot.Facts.Add(new RuleFact { Kind = "grpc.client", Value = "History", File = "src/Gw/obj/G.cs", Line = 1, Unit = "u:gw", Analyzer = "dotnet", Owner = "dotnet:internal.gateway" });
        snapshot.Facts.Add(new RuleFact { Kind = "grpc.client", Value = "Audit", File = "src/Gw/A.cs", Line = 2, Unit = "u:gw", Analyzer = "dotnet", Owner = "dotnet:internal.gateway" });

        var query = RuleRunner.FactsQuery("grpc_client", "file_not=**/obj/**;value=A*,\"B\"", 10);
        var result = RuleHost.Run(snapshot, query, TimeSpan.FromSeconds(10));
        Assert.Null(result.Error);
        var text = Assert.Single(result.Output).Text;
        Assert.StartsWith("1", text, StringComparison.Ordinal);
        Assert.Contains("Audit", text, StringComparison.Ordinal);

        var kinds = RuleHost.Run(snapshot, RuleRunner.FactsQuery(null, null, 50), TimeSpan.FromSeconds(10));
        Assert.Contains("grpc.client", Assert.Single(kinds.Output).Text, StringComparison.Ordinal);
        Assert.Throws<C4GenException>(() => RuleRunner.FactsQuery("grpc_client", "nokey", 5));
    }
}

/// <summary>Этап 2.3–2.4: описание API совпадает с prelude, справка и заготовки не расходятся с ним.</summary>
public class RulesApiTests
{
    private static string Repo(params string[] parts)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Tools.C4Gen.slnx"))) return Path.Combine(new[] { dir.FullName }.Concat(parts).ToArray());
        throw new InvalidOperationException("корень репозитория не найден");
    }

    [Fact]
    public void Every_prelude_function_is_described_and_every_description_exists()
    {
        var prelude = File.ReadAllText(Repo("src", "Tools.C4Gen.Core", "Rules", "prelude.lua"));
        var globals = System.Text.RegularExpressions.Regex.Matches(prelude, @"(?m)^function (\w+)\(").Select(m => m.Groups[1].Value);
        var selection = System.Text.RegularExpressions.Regex.Matches(prelude, @"(?m)^function Sel:(\w+)\(").Select(m => "Selection:" + m.Groups[1].Value);
        var inPrelude = globals.Concat(selection).Append("Element:files").Append("Element:facts").Append("Fact:users").Append("Project:users").ToHashSet();
        // Функции проверок регистрирует отдельная песочница. Их примеры выполняются ниже.
        var described = RulesApi.Functions.Where(f => f.Group != "Проверки").Select(RulesApi.KeyOf).ToHashSet();

        Assert.Empty(inPrelude.Except(described));
        Assert.Empty(described.Except(inPrelude));
    }

    [Fact]
    public void Help_mentions_every_function_and_definitions_are_generated()
    {
        var readme = File.ReadAllText(Repo("docs", "rules", "README.md"));
        var help = File.ReadAllText(Repo("src", "Tools.C4Gen.Desktop", "Help", "18-rules.md"));
        foreach (var name in RulesApi.Functions.Select(f => f.Name).Distinct())
        {
            Assert.True(readme.Contains($"`{name}", StringComparison.Ordinal) || readme.Contains($":{name}", StringComparison.Ordinal), $"docs/rules/README.md: нет {name}");
            Assert.True(help.Contains(name, StringComparison.Ordinal), $"Help/18-rules.md: нет {name}");
        }

        var definitions = RulesApi.LuaDefinitions();
        Assert.StartsWith("---@meta c4gen", definitions, StringComparison.Ordinal);
        Assert.Contains("function link(spec) end", definitions, StringComparison.Ordinal);
        Assert.Contains("---@field grpc_client c4gen.Selection", definitions, StringComparison.Ordinal);
        Assert.Contains("---@field where fun(self: c4gen.Selection, spec:", definitions, StringComparison.Ordinal);
        Assert.Contains("| `link(spec)` |", RulesApi.Markdown(), StringComparison.Ordinal);
    }

    [Fact]
    public void Templates_are_the_examples_and_init_writes_editor_files()
    {
        foreach (var name in RuleRunner.Templates)
            Assert.Equal(File.ReadAllText(Repo("docs", "rules", "examples", name + ".lua")), RuleRunner.Template(name, name));
        Assert.Contains("--only mine", RuleRunner.Template(null, "mine"), StringComparison.Ordinal);
        Assert.Throws<C4GenException>(() => RuleRunner.Template("nope", "x"));

        var files = RuleScaffold.Files().ToList();
        Assert.Equal(new[] { "c4gen.d.lua", ".luarc.json", "README.md" }, files.Select(f => f.File).ToArray());
        System.Text.Json.JsonDocument.Parse(files[1].Text).Dispose();

        using var dir = new TempDir();
        dir.Write(".c4gen/rules/c4gen.d.lua", files[0].Text);
        dir.Write(".c4gen/rules/grpc.lua", "-- правило");
        Assert.Equal(".c4gen/rules/grpc.lua", Assert.Single(RuleRunner.FindFiles(new RulesConfig(), dir.Path, dir.Path)).Name);
    }
}

/// <summary>Примеры из справки — рабочие правила: прогоняются на фикстуре Acme с добавками, которых им не хватает.</summary>
public class RulesExamplesTests : IDisposable
{
    private readonly TempDir copy = Fixture.Copy("Acme");

    public void Dispose() => copy.Dispose();

    private EngineResult Run(out RulesRun run)
    {
        RulesRun? captured = null;
        var result = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path], Check = true, NoCache = true, RulesReport = r => captured = r });
        run = captured ?? throw new InvalidOperationException("правила не выполнялись");
        return result;
    }

    private static string Fqn(EngineResult r, string title) => r.Model.AllElements().Single(e => e.Kind == "container" && e.Title == title).Fqn;

    private void AddGrpc(string client = "HistoryService", string server = "HistoryService")
    {
        copy.Write("src/Services/History/Acme.History.Api/HistoryGrpc.cs",
            $"namespace Acme.History.Api;\n\npublic class HistoryGrpcService : {server}.{server}Base\n{{\n}}\n");
        copy.Write("src/Services/Payments/Acme.Payments.Api/HistoryCaller.cs",
            $"namespace Acme.Payments.Api;\n\npublic class HistoryCaller\n{{\n    private readonly {client}.{client}Client client = null!;\n}}\n");
    }

    [Fact]
    public void Examples_run_on_Acme_and_give_their_relations()
    {
        AddGrpc();
        copy.Write("src/Gateways/Acme.InternalGateway/appsettings.json", """
            {
              "ReverseProxyConfiguration": {
                "Clusters": { "history": { "Destinations": { "d1": { "Address": "http://acme-history-api:8080" } } } }
              }
            }
            """);
        copy.Write("frontend/acme-portal/src/api/api-routes.ts", "export const routes = {\n  history: 'api/history/{id}',\n};\n");
        foreach (var file in Directory.EnumerateFiles(Fixture.RepoPath("docs", "rules", "examples"), "*.lua"))
            File.Copy(file, Path.Combine(Directory.CreateDirectory(Path.Combine(copy.Path, ".c4gen", "rules")).FullName, Path.GetFileName(file)));

        var result = Run(out var run);

        Assert.False(run.HasErrors, run.Render());
        bool FromRule(Model.C4Relation r, string rule) => (r.Evidence ?? []).Any(e => e.StartsWith($".c4gen/rules/{rule}:", StringComparison.Ordinal));
        Assert.Contains(result.Model.Relations, r => r.Source == Fqn(result, "Payments") && r.Target == Fqn(result, "History") && r.Kind == "grpc" && FromRule(r, "grpc.lua"));
        Assert.Contains(result.Model.Relations, r => r.Source == Fqn(result, "InternalGateway") && r.Target == Fqn(result, "History") && r.Kind == "proxy" && FromRule(r, "yarp.lua"));
        Assert.Contains(result.Model.Relations, r => r.Source == Fqn(result, "acme-portal") && FromRule(r, "endpoints.lua"));
        var crm = result.Model.AllElements().Single(e => e.Title == "CRM партнёра");
        Assert.Contains(result.Model.Relations, r => r.Source == Fqn(result, "Payments") && r.Target == crm.Fqn);
        Assert.Contains("legacy", result.Model.Find(Fqn(result, "Payments"))!.Tags);
        Assert.Contains(run.Files, f => f.Name.EndsWith("events.lua", StringComparison.Ordinal) && f.Declarations.Count > 0);
        // override "yarp": встроенный разбор маршрутов выключен — внешний шлюз (ocelot) без своих маршрутов
        Assert.DoesNotContain(result.Model.Relations, r => r.Source == Fqn(result, "InternalGateway") && r.Kind == "proxy" && !FromRule(r, "yarp.lua"));
    }

    [Fact]
    public void Override_and_classify_change_the_built_in_relations()
    {
        AddGrpc();
        var baseline = Run(out _);
        Assert.Contains(baseline.Model.Relations, r => r.Kind == "grpc" && r.Source == Fqn(baseline, "Payments"));
        Assert.Contains(baseline.Model.Relations, r => r.Kind == "async" && (r.Title ?? "").Contains("PaymentCreated", StringComparison.Ordinal));

        copy.Write(".c4gen/rules/switches.lua", "override \"grpc\"\nclassify_messages { domain = { \"PaymentCreated\" } }\n");
        var result = Run(out var run);

        // override без своих связей — ошибка (0.7.22), но выключение и classify действуют
        var switches = run.Files.Single(f => f.Name.EndsWith("switches.lua", StringComparison.Ordinal));
        Assert.True(switches.EmptyOverride, run.Render());
        Assert.Contains(result.Diagnostics.Warnings, w => w.Contains("override grpc", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Model.Relations, r => r.Kind == "grpc");
        Assert.DoesNotContain(result.Model.Relations, r => (r.Title ?? "").Contains("PaymentCreated", StringComparison.Ordinal));
        Assert.Contains("override grpc", run.Render(), StringComparison.Ordinal);
    }

    [Fact]
    public void Rules_show_up_in_report_and_diagnose()
    {
        AddGrpc("HistoryApi", "History");
        copy.Write(".c4gen/rules/grpc.lua", "link { from = facts.grpc_client:key(function(f) return (f.value:gsub(\"Api$\", \"\")) end), to = facts.grpc_server, kind = \"grpc\" }\n");
        copy.Write(".c4gen/rules/empty.lua", "link { from = facts.grpc_client, to = facts.message_consume }\n");

        var result = Run(out var run);

        Assert.False(run.HasErrors, run.Render());
        Assert.Contains("## Связи от правил проекта", Output.ReportWriter.Render(result.Model, result.Diagnostics, "Acme", result.Projects.Count), StringComparison.Ordinal);
        var suspects = Diagnose.DiagnosticChecks.Run(result);
        var empty = Assert.Single(suspects, s => s.Code == "DIAG014");
        Assert.Equal(".c4gen/rules/empty.lua", empty.Subject);
    }
}

/// <summary>Вкладка «Правила» в Desktop: список файлов с выключенными, условия панели «Факты», вставка выборки.</summary>
public class RulesDesktopSupportTests
{
    [Fact]
    public void Disabled_rules_are_listed_but_not_run_unless_asked_by_name()
    {
        using var dir = new TempDir();
        dir.Write(".c4gen/rules/grpc.lua", "-- a");
        dir.Write(".c4gen/rules/yarp.lua", "-- b\nscript { enabled = false }");
        dir.Write(".c4gen/rules/old/legacy.lua", "script { enabled = false }");
        var config = new RulesConfig();

        var listed = RuleRunner.ListFiles(config, dir.Path, dir.Path);
        Assert.Equal(new[] { (".c4gen/rules/grpc.lua", false), (".c4gen/rules/old/legacy.lua", true), (".c4gen/rules/yarp.lua", true) },
            listed.Select(f => (f.Name, f.Disabled)).ToArray());
        Assert.Equal(new[] { ".c4gen/rules/grpc.lua" }, RuleRunner.FindFiles(config, dir.Path, dir.Path).Select(f => f.Name).ToArray());
        // проверка одного файла по имени — и выключенного тоже: перед включением
        Assert.Equal(".c4gen/rules/yarp.lua", Assert.Single(RuleRunner.FindFiles(config, dir.Path, dir.Path, only: "yarp")).Name);
        Assert.Equal(".c4gen/rules/old/legacy.lua", Assert.Single(RuleRunner.FindFiles(config, dir.Path, dir.Path, only: "old/legacy")).Name);
    }

    [Fact]
    public void Where_conditions_filter_like_rules_and_become_a_selection()
    {
        var conditions = RuleRunner.ParseWhere("file_not=**/obj/**;value=Policy*,~^Billing");
        string?[] Fields(string value, string file, string key) => key switch { "value" => [value], "file" => [file], _ => [] };

        Assert.True(RuleRunner.Matches(conditions, k => Fields("PolicyService", "src/P/A.cs", k)));
        Assert.True(RuleRunner.Matches(conditions, k => Fields("BillingService", "src/B/A.cs", k)));
        Assert.False(RuleRunner.Matches(conditions, k => Fields("PolicyService", "src/P/obj/G.cs", k)));
        Assert.False(RuleRunner.Matches(conditions, k => Fields("Audit", "src/A.cs", k)));
        Assert.Empty(RuleRunner.ParseWhere("  "));

        Assert.Equal("facts.grpc_client:where { file_not = { \"**/obj/**\" }, value = { \"Policy*\", \"~^Billing\" } }",
            RuleRunner.FactsSnippet("grpc_client", "file_not=**/obj/**;value=Policy*,~^Billing"));
        Assert.Equal("facts[\"node.route\"]", RuleRunner.FactsSnippet("node.route", null));
    }
}

/// <summary>Пример на каждую функцию: есть, выполняется без ошибок на демо-данных Acme и совпадает со справкой.</summary>
public class RulesFunctionExamplesTests : IDisposable
{
    private readonly TempDir dir = new();

    public void Dispose() => dir.Dispose();

    /// <summary>Демо-данные в духе Acme: те имена, на которые ссылаются примеры.</summary>
    private RuleSnapshot Snapshot()
    {
        dir.Write("src/Gateways/Acme.InternalGateway/appsettings.json", """
            {
              // YARP в своей секции
              "ReverseProxyConfiguration": {
                "Clusters": { "history": { "Destinations": { "d1": { "Address": "http://acme-history-api:8080" } } } },
              },
            }
            """);
        dir.Write("src/Services/Payments/Acme.Payments.Api/appsettings.json", """{ "Services": { "History": { "Url": "http://acme-history-api:8080" } } }""");
        dir.Write("frontend/acme-portal/src/api/api-routes.ts", "export const routes = {\n  history: 'api/history/{id}',\n};\n");

        var s = new RuleSnapshot { RootDir = dir.Path };
        void Element(string reference, string id, string title, string kind, string? system, string[] tags, string? unit)
        {
            var e = new RuleElement { Ref = reference, Id = id, Fqn = reference[7..], Title = title, Kind = kind, Analyzer = "dotnet", System = system, Tags = tags.ToList(), Units = unit is null ? new List<string>() : new List<string> { unit } };
            if (unit is null) s.AddElement(e);
            else s.AddElement(e, unit);
        }
        Element("dotnet:internal", "internal", "Acme internal", "system", null, [], null);
        Element("dotnet:external", "external", "Acme external", "system", null, [], null);
        Element("dotnet:internal.payments", "payments", "Payments", "container", "internal", ["webapi"], "u:payments");
        Element("dotnet:internal.history", "history", "History", "container", "internal", ["webapi"], "u:history");
        Element("dotnet:internal.gateway", "gateway", "InternalGateway", "container", "internal", ["gateway"], "u:gateway");
        Element("dotnet:external.portal", "portal", "acme-portal", "container", "external", ["frontend"], "u:portal");

        void Unit(string id, string name, string path, string kind, string? owner, params string[] refs) =>
            s.AddUnit(new RuleUnit { Id = id, Name = name, Path = path, Kind = kind, Analyzer = "dotnet", Owner = owner, Refs = refs.ToList() });
        Unit("u:payments", "Acme.Payments.Api", "src/Services/Payments/Acme.Payments.Api/Acme.Payments.Api.csproj", "service", "dotnet:internal.payments", "u:sdk");
        Unit("u:history", "Acme.History.Api", "src/Services/History/Acme.History.Api/Acme.History.Api.csproj", "service", "dotnet:internal.history");
        Unit("u:gateway", "Acme.InternalGateway", "src/Gateways/Acme.InternalGateway/Acme.InternalGateway.csproj", "gateway", "dotnet:internal.gateway", "u:sdk");
        Unit("u:portal", "acme-portal", "frontend/acme-portal/package.json", "frontend", "dotnet:external.portal");
        Unit("u:sdk", "Acme.Audit.Sdk", "src/Libs/Acme.Audit.Sdk/Acme.Audit.Sdk.csproj", "library", null);

        void Fact(string kind, string value, string file, int line, string unit, string? owner, Dictionary<string, string>? attrs = null) =>
            s.Facts.Add(new RuleFact { Kind = kind, Value = value, File = file, Line = line, Unit = unit, Analyzer = "dotnet", Owner = owner, Attrs = attrs ?? [] });
        Fact("grpc.client", "HistoryService", "src/Services/Payments/Acme.Payments.Api/HistoryCaller.cs", 10, "u:payments", "dotnet:internal.payments");
        Fact("grpc.client", "HistoryServiceClient", "src/Services/Payments/Acme.Payments.Api/obj/Generated.cs", 3, "u:payments", "dotnet:internal.payments");
        Fact("grpc.client", "AuditServiceClient", "src/Libs/Acme.Audit.Sdk/AuditClient.cs", 5, "u:sdk", null);
        Fact("grpc.server", "HistoryService", "src/Services/History/Acme.History.Api/HistoryGrpc.cs", 7, "u:history", "dotnet:internal.history");
        Fact("grpc.server", "AuditService", "src/Services/History/Acme.History.Api/AuditGrpc.cs", 2, "u:history", "dotnet:internal.history");
        Fact("message.publish", "PaymentCreated", "src/Services/Payments/Acme.Payments.Api/Handler.cs", 20, "u:payments", "dotnet:internal.payments");
        Fact("message.consume", "PaymentCreated", "src/Services/History/Acme.History.Api/Consumer.cs", 8, "u:history", "dotnet:internal.history");
        Fact("http.client", "History", "src/Services/Payments/Acme.Payments.Api/appsettings.json", 1, "u:payments", "dotnet:internal.payments",
            new() { ["detail"] = "config:Services:History:Url", ["extra"] = "http://acme-history-api:8080" });
        Fact("openapi.endpoint", "GET /api/history/{id}", "src/Services/History/Acme.History.Api/openapi/history.json", 1, "u:history", "dotnet:internal.history",
            new() { ["method"] = "GET", ["path"] = "/api/history/{id}", ["operationId"] = "GetHistory" });
        s.Relations.Add(new RuleRelation("dotnet:internal.gateway", "dotnet:internal.payments", "http", "payments", false));
        s.HostKeys["history"] = ["dotnet:internal.history"];
        s.HostKeys["payments"] = ["dotnet:internal.payments"];
        s.PrefixTokens.Add("acme");
        return s;
    }

    [Fact]
    public void Every_function_has_an_example()
    {
        Assert.Empty(RulesApi.Names.Except(RulesApi.Examples.Keys));
        Assert.Empty(RulesApi.Examples.Keys.Except(RulesApi.Names));
    }

    public static TheoryData<string> Names()
    {
        var data = new TheoryData<string>();
        foreach (var name in RulesApi.Names) data.Add(name);
        return data;
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void Example_runs_without_errors(string name)
    {
        if (RulesApi.Functions.Any(f => f.Name == name && f.Group == "Проверки"))
        {
            const string folder = ".c4gen/rules/";
            dir.Write(folder + "handler.cs.tpl", "class Handler { {{...body}} }");
            dir.Write(folder + "common.lua", "script{type='library'}");
            var example = RulesApi.Examples[name];
            var code = name == "report" ? "script{type='check'}\n" + example :
                "script{type='template',applies={files='src/*.cs'}}\n" + example +
                (name == "template" ? "" : "\n" + (name == "file"
                    ? RulesApi.Examples["template"].Replace("file \"handler.cs.tpl\"", "structure", StringComparison.Ordinal)
                    : RulesApi.Examples["template"]));
            dir.Write(folder + "example.lua", code);
            dir.Write("src/Order.cs", "class Handler { SaveChangesAsync(); }");
            var issues = Templates.TemplateQuality.Run(Config.C4GenConfig.Default(dir.Path), dir.Path, null,
                [], [], out _, default, Snapshot, analyze: true);
            Assert.Single(issues);
            return;
        }
        var result = RuleHost.Run(Snapshot(), new RuleFile($"{name.Replace(':', '-')}.lua", RulesApi.Examples[name]), TimeSpan.FromSeconds(10));
        Assert.True(result.Error is null, $"{name}: {result.Error}");
        if (name is "override" or "classify_messages")
        {
            // объявления собирает первый проход
            var declared = RuleHost.Run(new RuleSnapshot(), new RuleFile(name + ".lua", RulesApi.Examples[name]), new RuleLimits(), declare: true);
            Assert.Null(declared.Error);
            Assert.True(declared.Overrides.Count + declared.DomainMessages.Count > 0, $"{name}: объявление не собрано");
            return;
        }
        Assert.True(result.Produced || result.Output.Count > 0 || result.Links.Count > 0, $"{name}: пример ничего не показал и не сделал");
    }

    [Fact]
    public void Examples_are_in_the_help_and_editor_hints()
    {
        static string Normalize(string text) => text.Replace("\r\n", "\n");
        var docs = Normalize(File.ReadAllText(Fixture.RepoPath("docs", "rules", "functions.md")));
        var help = Normalize(File.ReadAllText(Fixture.RepoPath("src", "Tools.C4Gen.Desktop", "Help", "19-rules-functions.md")));
        foreach (var (name, example) in RulesApi.Examples)
        {
            Assert.True(docs.Contains(Normalize(example), StringComparison.Ordinal), $"docs/rules/functions.md: нет примера {name}");
            Assert.True(help.Contains(Normalize(example), StringComparison.Ordinal), $"Help/19-rules-functions.md: нет примера {name}");
        }
        Assert.Contains("---Пример:", RulesApi.LuaDefinitions(), StringComparison.Ordinal);
        Assert.Contains("```lua", RulesApi.Reference(), StringComparison.Ordinal);
    }
}
