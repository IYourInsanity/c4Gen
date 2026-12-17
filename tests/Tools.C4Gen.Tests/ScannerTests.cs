using Tools.C4Gen.Analysis;
using Tools.C4Gen.Config;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Tests;

public class AppSettingsScannerTests
{
    private static readonly HttpConfigTemplate Template = new()
    {
        Section = "ExternalHttp:Routes:*", Address = "Address", Disabled = "IsDisabled", IdentityProvider = "Security:IdentityProviderAddress",
    };

    [Fact]
    public void Template_yields_http_targets_and_token_clients_and_skips_disabled()
    {
        using var dir = new TempDir();
        dir.Write("appsettings.json", """
            {
              "Logging": {},
              "ExternalHttp": { "Routes": {
                "Scoring": { "Address": "https://scoring.partner.example/api", "Security": { "IdentityProviderAddress": "https://sso.local/realms/acme" } },
                "Legacy": { "Address": "https://legacy.example", "IsDisabled": true }
              } },
              "History": { "BaseUrl": "http://acme-history-api:8080" }
            }
            """);
        var project = dir.Project("Acme.Payments.Api");
        AppSettingsScanner.Scan(project, ["appsettings*.json"], [Template]);

        var http = project.Facts.Where(f => f.Kind == FactKind.HttpClient).ToList();
        Assert.Contains(http, f => f.Value == "Scoring" && f.Extra == "https://scoring.partner.example/api");
        Assert.Contains(http, f => f.Value == "History" && f.Extra == "http://acme-history-api:8080");
        Assert.DoesNotContain(http, f => f.Value == "Legacy");
        Assert.DoesNotContain(project.Facts, f => f.Value.Contains("legacy"));
        Assert.Contains(project.Facts, f => f.Kind == FactKind.TokenClient && f.Value == "https://sso.local/realms/acme");
        Assert.Contains(project.Facts, f => f.Kind == FactKind.Section && f.Value == "ExternalHttp");
        Assert.DoesNotContain(project.Facts, f => f.Kind == FactKind.Section && f.Value == "Logging");
    }

    [Fact]
    public void Addresses_in_grpc_sections_are_grpc_clients()
    {
        using var dir = new TempDir();
        dir.Write("appsettings.json", """
            {
              "Grpc": { "Policy": { "Address": "http://policy-api:5001" } },
              "Services": { "Billing": { "GrpcUrl": "http://billing-api:5001" } },
              "History": { "BaseUrl": "http://acme-history-api:8080" }
            }
            """);
        var project = dir.Project("Acme.Payments.Api");
        AppSettingsScanner.Scan(project, ["appsettings*.json"], []);

        var http = project.Facts.Where(f => f.Kind == FactKind.HttpClient).ToList();
        Assert.Contains(http, f => f.Value == "Policy" && f.Detail == "grpc:Grpc:Policy:Address");
        Assert.Contains(http, f => f.Value == "Billing" && f.Detail == "grpc:Services:Billing:GrpcUrl");
        Assert.Contains(http, f => f.Value == "History" && f.Detail == "config:History:BaseUrl");
    }

    [Theory]
    [InlineData("Grpc:Policy:Address", true)]
    [InlineData("GrpcClients:Policy:Url", true)]
    [InlineData("History:BaseUrl", false)]
    public void Grpc_paths(string path, bool expected) => Assert.Equal(expected, AppSettingsScanner.IsGrpcPath(path));

    [Theory]
    [InlineData("appsettings.json", "base")]
    [InlineData("appsettings.Staging.Kube.json", "Staging.Kube")]
    public void EnvironmentOf(string file, string expected) => Assert.Equal(expected, AppSettingsScanner.EnvironmentOf(file));
}

public class GatewayConfigScannerTests
{
    [Fact]
    public void Reads_yarp_routes_and_clusters()
    {
        using var dir = new TempDir();
        dir.Write("appsettings.json", """
            { "ReverseProxy": {
                "Routes": { "history-route": { "ClusterId": "history", "Match": { "Path": "/api/history/{**catch-all}" } } },
                "Clusters": { "history": { "Destinations": { "d1": { "Address": "http://acme-history-api:8080" } } } } } }
            """);
        var project = dir.Project("Acme.InternalGateway");
        GatewayConfigScanner.Scan(project, ["appsettings*.json"]);

        var route = Assert.Single(project.GatewayRoutes);
        Assert.Equal("history", route.ClusterId);
        Assert.Equal("/api/history/{**catch-all}", route.Path);
        Assert.Contains("http://acme-history-api:8080", project.GatewayClusters["history"]);
    }

    [Fact]
    public void Reads_ocelot_routes_with_service_name()
    {
        using var dir = new TempDir();
        dir.Write("ocelot.json", """
            { "Routes": [ { "UpstreamPathTemplate": "/pay/{x}", "DownstreamPathTemplate": "/api/payments/{x}", "ServiceName": "payments" } ] }
            """);
        var project = dir.Project("Acme.ExternalGateway");
        GatewayConfigScanner.Scan(project, ["ocelot*.json"]);

        var route = Assert.Single(project.GatewayRoutes);
        Assert.Equal("payments", route.ClusterId);
        Assert.Equal("/pay/{x}", route.UpstreamPath);
        Assert.Equal("/api/payments/{x}", route.Path);
        Assert.Equal("Ocelot", route.Source);
    }
}

public class FrontendEndpointScannerTests
{
    [Theory]
    [InlineData("/api/payments", "/api/payments")]
    [InlineData("${API_URL}/api/payments/${id}", "/api/payments/{x}")]
    [InlineData("/api/search?q=1", "/api/search")]
    [InlineData("https://api.example.com/v1/x", "https://api.example.com/v1/x")]
    [InlineData("/assets/logo.svg", null)]
    [InlineData("application/json", null)]
    [InlineData("/", null)]
    [InlineData("Hello world", null)]
    public void Normalize(string raw, string? expected) => Assert.Equal(expected, FrontendEndpointScanner.Normalize(raw));

    [Fact]
    public void Scans_only_endpoint_files_with_line_numbers()
    {
        using var dir = new TempDir();
        dir.Write("src/api/endpoints.ts", "export const e = {\n  pay: '/api/payments',\n  one: (id) => `${BASE}/api/payments/${id}`,\n};\n");
        dir.Write("src/components/Button.tsx", "const x = '/api/should-not-be-read';");
        var front = new ProjectInfo { Name = "portal", FullPath = Path.Combine(dir.Path, "package.json"), Kind = ProjectKind.Spa, IsFrontend = true };

        FrontendEndpointScanner.Scan(front, ["src/api/**/*.ts"]);

        Assert.Equal(["/api/payments", "/api/payments/{x}"], front.Facts.Select(f => f.Value).Order());
        Assert.Equal(2, front.Facts.Single(f => f.Value == "/api/payments").Line);
    }
}

public class SourceScannerTests
{
    private static SourceScanner Scanner(params string[] markers) => new(new ScanOptions(
        new HashSet<string> { "Publish", "PublishAsync", "Send" },
        new HashSet<string> { "Handle", "HandleAsync", "Consume" },
        new HashSet<string> { "AddHttpClient", "AddRefitClient" },
        markers.ToHashSet()));

    [Fact]
    public void Finds_db_contexts_http_clients_and_type_markers()
    {
        using var dir = new TempDir();
        var file = dir.Write("Setup.cs", """
            public sealed class PaymentsDbContext(DbContextOptions o) : DbContext(o);
            public static class Setup
            {
                public static void Add(IServiceCollection services)
                {
                    services.AddHttpClient<IHistoryApi, HistoryApi>();
                    services.AddRefitClient<IScoringApi>();
                    var ds = new NpgsqlDataSourceBuilder("x");
                }
            }
            """);
        var project = dir.Project("Acme.Payments.Api", ProjectKind.WebApi, file);
        Scanner("NpgsqlDataSourceBuilder").Scan(project);

        Assert.Contains(project.Facts, f => f.Kind == FactKind.DbContext && f.Value == "PaymentsDbContext" && f.Line == 1);
        Assert.Contains(project.Facts, f => f.Kind == FactKind.HttpClient && f.Value.Contains("IHistoryApi"));
        Assert.Contains(project.Facts, f => f.Kind == FactKind.HttpClient && f.Value.Contains("IScoringApi") && f.Detail == "refit");
        Assert.Contains(project.Facts, f => f.Kind == FactKind.TypeRef && f.Value == "NpgsqlDataSourceBuilder");
    }

    [Fact]
    public void Http_mediator_and_hub_sends_are_not_publications()
    {
        using var dir = new TempDir();
        var file = dir.Write("Calls.cs", """
            public sealed class Calls(HttpClient httpClient, IMessageBus bus, ISender sender, IHubContext<H> hub)
            {
                public async Task Run()
                {
                    await httpClient.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/x"));
                    await client.SendAsync(new HttpRequestMessage());
                    await sender.Send(new CreatePolicy());
                    await hub.Clients.All.SendAsync("changed", new PolicyChanged());
                    await bus.PublishAsync(new PaymentCreated());
                }
            }
            """);
        var project = dir.Project("Acme.Payments.Api", ProjectKind.WebApi, file);
        Scanner().Scan(project);

        Assert.Equal(new[] { "PaymentCreated" }, project.Facts.Where(f => f.Kind == FactKind.Publishes).Select(f => f.Value).ToArray());
    }

    [Fact]
    public void Mediator_requests_are_removed_across_projects()
    {
        using var dir = new TempDir();
        var contracts = dir.Project("Acme.Contracts", ProjectKind.Library, dir.Write("Contracts.cs", """
            public sealed record CreatePolicy : IRequest<Guid>;
            public abstract record PolicyNotification : INotification;
            public sealed record PolicyCreated : PolicyNotification;
            public sealed record PaymentCreated : IntegrationEvent;
            """));
        var api = dir.Project("Acme.Policy.Api", ProjectKind.WebApi, dir.Write("Endpoint.cs", """
            public sealed class Endpoint(IDispatcher dispatcher, IMessageBus bus)
            {
                public async Task Run()
                {
                    await dispatcher.Send(new CreatePolicy());
                    await dispatcher.Publish(new PolicyCreated());
                    await bus.PublishAsync(new PaymentCreated());
                }
            }
            """));
        Scanner().Scan(contracts);
        Scanner().Scan(api);

        var found = InProcessMessages.Apply(new[] { contracts, api });

        Assert.Equal(new[] { "CreatePolicy", "PolicyCreated", "PolicyNotification" }, found.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "PaymentCreated" }, api.Facts.Where(f => f.Kind == FactKind.Publishes).Select(f => f.Value).ToArray());
    }

    [Fact]
    public void Async_publish_methods_count_without_listing_them()
    {
        using var dir = new TempDir();
        var file = dir.Write("Handler.cs", """
            public sealed class CreatePaymentHandler(IMessageBus bus)
            {
                public async Task Handle(CreatePayment c)
                {
                    await bus.PublishAsync(new PaymentCreated(1));
                    await bus.SendAsync(new NotifyClient(1));
                }
            }
            """);
        var project = dir.Project("Acme.Payments.Api", ProjectKind.WebApi, file);
        // в настройках только Publish и Send — как по умолчанию
        new SourceScanner(new ScanOptions(
            new HashSet<string> { "Publish", "Send" },
            new HashSet<string> { "Handle" },
            new HashSet<string>(),
            new HashSet<string>())).Scan(project);

        var published = project.Facts.Where(f => f.Kind == FactKind.Publishes).ToList();
        Assert.Contains(published, f => f.Value == "PaymentCreated" && f.Extra is null && f.Line == 5);
        Assert.Contains(published, f => f.Value == "NotifyClient" && f.Extra is null);
    }

    [Fact]
    public void Integration_events_are_resolved_through_inheritance()
    {
        using var dir = new TempDir();
        var contracts = dir.Write("Contracts.cs", """
            public abstract record IntegrationEvent;
            public abstract record DomainEvent : IntegrationEvent;
            public sealed record PaymentCreated(int Id) : DomainEvent;
            public sealed record NotAnEvent(int Id);
            """);
        var publisher = dir.Write("Publisher.cs", """
            public sealed class CreatePaymentHandler(IOutbox outbox)
            {
                public Task Handle(CreatePayment c) => outbox.Enqueue(new PaymentCreated(1));
                public void Other() => new NotAnEvent(2);
            }
            """);
        var consumer = dir.Write("Consumer.cs", """
            public static class PaymentCreatedHandler
            {
                public static void Handle(PaymentCreated message) { }
            }
            """);

        var shared = dir.Project("Shared", ProjectKind.Library, contracts);
        var payments = dir.Project("Payments", ProjectKind.WebApi, publisher);
        var history = dir.Project("History", ProjectKind.WebApi, consumer);
        var scanner = Scanner();
        foreach (var p in new[] { shared, payments, history }) scanner.Scan(p);

        var events = IntegrationEventResolver.Apply([shared, payments, history], ["IntegrationEvent"]);

        Assert.Contains("PaymentCreated", events);
        Assert.DoesNotContain("NotAnEvent", events);
        Assert.Contains(payments.Facts, f => f.Kind == FactKind.Publishes && f.Value == "PaymentCreated" && f.Line == 3);
        Assert.Contains(history.Facts, f => f.Kind == FactKind.Consumes && f.Value == "PaymentCreated");
    }
}
