using System.Text.Json.Nodes;
using Tools.C4Gen.Config;

namespace Tools.C4Gen.Tests;

/// <summary>
/// Слияние моих правок формы с правками c4gen.json снаружи (v53): на тексте Acme с комментариями, как в
/// <see cref="JsoncWriterTests"/>. Три снимка — сохранённый (основа), диск и форма; снимок слияния пишется в текст диска.
/// </summary>
public sealed class ConfigMergeTests
{
    private static readonly string Dir = JsoncWriterTests.Dir;
    private static readonly string Base = JsoncWriterTests.Base;

    private static JsonNode? Snap(string text) => ConfigDiff.Snapshot(C4GenConfig.Parse(text, Dir));

    /// <summary>Форма: Acme из <see cref="Base"/> с правкой.</summary>
    private static JsonNode? Form(Action<C4GenConfig> change)
    {
        var config = C4GenConfig.Parse(Base, Dir);
        change(config);
        config.Normalize(Dir);
        return ConfigDiff.Snapshot(config);
    }

    /// <summary>Диск: текст файла после правки «снаружи» (точечно, как сохранил бы редактор).</summary>
    private static string Disk(Action<C4GenConfig> change)
    {
        var config = C4GenConfig.Parse(Base, Dir);
        change(config);
        config.Normalize(Dir);
        var result = ConfigFile.Render(Base, config);
        Assert.True(result.Ok, result.Error);
        return result.Text;
    }

    private static string Replace(string text, string before, string after)
    {
        Assert.Contains(before, text);
        return text.Replace(before, after);
    }

    /// <summary>Снимок слияния → текст диска; сверка: файл читается, и его снимок — это слияние.</summary>
    private static string Write(string disk, JsonNode merged)
    {
        var result = JsoncWriter.Write(disk, merged, Dir);
        Assert.True(result.Ok, result.Error);
        Assert.Empty(ConfigDiff.Compare(Snap(result.Text), merged));
        return result.Text;
    }

    private static ElementEntry Element(C4GenConfig config, string id) => config.Elements.First(e => e.Id == id);

    private static ISet<string> None() => new HashSet<string>();

    [Fact]
    public void Different_keys_merge_without_conflict_and_keep_their_lines()
    {
        // снаружи — title у scoring, у меня — уровень правила в quality
        var disk = Disk(c => Element(c, "scoring").Title = "Скоринг БКИ");
        var saved = Snap(Base);
        var form = Form(c => c.Quality.Rules["ARCH001"] = "error");

        var result = ConfigMerge.Compare(saved, Snap(disk), form);

        Assert.Empty(result.Conflicts);
        Assert.Equal("elements[scoring].title", Assert.Single(result.Theirs).Path);
        Assert.Equal("quality.rules.ARCH001", Assert.Single(result.Mine).Path);

        var text = Write(disk, ConfigMerge.Merge(saved, Snap(disk), form, None()));
        Assert.Contains("\"title\": \"Скоринг БКИ\"", text);                          // их строка на месте
        Assert.Contains("\"ARCH001\": \"error\"", text);                               // моя — добавлена
        Assert.Contains("\"ARCH008\": \"warning\"", text);
        Assert.Contains("// договор до 2027", text);                                   // комментарии остались
        Assert.Contains("// транзитивные реализации — шум, пока не починили", text);
        Assert.Contains("// платёжный контур — согласовать с владельцем", text);
    }

    [Fact]
    public void Comment_added_outside_is_not_a_change_and_survives_the_write()
    {
        var disk = Replace(Base, "  // ── реестр\n", "  // ── реестр\n  // добавлено в VS Code\n");
        var saved = Snap(Base);
        var form = Form(c => c.Quality.Rules["ARCH001"] = "error");

        var result = ConfigMerge.Compare(saved, Snap(disk), form);

        Assert.Empty(result.Theirs);   // снимки равны — в ключах разницы нет
        Assert.Empty(result.Conflicts);
        Assert.Equal("quality.rules.ARCH001", Assert.Single(result.Mine).Path);

        var text = Write(disk, ConfigMerge.Merge(saved, Snap(disk), form, None()));
        Assert.Contains("// добавлено в VS Code", text);
        Assert.Contains("\"ARCH001\": \"error\"", text);
    }

    [Fact]
    public void The_same_edit_on_both_sides_is_neither_conflict_nor_mine()
    {
        var disk = Disk(c => Element(c, "scoring").Title = "Скоринг БКИ");
        var saved = Snap(Base);
        var form = Form(c => Element(c, "scoring").Title = "Скоринг БКИ");

        var result = ConfigMerge.Compare(saved, Snap(disk), form);

        Assert.Empty(result.Conflicts);
        Assert.Empty(result.Mine);
        Assert.Equal("elements[scoring].title", Assert.Single(result.Theirs).Path);
        Assert.Empty(ConfigDiff.Compare(ConfigMerge.Merge(saved, Snap(disk), form, None()), Snap(disk)));
    }

    [Fact]
    public void Record_removed_outside_and_edited_by_me_is_one_conflict_on_the_record()
    {
        var disk = Disk(c => c.Elements.RemoveAll(e => e.Id == "scoring"));
        var saved = Snap(Base);
        var form = Form(c =>
        {
            Element(c, "scoring").Title = "Скоринг БКИ";
            Element(c, "scoring").Description = "поправил у себя";   // два моих изменения в одной записи — спор один
        });

        var result = ConfigMerge.Compare(saved, Snap(disk), form);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("elements[scoring]", conflict.Path);
        Assert.Equal(2, conflict.Mine.Count);
        Assert.Equal(ConfigChangeKind.Removed, Assert.Single(conflict.Theirs).Kind);
        Assert.Empty(result.Mine);
        Assert.NotNull(conflict.Saved);
        Assert.NotNull(conflict.Form);
        Assert.Null(conflict.Disk);
        Assert.Equal("(нет)", conflict.TheirsText);

        // «моё» — запись возвращается с моими правками
        var mine = C4GenConfig.Parse(Write(disk, ConfigMerge.Merge(saved, Snap(disk), form, new HashSet<string> { "elements[scoring]" })), Dir);
        var back = Element(mine, "scoring");
        Assert.Equal("Скоринг БКИ", back.Title);
        Assert.Equal("поправил у себя", back.Description);

        // «снаружи» — записи нет
        var theirs = C4GenConfig.Parse(Write(disk, ConfigMerge.Merge(saved, Snap(disk), form, None())), Dir);
        Assert.DoesNotContain(theirs.Elements, e => e.Id == "scoring");
    }

    [Fact]
    public void Record_edited_outside_and_removed_by_me_is_a_conflict_too()
    {
        var disk = Disk(c => Element(c, "scoring").Title = "Скоринг БКИ");
        var saved = Snap(Base);
        var form = Form(c => c.Elements.RemoveAll(e => e.Id == "scoring"));

        var result = ConfigMerge.Compare(saved, Snap(disk), form);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("elements[scoring]", conflict.Path);
        Assert.Equal("elements[scoring].title", Assert.Single(conflict.Theirs).Path);

        var mine = C4GenConfig.Parse(Write(disk, ConfigMerge.Merge(saved, Snap(disk), form, new HashSet<string> { "elements[scoring]" })), Dir);
        Assert.DoesNotContain(mine.Elements, e => e.Id == "scoring");
        var theirs = C4GenConfig.Parse(Write(disk, ConfigMerge.Merge(saved, Snap(disk), form, None())), Dir);
        Assert.Equal("Скоринг БКИ", Element(theirs, "scoring").Title);
    }

    [Fact]
    public void Both_changed_name_differently_is_a_conflict_with_a_choice()
    {
        var disk = Disk(c => c.Name = "Acme · диск");
        var saved = Snap(Base);
        var form = Form(c =>
        {
            c.Name = "Acme · форма";
            c.Quality.Rules["ARCH001"] = "error";   // этот ключ без спора — сливается при любом выборе
        });

        var result = ConfigMerge.Compare(saved, Snap(disk), form);

        var conflict = Assert.Single(result.Conflicts);
        Assert.Equal("name", conflict.Path);
        Assert.Equal("Acme", conflict.SavedText);
        Assert.Equal("Acme · форма", conflict.MineText);
        Assert.Equal("Acme · диск", conflict.TheirsText);
        Assert.Equal("quality.rules.ARCH001", Assert.Single(result.Mine).Path);
        Assert.Equal(2, result.MineCount);

        var mine = C4GenConfig.Parse(Write(disk, ConfigMerge.Merge(saved, Snap(disk), form, new HashSet<string> { "name" })), Dir);
        Assert.Equal("Acme · форма", mine.Name);
        Assert.Equal("error", mine.Quality.Rules["ARCH001"]);

        var theirs = C4GenConfig.Parse(Write(disk, ConfigMerge.Merge(saved, Snap(disk), form, None())), Dir);
        Assert.Equal("Acme · диск", theirs.Name);
        Assert.Equal("error", theirs.Quality.Rules["ARCH001"]);
    }

    [Fact]
    public void Conflict_paths_are_compared_by_steps_not_by_text()
    {
        // elements[x] и elements[xy] — разные записи, хотя «elements[x» — начало строки второго пути
        var saved = JsonNode.Parse("""{ "elements": [ { "id": "x", "title": "a" }, { "id": "xy", "title": "a" } ] }""");
        var disk = JsonNode.Parse("""{ "elements": [ { "id": "x", "title": "a" }, { "id": "xy", "title": "диск" } ] }""");
        var form = JsonNode.Parse("""{ "elements": [ { "id": "x", "title": "форма" }, { "id": "xy", "title": "a" } ] }""");

        var result = ConfigMerge.Compare(saved, disk, form);

        Assert.Empty(result.Conflicts);
        Assert.Equal("elements[x].title", Assert.Single(result.Mine).Path);
        Assert.Equal("elements[xy].title", Assert.Single(result.Theirs).Path);
        var merged = ConfigMerge.Merge(saved, disk, form, None());
        Assert.Equal("форма", (string?)merged["elements"]![0]!["title"]);
        Assert.Equal("диск", (string?)merged["elements"]![1]!["title"]);
    }

    [Fact]
    public void Apply_after_puts_an_added_record_where_the_form_has_it_and_revert_still_works()
    {
        var saved = JsonNode.Parse("""{ "elements": [ { "id": "a" }, { "id": "c" } ] }""");
        var form = JsonNode.Parse("""{ "elements": [ { "id": "a" }, { "id": "b" }, { "id": "c" } ] }""");
        var added = Assert.Single(ConfigDiff.Compare(saved, form));
        Assert.Equal(ConfigChangeKind.Added, added.Kind);

        // диск — как сохранённый, плюс чужая запись в начале: «моя» встаёт по месту в форме (второй), но не за пределы массива
        var disk = JsonNode.Parse("""{ "elements": [ { "id": "z" }, { "id": "a" }, { "id": "c" } ] }""");
        var applied = ConfigPatch.Apply(disk, added, after: true, positionFrom: form);
        Assert.Equal(new[] { "z", "b", "a", "c" }, applied["elements"]!.AsArray().Select(x => (string?)x!["id"]).ToArray());
        Assert.Equal(3, disk!["elements"]!.AsArray().Count);   // исходный снимок не менялся

        // Revert — Apply(after: false) по сохранённому: запись убирается
        var reverted = ConfigPatch.Revert(form, added, saved);
        Assert.Equal(new[] { "a", "c" }, reverted["elements"]!.AsArray().Select(x => (string?)x!["id"]).ToArray());
    }
}
