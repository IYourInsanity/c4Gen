using System.IO.Compression;
using Tools.C4Gen.Config;
using Tools.C4Gen.Diagnose;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Tests;

/// <summary>Диагностический отчёт: обезличивание, эвристики подозрений, архив без исходных имён.</summary>
public class DiagnoseTests : IDisposable
{
    private readonly TempDir dir = new();

    public void Dispose() => dir.Dispose();

    // ================================================================== обезличивание

    [Fact]
    public void Same_word_gets_the_same_pseudonym_and_generic_words_stay()
    {
        var a = Anonymizer.Create(dir.Path);
        var project = a.Text("Bgs.Policy.Gateway.Api");
        var route = a.Text("/api/policy/{id}/documents");
        var message = a.Text("PolicyCreatedEvent");

        Assert.Equal("W01.W02.Gateway.Api", project);
        Assert.Equal("/api/w02/{id}/documents", route);
        Assert.Equal("W02CreatedEvent", message);
        Assert.Equal("W03_2", a.Text("Kasko2")); // псевдоним и цифры не сливаются
        Assert.Equal("Bgs.Policy.Gateway.Api", a.Decode(project));
        Assert.Equal("Kasko2", a.Decode("W03_2"));
    }

    [Fact]
    public void Packages_public_stay_internal_are_pseudonymized()
    {
        var a = Anonymizer.Create(dir.Path);
        a.AddCompanyWord("Ftf");
        Assert.Equal("Npgsql.EntityFrameworkCore.PostgreSQL", a.Package("Npgsql.EntityFrameworkCore.PostgreSQL"));
        Assert.Equal("WolverineFx.Kafka", a.Package("WolverineFx.Kafka"));
        Assert.Equal("npm:axios", a.Package("npm:axios"));
        Assert.Equal("npm:@tanstack/react-query", a.Package("npm:@tanstack/react-query"));
        Assert.DoesNotContain("Ftf", a.Package("Ftf.SDK.Cache"));
        Assert.EndsWith(".SDK.Cache", a.Package("Ftf.SDK.Cache"));
        Assert.DoesNotContain("Insurio", a.Package("Insurio.Billing"));
        Assert.DoesNotContain("acme", a.Package("npm:@acme/ui-kit"));
    }

    [Fact]
    public void Addresses_mail_and_root_are_masked()
    {
        var root = Path.Combine(dir.Path, "repo");
        var a = Anonymizer.Create(root);
        var text = a.Text($"http://admin:secret@10.20.30.40:8080/api, ivan.petrov@corp.by, {Path.Combine(root, "src", "Policy")}");
        Assert.DoesNotContain("10.20.30.40", text);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("petrov", text);
        Assert.DoesNotContain(root, text);
        Assert.Contains("8080", text);
    }

    [Fact]
    public void Mapping_is_stable_between_runs()
    {
        var mapping = Path.Combine(dir.Path, "mapping.json");
        var first = Anonymizer.Create(dir.Path);
        var a = first.Text("PolicyService");
        first.Save(mapping);

        var second = Anonymizer.Load(mapping, dir.Path);
        Assert.Equal("W02", second.Text("Claims")); // новое слово — следующий номер
        Assert.Equal(a, second.Text("PolicyService"));
    }

    [Fact]
    public void Redact_catches_leftovers_but_not_parts_of_other_words_or_json_keys()
    {
        var a = Anonymizer.Create(dir.Path);
        a.AddSensitive("Личный кабинет");
        a.AddCompanyWord("Rate");
        a.Text("code"); // слово, однажды получившее псевдоним, не трогает ключи JSON
        var (text, count) = a.Redact("{\"code\": \"Элемент «Личный кабинет», MyRateLimiter, Generated, separate\"}");
        Assert.Equal(2, count);
        Assert.Contains("\"code\"", text);
        Assert.DoesNotContain("Личный кабинет", text);
        Assert.DoesNotContain("Rate", text);
        Assert.Contains("Generated", text);
        Assert.Contains("separate", text);
        Assert.Empty(a.FindLeaks(text));
    }

    [Fact]
    public void Rule_ids_are_not_pseudonymized()
    {
        var a = Anonymizer.Create(dir.Path);
        Assert.Equal("ARCH008, NET001, DIAG005, RCS1001: W01", a.Text("ARCH008, NET001, DIAG005, RCS1001: Policy"));
    }

    [Fact]
    public void Public_type_names_keep_their_words()
    {
        var a = Anonymizer.Create(dir.Path);
        Assert.Equal("NpgsqlDataSourceBuilder", a.Text("NpgsqlDataSourceBuilder"));
        Assert.Equal("IServiceCollectionExtensions", a.Text("IServiceCollectionExtensions"));
        Assert.Equal("IConnectionMultiplexer", a.Text("IConnectionMultiplexer"));
        Assert.Equal("PostgreSQL", a.Text("PostgreSQL"));
    }

    // ================================================================== эвристики

    /// <summary>Шлюз, сервис и общая библиотека с Npgsql: связь шлюза с БД держится только на библиотеке.</summary>
    private EngineResult Landscape()
    {
        var model = new C4Model { Title = "Insurio" };
        var system = model.AddRoot("insurio", "system", "Insurio");
        var gateway = system.AddChild("gateway", "container", "Policy Gateway");
        var service = system.AddChild("policy", "container", "Policy Service");
        var claims = system.AddChild("claims", "container", "Claims Service");
        system.AddChild("billing", "container", "Billing Service"); // без связей
        var db = system.AddChild("policy_db", "database", "Policy DB");

        var gatewayPath = dir.Write("src/Gateway/Insurio.Policy.Gateway.csproj", "<Project />");
        var servicePath = dir.Write("src/Policy/Insurio.Policy.Api.csproj", "<Project />");
        var commonPath = dir.Write("src/Common/Insurio.Common.Data.csproj", "<Project />");
        var projects = new Dictionary<string, ProjectInfo>(StringComparer.OrdinalIgnoreCase)
        {
            [gatewayPath] = new() { Name = "Insurio.Policy.Gateway", FullPath = gatewayPath, Kind = ProjectKind.WebApi },
            [servicePath] = new() { Name = "Insurio.Policy.Api", FullPath = servicePath, Kind = ProjectKind.WebApi },
            [commonPath] = new() { Name = "Insurio.Common.Data", FullPath = commonPath, Kind = ProjectKind.Library },
        };
        projects[commonPath].Packages.Add("Npgsql");
        projects[gatewayPath].Packages.Add("Yarp.ReverseProxy");
        model.ContainerOfProject[gatewayPath] = gateway;
        model.ContainerOfProject[servicePath] = service;
        model.FactProjectsOf[gateway.Fqn] = [gatewayPath];
        model.FactProjectsOf[service.Fqn] = [servicePath, commonPath];

        model.Relations.Add(new C4Relation(gateway.Fqn, db.Fqn, "читает/пишет", "PostgreSQL", "uses",
            Evidence: ["src/Common/Insurio.Common.Data.csproj — пакет Npgsql"]));
        model.Relations.Add(new C4Relation(service.Fqn, db.Fqn, "читает/пишет", "PostgreSQL", "uses",
            Evidence: ["src/Policy/PolicyDbContext.cs:12 — DbContext PolicyDbContext"]));
        model.Relations.Add(new C4Relation(gateway.Fqn, service.Fqn, "/api/policy/**", "YARP", "proxy", Evidence: ["src/Gateway/appsettings.json — маршрут policy"]));
        model.Relations.Add(new C4Relation(service.Fqn, claims.Fqn, "GET /api/claims", "HTTP", "http", Evidence: ["src/Policy/ClaimsClient.cs:5 — HttpClient"]));
        model.Relations.Add(new C4Relation(claims.Fqn, service.Fqn, "GET /api/policy", "HTTP", "http", Evidence: ["claims.host"], Inferred: true));

        var diag = new Diagnostics();
        diag.Containers.Add(new ContainerRow("Insurio.Policy.Gateway", "Gateway", "Insurio", "Insurio.slnx", gateway.Fqn));
        diag.LibraryHomes.Add(new LibraryHome("Insurio.Common.Data", null, "Policy Gateway, Policy Service"));

        var config = C4GenConfig.Default(dir.Path);
        config.Elements.Add(new ElementEntry
        {
            Type = ElementEntry.Service, Title = "Старый сервис",
            Find = [new ResourceFind { By = ResourceFind.Project, Value = "Insurio.Removed.Api" }],
        });
        return new EngineResult
        {
            RootDir = dir.Path,
            OutputDir = Path.Combine(dir.Path, "docs", "c4"),
            Config = config,
            Model = model,
            Diagnostics = diag,
            Projects = projects,
            Solutions = [Path.Combine(dir.Path, "Insurio.slnx")],
            Changes = [],
        };
    }

    [Fact]
    public void Gateway_database_through_a_foreign_library_is_a_high_suspect()
    {
        var suspects = DiagnosticChecks.Run(Landscape());

        var shared = Assert.Single(suspects, s => s.Code == "DIAG001");
        Assert.Equal(SuspectLevel.High, shared.Level);
        Assert.Contains("insurio.gateway", shared.Subject);
        Assert.Contains(shared.Details, d => d.Contains("Insurio.Common.Data", StringComparison.Ordinal));

        Assert.Equal(SuspectLevel.High, Assert.Single(suspects, s => s.Code == "DIAG002").Level);
        Assert.Equal(SuspectLevel.High, suspects[0].Level); // высокие — первыми
        Assert.DoesNotContain(suspects, s => s.Code == "DIAG001" && s.Subject.Contains("insurio.policy →", StringComparison.Ordinal));
    }

    [Fact]
    public void Other_heuristics_find_guesses_cycles_isolated_and_dead_rules()
    {
        var suspects = DiagnosticChecks.Run(Landscape());
        Assert.Contains(suspects, s => s.Code == "DIAG003" && s.Subject == "Insurio.Common.Data");
        Assert.Contains(suspects, s => s.Code == "DIAG004" && s.Subject.StartsWith("insurio.claims → insurio.policy", StringComparison.Ordinal));
        Assert.Contains(suspects, s => s.Code == "DIAG007" && s.Subject == "insurio.billing");
        Assert.Contains(suspects, s => s.Code == "DIAG009" && s.Subject.Contains("insurio.claims", StringComparison.Ordinal));
        Assert.Contains(suspects, s => s.Code == "DIAG010" && s.Subject == "elements[Insurio.Removed.Api]");
    }

    [Fact]
    public void Per_service_resources_count_as_fired_and_weak_strings_are_reported()
    {
        var r = Landscape();
        r.Config.Elements.Add(new ElementEntry { Type = ElementEntry.Resource, Id = "postgres", Kind = "database", Scope = "perService" });
        r.Config.Elements.Add(new ElementEntry { Type = ElementEntry.Resource, Id = "mongo", Kind = "database", Scope = "perService" });
        r.Model.PerServiceResources.Add("postgres");
        for (var i = 0; i < 12; i++)
            Diagnostics.AddTo(r.Diagnostics.WeakFrontendStrings, "Portal", $"/api/x{i:00}/{{}} — нет операции");

        var suspects = DiagnosticChecks.Run(r);

        Assert.DoesNotContain(suspects, s => s.Code == "DIAG010" && s.Subject == "elements[postgres]");
        Assert.Contains(suspects, s => s.Code == "DIAG010" && s.Subject == "elements[mongo]");
        var weak = Assert.Single(suspects, s => s.Code == "DIAG013");
        Assert.Equal("Portal", weak.Subject);
        Assert.Equal("строк без пары: 12", weak.Details[0]);
        Assert.Equal(11, weak.Details.Count); // число и 10 примеров
    }

    [Fact]
    public void Report_archive_has_no_original_names()
    {
        var r = Landscape();
        var result = DiagnosticReport.Create(r, new DateTimeOffset(2026, 12, 8, 18, 0, 0, TimeSpan.FromHours(3)));

        Assert.Empty(result.Leaks);
        Assert.NotNull(result.ZipPath);
        Assert.True(File.Exists(result.MappingPath));
        using var zip = ZipFile.OpenRead(result.ZipPath!);
        Assert.Contains(zip.Entries, e => e.Name == "diagnostics.md");
        Assert.Contains(zip.Entries, e => e.Name == "model.json");
        Assert.DoesNotContain(zip.Entries, e => e.Name == DiagnosticReport.MappingFile);

        foreach (var entry in zip.Entries)
        {
            using var reader = new StreamReader(entry.Open());
            var text = reader.ReadToEnd();
            foreach (var original in new[] { "Insurio", "Policy", "Claims", "Billing", "Старый сервис", dir.Path })
                Assert.DoesNotContain(original, text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Gateway", text); // общие слова остаются
        }

        // расшифровка по таблице профиля
        var md = File.ReadAllText(Path.Combine(result.PreviewDir, "diagnostics.md"));
        Assert.Contains("DIAG001", md);
        Assert.Contains("insurio.gateway", DiagnosticReport.Decode(r.OutputDir, r.RootDir, "w01.gateway"));
    }

    [Fact]
    public void Evidence_path_is_parsed()
    {
        Assert.Equal("src/A/B.cs", DiagnosticChecks.ProjectLocator.PathOf("src/A/B.cs:12 — DbContext X"));
        Assert.Equal("src/A/A.csproj", DiagnosticChecks.ProjectLocator.PathOf("src/A/A.csproj — пакет Npgsql"));
        Assert.Equal(@"C:\r\a.cs", DiagnosticChecks.ProjectLocator.PathOf(@"C:\r\a.cs:3 — x"));
        Assert.Null(DiagnosticChecks.ProjectLocator.PathOf("appsettings.json — секция Postgres"));
    }
}
