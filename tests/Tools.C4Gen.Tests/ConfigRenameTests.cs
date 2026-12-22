using Tools.C4Gen.Config;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Tests;

/// <summary>
/// «Переименовать везде» (0.7.18): места со ссылками на id (<see cref="ConfigLinks.References"/>), замена
/// (<see cref="ConfigLinks.Rename"/>) на стенде Acme и поиск и замена в <c>manual/*.c4</c> (<see cref="ManualRefs"/>). Без SDK.
/// </summary>
public class ConfigRenameTests
{
    private static C4GenConfig Acme() =>
        C4GenConfig.Parse(File.ReadAllText(Path.Combine(Fixture.Path("Acme"), "c4gen.json")), Fixture.Path("Acme"), keepEmpty: true);

    private static string[] Paths(IEnumerable<ConfigReference> references) => references.Select(r => r.Path).ToArray();

    // ------------------------------------------------------------------ запись реестра

    [Fact]
    public void Element_references_are_actor_uses_external_calls_and_library_owner()
    {
        var config = Acme();
        config.Elements[1].Calls.Add(new ElementLink { To = "acme_portal", Title = "callback" });
        config.Elements.Add(new ElementEntry { Type = "library", Id = "lib", Owner = "acme_portal" });

        var references = ConfigLinks.References(config, LinkKind.Element, "acme_portal");

        Assert.Equal(new[] { "$.actors[0].uses[0].to", "$.elements[1].calls[0].to", "$.elements[2].owner" }, Paths(references));
        Assert.All(references, r => Assert.Equal(LinkKind.Element, r.Kind));
        Assert.Equal("actors[0].uses[0].to", references[0].Place);
        Assert.Equal("актор client — работает через", references[0].Text);
        Assert.Equal("запись scoring — вызывает", references[1].Text);
        Assert.Equal("библиотека lib — хозяин", references[2].Text);
    }

    [Fact]
    public void References_ignore_case_but_not_project_keys_or_fields_the_type_does_not_use()
    {
        var config = Acme();
        config.Actors[0].Uses.Add(new ElementLink { To = "ACME_PORTAL" });       // тот же id, другой регистр — ссылка
        config.Actors[0].Uses.Add(new ElementLink { To = "acme-portal" });       // имя проекта — не ссылка на id
        config.Elements.Add(new ElementEntry { Type = "service", Id = "svc", Owner = "acme_portal" });   // owner у сервиса не используется

        Assert.Equal(new[] { "$.actors[0].uses[0].to", "$.actors[0].uses[1].to" },
            Paths(ConfigLinks.References(config, LinkKind.Element, "acme_portal")));
    }

    [Fact]
    public void A_record_nobody_points_to_has_no_references_and_an_actor_never_has_any()
    {
        var config = Acme();
        Assert.Empty(ConfigLinks.References(config, LinkKind.Element, "acme_portal_missing"));
        // на scoring в Acme ссылается связь фронта (v74: calls у всех типов, кроме библиотеки)
        var scoring = Assert.Single(ConfigLinks.References(config, LinkKind.Element, "scoring"));
        Assert.Equal("$.elements[0].calls[0].to", scoring.Path);
        Assert.Empty(ConfigLinks.References(config, LinkKind.Element, ""));
        Assert.Empty(ConfigLinks.References(config, LinkKind.Actor, "client"));
        Assert.Empty(ConfigLinks.Rename(config, LinkKind.Actor, "client", "customer"));
    }

    [Fact]
    public void Renaming_the_id_alone_breaks_links_and_Rename_mends_every_place()
    {
        var config = Acme();
        config.Elements.Add(new ElementEntry { Type = "service", Id = "payments" });                      // elements[2]
        config.Elements.Add(new ElementEntry { Type = "library", Id = "lib", Owner = "payments" });       // elements[3]
        config.Elements[1].Calls.Add(new ElementLink { To = "payments" });
        config.Actors[0].Uses.Add(new ElementLink { To = "payments" });
        Assert.Empty(ConfigLinks.Check(config).Where(p => p.Level == ConfigLevel.Error));

        // смена id в карточке: ссылки ещё на старый id — проверка их видит
        config.Elements[2].Id = "billing";
        var broken = ConfigLinks.Check(config).Where(p => p.Level == ConfigLevel.Error).Select(p => p.Path).Order().ToArray();
        Assert.Equal(new[] { "$.actors[0].uses[1].to", "$.elements[1].calls[0].to", "$.elements[3].owner" }, broken);

        var renamed = ConfigLinks.Rename(config, LinkKind.Element, "payments", "billing");

        Assert.Equal(3, renamed.Count);
        Assert.Equal("billing", config.Actors[0].Uses[1].To);
        Assert.Equal("billing", config.Elements[1].Calls[0].To);
        Assert.Equal("billing", config.Elements[3].Owner);
        Assert.Equal("acme_portal", config.Actors[0].Uses[0].To);   // чужие ссылки не задеты
        Assert.Equal("billing", config.Elements[2].Id);             // сама запись — как была
        Assert.Empty(ConfigLinks.Check(config).Where(p => p.Level == ConfigLevel.Error));
        Assert.Empty(ConfigLinks.References(config, LinkKind.Element, "payments"));
    }

    [Fact]
    public void Rename_to_the_same_or_a_blank_id_changes_nothing()
    {
        var config = Acme();
        Assert.Empty(ConfigLinks.Rename(config, LinkKind.Element, "acme_portal", "acme_portal"));
        Assert.Empty(ConfigLinks.Rename(config, LinkKind.Element, "acme_portal", "  "));
        Assert.Equal("acme_portal", config.Actors[0].Uses[0].To);

        // новый id обрезается; смена только регистра — переименование (в manual регистр различается)
        Assert.Single(ConfigLinks.Rename(config, LinkKind.Element, "acme_portal", " Acme_Portal "));
        Assert.Equal("Acme_Portal", config.Actors[0].Uses[0].To);
    }

    // ------------------------------------------------------------------ система

    [Fact]
    public void System_references_are_sources_and_records_and_rename_mends_them()
    {
        var config = Acme();
        var references = ConfigLinks.References(config, LinkKind.System, "external");
        Assert.Equal(new[] { "$.sources[1].system", "$.elements[0].system" }, Paths(references));
        Assert.Equal("источник Acme.External — система", references[0].Text);
        Assert.Equal("запись acme_portal — система", references[1].Text);

        config.Systems[1].Id = "outer";
        Assert.Equal(2, ConfigLinks.Check(config).Count(p => p.Level == ConfigLevel.Error));
        Assert.Equal(2, ConfigLinks.Rename(config, LinkKind.System, "external", "outer").Count);
        Assert.Equal("outer", config.Sources[1].System);
        Assert.Equal("outer", config.Elements[0].System);
        Assert.Empty(ConfigLinks.Check(config));
    }

    // ------------------------------------------------------------------ manual/*.c4

    private const string ManualText =
        "model {\n" +
        "  extend internal.payments {\n" +
        "    -> redis 'redis queue'      // redis — комментарий\n" +
        "  }\n" +
        "  extend redis {\n" +
        "    metadata { note 'redis' }\n" +
        "  }\n" +
        "  internal.redis -> redis_cache\n" +
        "  my-redis -> redis.child\n" +
        "}\n";

    [Fact]
    public void Manual_match_is_the_element_name_not_a_string_comment_or_part_of_another_name()
    {
        using var dir = new TempDir();
        dir.Write("manual/manual.c4", ManualText);

        var hit = Assert.Single(ManualRefs.Find(dir.Path, "redis"));
        Assert.Equal("manual/manual.c4", hit.File);
        Assert.Equal(3, hit.Count);   // «-> redis», «extend redis», «redis.child»

        var replaced = ManualRefs.Replace(ManualText, "redis", "cache", out var count);
        Assert.Equal(3, count);
        Assert.Contains("-> cache 'redis queue'      // redis — комментарий", replaced);
        Assert.Contains("extend cache {", replaced);
        Assert.Contains("note 'redis'", replaced);
        Assert.Contains("internal.redis -> redis_cache", replaced);
        Assert.Contains("my-redis -> cache.child", replaced);
    }

    [Fact]
    public void Manual_scanner_skips_escaped_quotes_and_block_comments_and_is_case_sensitive()
    {
        const string text = "-> redis 'it\\'s redis' \"redis\" /* redis */ Redis";
        var replaced = ManualRefs.Replace(text, "redis", "cache", out var count);
        Assert.Equal(1, count);
        Assert.Equal("-> cache 'it\\'s redis' \"redis\" /* redis */ Redis", replaced);
    }

    [Fact]
    public void Manual_find_looks_only_into_manual_including_subfolders()
    {
        using var dir = new TempDir();
        dir.Write("manual/a.c4", "-> redis\n");
        dir.Write("manual/sub/b.c4", "extend redis { }\n-> redis\n");
        dir.Write("manual/c.c4", "-> postgres\n");
        dir.Write("landscape.c4", "-> redis\n");   // сгенерированное — не manual

        var hits = ManualRefs.Find(dir.Path, "redis");
        Assert.Equal(new[] { "manual/a.c4:1", "manual/sub/b.c4:2" }, hits.Select(h => $"{h.File}:{h.Count}").ToArray());
        Assert.Empty(ManualRefs.Find(dir.Path, ""));
        Assert.Empty(ManualRefs.Find(Path.Combine(dir.Path, "nowhere"), "redis"));
    }

    [Fact]
    public void Manual_apply_writes_only_the_chosen_files_inside_manual()
    {
        using var dir = new TempDir();
        dir.Write("manual/a.c4", "-> redis\n");
        dir.Write("manual/b.c4", "-> redis\n");
        dir.Write("landscape.c4", "-> redis\n");

        var written = ManualRefs.Apply(dir.Path,
            [new ManualRename("redis", "cache", ["manual/a.c4", "landscape.c4", "../manual/a.c4", "manual/missing.c4"])]);

        Assert.Equal(new[] { "manual/a.c4" }, written.ToArray());
        Assert.Equal("-> cache\n", File.ReadAllText(Path.Combine(dir.Path, "manual", "a.c4")));
        Assert.Equal("-> redis\n", File.ReadAllText(Path.Combine(dir.Path, "manual", "b.c4")));       // не выбран
        Assert.Equal("-> redis\n", File.ReadAllText(Path.Combine(dir.Path, "landscape.c4")));         // вне manual
    }

    [Fact]
    public void Manual_apply_gives_each_rename_its_own_files_in_order_and_keeps_hand_edits()
    {
        using var dir = new TempDir();
        var a = dir.Write("manual/a.c4", "-> a\n-> c\n-> pg\n");
        var b = dir.Write("manual/b.c4", "-> pg\n");

        // у «pg → db» подтверждён только b.c4; «a → b» и затем «c → a» — по порядку: «c» становится «a» и дальше не переименовывается
        var written = ManualRefs.Apply(dir.Path,
        [
            new ManualRename("a", "b", ["manual/a.c4"]),
            new ManualRename("c", "a", ["manual/a.c4"]),
            new ManualRename("pg", "db", ["manual/b.c4"]),
        ]);

        Assert.Equal(2, written.Count);
        Assert.Equal("-> b\n-> a\n-> pg\n", File.ReadAllText(a));
        Assert.Equal("-> db\n", File.ReadAllText(b));

        // правка руками за время ожидания не откатывается: пишется поверх текста с диска; нет совпадений — файл не трогается
        File.WriteAllText(a, "-> b\n// моя правка\n");
        Assert.Empty(ManualRefs.Apply(dir.Path, [new ManualRename("redis", "cache", ["manual/a.c4"])]));
        Assert.Equal("-> b\n// моя правка\n", File.ReadAllText(a));
    }

    // ------------------------------------------------------------------ очередь переименований manual (полоса состояния)

    [Fact]
    public void Plan_keeps_added_renames_in_order_and_counts_distinct_files()
    {
        var plan = new ManualRenamePlan();
        Assert.True(plan.IsEmpty);

        plan.Add("redis", "cache", ["manual/a.c4", "manual/b.c4"]);
        plan.Add("pg", "db", ["manual/b.c4"]);
        plan.Add("kafka", "bus", []);          // файлов нет — нечего записывать
        plan.Add(" same ", "same", ["manual/c.c4"]);   // тот же id — нечего записывать

        Assert.Equal(new[] { "redis → cache", "pg → db" }, plan.Items.Select(i => $"{i.Old} → {i.New}").ToArray());
        Assert.Equal(2, plan.FileCount);
        Assert.False(plan.IsEmpty);
    }

    [Fact]
    public void Plan_joins_a_chain_into_one_rename_and_drops_a_rename_that_was_taken_back()
    {
        var plan = new ManualRenamePlan();
        plan.Add("a", "b", ["manual/x.c4"]);
        plan.Add("b", "c", ["manual/y.c4"]);   // запись переименовали ещё раз до сохранения

        var chain = Assert.Single(plan.Items);
        Assert.Equal(("a", "c"), (chain.Old, chain.New));
        Assert.Equal(new[] { "manual/x.c4", "manual/y.c4" }, chain.Files.ToArray());

        plan.Add("c", "a", []);   // вернули как было
        Assert.True(plan.IsEmpty);
    }

    [Fact]
    public void Plan_applies_to_disk_and_a_single_rename_can_be_taken_back()
    {
        using var dir = new TempDir();
        var x = dir.Write("manual/x.c4", "-> a\n-> pg\n");

        var plan = new ManualRenamePlan();
        plan.Add("a", "b", ["manual/x.c4"]);
        plan.Add("pg", "db", ["manual/x.c4"]);
        Assert.True(plan.Remove(plan.Items[1]));       // «Вернуть» у одной строки
        Assert.False(plan.Remove(new ManualRename("zzz", "yyy", ["manual/x.c4"])));

        Assert.Equal(new[] { "manual/x.c4" }, plan.Apply(dir.Path).ToArray());
        Assert.Equal("-> b\n-> pg\n", File.ReadAllText(x));

        plan.Clear();
        Assert.Empty(plan.Apply(dir.Path));
    }
}
