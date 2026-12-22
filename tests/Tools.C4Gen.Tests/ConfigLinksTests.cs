using Tools.C4Gen.Config;

namespace Tools.C4Gen.Tests;

/// <summary>
/// Проверка ссылок c4gen.json (0.7.7): каждое правило на стенде Acme (его конфиг читается как редактор — без выбрасывания пустого),
/// «похожие id», строки файла и вывод. Без SDK.
/// </summary>
public class ConfigLinksTests
{
    [Theory]
    [InlineData("c4gen.example.jsonc")]
    [InlineData("tests/fixtures/Acme/c4gen.json")]
    public void Shipped_configs_load_and_pass_check_config(string relativePath)
    {
        var path = Fixture.RepoPath(relativePath);
        var report = ConfigLinks.Report(path, File.ReadAllText(path), Path.GetDirectoryName(path)!);
        Assert.False(report.Failed, report.Text);
        C4GenConfig.Load(path);
    }

    private static string AcmeText => File.ReadAllText(Path.Combine(Fixture.Path("Acme"), "c4gen.json"));

    private static C4GenConfig Acme() => C4GenConfig.Parse(AcmeText, Fixture.Path("Acme"), keepEmpty: true);

    private static IReadOnlyList<ConfigProblem> Check(Action<C4GenConfig> change)
    {
        var config = Acme();
        change(config);
        return ConfigLinks.Check(config);
    }

    private static ConfigProblem Single(IReadOnlyList<ConfigProblem> problems, string rule) =>
        Assert.Single(problems, p => p.Rule == rule);

    [Fact]
    public void Acme_has_no_link_problems()
    {
        Assert.Empty(ConfigLinks.Check(Acme()));
        Assert.Equal("ссылки в порядке", ConfigLinks.Summary([]));
    }

    [Fact]
    public void Source_system_must_exist_and_gets_similar_ids()
    {
        var p = Single(Check(c => c.Sources[0].System = "interna"), ConfigLinks.RuleSourceSystem);
        Assert.Equal(ConfigLevel.Error, p.Level);
        Assert.Equal("$.sources[0].system", p.Path);
        Assert.Equal(new[] { "internal" }, p.Similar.ToArray());
        Assert.Contains("не описана", p.Message);
    }

    [Fact]
    public void Element_system_must_exist()
    {
        var p = Single(Check(c => c.Elements[0].System = "legacy"), ConfigLinks.RuleElementSystem);
        Assert.Equal("$.elements[0].system", p.Path);
        Assert.Empty(p.Similar);
    }

    [Fact]
    public void Element_kind_must_be_in_the_catalog_and_the_catalog_is_passed_in()
    {
        var config = Acme();
        config.Elements.Add(new ElementEntry { Type = "resource", Id = "bus", Kind = "kafka-cluster" });
        var p = Single(ConfigLinks.Check(config), ConfigLinks.RuleKind);
        Assert.Equal("$.elements[2].kind", p.Path);

        // несохранённый вид из «Справочников» тоже считается
        var withKind = new ConfigCatalogs([.. ResourceKinds.BuiltIn, new ResourceKindDef { Id = "kafka-cluster", Base = "queue" }]);
        Assert.Empty(ConfigLinks.Check(config, withKind));

        // опечатка — похожий вид из справочника
        config.Elements[2].Kind = "databse";
        Assert.Contains("database", Single(ConfigLinks.Check(config), ConfigLinks.RuleKind).Similar);
    }

    [Fact]
    public void Link_target_must_be_an_id_or_a_project_key_of_a_record()
    {
        var p = Single(Check(c => c.Actors[0].Uses[0].To = "acme_portl"), ConfigLinks.RuleTarget);
        Assert.Equal("$.actors[0].uses[0].to", p.Path);
        Assert.Equal(new[] { "acme_portal" }, p.Similar.ToArray());

        var call = Single(Check(c => c.Elements[1].Calls.Add(new ElementLink { To = "nowhere" })), ConfigLinks.RuleTarget);
        Assert.Equal("$.elements[1].calls[0].to", call.Path);
        Assert.Empty(call.Similar);
    }

    [Fact]
    public void Owner_must_lead_to_a_service()
    {
        // библиотека без хозяина-записи
        var missing = Single(Check(c => c.Elements.Add(new ElementEntry { Type = "library", Id = "lib", Owner = "paymnts" })), ConfigLinks.RuleOwner);
        Assert.Equal("$.elements[2].owner", missing.Path);

        // хозяин — не сервис
        var notService = Single(Check(c => c.Elements.Add(new ElementEntry { Type = "library", Id = "lib", Owner = "scoring" })), ConfigLinks.RuleOwner);
        Assert.Contains("не сервис", notService.Message);

        // сервис — в порядке
        Assert.Empty(Check(c =>
        {
            c.Elements.Add(new ElementEntry { Type = "service", Id = "payments" });
            c.Elements.Add(new ElementEntry { Type = "library", Id = "lib", Owner = "payments" });
        }));
    }

    [Fact]
    public void Duplicate_ids_are_errors_in_elements_actors_and_systems()
    {
        var elements = Single(Check(c => c.Elements.Add(new ElementEntry { Type = "external", Id = "SCORING" })), ConfigLinks.RuleDuplicate);
        Assert.Equal("$.elements[2].id", elements.Path);
        Assert.Contains("он уже у записи 2", elements.Message);

        var actors = Single(Check(c => c.Actors.Add(new ActorConfig { Id = "client" })), ConfigLinks.RuleDuplicate);
        Assert.Equal("$.actors[1].id", actors.Path);

        var systems = Single(Check(c => c.Systems.Add(new SystemConfig { Id = "internal" })), ConfigLinks.RuleDuplicate);
        Assert.Equal("$.systems[2].id", systems.Path);
    }

    [Fact]
    public void Empty_required_fields_are_errors()
    {
        var problems = Check(c =>
        {
            c.Systems.Add(new SystemConfig());
            c.Actors.Add(new ActorConfig());
            c.Elements[0].Find.Add(new ResourceFind { By = ResourceFind.Code });
            c.Elements[0].Find.Add(new ResourceFind { By = ResourceFind.Section, Path = "Redis*" });   // у section значение не обязательно
            c.Actors[0].Uses.Add(new ElementLink());
        }).Where(p => p.Rule == ConfigLinks.RuleEmpty).Select(p => p.Path).ToArray();
        Assert.Equal(new[] { "$.systems[2].id", "$.elements[0].find[1].value", "$.actors[1].id", "$.actors[0].uses[1].to" }, problems);
    }

    [Fact]
    public void Empty_records_survive_loading_only_with_keepEmpty()
    {
        const string json = """{ "systems": [ { "id": "" } ], "actors": [ { "id": "", "uses": [ { "to": "" } ] } ] }""";
        Assert.Empty(C4GenConfig.Parse(json, "/x").Systems);
        var kept = C4GenConfig.Parse(json, "/x", keepEmpty: true);
        Assert.Equal(new[] { "$.systems[0].id", "$.actors[0].id", "$.actors[0].uses[0].to" },
            ConfigLinks.Check(kept).Select(p => p.Path).ToArray());
    }

    [Fact]
    public void Disabled_target_is_a_warning()
    {
        // выключенная запись без ссылок на неё — не проблема (связь фронта Acme на scoring убрана)
        Assert.Empty(Check(c =>
        {
            c.Elements[0].Calls.Clear();
            c.Elements[1].Enabled = false;
        }));

        var p = Single(Check(c =>
        {
            c.Elements[0].Calls.Clear();
            c.Elements[1].Enabled = false;
            c.Actors[0].Uses.Add(new ElementLink { To = "scoring" });
        }), ConfigLinks.RuleDisabled);
        Assert.Equal(ConfigLevel.Warning, p.Level);
        Assert.Equal("$.actors[0].uses[1].to", p.Path);

        // связь записи (calls) на выключенную запись — то же предупреждение
        var call = Single(Check(c => c.Elements[1].Enabled = false), ConfigLinks.RuleDisabled);
        Assert.Equal("$.elements[0].calls[0].to", call.Path);
    }

    [Fact]
    public void Project_key_instead_of_id_is_a_warning_with_the_id_as_replacement()
    {
        var p = Single(Check(c => c.Actors[0].Uses[0].To = "acme-portal"), ConfigLinks.RuleProjectKey);
        Assert.Equal(ConfigLevel.Warning, p.Level);
        Assert.Equal(new[] { "acme_portal" }, p.Similar.ToArray());
        Assert.Contains("Заменить на acme_portal", p.Hint);
    }

    [Fact]
    public void Project_key_of_a_record_without_id_is_fine()
    {
        Assert.Empty(Check(c =>
        {
            c.Elements.Add(new ElementEntry { Type = "service", Find = [new ResourceFind { By = ResourceFind.Project, Value = "Acme.Payments.Api" }] });
            c.Actors[0].Uses.Add(new ElementLink { To = "Acme.Payments.Api" });
        }));
    }

    [Fact]
    public void Hidden_field_with_a_value_is_a_warning()
    {
        var p = Single(Check(c => c.Elements[1].Role = "gateway"), ConfigLinks.RuleHidden);
        Assert.Equal(ConfigLevel.Warning, p.Level);
        Assert.Equal("$.elements[1].role", p.Path);

        // у записи без типа все поля видны; значение своего типа — не скрытое
        Assert.Empty(Check(c => c.Elements.Add(new ElementEntry { Id = "x", Role = "gateway" })));
        Assert.Empty(Check(c => c.Elements.Add(new ElementEntry { Type = "service", Id = "gw", Role = "gateway" })));
    }

    [Fact]
    public void Calls_of_service_frontend_and_resource_are_checked_like_external_calls()
    {
        // у фронта Acme calls уже есть (acme_portal → scoring)
        Assert.Single(Acme().Elements[0].Calls);
        Assert.Empty(Check(c =>
        {
            c.Elements.Add(new ElementEntry { Type = "service", Id = "pay", Calls = [new ElementLink { To = "acme_portal" }] });
            c.Elements.Add(new ElementEntry { Type = "resource", Id = "pg", Kind = "database", Calls = [new ElementLink { To = "pay" }] });
        }));

        var missing = Single(Check(c => c.Elements.Add(new ElementEntry { Type = "service", Id = "pay", Calls = [new ElementLink { To = "nowhere" }] })),
            ConfigLinks.RuleTarget);
        Assert.Equal("$.elements[2].calls[0].to", missing.Path);
        Assert.Equal(ConfigLevel.Error, missing.Level);
    }

    [Fact]
    public void Library_calls_are_an_error_with_path_while_other_hidden_fields_stay_warnings()
    {
        var problems = Check(c =>
        {
            c.Elements.Add(new ElementEntry { Type = "library", Id = "lib", Calls = [new ElementLink { To = "scoring" }] });   // elements[2]
            c.Elements[1].Role = "gateway";                                                                                     // скрытое поле
        });

        var library = Single(problems, ConfigLinks.RuleLibraryCalls);
        Assert.Equal(ConfigLevel.Error, library.Level);
        Assert.Equal("$.elements[2].calls", library.Path);
        Assert.DoesNotContain(problems, p => p.Rule == ConfigLinks.RuleHidden && p.Path == "$.elements[2].calls");

        var hidden = Single(problems, ConfigLinks.RuleHidden);
        Assert.Equal(ConfigLevel.Warning, hidden.Level);
        Assert.Equal("$.elements[1].role", hidden.Path);
    }

    [Fact]
    public void Second_call_to_the_same_target_is_an_error_pointing_to_the_first()
    {
        // и у внешней системы, и у фронта; регистр id не важен
        var problems = Check(c =>
        {
            c.Elements[1].Calls.Add(new ElementLink { To = "acme_portal", Title = "callback" });
            c.Elements[1].Calls.Add(new ElementLink { To = "ACME_PORTAL", Title = "уведомление" });
            c.Elements[0].Calls.Add(new ElementLink { To = "scoring", Title = "другая подпись" });   // у фронта Acme calls[0] → scoring уже есть
        }).Where(p => p.Rule == ConfigLinks.RuleDuplicateLink).ToList();

        Assert.Equal(2, problems.Count);
        Assert.All(problems, p => Assert.Equal(ConfigLevel.Error, p.Level));
        var external = Assert.Single(problems, p => p.Path.StartsWith("$.elements[1]"));
        Assert.Equal("$.elements[1].calls[1].to", external.Path);
        Assert.Contains("calls[0]", external.Message);
        var frontend = Assert.Single(problems, p => p.Path.StartsWith("$.elements[0]"));
        Assert.Equal("$.elements[0].calls[1].to", frontend.Path);
        Assert.Contains("calls[0]", frontend.Message);
    }

    [Theory]
    [InlineData("acme_portal", "acme-portal")]
    [InlineData("acme-portal", "acme_portal")]
    public void Same_record_by_id_and_by_project_key_is_one_target(string first, string second)
    {
        // id «acme_portal» и ключ проекта «acme-portal» — одна запись реестра: вторая строка — повтор, в каком бы порядке ни шли
        var problems = Check(c => c.Elements.Add(new ElementEntry
        {
            Type = "service", Id = "pay",
            Calls = [new ElementLink { To = first, Title = "первая" }, new ElementLink { To = second, Title = "вторая" }],
        }));

        var duplicate = Single(problems, ConfigLinks.RuleDuplicateLink);
        Assert.Equal(ConfigLevel.Error, duplicate.Level);
        Assert.Equal("$.elements[2].calls[1].to", duplicate.Path);
        Assert.Contains("calls[0]", duplicate.Message);

        // неизвестные цели — по тексту: «нет в реестре» у первой, повтор у второй
        var unknown = Check(c => c.Elements.Add(new ElementEntry
        {
            Type = "service", Id = "pay", Calls = [new ElementLink { To = "nowhere" }, new ElementLink { To = "NOWHERE" }],
        }));
        Assert.Equal("$.elements[2].calls[0].to", Single(unknown, ConfigLinks.RuleTarget).Path);
        Assert.Equal("$.elements[2].calls[1].to", Single(unknown, ConfigLinks.RuleDuplicateLink).Path);
    }

    [Fact]
    public void Hidden_fields_are_listed_and_cleared_for_the_card()
    {
        var entry = new ElementEntry { Type = "library", Id = "lib", Role = "gateway", Kind = "database", Calls = [new ElementLink { To = "x" }] };
        var hidden = ConfigLinks.HiddenFields(entry).Select(p => p.Name).Order().ToArray();
        Assert.Equal(new[] { "Calls", "Kind", "Role" }, hidden);

        foreach (var property in ConfigLinks.HiddenFields(entry)) ConfigLinks.Clear(entry, property);
        Assert.Null(entry.Role);
        Assert.Null(entry.Kind);
        Assert.Empty(entry.Calls);
        Assert.Empty(ConfigLinks.HiddenFields(entry));

        // calls теперь у ресурса свой (v74): не скрытое поле
        Assert.Empty(ConfigLinks.HiddenFields(new ElementEntry { Type = "resource", Id = "db", Calls = [new ElementLink { To = "x" }] }));
    }

    [Fact]
    public void Errors_come_before_warnings_and_summary_counts_both()
    {
        var problems = Check(c =>
        {
            c.Elements[1].Role = "gateway";
            c.Sources[0].System = "nope";
            c.Actors[0].Uses[0].To = "acme-portal";
        });
        Assert.Equal(new[] { ConfigLevel.Error, ConfigLevel.Warning, ConfigLevel.Warning }, problems.Select(p => p.Level).ToArray());
        Assert.Equal("1 ошибка, 2 предупреждения", ConfigLinks.Summary(problems));
    }

    [Fact]
    public void Similar_ids_are_close_by_edit_distance_and_exclude_the_value()
    {
        Assert.Equal(new[] { "internal_gw" }, ConfigLinks.SimilarIds("external_gw", ["internal_gw", "acme_portal", "external_gw"]).ToArray());
        Assert.Empty(ConfigLinks.SimilarIds("zzz", ["internal_gw"]));
        Assert.Equal(3, ConfigLinks.SimilarIds("redis", ["redis1", "redis2", "redis3", "redis4"]).Count);
    }

    [Fact]
    public void Check_config_prints_the_format_first_and_the_links_after_it()
    {
        var ok = ConfigLinks.Report("c4gen.json", AcmeText, Fixture.Path("Acme"));
        Assert.True(ok.FormatOk);
        Assert.False(ok.Failed);
        Assert.Contains("в формате c4gen, ошибок нет.", ok.Text);
        Assert.Contains("ссылки в порядке", ok.Text);

        var json = AcmeText.Replace("\"to\": \"acme_portal\"", "\"to\": \"acme-portl\"").Replace("\"system\": \"external\" }", "\"system\": \"extrnal\" }");
        var bad = ConfigLinks.Report("c4gen.json", json, Fixture.Path("Acme"));
        Assert.True(bad.Failed);
        Assert.Equal(2, bad.Errors);
        Assert.True(bad.Text.IndexOf("в формате c4gen", StringComparison.Ordinal) < bad.Text.IndexOf("ссылки — 2 ошибки.", StringComparison.Ordinal));
        Assert.Contains("«acme-portl» — нет в реестре", bad.Text);
        Assert.Contains("Похожие: acme_portal", bad.Text);

        // только предупреждения — не сбой
        var warn = ConfigLinks.Report("c4gen.json", AcmeText.Replace("\"to\": \"acme_portal\"", "\"to\": \"acme-portal\""), Fixture.Path("Acme"));
        Assert.False(warn.Failed);
        Assert.Equal(1, warn.Warnings);

        // не в формате — ссылки не проверяются
        var old = ConfigLinks.Report("c4gen.json", """{ "nmae": "x" }""", Fixture.Path("Acme"));
        Assert.True(old.Failed);
        Assert.False(old.FormatOk);
        Assert.Contains("Ссылки не проверены", old.Text);
    }

    [Fact]
    public void Problems_get_file_lines_and_check_config_text_lists_them()
    {
        var json = AcmeText.Replace("\"system\": \"internal\" }", "\"system\": \"interna\" }");
        var config = C4GenConfig.Parse(json, Fixture.Path("Acme"), keepEmpty: true);
        var problems = ConfigLinks.WithLines(ConfigLinks.Check(config), json);
        var p = Assert.Single(problems);
        Assert.Equal(json[..json.IndexOf("interna", StringComparison.Ordinal)].Count(ch => ch == '\n') + 1, p.Line);

        var text = ConfigLinks.ToText("c4gen.json", problems);
        Assert.Contains("c4gen.json: ссылки — 1 ошибка.", text);
        Assert.Contains($"sources[0].system · строка {p.Line}", text);
        Assert.Contains("ошибка: система «interna» не описана", text);
        Assert.Contains("Возможно, internal.", text);
        Assert.Contains("ссылки в порядке", ConfigLinks.ToText("c4gen.json", []));
    }
}
