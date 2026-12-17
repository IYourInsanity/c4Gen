using Tools.C4Gen.Config;
using Tools.C4Gen.Model;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Tests;

public class LikeC4WriterTests
{
    private static C4Model SampleModel()
    {
        var model = new C4Model { Title = "Acme" };
        var system = model.AddRoot("internal", "system", "Acme");
        var payments = system.AddChild("payments", "container", "Payments");
        payments.Solution = "Acme.Internal";
        payments.Metadata["project"] = "Acme.Payments.Api";
        var history = system.AddChild("history", "container", "History");
        history.Solution = "Acme.Internal";
        var redis = model.AddRoot("redis", "cache", "Redis");
        redis.Tags.Add("infrastructure");
        redis.Tags.Add("external");
        model.Relations.Add(new C4Relation(payments.Fqn, history.Fqn, "PaymentCreated", "Kafka", "async", Tags: ["inferred"], Inferred: true));
        model.Relations.Add(new C4Relation(payments.Fqn, redis.Fqn, "Redis", Kind: "uses"));
        return model;
    }

    [Fact]
    public void Spec_declares_relationship_kinds_and_used_tags()
    {
        var files = LikeC4Writer.Render(SampleModel(), C4GenConfig.Default("/x"), "Acme");
        var spec = files.Single(f => f.RelativePath == "_spec/spec.c4").Content;

        foreach (var kind in new[] { "proxy", "http", "grpc", "async", "uses", "hosts" })
            Assert.Contains($"relationship {kind} {{", spec);
        Assert.Contains("tag inferred", spec);
        Assert.Contains("tag external", spec);
    }

    [Fact]
    public void Typed_relations_and_muted_external_infrastructure()
    {
        var files = LikeC4Writer.Render(SampleModel(), C4GenConfig.Default("/x"), "Acme");
        var all = string.Join("\n", files.Select(f => f.Content));

        Assert.Contains("internal.payments -[async]-> internal.history 'PaymentCreated'", all);
        Assert.Contains("#inferred", all);
        Assert.Contains("internal.payments -[uses]-> redis", all);
        Assert.Contains("color muted", files.Single(f => f.RelativePath.StartsWith("_landscape/infrastructure")).Content);
        Assert.All(files, f => Assert.Equal(f.Content.Count(c => c == '{'), f.Content.Count(c => c == '}')));
    }

    [Fact]
    public void Sync_writes_then_reports_no_changes_and_IdMigration_reads_back()
    {
        using var dir = new TempDir();
        var model = SampleModel();
        var files = LikeC4Writer.Render(model, C4GenConfig.Default("/x"), "Acme");

        Assert.NotEmpty(LikeC4Writer.Sync(dir.Path, files, dryRun: false));
        Assert.Empty(LikeC4Writer.Sync(dir.Path, files, dryRun: true));

        var previous = IdMigration.ReadPrevious(dir.Path);
        Assert.Equal("internal.payments", previous["Acme.Payments.Api"]);
    }

    [Fact]
    public void IdMigration_rewrites_manual_references()
    {
        using var dir = new TempDir();
        dir.Write("manual/manual.c4", "model {\n  extend internal.payments {\n    -> internal.history\n  }\n}\n");

        var rewritten = IdMigration.RewriteManual(dir.Path, [("internal.payments", "internal.billing")]);

        Assert.Single(rewritten);
        var text = File.ReadAllText(Path.Combine(dir.Path, "manual", "manual.c4"));
        Assert.Contains("extend internal.billing", text);
        Assert.Contains("internal.history", text);
    }
}
