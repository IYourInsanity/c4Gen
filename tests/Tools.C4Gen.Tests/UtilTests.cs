using Tools.C4Gen.Util;

namespace Tools.C4Gen.Tests;

public class NamingTests
{
    private static readonly IReadOnlySet<string> Acme = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "acme" };

    [Theory]
    [InlineData("acme-history-api", "history")]
    [InlineData("payments", "payments")]
    [InlineData("acme-payment-gateway-svc", "paymentgateway")]
    [InlineData("api", "")]
    public void HostKey_drops_prefixes_and_service_words(string label, string expected) =>
        Assert.Equal(expected, Naming.HostKey(label, Acme));

    [Fact]
    public void TokenKey_ignores_word_order() =>
        Assert.Equal(Naming.TokenKey("InternalGateway", Acme), Naming.TokenKey("Gateway.Internal", Acme));

    [Theory]
    [InlineData("http://acme-history-api:8080/x", "acme-history-api")]
    [InlineData("https://scoring.partner.example/api", "scoring")]
    [InlineData("http://localhost:5000", null)]
    [InlineData("http://10.0.0.1:80", null)]
    [InlineData("payments:443", "payments")]
    public void HostLabel_takes_first_dns_label(string url, string? expected) =>
        Assert.Equal(expected, Naming.HostLabel(url));

    [Fact]
    public void HostName_keeps_localhost() => Assert.Equal("localhost", Naming.HostName("http://localhost:5000/api"));

    [Theory]
    [InlineData("IHistoryApi", "History")]
    [InlineData("PaymentGatewayClient", "PaymentGateway")]
    [InlineData("Acme.Clients.IScoringHttpClient", "Scoring")]
    [InlineData("AccessSettings.ConnectionName", "Access")]
    public void ClientBaseName_strips_interface_and_suffixes(string name, string expected) =>
        Assert.Equal(expected, Naming.ClientBaseName(name));

    [Fact]
    public void AutoPrefix_uses_largest_group() =>
        Assert.Equal("Acme.", Naming.AutoPrefix(["Acme.Payments.Api", "Acme.History.Api", "Tools.Migrator"]));

    [Fact]
    public void StripSuffixes_prefers_longest() =>
        Assert.Equal("Acme.Payments", Naming.StripSuffixes("Acme.Payments.WebApi", [".Api", ".WebApi"]));
}

public class IdsAndGlobTests
{
    [Theory]
    [InlineData("PaymentGateway", "payment_gateway")]
    [InlineData("acme-portal", "acme_portal")]
    [InlineData("Variant", "variant_")]
    [InlineData("node", "node")]
    [InlineData("1C", "n1_c")]
    public void ToId_is_valid_likec4_identifier(string raw, string expected) => Assert.Equal(expected, Ids.ToId(raw));

    [Fact]
    public void Unique_appends_counter()
    {
        var used = new HashSet<string>();
        Assert.Equal("a", Ids.Unique("a", used));
        Assert.Equal("a_2", Ids.Unique("a", used));
    }

    [Theory]
    [InlineData("Acme.Payments.Api", "Acme.*", true)]
    [InlineData("acme.payments.api", "ACME.*.API", true)]
    [InlineData("Acme.Payments", "*.Api", false)]
    [InlineData("scoring.partner.example", "*.partner.example", true)]
    public void Glob_is_case_insensitive(string text, string pattern, bool expected) => Assert.Equal(expected, Glob.IsMatch(text, pattern));
}

public class PathsTests
{
    [Fact]
    public void ExpandGlob_supports_double_star_and_relative_parents()
    {
        using var dir = new TempDir();
        dir.Write("repo/front/src/api/endpoints.ts", "");
        dir.Write("repo/front/src/api/nested/more.ts", "");
        dir.Write("repo/front/node_modules/x/endpoints.ts", "");
        dir.Write("other/Frontend.Admin/package.json", "{}");

        var baseDir = Path.Combine(dir.Path, "repo", "front");
        var files = Paths.ExpandGlob(baseDir, "src/**/*.ts").Select(Path.GetFileName).ToList();
        Assert.Equal(["endpoints.ts", "more.ts"], files.Order());

        var all = Paths.ExpandGlob(baseDir, "**/endpoints*.ts");
        Assert.DoesNotContain(all, f => f.Contains("node_modules"));

        var parents = Paths.ExpandGlob(baseDir, "../../other/Frontend*");
        Assert.Single(parents);
    }
}
