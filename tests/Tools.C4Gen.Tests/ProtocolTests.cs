using System.Text;
using System.Text.Json.Nodes;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Tests;

/// <summary>Примеры протокола из docs/protocol/examples — ищутся вверх от папки сборки тестов.</summary>
internal static class ProtocolExamples
{
    public static string Dir
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                var candidate = Path.Combine(dir.FullName, "docs", "protocol", "examples");
                if (Directory.Exists(candidate)) return candidate;
            }
            throw new DirectoryNotFoundException("docs/protocol/examples не найдены");
        }
    }

    public static Fragment Fragment(string relative) => ProtocolJson.ReadFragmentFile(Path.Combine(Dir, relative));
    public static AnalyzerManifest Manifest(string id) => ProtocolJson.ReadManifestFile(Path.Combine(Dir, "manifests", $"{id}.c4gen-analyzer.json"));
}

public class ContractKeyTests
{
    [Theory]
    [InlineData("get", "/api/payments/{id}", "GET /api/payments/{}")]
    [InlineData(null, "${API}/api/payments/${id}", "* /api/payments/{}")]
    [InlineData("POST", "https://host:8080/api/x/?q=1", "POST /api/x")]
    [InlineData("*", "/api/history/{**catch-all}", "* /api/history/**")]
    [InlineData("GET", "/users/:id/orders", "GET /users/{}/orders")]
    [InlineData("GET", "/api/items/{id:int}", "GET /api/items/{}")]
    public void Http_route_normalization(string? method, string path, string expected) =>
        Assert.Equal(expected, ContractKeys.HttpRoute(method, path));

    [Fact]
    public void Specific_route_beats_gateway_prefix()
    {
        var gateway = ContractKeys.MatchHttp("POST /api/payments/create", "* /api/payments/**");
        var spec = ContractKeys.MatchHttp("POST /api/payments/create", "POST /api/payments/create");
        Assert.NotNull(gateway);
        Assert.NotNull(spec);
        Assert.True(spec > gateway);
    }

    [Theory]
    [InlineData("GET /api/payments/{}", "GET /api/payments/42", true)]
    [InlineData("GET /api/payments", "POST /api/payments", false)]
    [InlineData("GET /api/payments/1/items", "* /api/payments/{}", false)]
    [InlineData("* /api/history/**", "* /api/history/**", true)]
    [InlineData("GET /api/history/entries", "* /api/history/**", true)]
    [InlineData("GET /api", "* /api/**", true)]
    [InlineData("GET /api/reports/monthly", "* /api/payments/**", false)]
    public void Path_template_matching(string required, string provided, bool matches) =>
        Assert.Equal(matches, ContractKeys.MatchHttp(required, provided) is not null);

    [Fact]
    public void Glob_and_exact()
    {
        Assert.NotNull(ContractKeys.Match(MatchModes.Glob, "Acme.Payments.Created", "Acme.Payments.*"));
        Assert.Null(ContractKeys.Match(MatchModes.Exact, "paymentcreated", "PaymentCreated"));
        Assert.NotNull(ContractKeys.Match(MatchModes.CaseInsensitive, "paymentcreated", "PaymentCreated"));
    }
}

public class FragmentValidatorTests
{
    [Theory]
    [InlineData("acme/dotnet.fragment.json", "dotnet")]
    [InlineData("acme/node.fragment.json", "node")]
    [InlineData("factorio/modpack.fragment.json", "factorio")]
    public void Examples_are_valid(string file, string analyzer)
    {
        var manifest = ProtocolExamples.Manifest(analyzer);
        Assert.Empty(FragmentValidator.Validate(manifest));
        var issues = FragmentValidator.Validate(ProtocolExamples.Fragment(file), manifest);
        Assert.DoesNotContain(issues, i => i.IsError);
    }

    [Fact]
    public void Broken_fragment_is_reported()
    {
        var f = new Fragment { Analyzer = new AnalyzerRef { Id = "demo", Version = "1" } };
        f.Elements.Add(new FragmentElement { Id = "demo:a", Title = "A", Parent = "demo:b" });
        f.Elements.Add(new FragmentElement { Id = "demo:b", Title = "B", Parent = "demo:a" });
        f.Elements.Add(new FragmentElement { Id = "demo:a", Title = "A2", C4 = "planet" });
        f.Relations.Add(new FragmentRelation { From = "demo:a", To = "demo:missing", Kind = "http" });
        f.Findings.Add(new FragmentFinding { RuleId = "X1", Severity = "Fatal", Message = "m", Subject = "s" });

        var errors = FragmentValidator.Validate(f).Where(i => i.IsError).Select(i => i.Path + ": " + i.Message).ToList();

        Assert.Contains(errors, e => e.StartsWith("elements[2].id") && e.Contains("повтор"));
        Assert.Contains(errors, e => e.StartsWith("elements[2].c4"));
        Assert.Contains(errors, e => e.Contains("цикл вложенности"));
        Assert.Contains(errors, e => e.StartsWith("relations[0].to"));
        Assert.Contains(errors, e => e.StartsWith("findings[0].severity"));
        Assert.Contains(errors, e => e.StartsWith("findings[0].key"));
    }

    [Fact]
    public void Round_trip_keeps_contracts()
    {
        var original = ProtocolExamples.Fragment("acme/dotnet.fragment.json");
        var copy = ProtocolJson.ReadFragment(ProtocolJson.Write(original));
        Assert.Equal(original.Provides.Count, copy.Provides.Count);
        Assert.Equal("dotnet:payments", copy.Provides[0].Contract.Attribute("via"));
        Assert.Equal(original.Units.SelectMany(u => u.DependsOn).Count(), copy.Units.SelectMany(u => u.DependsOn).Count());
    }

    [Fact]
    public void Schemas_are_embedded()
    {
        Assert.Contains("fragment v1", ProtocolSchemas.Fragment);
        Assert.Contains("analyzer manifest v1", ProtocolSchemas.Manifest);
    }
}

public class ContractMatcherTests
{
    private static MatchResult Acme() => ContractMatcher.Match(
        [ProtocolExamples.Fragment("acme/dotnet.fragment.json"), ProtocolExamples.Fragment("acme/node.fragment.json")],
        [ProtocolExamples.Manifest("dotnet"), ProtocolExamples.Manifest("node")]);

    [Fact]
    public void Frontend_calls_go_to_gateways_across_analyzers()
    {
        var links = Acme().Merged().ToList();

        var external = Assert.Single(links, l => l.From == "node:acme-portal" && l.To == "dotnet:externalgateway");
        Assert.Equal("http", external.Relation);
        Assert.Equal("dotnet:payments", external.Via);
        Assert.Contains("createPayment", external.Title);
        Assert.Contains("payment", external.Title);

        var history = Assert.Single(links, l => l.From == "node:acme-portal" && l.To == "dotnet:internalgateway");
        Assert.Equal("dotnet:history", history.Via);
    }

    [Fact]
    public void Events_point_from_publisher_to_subscriber()
    {
        var link = Assert.Single(Acme().Links, l => l.Contract.Kind == WellKnownContracts.MessageTopic);
        Assert.Equal("dotnet:payments", link.From);
        Assert.Equal("dotnet:history", link.To);
        Assert.Equal("async", link.Relation);
        Assert.Contains(link.Evidence, e => e.File.EndsWith("CreatePaymentHandler.cs"));
        Assert.Contains(link.Evidence, e => e.File.EndsWith("PaymentCreatedHandler.cs"));
    }

    [Fact]
    public void Unknown_call_is_unmatched()
    {
        var unmatched = Assert.Single(Acme().Unmatched);
        Assert.Equal("GET /api/reports/monthly", unmatched.Require.Contract.Key);
    }

    [Fact]
    public void Ambiguity_modes()
    {
        Fragment Provider(string id, string key) => new()
        {
            Analyzer = new AnalyzerRef { Id = "a", Version = "1" },
            Elements = [new FragmentElement { Id = id, Title = id }],
            Provides = [new ContractProvide { Element = id, Contract = new Contract("rpc", key) }],
        };
        var caller = new Fragment
        {
            Analyzer = new AnalyzerRef { Id = "b", Version = "1" },
            Elements = [new FragmentElement { Id = "b:caller", Title = "caller" }],
            Requires = [new ContractRequire { Element = "b:caller", Contract = new Contract("rpc", "Svc.Do"), Relation = "call" }],
        };
        var fragments = new List<Fragment> { Provider("a:one", "Svc.Do"), Provider("a:two", "Svc.Do"), caller };

        ContractKind Kind(string ambiguity) => new() { Id = "rpc", Match = MatchModes.Exact, Ambiguity = ambiguity };
        AnalyzerManifest With(string ambiguity) => new() { Id = "a", ContractKinds = [Kind(ambiguity)] };

        var inferred = ContractMatcher.Match(fragments, [With(AmbiguityModes.Inferred)]);
        Assert.Equal(2, inferred.Links.Count);
        Assert.All(inferred.Links, l => Assert.True(l.Inferred && l.Ambiguous));

        var skip = ContractMatcher.Match(fragments, [With(AmbiguityModes.Skip)]);
        Assert.Empty(skip.Links);
        Assert.Equal(["a:one", "a:two"], Assert.Single(skip.Unmatched).Candidates.Order(StringComparer.Ordinal));

        var all = ContractMatcher.Match(fragments, [With(AmbiguityModes.All)]);
        Assert.Equal(2, all.Links.Count);
        Assert.All(all.Links, l => Assert.False(l.Ambiguous));
    }

    [Fact]
    public void Unsubscribed_event_is_reported()
    {
        var factorio = ContractMatcher.Match([ProtocolExamples.Fragment("factorio/modpack.fragment.json")], [ProtocolExamples.Manifest("factorio")]);
        var unused = Assert.Single(factorio.Unused);
        Assert.Equal("logistics-crate-filled", unused.Provide.Contract.Key);
    }
}

public class TransportTests
{
    private sealed class FakeAnalyzer : IAnalyzer
    {
        public AnalyzerRef Info { get; } = new() { Id = "fake", Version = "0.0.1" };
        public AnalyzerContext? Context { get; private set; }

        public Task InitializeAsync(AnalyzerContext context, CancellationToken ct)
        {
            Context = context;
            return Task.CompletedTask;
        }

        public Task<string?> FingerprintAsync(CancellationToken ct) => Task.FromResult<string?>("fp-1");

        public Task<Fragment> AnalyzeAsync(AnalyzeOptions options, IProgress<AnalyzerProgress> progress, CancellationToken ct)
        {
            progress.Report(new AnalyzerProgress("scan", "one", 1, 1));
            var fragment = new Fragment { Units = [new FragmentUnit { Id = "fake:u", Name = "u", Kind = "service", Path = "u.proj" }] };
            return Task.FromResult(fragment);
        }
    }

    [Fact]
    public async Task Stdio_conversation()
    {
        var requests = string.Join("\n",
            """{"id":"1","cmd":"initialize","protocol":"1","root":"/repo","config":{"solutions":["*.slnx"]}}""",
            """{"id":"2","cmd":"fingerprint"}""",
            """{"id":"3","cmd":"analyze"}""",
            """{"id":"4","cmd":"bogus"}""",
            """{"cmd":"shutdown"}""") + "\n";
        var analyzer = new FakeAnalyzer();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(requests));
        using var output = new MemoryStream();

        var code = await AnalyzerHost.RunStdioAsync(analyzer, input, output);

        Assert.Equal(0, code);
        Assert.Equal("/repo", analyzer.Context!.Root);
        Assert.Equal("*.slnx", analyzer.Context.Config["solutions"]![0]!.GetValue<string>());

        var replies = Encoding.UTF8.GetString(output.ToArray())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject())
            .ToList();
        Assert.Contains(replies, r => r["type"]!.GetValue<string>() == "initialized");
        Assert.Contains(replies, r => r["type"]!.GetValue<string>() == "fingerprint" && r["value"]!.GetValue<string>() == "fp-1");
        Assert.Contains(replies, r => r["type"]!.GetValue<string>() == "progress" && r["id"]!.GetValue<string>() == "3");
        var fragment = Assert.Single(replies, r => r["type"]!.GetValue<string>() == "fragment");
        Assert.Equal("fake", fragment["fragment"]!["analyzer"]!["id"]!.GetValue<string>());
        Assert.Contains(replies, r => r["type"]!.GetValue<string>() == "error" && r["id"]!.GetValue<string>() == "4");
    }
}
