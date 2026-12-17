using Tools.C4Gen.Analysis;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Tests;

/// <summary>
/// Карточка «Найти по» (0.7.30, макет 18): ключи конфигов для подсказок путей (<c>config-keys.json</c>), секретные пути,
/// «Проверить способы» без генерации (<see cref="FindProbe"/>). Без SDK.
/// </summary>
public class FindCardTests
{
    // ------------------------------------------------------------------ секретные пути

    [Theory]
    [InlineData("ConnectionStrings:Keycloak*", true)]
    [InlineData("ConnectionStrings", true)]
    [InlineData("Db:Password", true)]
    [InlineData("Auth:ClientSecret", true)]
    [InlineData("Auth:AccessToken", true)]
    [InlineData("Api:Key", true)]
    [InlineData("Redis:Host", false)]
    [InlineData("Configuration:Routes:*:Host", false)]
    [InlineData("Api:KeyPrefix", false)]
    [InlineData("**", false)]
    [InlineData("", false)]
    public void Secret_paths_are_recognised_by_name(string path, bool secret) => Assert.Equal(secret, SecretPaths.IsSecret(path));

    [Fact]
    public void Secret_value_is_masked_and_the_warning_needs_a_secret_path_and_a_value()
    {
        Assert.Equal("***", SecretPaths.Display("ConnectionStrings:Main", "Host=pg;Password=p4ss"));
        Assert.Equal("cache:6379", SecretPaths.Display("Redis:Host", "cache:6379"));
        Assert.Null(SecretPaths.Display("ConnectionStrings:Main", null));
        Assert.Equal("", SecretPaths.Display("ConnectionStrings:Main", ""));

        var secret = new ResourceFind { By = ResourceFind.Section, Path = "ConnectionStrings:Keycloak*", Value = "*" };
        Assert.NotNull(SecretPaths.WarningFor(secret));
        Assert.Null(SecretPaths.WarningFor(new ResourceFind { By = ResourceFind.Section, Path = "ConnectionStrings:Keycloak*" }));   // без значения — хватит пути
        Assert.Null(SecretPaths.WarningFor(new ResourceFind { By = ResourceFind.Section, Path = "Redis:Host", Value = "*cache*" }));
        Assert.Null(SecretPaths.WarningFor(new ResourceFind { By = ResourceFind.Code, Value = "ConnectionStrings" }));
    }

    // ------------------------------------------------------------------ ключи конфигов (разбор)

    [Fact]
    public void Scanner_emits_config_keys_with_array_indices_folded_and_no_values()
    {
        using var dir = new TempDir();
        dir.Write("appsettings.json", """
            {
              "Configuration": { "Routes": [ { "Host": "auth.keycloak.kuber.local", "Port": 8080 }, { "Host": "other.local" } ], "Hosts": ["a", "b"] },
              "ConnectionStrings": { "Db": "Host=pg;Password=p4ss" }
            }
            """);
        var project = dir.Project("Api");
        AppSettingsScanner.Scan(project, ["appsettings*.json"], [], null);

        var keys = project.Facts.Where(f => f.Kind == FactKind.ConfigKey).ToList();
        Assert.Equal(new[]
        {
            "Configuration", "Configuration:Hosts", "Configuration:Hosts:*", "Configuration:Routes", "Configuration:Routes:*",
            "Configuration:Routes:*:Host", "Configuration:Routes:*:Port", "ConnectionStrings", "ConnectionStrings:Db",
        }, keys.Select(f => f.Value).Order(StringComparer.Ordinal).ToArray());
        Assert.All(keys, f => Assert.True(f.Detail is null && f.Extra is null));   // значений нет — секреты в кэш не попадают
    }

    [Fact]
    public void Scanner_keeps_one_fact_per_key_across_files_and_stops_at_the_limit()
    {
        using var dir = new TempDir();
        dir.Write("appsettings.json", """{ "A": 1, "B": { "C": 2 } }""");
        dir.Write("appsettings.Development.json", """{ "A": 3, "D": 4 }""");
        var project = dir.Project("Api");
        AppSettingsScanner.Scan(project, ["appsettings*.json"], [], null);
        Assert.Equal(new[] { "A", "B", "B:C", "D" }, project.Facts.Where(f => f.Kind == FactKind.ConfigKey).Select(f => f.Value).Order(StringComparer.Ordinal).ToArray());

        using var big = new TempDir();
        big.Write("appsettings.json", "{" + string.Join(",", Enumerable.Range(0, 500).Select(i => $"\"K{i}\": 1")) + "}");
        var bigProject = big.Project("Big");
        AppSettingsScanner.Scan(bigProject, ["appsettings.json"], [], null);
        Assert.Equal(AppSettingsScanner.MaxKeys, bigProject.Facts.Count(f => f.Kind == FactKind.ConfigKey));
    }

    // ------------------------------------------------------------------ config-keys.json

    private static ProjectInfo WithKeys(TempDir dir, string name, params string[] keys)
    {
        var project = dir.Project(name);
        foreach (var key in keys) project.Facts.Add(new SourceFact(FactKind.ConfigKey, key, "appsettings.json"));
        return project;
    }

    [Fact]
    public void Config_keys_are_collected_per_path_with_their_projects_and_survive_a_round_trip()
    {
        using var dir = new TempDir();
        var state = ConfigKeysState.Compute(
        [
            WithKeys(dir, "Payments", "Configuration:Routes:*:Host", "Redis:Host"),
            WithKeys(dir, "History", "Configuration:Routes:*:Host", "Configuration:Routes:*:Port"),
        ]);

        Assert.Equal(new[] { "Configuration:Routes:*:Host", "Configuration:Routes:*:Port", "Redis:Host" }, state.Keys.Select(k => k.Path).ToArray());
        Assert.Equal(new[] { "History", "Payments" }, state.Keys[0].Projects.ToArray());
        Assert.Equal("2 проекта", state.Keys[0].CountText);
        Assert.Equal("1 проект", state.Keys[1].CountText);

        using var outDir = new TempDir();
        ConfigKeysState.Save(outDir.Path, state);
        var text = File.ReadAllText(ConfigKeysState.PathOf(outDir.Path));
        Assert.Contains("Redis:Host", text);
        var read = ConfigKeysState.Read(outDir.Path);
        Assert.NotNull(read);
        Assert.Equal(3, read!.Keys.Count);
        Assert.Equal(new[] { "History", "Payments" }, read.Keys[0].Projects.ToArray());
    }

    [Fact]
    public void An_empty_key_set_does_not_overwrite_the_previous_file_and_a_missing_file_reads_as_null()
    {
        using var outDir = new TempDir();
        Assert.Null(ConfigKeysState.Read(outDir.Path));
        ConfigKeysState.Save(outDir.Path, new ConfigKeysState());
        Assert.False(File.Exists(ConfigKeysState.PathOf(outDir.Path)));

        using var dir = new TempDir();
        ConfigKeysState.Save(outDir.Path, ConfigKeysState.Compute([WithKeys(dir, "A", "Redis:Host")]));
        ConfigKeysState.Save(outDir.Path, new ConfigKeysState());
        Assert.Single(ConfigKeysState.Read(outDir.Path)!.Keys);
    }

    [Fact]
    public void Suggestions_follow_what_is_typed_and_put_the_commonest_keys_first()
    {
        using var dir = new TempDir();
        var state = ConfigKeysState.Compute(
        [
            WithKeys(dir, "Payments", "Configuration:Routes:*:Host", "Redis:Host"),
            WithKeys(dir, "History", "Configuration:Routes:*:Host", "Configuration:Routes:*:Port"),
        ]);

        Assert.Equal(new[] { "Configuration:Routes:*:Host", "Configuration:Routes:*:Port", "Redis:Host" }, state.Suggest("").Select(k => k.Path).ToArray());
        Assert.Equal(state.Suggest("").Select(k => k.Path), state.Suggest("**").Select(k => k.Path));
        Assert.Equal(new[] { "Configuration:Routes:*:Host", "Redis:Host" }, state.Suggest("host").Select(k => k.Path).ToArray());   // регистр не важен, частые — выше
        Assert.Equal(new[] { "Redis:Host" }, state.Suggest("Redis*").Select(k => k.Path).ToArray());                                  // хвост «*» отбрасывается
        Assert.Equal(new[] { "Configuration:Routes:*:Host" }, state.Suggest("Configuration:Routes:*:Ho").Select(k => k.Path).ToArray());   // «*» внутри пути остаётся
        Assert.Empty(state.Suggest("Redis:Host"));                                                                                     // уже набрано целиком
        Assert.Single(state.Suggest("", limit: 1));
    }

    // ------------------------------------------------------------------ «Проверить способы»

    /// <summary>Два сервиса с конфигами и пакетом, фронт, и то, что обходить не надо (node_modules).</summary>
    private static TempDir Tree()
    {
        var dir = new TempDir();
        dir.Write("src/Payments/Payments.csproj",
            """<Project Sdk="Microsoft.NET.Sdk.Web"><ItemGroup><PackageReference Include="Keycloak.AuthServices.Authentication" Version="1.0" /></ItemGroup></Project>""");
        dir.Write("src/Payments/appsettings.json", """
            {
              "Configuration": { "Routes": [ { "Host": "auth.keycloak.kuber.local" } ] },
              "ConnectionStrings": { "Keycloak": "Host=db;Password=p4ss" }
            }
            """);
        dir.Write("src/Payments/Program.cs", "var a = 1;\nservices.AddKeycloakWebApi(cfg);\n");
        dir.Write("src/History/History.csproj", """<Project Sdk="Microsoft.NET.Sdk.Web" />""");
        dir.Write("src/History/appsettings.json", """{ "Configuration": { "Routes": [ { "Host": "x.keycloak.kuber.local" } ] } }""");
        dir.Write("src/Web/package.json", """{ "dependencies": { "ioredis": "5.0.0" } }""");
        dir.Write("node_modules/pkg/package.json", """{ "dependencies": { "ioredis": "5.0.0" } }""");
        return dir;
    }

    private static IReadOnlyList<FindProbeResult> Probe(TempDir dir, params ResourceFind[] finds) =>
        FindProbe.RunFinds(finds, dir.Path, new C4GenConfig());

    [Fact]
    public void Probe_section_reports_where_a_path_and_value_match()
    {
        using var dir = Tree();
        var result = Assert.Single(Probe(dir, new ResourceFind { By = ResourceFind.Section, Path = "Configuration:Routes:*:Host", Value = "*keycloak.kuber*" }));

        Assert.Equal(FindHitState.Hit, result.State);
        Assert.Equal(new[] { "History", "Payments" }, result.Matches.Select(m => m.Project).Order(StringComparer.Ordinal).ToArray());
        Assert.Contains("2 проекта", result.Text);
        Assert.Contains(result.Matches, m => m.Project == "Payments" && m.Where == "src/Payments/appsettings.json"
            && m.Text == "Configuration:Routes:0:Host = auth.keycloak.kuber.local");

        var none = Assert.Single(Probe(dir, new ResourceFind { By = ResourceFind.Section, Path = "Configuration:Routes:*:Host", Value = "*nowhere*" }));
        Assert.Equal(FindHitState.Miss, none.State);
        Assert.StartsWith("не нашлось", none.Text);
    }

    [Fact]
    public void Probe_masks_the_value_of_a_secret_path()
    {
        using var dir = Tree();
        var result = Assert.Single(Probe(dir, new ResourceFind { By = ResourceFind.Section, Path = "ConnectionStrings:Keycloak*", Value = "*" }));

        Assert.Equal(FindHitState.Hit, result.State);
        var match = Assert.Single(result.Matches);
        Assert.Equal("ConnectionStrings:Keycloak = ***", match.Text);
        Assert.DoesNotContain("p4ss", result.Text);
    }

    [Fact]
    public void Probe_package_reads_package_references_and_npm_dependencies_and_skips_node_modules()
    {
        using var dir = Tree();
        var results = Probe(dir,
            new ResourceFind { By = ResourceFind.Package, Value = "Keycloak.AuthServices" },
            new ResourceFind { By = ResourceFind.Package, Value = "npm:ioredis" },
            new ResourceFind { By = ResourceFind.Package, Value = "Npgsql" },
            new ResourceFind { By = ResourceFind.Package, Value = "Keycloak.AuthServices", Deep = true });

        Assert.Equal(new[] { 0, 1, 2, 3 }, results.Select(r => r.Index).ToArray());
        Assert.Equal(FindHitState.Hit, results[0].State);
        Assert.Equal("Payments", Assert.Single(results[0].Matches).Project);
        Assert.Contains("Без «в глубине»", results[0].Text);
        Assert.Equal("Web", Assert.Single(results[1].Matches).Project);          // node_modules не обходится
        Assert.Equal(FindHitState.Miss, results[2].State);
        Assert.DoesNotContain("Без «в глубине»", results[3].Text);
    }

    [Fact]
    public void Probe_code_finds_a_fragment_in_cs_files_with_the_line()
    {
        using var dir = Tree();
        var results = Probe(dir,
            new ResourceFind { By = ResourceFind.Code, Value = "AddKeycloakWebApi(" },
            new ResourceFind { By = ResourceFind.Code, Value = "NoSuchCall(" });

        var hit = Assert.Single(results[0].Matches);
        Assert.Equal(("Payments", "src/Payments/Program.cs:2"), (hit.Project, hit.Where));
        Assert.Equal(FindHitState.Hit, results[0].State);
        Assert.Equal(FindHitState.Miss, results[1].State);
    }

    [Fact]
    public void Probe_project_matches_by_file_name_or_front_folder_and_leaves_the_rest_to_generation()
    {
        using var dir = Tree();
        var results = Probe(dir,
            new ResourceFind { By = ResourceFind.Project, Value = "Payments" },
            new ResourceFind { By = ResourceFind.Project, Value = "Web" },
            new ResourceFind { By = ResourceFind.Project, Value = "Acme.Nope" });

        Assert.Equal(new[] { FindHitState.Hit, FindHitState.Hit, FindHitState.Unknown }, results.Select(r => r.State).ToArray());
        Assert.Contains("генерация", results[2].Text);
    }

    [Fact]
    public void Probe_says_so_for_an_empty_find_and_a_missing_folder()
    {
        using var dir = Tree();
        var empty = Assert.Single(Probe(dir, new ResourceFind { By = ResourceFind.Code, Value = "" }));
        Assert.Equal(FindHitState.Unknown, empty.State);

        var missing = Assert.Single(FindProbe.RunFinds([new ResourceFind { By = ResourceFind.Code, Value = "X" }],
            Path.Combine(dir.Path, "nowhere"), new C4GenConfig()));
        Assert.Equal(FindHitState.Unknown, missing.State);
        Assert.Equal("папка профиля не найдена", missing.Text);
    }

    [Fact]
    public void Probe_works_for_the_finds_of_a_registry_entry()
    {
        using var dir = Tree();
        var entry = new ElementEntry { Type = "resource", Id = "sso" };
        entry.Find.Add(new ResourceFind { By = ResourceFind.Package, Value = "Keycloak.AuthServices" });
        entry.Find.Add(new ResourceFind { By = ResourceFind.Section, Path = "Configuration:Routes:*:Host", Value = "*keycloak.kuber*" });

        var results = FindProbe.Run(entry, dir.Path, new C4GenConfig());

        Assert.Equal(new[] { FindHitState.Hit, FindHitState.Hit }, results.Select(r => r.State).ToArray());
    }
}
