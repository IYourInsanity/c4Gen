using Tools.C4Gen.Config;

namespace Tools.C4Gen.Tests;

/// <summary>Разница c4gen.json по ключам (0.7.17): полоса состояния, точки у разделов и строк, «Что изменится».</summary>
public class ConfigDiffTests
{
    private static C4GenConfig Acme() => C4GenConfig.Load(Path.Combine(Fixture.Path("Acme"), "c4gen.json"));

    [Fact]
    public void Same_config_has_no_changes()
    {
        var config = Acme();
        Assert.Empty(ConfigDiff.Compare(ConfigDiff.Snapshot(config), ConfigDiff.Snapshot(Acme())));
    }

    [Fact]
    public void Acme_example_gives_one_change_per_key_with_its_place()
    {
        var config = Acme();
        var before = ConfigDiff.Snapshot(config);
        // «Проблемы» → адрес сервиса, «Качество › Настройки» → уровень правила, «Анализаторы» → выключить node
        config.Elements.Add(new ElementEntry { Type = ElementEntry.Service, Id = "payments", Find = [ResourceFind.ForAddress("payments-api")] });
        config.Quality.Rules["ARCH008"] = "error";
        ConfigChanges.SetAnalyzerEnabled(config, "node", false);

        var changes = ConfigDiff.Compare(before, ConfigDiff.Snapshot(config));

        Assert.Equal(3, changes.Count);
        var added = Assert.Single(changes, c => c.Path == "elements[payments]");
        Assert.Equal(ConfigChangeKind.Added, added.Kind);
        Assert.Equal("settings/Элементы", added.Place?.ToString());
        Assert.Equal("payments", added.KeyUnder("elements"));

        var rule = Assert.Single(changes, c => c.Path == "quality.rules.ARCH008");
        Assert.Equal("(нет)", rule.BeforeText);
        Assert.Equal("error", rule.AfterText);
        Assert.Equal("quality", rule.Place?.ToString());
        Assert.Equal("ARCH008", rule.KeyUnder("quality.rules"));

        var node = Assert.Single(changes, c => c.Place?.ToString() == "analyzers/node");
        Assert.Equal("node", node.KeyUnder("analyzers"));
        Assert.Null(node.KeyUnder("elements"));
    }

    [Fact]
    public void Removing_a_record_does_not_mark_the_following_records()
    {
        var config = Acme();
        var before = ConfigDiff.Snapshot(config);
        var first = config.Elements[0].Id;
        config.Elements.RemoveAt(0);

        var change = Assert.Single(ConfigDiff.Compare(before, ConfigDiff.Snapshot(config)));

        Assert.Equal(ConfigChangeKind.Removed, change.Kind);
        Assert.Equal($"elements[{first}]", change.Path);
        Assert.StartsWith("− ", change.ToString());
    }

    [Fact]
    public void Field_of_a_record_is_its_own_change_and_returning_the_value_clears_it()
    {
        var config = Acme();
        var before = ConfigDiff.Snapshot(config);
        var entry = config.Elements.First(e => e.Id == "scoring");
        var title = entry.Title;

        entry.Title = "Скоринг (новый)";
        var change = Assert.Single(ConfigDiff.Compare(before, ConfigDiff.Snapshot(config)));
        Assert.Equal("elements[scoring].title", change.Path);
        Assert.Equal(ConfigChangeKind.Changed, change.Kind);
        Assert.Equal("Скоринг партнёра → Скоринг (новый)", $"{change.BeforeText} → {change.AfterText}");
        Assert.Equal("scoring", change.KeyUnder("elements"));

        entry.Title = title;
        Assert.Empty(ConfigDiff.Compare(before, ConfigDiff.Snapshot(config)));
    }

    [Fact]
    public void List_of_values_is_one_change()
    {
        var changes = ConfigDiff.Compare("""{ "elements": [ { "id": "a", "tags": ["x"] } ] }""",
            """{ "elements": [ { "id": "a", "tags": ["x", "y", "z"] } ] }""");

        var change = Assert.Single(changes);
        Assert.Equal("elements[a].tags", change.Path);
        Assert.Equal("""["x","y","z"]""", change.AfterText);
    }

    [Fact]
    public void Records_without_key_and_duplicate_keys_compare_by_index()
    {
        var keyless = ConfigDiff.Compare("""{ "elements": [ { "find": [ { "by": "project", "value": "A" } ] } ] }""",
            """{ "elements": [ { "find": [ { "by": "project", "value": "B" } ] } ] }""");
        Assert.Equal("elements[#0].find[#0].value", Assert.Single(keyless).Path);

        var duplicate = ConfigDiff.Compare("""{ "actors": [ { "id": "a" }, { "id": "a", "title": "x" } ] }""",
            """{ "actors": [ { "id": "a" }, { "id": "a", "title": "y" } ] }""");
        Assert.Equal("actors[#1].title", Assert.Single(duplicate).Path);
    }

    [Fact]
    public void Sources_are_keyed_by_analyzer_and_path()
    {
        var changes = ConfigDiff.Compare(
            """{ "sources": [ { "analyzer": "dotnet", "path": "A.slnx" }, { "analyzer": "dotnet", "path": "B.slnx" } ] }""",
            """{ "sources": [ { "analyzer": "dotnet", "path": "B.slnx", "system": "internal" } ] }""");

        Assert.Equal(2, changes.Count);
        Assert.Contains(changes, c => c.Path == "sources[dotnet:B.slnx].system" && c.Kind == ConfigChangeKind.Added);
        Assert.Contains(changes, c => c.Path == "sources[dotnet:A.slnx]" && c.Kind == ConfigChangeKind.Removed);
    }

    [Fact]
    public void Schema_is_not_a_change()
    {
        Assert.Empty(ConfigDiff.Compare("""{ "name": "x" }""", """{ "$schema": "./c4gen.schema.json", "name": "x" }"""));
    }

    [Fact]
    public void Row_key_of_a_config_object_is_the_same_as_in_the_diff()
    {
        Assert.Equal("payments", ConfigDiff.KeyOf(new ElementEntry { Id = "payments" }, 4));
        Assert.Equal("#4", ConfigDiff.KeyOf(new ElementEntry(), 4));
        Assert.Equal("dotnet:A.slnx", ConfigDiff.KeyOf(new SourceConfig { Analyzer = "dotnet", Path = "A.slnx" }, 0));
    }
}
