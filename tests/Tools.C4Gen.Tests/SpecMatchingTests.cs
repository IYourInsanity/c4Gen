using Tools.C4Gen.Analysis;
using Tools.C4Gen.Analyzer.Node;
using Tools.C4Gen.Config;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;

namespace Tools.C4Gen.Tests;

/// <summary>v28: YARP в секции с любым именем, слабые требования (строки фронта ↔ OpenAPI), via-предпочтение, слияние ресурсов.</summary>
public class SpecMatchingTests
{
    [Fact]
    public void Yarp_is_found_by_shape_not_by_section_name()
    {
        using var dir = new TempDir();
        dir.Write("appsettings.json", """
            { "ReverseProxyConfiguration": {
                "Routes": [ { "RouteId": "policy", "ClusterId": "policy", "Match": { "Path": "/api/policy/{**rest}" } } ],
                "Clusters": [ { "ClusterId": "policy", "Destinations": { "d1": { "Address": "http://policy-api:8080" } } } ] },
              "Routes": { "NotYarp": "x" } }
            """);
        var project = dir.Project("Acme.Gateway");
        GatewayConfigScanner.Scan(project, ["appsettings*.json"]);

        var route = Assert.Single(project.GatewayRoutes);
        Assert.Equal("policy", route.ClusterId);
        Assert.Contains("http://policy-api:8080", project.GatewayClusters["policy"]);
    }

    private static Fragment Provider(string analyzer, string element, params (string Key, string? Via)[] keys) => new()
    {
        Analyzer = new AnalyzerRef { Id = analyzer, Version = "1" },
        Elements = [new FragmentElement { Id = element, Title = element }],
        Provides = keys.Select(k =>
        {
            var contract = new Contract(WellKnownContracts.HttpRoute, k.Key);
            if (k.Via is not null) contract.Attributes[ContractAttributes.Via] = k.Via;
            return new ContractProvide { Element = element, Contract = contract };
        }).ToList(),
    };

    private static Fragment Front(params (string Key, bool Weak)[] keys) => new()
    {
        Analyzer = new AnalyzerRef { Id = "node", Version = "1" },
        Elements = [new FragmentElement { Id = "node:portal", Title = "portal" }],
        Requires = keys.Select(k =>
        {
            var contract = new Contract(WellKnownContracts.HttpRoute, k.Key);
            if (k.Weak) contract.Attributes[ContractAttributes.Weak] = "true";
            return new ContractRequire { Element = "node:portal", Contract = contract, Relation = "http" };
        }).ToList(),
    };

    [Fact]
    public void Weak_literals_match_only_concrete_operations()
    {
        var fragments = new List<Fragment>
        {
            Provider("dotnet", "dotnet:policy", ("GET /api/policy/{}", null), ("POST /api/policy/{}/sign", null)),
            Provider("dotnet", "dotnet:gateway", ("* /api/policy/**", "dotnet:policy")),
            Front(
                ("* /portal/api/policy/{}", true),   // базовый путь шлюза перед путём спеки
                ("* /policies/{}", true),            // путь роутера фронта: один литеральный сегмент
                ("* /api/unknown/thing", true),      // под ** шлюза, но конкретной операции нет
                ("GET /api/reports/monthly", false)), // обычный вызов без пары — как раньше
        };
        var result = ContractMatcher.Match(fragments);

        var link = Assert.Single(result.Links);
        Assert.Equal("dotnet:policy", link.To);
        Assert.Equal(2, result.WeakDropped.Count);
        Assert.Equal("GET /api/reports/monthly", Assert.Single(result.Unmatched).Require.Contract.Key);
    }

    [Fact]
    public void Weak_substitution_does_not_match_a_literal_and_ambiguity_is_dropped()
    {
        var fragments = new List<Fragment>
        {
            Provider("dotnet", "dotnet:payments", ("POST /api/payments/create", null), ("GET /api/payments/{}", null)),
            Provider("dotnet", "dotnet:policy", ("POST /api/policy/create", null), ("GET /api/v1/policy/list", null)),
            Provider("dotnet", "dotnet:claims", ("GET /api/claims/{}", null), ("GET /api/docs/{}", null)),
            Provider("dotnet", "dotnet:files", ("GET /api/docs/{}", null)),
            Front(
                ("* /api/{}/create", true),        // подстановка ≠ литерал: ни payments, ни policy
                ("* /api/v1/{}", true),            // значимых сегментов нет
                ("* /api/docs/{}", true),          // два сервиса с одинаковой операцией — не угадываем
                ("* /payments/{}", true),          // baseURL = /api: строка короче на незначимый сегмент
                ("* /policy/list", true)),         // baseURL = /api/v1
        };
        var result = ContractMatcher.Match(fragments);

        Assert.Equal(new[] { "dotnet:payments", "dotnet:policy" }, result.Links.Select(l => l.To).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(3, result.WeakDropped.Count);
        var docs = Assert.Single(result.WeakDropped, d => d.Require.Contract.Key == "* /api/docs/{}");
        Assert.Equal(new[] { "dotnet:claims", "dotnet:files" }, docs.Candidates.Order(StringComparer.Ordinal).ToArray());
        Assert.Empty(result.WeakDropped.Single(d => d.Require.Contract.Key == "* /api/{}/create").Candidates);
    }

    [Theory]
    [InlineData("api", false)]
    [InlineData("v2", false)]
    [InlineData("Internal", false)]
    [InlineData("{}", false)]
    [InlineData("vault", true)]
    [InlineData("policy", true)]
    public void Significant_segments(string segment, bool expected) => Assert.Equal(expected, ContractMatcher.IsSignificant(segment));

    [Fact]
    public void Gateway_operation_with_via_yields_to_the_service_itself()
    {
        var fragments = new List<Fragment>
        {
            Provider("dotnet", "dotnet:policy", ("GET /api/policy/list", null)),
            Provider("dotnet", "dotnet:gateway", ("GET /api/policy/list", "dotnet:policy")),
            Front(("GET /api/policy/list", false)),
        };
        var link = Assert.Single(ContractMatcher.Match(fragments).Links);
        Assert.Equal("dotnet:policy", link.To);
        Assert.False(link.Ambiguous);
    }

    [Theory]
    [InlineData("/api/policy/list", "/api/policy/list", false)]
    [InlineData("policy/list", "/policy/list", true)]
    [InlineData("${BASE}policy/${id}/documents?full=1", "/policy/{x}/documents", true)]
    [InlineData("application/json", null, false)]
    [InlineData("policy", null, false)]
    [InlineData("./policy/list", null, false)]
    [InlineData("img/logo.svg", null, false)]
    public void Catalog_paths_may_omit_the_leading_slash(string raw, string? expected, bool relative)
    {
        Assert.Equal(expected, ApiPath.NormalizeCatalog(raw, out var isRelative));
        Assert.Equal(relative, isRelative);
    }

    [Fact]
    public void Relative_catalog_entries_are_weak_calls()
    {
        var js = JsText.FromCode("""
            export const endpoints = {
              policyList: 'policy/list',
              payment: '/api/payments/create',
            };
            """);
        var calls = CallScanner.Catalog(js, "src/shared/endpoints.ts");
        Assert.True(calls.Single(c => c.Title == "policyList").Weak);
        Assert.False(calls.Single(c => c.Title == "payment").Weak);
        Assert.Equal("/policy/list", calls.Single(c => c.Title == "policyList").Target);
    }

    [Fact]
    public void Literals_skip_imports_assets_and_short_paths()
    {
        var js = JsText.FromCode("""
            import { x } from '/src/api/client';
            const a = require('/lib/util/thing');
            const logo = '/assets/img/logo.svg';
            const route = '/policies';
            const url = `${API}/api/policy/${id}/documents`;
            const other = "/api/claims/list?page=1";
            """);
        var targets = CallScanner.Literals(js, "a.ts").Select(c => c.Target).ToList();
        Assert.Equal(new[] { "/api/policy/{x}/documents", "/api/claims/list" }, targets);
    }

    [Fact]
    public void Config_resource_of_the_same_technology_replaces_the_builtin()
    {
        var warnings = new List<string>();
        var user = new List<ResourceConfig>
        {
            new() { Id = "redis_resource", Kind = "cache", Title = "Redis", Technology = "redis", Match = new MatchConfig { Sections = ["CacheConfiguration"] } },
            new() { Id = "elastic_search_resource", Kind = "search", Title = "Elastic", Technology = "elastic" },
            new() { Id = "grafana_resource", Kind = "external", Title = "Grafana", Technology = "grafana" },
        };
        foreach (var u in user) u.Normalize();
        var resources = ResourceCatalog.Build(user, warnings);

        Assert.DoesNotContain(resources, r => r.Id == "redis");
        Assert.DoesNotContain(resources, r => r.Id == "elasticsearch");
        var redis = Assert.Single(resources, r => r.Id == "redis_resource");
        Assert.Contains("StackExchange.Redis", redis.Match.Packages);
        Assert.Contains("CacheConfiguration", redis.Match.Sections);
        Assert.Contains(resources, r => r.Id == "grafana_resource");
        Assert.Equal(2, warnings.Count(w => w.Contains("объединён", StringComparison.Ordinal)));
    }
}
