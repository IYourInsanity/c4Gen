using Tools.C4Gen.Engine;

namespace Tools.C4Gen.Tests;

public class ModelDiffTests
{
    private static ModelSnapshot Snapshot(string id, SnapshotElement[] elements, SnapshotRelation[] relations, string file) => new()
    {
        Id = id,
        Elements = elements.ToList(),
        Relations = relations.ToList(),
        Files = new Dictionary<string, string> { ["model.c4"] = file },
    };

    [Fact]
    public void Detects_renames_new_relations_and_confirmed_guesses()
    {
        var before = Snapshot("a",
            [new("s.payments", "container", "Payments", null, "Acme.Payments.Api"), new("scoring", "external_system", "Scoring", null, null)],
            [new("s.payments", "scoring", "http", "Scoring", Inferred: true)],
            "model {\n  a\n  b\n}\n");
        var after = Snapshot("b",
            [new("s.billing", "container", "Payments", null, "Acme.Payments.Api"), new("scoring", "external_system", "Scoring", null, null), new("s.history", "container", "History", null, "Acme.History.Api")],
            [new("s.billing", "scoring", "http", "Scoring", Inferred: false), new("s.billing", "s.history", "async", "PaymentCreated", false)],
            "model {\n  a\n  c\n}\n");

        var diff = ModelDiff.Compare(before, after);

        Assert.Contains(diff.Elements, e => e.Kind == ChangeKind.Renamed && e.Fqn == "s.billing");
        Assert.Contains(diff.Elements, e => e.Kind == ChangeKind.Added && e.Fqn == "s.history");
        Assert.DoesNotContain(diff.Elements, e => e.Kind == ChangeKind.Removed);
        Assert.Contains(diff.Relations, r => r.Kind == ChangeKind.Added && r.Target == "s.history");
        Assert.Equal(1, diff.ConfirmedGuesses);

        var file = Assert.Single(diff.Files);
        Assert.Equal(1, file.Added);
        Assert.Equal(1, file.Removed);
        Assert.Contains("s.history", ModelDiff.ToMarkdown(diff));
    }

    [Fact]
    public void LineDiff_keeps_common_lines()
    {
        var lines = ModelDiff.LineDiff("a\nb\nc", "a\nx\nc");
        Assert.Equal(" -+ ", string.Concat(lines.Select(l => l.Op)));
    }
}
