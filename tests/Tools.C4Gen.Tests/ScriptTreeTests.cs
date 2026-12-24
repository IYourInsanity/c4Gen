using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Tests;

/// <summary>Дерево вкладки «Правила» (v79): папки, группировка, поиск и фильтры.</summary>
public class ScriptTreeTests
{
    private static readonly IReadOnlySet<string> Open = new HashSet<string>();

    private static ScriptItem Item(string path, string code = "", ScriptIssue issue = ScriptIssue.None) =>
        new(path, ScriptHeaderReader.Read(path, code).Header, code, issue);

    private static readonly ScriptItem[] Items =
    [
        Item("grpc.lua", "-- Клиенты gRPC\nlink { from = facts.grpc_client }"),
        Item("messaging/events.lua", "script { title = \"Доменные события\", enabled = false, tags = { \"события\" } }"),
        Item("messaging/checks/version.lua",
            "script { type = \"check\", run = { \"generate\", \"analyze\" }, tags = { \"События\", \"контракты\" } }\nfor _, m in ipairs(facts.message_publish) do end", ScriptIssue.Error),
        Item("messaging-old/a.lua", "", ScriptIssue.Warning),
        Item("lib/wolverine.lua", "script { type = \"library\" }"),
    ];

    private static string[] Show(ScriptTreeResult tree) =>
        tree.Rows.Select(r => new string(' ', r.Depth) + r.Title + (r.Item is null ? $" ({r.Count})" : "")).ToArray();

    private static ScriptTreeResult Build(ScriptQuery query, string? keep = null) => ScriptTree.Build(Items, query, Open, keep);

    private static string[] Paths(ScriptTreeResult tree) => tree.Rows.Where(r => r.Item is not null).Select(r => r.Item!.Path).ToArray();

    [Fact]
    public void Folders_are_nested_and_come_before_files()
    {
        var tree = Build(new ScriptQuery());
        Assert.Equal(new[]
        {
            "lib (1)", " wolverine.lua",
            "messaging (2)", " checks (1)", "  version.lua", " events.lua",
            "messaging-old (1)", " a.lua",
            "grpc.lua",
        }, Show(tree));
        Assert.Equal(5, tree.Shown);
        Assert.Equal(new[] { "messaging", "checks" }, tree.Rows.Where(r => r.HasError).Select(r => r.Title).ToArray());
        Assert.Equal(tree.Rows.Count, tree.Rows.Select(r => r.Key).Distinct().Count());
    }

    [Fact]
    public void Collapsed_folder_hides_content_but_keeps_the_count()
    {
        var all = Build(new ScriptQuery());
        var key = all.Rows.Single(r => r.Title == "messaging").Key;
        var tree = ScriptTree.Build(Items, new ScriptQuery(), new HashSet<string> { key });
        Assert.Equal(new[] { "lib (1)", " wolverine.lua", "messaging (2)", "messaging-old (1)", " a.lua", "grpc.lua" }, Show(tree));
        Assert.Equal(5, tree.Shown);
        // «Свернуть все» знает и о вложенных папках
        Assert.Equal(all.Groups, tree.Groups);

        var closed = ScriptTree.Build(Items, new ScriptQuery(), all.Groups.ToHashSet());
        Assert.Equal(new[] { "lib (1)", "messaging (2)", "messaging-old (1)", "grpc.lua" }, Show(closed));
        // путь к файлу раскрывается целиком
        var opened = all.Groups.Except(ScriptTree.FoldersOf("messaging/checks/version.lua")).ToHashSet();
        Assert.Contains("  version.lua", Show(ScriptTree.Build(Items, new ScriptQuery(), opened)));
    }

    [Fact]
    public void Search_opens_folders_and_shows_the_line_of_code()
    {
        var collapsed = Build(new ScriptQuery()).Groups.ToHashSet();
        var tree = ScriptTree.Build(Items, new ScriptQuery("MESSAGE_publish"), collapsed);
        var hit = Assert.Single(tree.Rows, r => r.Item is not null);
        Assert.Equal((2, "for _, m in ipairs(facts.message_publish) do end"), (hit.Line, hit.LineText));
        Assert.Equal(1, tree.Shown);
    }

    [Theory]
    [InlineData("grpc.lua", "grpc.lua")]
    [InlineData("клиенты", "grpc.lua")]
    [InlineData("messaging/ev", "messaging/events.lua")]
    [InlineData("контракты", "messaging/checks/version.lua")]
    public void Name_title_folder_and_tag_match_without_a_line(string text, string path)
    {
        var hit = Assert.Single(Build(new ScriptQuery(text)).Rows, r => r.Item is not null);
        Assert.Equal((path, 0, ""), (hit.Item!.Path, hit.Line, hit.LineText));
    }

    [Fact]
    public void Long_line_is_cut_around_the_match()
    {
        var code = new string('x', 300) + "needle" + new string('y', 300);
        var hit = ScriptTree.Build(new[] { Item("a.lua", code) }, new ScriptQuery("needle"), Open).Rows.Single();
        Assert.StartsWith("…xxx", hit.LineText, StringComparison.Ordinal);
        Assert.InRange(hit.LineText.IndexOf("needle", StringComparison.Ordinal), 1, 40);
        Assert.InRange(hit.LineText.Length, 100, 170);
    }

    [Fact]
    public void Filters_work_together_with_search()
    {
        Assert.Equal(new[] { "messaging/events.lua" }, Paths(Build(new ScriptQuery(State: ScriptState.Off))));
        Assert.Equal(new[] { "messaging/checks/version.lua", "messaging-old/a.lua" }, Paths(Build(new ScriptQuery(State: ScriptState.Problems))));
        Assert.Equal(new[] { "messaging/checks/version.lua" }, Paths(Build(new ScriptQuery("события", ScriptType.Check))));
        var nothing = Build(new ScriptQuery("сага"));
        Assert.Empty(nothing.Rows);
        Assert.Equal(0, nothing.Shown);
    }

    [Fact]
    public void Edited_script_stays_visible_when_it_leaves_the_filter() =>
        Assert.Equal(new[] { "messaging/events.lua", "grpc.lua" }, Paths(Build(new ScriptQuery(State: ScriptState.Off), keep: "grpc.lua")));

    [Fact]
    public void Groups_by_type_run_and_tag()
    {
        Assert.Equal(new[]
        {
            "Модель (3)", " grpc.lua", " messaging/events.lua", " messaging-old/a.lua",
            "Проверка (1)", " messaging/checks/version.lua",
            "Библиотека (1)", " lib/wolverine.lua",
        }, Show(Build(new ScriptQuery(Group: ScriptGroup.Type))));

        // скрипт с двумя запусками виден в обеих группах, но считается один раз
        var run = Build(new ScriptQuery(Group: ScriptGroup.Run));
        Assert.Equal(new[] { "Генерация C4", "Проверка качества", "Подключаются через use", "Выключены" },
            run.Rows.Where(r => r.Item is null).Select(r => r.Title).ToArray());
        Assert.Equal(2, Paths(run).Count(p => p == "messaging/checks/version.lua"));
        Assert.Equal(5, run.Shown);

        var tags = Build(new ScriptQuery(Group: ScriptGroup.Tag)).Rows.Where(r => r.Item is null).ToArray();
        Assert.Equal(new[] { ("контракты", 1), ("События", 2), ("Без меток", 3) }, tags.Select(r => (r.Title, r.Count)).ToArray());
    }

    [Fact]
    public void Empty_list_gives_an_empty_tree() => Assert.Empty(ScriptTree.Build([], new ScriptQuery("a"), Open).Rows);

    [Fact]
    public void Search_reads_the_structure_after_the_script()
    {
        var header = ScriptHeaderReader.Read("handler.lua", "script { type = \"template\" }").Header;
        var item = new ScriptItem("handler.lua", header, "template {}\n-- sealed в скрипте", Structure: "namespace A;\n  public sealed class {{event}}Handler;");
        ScriptTreeRow Hit(string text) => Assert.Single(ScriptTree.Build(new[] { item }, new ScriptQuery(text), new HashSet<string>()).Rows);

        Assert.Equal((2, "public sealed class {{event}}Handler;", true), (Hit("public").Line, Hit("public").LineText, Hit("public").InStructure));
        Assert.Equal((2, false), (Hit("sealed").Line, Hit("sealed").InStructure));
    }
}
