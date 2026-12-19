using System.Text.Json.Nodes;
using Tools.C4Gen.Config;
using Tools.C4Gen.Orchestration;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Tests;

/// <summary>
/// Форма настроек анализатора по схеме манифеста (0.7.24, v70): группы из поля group, типы полей, совместимость со старыми
/// схемами без group, правка одного ключа без потери остальных (в том числе значений Sonar не по схеме) и точечная
/// запись JSONC на Acme.
/// </summary>
public sealed class AnalyzerSettingsFormTests
{
    private static AnalyzerManifest Manifest(string project, string file) => ProtocolJson.ReadManifestFile(Fixture.RepoPath("src", project, file));

    private static IReadOnlyList<SettingGroup> Dotnet()
    {
        var groups = AnalyzerSettingsForm.Load(Manifest("Tools.C4Gen.Analyzer.Dotnet", "c4gen-analyzer.json"), out var problem);
        Assert.Null(problem);
        return groups;
    }

    private static SettingField Field(IReadOnlyList<SettingGroup> groups, string path) =>
        groups.SelectMany(g => g.Fields).SelectMany(f => f.Children.Prepend(f)).Single(f => f.Path == path);

    private static string GroupOf(IReadOnlyList<SettingGroup> groups, string name) =>
        groups.Single(g => g.Fields.Any(f => f.Name == name)).Title;

    [Fact]
    public void Dotnet_schema_is_split_into_groups_with_sonar_kept_together()
    {
        var groups = Dotnet();

        Assert.Equal(new[] { "Файлы", "Что разбирать", "HTTP-клиенты", "Шлюзы", "Слайсы", "События", "Проверка кода" },
            groups.Select(g => g.Title).ToArray());
        Assert.Equal(17, groups.Sum(g => g.Fields.Count));
        foreach (var key in new[] { CodeAnalysisSettings.PackagesKey, CodeAnalysisSettings.RulesKey, CodeAnalysisSettings.ExcludeKey, CodeAnalysisSettings.ConfigKey, CodeAnalysisSettings.TimeoutKey })
            Assert.Equal("Проверка кода", GroupOf(groups, key));
    }

    [Fact]
    public void Field_kinds_follow_the_schema()
    {
        var groups = Dotnet();

        Assert.Equal(SettingKind.List, Field(groups, "configFiles").Kind);
        Assert.Equal("appsettings.json, appsettings.*.json, ocelot*.json, yarp*.json, reverseproxy*.json", Field(groups, "configFiles").DefaultText);
        Assert.Equal(SettingKind.Flags, Field(groups, "disabled").Kind);
        Assert.Contains("grpc", Field(groups, "disabled").Options);
        Assert.Equal(SettingKind.Choice, Field(groups, "crossServiceDetail").Kind);
        Assert.Equal(SettingKind.Bool, Field(groups, "apiCatalog").Kind);
        Assert.Equal(SettingKind.Json, Field(groups, "httpConfigTemplates").Kind);
        var timeout = Field(groups, "codeAnalysisTimeout");
        Assert.Equal(SettingKind.Number, timeout.Kind);
        Assert.True(timeout.IsInteger);

        // events — поля вместо сырого JSON: три списка и таблица издателей
        var events = Field(groups, "events");
        Assert.Equal(SettingKind.Object, events.Kind);
        Assert.Equal(new[] { "events.baseTypes", "events.handlerMethods", "events.publishMethods", "events.publishers" },
            events.Children.Select(c => c.Path).ToArray());
        Assert.Equal(SettingKind.List, Field(groups, "events.baseTypes").Kind);
        Assert.Equal(SettingKind.Map, Field(groups, "events.publishers").Kind);
    }

    [Fact]
    public void Node_and_factorio_schemas_have_groups_for_every_field()
    {
        foreach (var (project, file) in new[] { ("Tools.C4Gen.Analyzer.Node", "c4gen-analyzer.json"), ("Tools.C4Gen.Analyzer.Factorio", "c4gen-analyzer.json") })
        {
            var groups = AnalyzerSettingsForm.Load(Manifest(project, file), out var problem);
            Assert.Null(problem);
            Assert.True(groups.Count > 1, project);
            Assert.DoesNotContain(groups, g => g.Title == AnalyzerSettingsForm.DefaultGroup);
        }
    }

    [Fact]
    public void Old_schema_without_group_is_one_group_settings()
    {
        var schema = JsonNode.Parse("""
            { "properties": {
                "paths": { "type": "array", "items": { "type": "string" }, "title": "Пути" },
                "weak": { "type": "boolean", "default": true },
                "odd": { "type": "array", "items": { "type": "object" } }
            } }
            """)!.AsObject();

        var group = Assert.Single(AnalyzerSettingsForm.Parse(schema));
        Assert.Equal("Настройки", group.Title);
        Assert.Equal(new[] { "paths", "weak", "odd" }, group.Fields.Select(f => f.Name).ToArray());
        Assert.Equal("weak", group.Fields[1].Title);
        Assert.Equal(SettingKind.Json, group.Fields[2].Kind);
    }

    [Fact]
    public void Manifest_without_schema_has_no_form_and_missing_schema_is_reported()
    {
        using var temp = new TempDir();
        var none = new AnalyzerManifest { Id = "go", Directory = temp.Path };
        Assert.Empty(AnalyzerSettingsForm.Load(none, out var noProblem));
        Assert.Null(noProblem);

        var missing = new AnalyzerManifest { Id = "go", Directory = temp.Path, Config = new ConfigInfo { Schema = "go.schema.json" } };
        Assert.Empty(AnalyzerSettingsForm.Load(missing, out var problem));
        Assert.Contains("не найдена", problem);

        File.WriteAllText(Path.Combine(temp.Path, "go.schema.json"), "{ broken");
        Assert.Empty(AnalyzerSettingsForm.Load(missing, out var broken));
        Assert.Contains("не читается", broken);
    }

    [Fact]
    public void Set_changes_one_key_and_reset_removes_it()
    {
        var settings = JsonNode.Parse("""{ "custom": 1, "events": { "baseTypes": ["IEvent"] }, "codeAnalyzers": ["A", "B"] }""")!.AsObject();

        settings = AnalyzerSettingsForm.Set(settings, "configFiles", AnalyzerSettingsForm.StringArray(new[] { "a.json", " ", "b.json" }))!;
        Assert.Equal(new[] { "a.json", "b.json" }, AnalyzerSettingsForm.Items(settings["configFiles"]));
        settings = AnalyzerSettingsForm.Set(settings, "events.publishMethods", AnalyzerSettingsForm.StringArray(new[] { "Publish" }))!;
        Assert.Equal(2, settings["events"]!.AsObject().Count);

        // ↺ у вложенного: пустой объект events уходит вместе с последним ключом
        settings = AnalyzerSettingsForm.Set(settings, "events.publishMethods", null)!;
        settings = AnalyzerSettingsForm.Set(settings, "events.baseTypes", null)!;
        Assert.False(settings.ContainsKey("events"));

        // ключ вне схемы и значение Sonar не по схеме (массив) — как были
        Assert.Equal(1, settings["custom"]!.GetValue<int>());
        Assert.Equal(new[] { "A", "B" }, AnalyzerSettingsForm.Items(settings["codeAnalyzers"]));
        Assert.Equal(new[] { "custom" }, AnalyzerSettingsForm.Unknown(settings, Dotnet()).ToArray());

        Assert.Null(AnalyzerSettingsForm.Set(new JsonObject { ["x"] = 1 }, "x", null));
        Assert.Null(AnalyzerSettingsForm.Set(null, "x", null));
    }

    [Fact]
    public void Value_not_matching_schema_is_edited_as_json_not_lost()
    {
        var groups = Dotnet();
        var packages = Field(groups, CodeAnalysisSettings.PackagesKey);
        var array = JsonNode.Parse("""["SonarAnalyzer.CSharp@10.4.0", "Roslynator.Analyzers"]""");

        Assert.False(AnalyzerSettingsForm.Fits(packages, array));
        Assert.True(AnalyzerSettingsForm.Fits(packages, JsonValue.Create("SonarAnalyzer.CSharp")));
        Assert.True(AnalyzerSettingsForm.Fits(packages, null));
        Assert.False(AnalyzerSettingsForm.Fits(Field(groups, "codeAnalysisTimeout"), JsonValue.Create("45")));
        Assert.False(AnalyzerSettingsForm.Fits(Field(groups, "events"), JsonNode.Parse("""{ "baseTypes": "IEvent" }""")));

        // правка JSON-текстом возвращает тот же массив
        var input = AnalyzerSettingsForm.Parse(packages, AnalyzerSettingsForm.Display(array), asJson: true);
        Assert.True(input.IsValid);
        Assert.Equal(array!.ToJsonString(), input.Value!.ToJsonString());
    }

    [Fact]
    public void Text_input_is_checked_by_field_kind()
    {
        var groups = Dotnet();
        var timeout = Field(groups, "codeAnalysisTimeout");

        Assert.Equal(45L, AnalyzerSettingsForm.Parse(timeout, " 45 ").Value!.GetValue<long>());
        Assert.Equal("нужно целое число", AnalyzerSettingsForm.Parse(timeout, "4.5").Error);
        Assert.Equal("нужно число", AnalyzerSettingsForm.Parse(timeout, "сорок").Error);
        Assert.Null(AnalyzerSettingsForm.Parse(timeout, "  ").Value);
        Assert.True(AnalyzerSettingsForm.Parse(timeout, "").IsValid);

        var detail = Field(groups, "crossServiceDetail");
        Assert.Equal("component", AnalyzerSettingsForm.Parse(detail, "component").Value!.GetValue<string>());
        Assert.StartsWith("нет такого варианта", AnalyzerSettingsForm.Parse(detail, "slice").Error);

        Assert.StartsWith("не JSON", AnalyzerSettingsForm.Parse(Field(groups, "httpConfigTemplates"), "[{ ").Error);
        Assert.Equal("Staging", AnalyzerSettingsForm.Parse(Field(groups, "environment"), " Staging ").Value!.GetValue<string>());
    }

    [Fact]
    public void Editing_acme_settings_keeps_comments_and_sonar_values()
    {
        var dir = Fixture.Path("Acme");
        // рабочий конфиг с Sonar массивом и строкой — как допускает CodeAnalysisSettings
        var text = File.ReadAllText(Path.Combine(dir, "c4gen.json")).ReplaceLineEndings("\n").Replace(
            "        \"httpConfigTemplates\": [",
            "        \"codeAnalyzers\": [\"SonarAnalyzer.CSharp\", \"Roslynator.Analyzers\"],\n        \"codeAnalysisRules\": \"S*\",\n        \"httpConfigTemplates\": [");
        Assert.Contains("codeAnalyzers", text);

        var config = C4GenConfig.Parse(text, dir);
        ConfigChanges.SetAnalyzerSetting(config, "dotnet", "gatewayPattern", JsonValue.Create("*Gw*"));
        ConfigChanges.SetAnalyzerSetting(config, "dotnet", "events.baseTypes", AnalyzerSettingsForm.StringArray(new[] { "IIntegrationEvent" }));
        config.Normalize(dir);
        var result = ConfigFile.Render(text, config);
        Assert.True(result.Ok, result.Error);

        Assert.Contains("// свой формат HTTP-клиентов: адрес и выключатель — в секции ExternalHttp", result.Text);
        Assert.Contains("\"codeAnalyzers\": [\"SonarAnalyzer.CSharp\", \"Roslynator.Analyzers\"],", result.Text);
        Assert.Contains("\"codeAnalysisRules\": \"S*\",", result.Text);
        var saved = C4GenConfig.Parse(result.Text, dir);
        var settings = saved.Analyzers["dotnet"].Settings!;
        Assert.Equal("*Gw*", settings["gatewayPattern"]!.GetValue<string>());
        Assert.Equal(new[] { "IIntegrationEvent" }, AnalyzerSettingsForm.Items(settings["events"]!["baseTypes"]));
        Assert.Equal(new[] { "SonarAnalyzer.CSharp", "Roslynator.Analyzers" }, CodeAnalysisSettings.From(saved).Packages);
        Assert.Equal(new[] { "S*" }, CodeAnalysisSettings.From(saved).Rules);

        // ↺ возвращает файл к исходному тексту
        ConfigChanges.SetAnalyzerSetting(saved, "dotnet", "gatewayPattern", null);
        ConfigChanges.SetAnalyzerSetting(saved, "dotnet", "events.baseTypes", null);
        saved.Normalize(dir);
        var back = ConfigFile.Render(result.Text, saved);
        Assert.True(back.Ok, back.Error);
        Assert.Equal(text, back.Text);
    }

    [Fact]
    public void Reset_without_section_does_not_create_it()
    {
        var config = new C4GenConfig();
        ConfigChanges.SetAnalyzerSetting(config, "node", "paths", null);
        Assert.False(config.Analyzers.ContainsKey("node"));
        ConfigChanges.SetAnalyzerSetting(config, "node", "paths", AnalyzerSettingsForm.StringArray(new[] { "apps/*" }));
        Assert.Equal(new[] { "apps/*" }, AnalyzerSettingsForm.Items(config.Analyzers["node"].Settings!["paths"]));
    }
}
