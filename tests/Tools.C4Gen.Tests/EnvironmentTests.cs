using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Engine;

namespace Tools.C4Gen.Tests;

public class EnvironmentTests : IDisposable
{
    private readonly TempDir copy = Fixture.Copy("Acme");
    private readonly string original;
    private static string Cli => Fixture.RepoPath("src", "Tools.C4Gen.Cli", "bin",
        typeof(EnvironmentTests).Assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()!.Configuration,
        "net10.0", "c4gen.dll");
    private string Config => Path.Combine(copy.Path, "c4gen.json");
    private string Output => Path.Combine(copy.Path, "docs", "c4");

    public EnvironmentTests()
    {
        var config = Fixture.Json(Config)!;
        config["analyzers"]!["dotnet"]!["settings"]!["environment"] = "Default";
        original = config.ToJsonString();
        File.WriteAllText(Config, original);

        var gateway = Path.Combine(copy.Path, "src", "Gateways", "Acme.InternalGateway");
        var template = File.ReadAllText(Path.Combine(gateway, "appsettings.json"));
        File.WriteAllText(Path.Combine(gateway, "appsettings.Default.json"), template);
        File.WriteAllText(Path.Combine(gateway, "appsettings.Staging.json"),
            template.Replace("history-cluster", "payments-cluster").Replace("acme-history-api", "acme-payments-api"));
    }

    public void Dispose() => copy.Dispose();

    private void CheckSnapshot(string expected, string? id = null)
    {
        var latest = SnapshotStore.List(Output).First();
        if (id is not null) Assert.Equal(id, latest.Id);
        Assert.Equal(expected, latest.Environment);
        var snapshot = SnapshotStore.Load(Output, latest.Id)!;
        var gateway = snapshot.Elements.Single(e => e.Title == "InternalGateway").Fqn;
        var targets = snapshot.Relations.Where(r => r.Source == gateway && r.Kind == "proxy")
            .Select(r => snapshot.Elements.Single(e => e.Fqn == r.Target).Title).Order().ToArray();
        Assert.Equal(expected switch
        {
            "Default" => new[] { "History" },
            "Staging" => new[] { "Payments" },
            _ => new[] { "History", "Payments" },
        }, targets);
        Assert.Equal(original, File.ReadAllText(Config));
    }

    [Fact]
    public async Task Desktop_worker_reuses_process_but_not_previous_profiles_environment()
    {
        await using var worker = new WorkerClient(() => Cli);
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var profile = new Profile { Root = copy.Path };
        foreach (var choice in new string?[] { null, "Staging", "", null })
        {
            profile.Environment = choice;
            var run = await worker.GenerateAsync(profile, false, false, null, timeout.Token);
            Assert.Equal(choice ?? "Default", run.Environment);
            Assert.NotNull(run.SnapshotId);
            var summary = new Desktop.ViewModels.ModelSummary(run, false);
            Assert.Contains(run.Environment == "" ? "без приоритета" : run.Environment!, summary.Status);
            CheckSnapshot(choice ?? "Default", run.SnapshotId);
            var list = await worker.SnapshotsAsync(profile);
            Assert.Equal(run.Environment, list.Snapshots.First().Environment);
        }
    }

    [Theory]
    [InlineData(null, null, "Default")]
    [InlineData("Staging", null, "Staging")]
    [InlineData("Default", "Staging", "Staging")]
    [InlineData(" ", null, "Default")]
    public async Task Cli_precedence(string? variable, string? flag, string expected)
    {
        var info = new ProcessStartInfo("dotnet") { UseShellExecute = false, ArgumentList = { Cli, "generate", copy.Path } };
        if (variable is null) info.Environment.Remove("C4GEN_ENVIRONMENT");
        else info.Environment["C4GEN_ENVIRONMENT"] = variable;
        if (flag is not null)
        {
            info.ArgumentList.Add("--environment");
            info.ArgumentList.Add(flag);
            info.ArgumentList.Add("--analyzers");
        }
        using var process = Process.Start(info)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.Equal(0, process.ExitCode);
        CheckSnapshot(expected);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Staging")]
    public void Profile_round_trip(string? value)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var profile = JsonSerializer.Deserialize<Profile>("""{"name":"Acme"}""", options)!;
        Assert.Null(profile.Environment);
        profile.Environment = value;
        Assert.Equal(value, JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(profile, options), options)!.Environment);
    }
}
