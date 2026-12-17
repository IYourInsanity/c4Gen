using System.Text.Json.Nodes;
using Tools.C4Gen.Config;
using Xunit;

namespace Tools.C4Gen.Tests;

/// <summary>
/// Точечное сохранение JSONC (0.7.9): на тексте Acme с комментариями меняются только изменённые строки — по примерам
/// плана И2 (значение в записи, новые записи, удаление записи с комментарием, возврат к умолчанию, вложенные объекты).
/// </summary>
public sealed class JsoncWriterTests
{
    internal static readonly string Dir = Fixture.Path("Acme");

    /// <summary>Acme с комментариями, записью payments (как в макете 12) и quality.</summary>
    internal static readonly string Base = """
        {
          "$schema": "./c4gen.schema.json",
          "name": "Acme",
          "sources": [
            { "analyzer": "dotnet", "kind": "solution", "path": "Acme.Internal.slnx", "system": "internal" },
            { "analyzer": "dotnet", "kind": "solution", "path": "Acme.External.slnx", "system": "external" }
          ],
          "systems": [
            { "id": "internal", "title": "Acme · внутренний контур" },
            { "id": "external", "title": "Acme · внешний контур" }
          ],

          // ── реестр
          "elements": [
            // платёжный контур — согласовать с владельцем
            { "type": "service", "id": "payments", "find": [ { "by": "project", "value": "Acme.Payments.Api" } ] },
            { "type": "frontend", "id": "acme_portal", "system": "external", "find": [ { "by": "project", "value": "acme-portal" } ] },
            // скоринг: адрес из ExternalHttp
            { "type": "external", "id": "scoring", "title": "Скоринг партнёра", "find": [ { "by": "section", "path": "ExternalHttp:Routes:*:Address", "value": "*scoring.partner.example*" } ] }  // договор до 2027
          ],
          "actors": [
            { "id": "client", "title": "Клиент", "uses": [ { "to": "acme-portal" } ] }
          ],
          "analyzers": {
            "dotnet": {
              "settings": {
                "httpConfigTemplates": [
                  { "section": "ExternalHttp:Routes:*", "address": "Address", "disabled": "IsDisabled", "identityProvider": "Security:IdentityProviderAddress" }
                ]
              }
            }
          },
          "quality": {
            "rules": {
              "ARCH008": "warning"   // транзитивные реализации — шум, пока не починили
            }
          }
        }
        """.ReplaceLineEndings("\n") + "\n";

    private const string QualityBlock = """
          },
          "quality": {
            "rules": {
              "ARCH008": "warning"   // транзитивные реализации — шум, пока не починили
            }
          }

        """;

    private static string Quality => QualityBlock.ReplaceLineEndings("\n");

    private static JsoncResult Edit(string text, Action<C4GenConfig> change)
    {
        var config = C4GenConfig.Parse(text, Dir);
        change(config);
        config.Normalize(Dir);
        var result = ConfigFile.Render(text, config);
        Assert.True(result.Ok, result.Error);
        return result;
    }

    private static string Changed(string text, string before, string after)
    {
        Assert.Contains(before, text);
        return text.Replace(before, after);
    }

    private static ElementEntry Element(C4GenConfig config, string id) => config.Elements.First(e => e.Id == id);

    [Fact]
    public void Nothing_changed_keeps_the_text()
    {
        var result = Edit(Base, _ => { });
        Assert.Equal(Base, result.Text);
        Assert.Empty(result.Edits);
    }

    [Fact]
    public void Value_in_a_record_changes_only_its_line()
    {
        var result = Edit(Base, c =>
        {
            Element(c, "payments").Title = "Платежи";
            Element(c, "payments").Find[0].Value = "Acme.Payments.Host";
        });

        // новое поле — после id (порядок класса), значение find — на месте; комментарий над записью остаётся
        var expected = Changed(Base,
            """{ "type": "service", "id": "payments", "find": [ { "by": "project", "value": "Acme.Payments.Api" } ] },""",
            """{ "type": "service", "id": "payments", "title": "Платежи", "find": [ { "by": "project", "value": "Acme.Payments.Host" } ] },""");
        Assert.Equal(expected, result.Text);
        var edit = Assert.Single(result.Edits);
        Assert.Equal("elements[payments]", edit.Path);
        Assert.Equal(16, edit.Line);
        Assert.Same(edit, result.EditFor("elements[payments].title"));
        Assert.Same(edit, result.EditFor("elements[payments].find[#0].value"));
    }

    [Fact]
    public void New_records_go_to_the_end_in_one_line_like_neighbors()
    {
        var result = Edit(Base, c =>
        {
            c.Elements.Add(new ElementEntry
            {
                Type = "resource", Id = "redis", Kind = "cache",
                Find = [new ResourceFind { By = ResourceFind.Section, Path = "Redis:*", Value = "redis:6379" }],
            });
            c.Actors.Add(new ActorConfig { Id = "operator", Title = "Оператор", Uses = [new ElementLink { To = "scoring" }] });
        });

        var expected = Changed(Base,
            "\"*scoring.partner.example*\" } ] }  // договор до 2027\n",
            "\"*scoring.partner.example*\" } ] },  // договор до 2027\n" +
            "    { \"type\": \"resource\", \"id\": \"redis\", \"kind\": \"cache\", \"find\": [ { \"by\": \"section\", \"value\": \"redis:6379\", \"path\": \"Redis:*\" } ] }\n");
        expected = Changed(expected,
            "{ \"id\": \"client\", \"title\": \"Клиент\", \"uses\": [ { \"to\": \"acme-portal\" } ] }\n",
            "{ \"id\": \"client\", \"title\": \"Клиент\", \"uses\": [ { \"to\": \"acme-portal\" } ] },\n" +
            "    { \"id\": \"operator\", \"title\": \"Оператор\", \"uses\": [ { \"to\": \"scoring\" } ] }\n");
        Assert.Equal(expected, result.Text);
        Assert.Equal(new[] { "elements[redis]", "actors[operator]" }, result.Edits.Select(e => e.Path).ToArray());
    }

    [Fact]
    public void Removed_record_takes_its_comments_and_the_dangling_comma()
    {
        var result = Edit(Base, c => c.Elements.RemoveAll(e => e.Id == "scoring"));

        var expected = Changed(Base,
            "\"value\": \"acme-portal\" } ] },\n" +
            "    // скоринг: адрес из ExternalHttp\n" +
            "    { \"type\": \"external\", \"id\": \"scoring\", \"title\": \"Скоринг партнёра\", \"find\": [ { \"by\": \"section\", \"path\": \"ExternalHttp:Routes:*:Address\", \"value\": \"*scoring.partner.example*\" } ] }  // договор до 2027\n",
            "\"value\": \"acme-portal\" } ] }\n");
        Assert.Equal(expected, result.Text);

        var edit = result.EditFor("elements[scoring]");
        Assert.NotNull(edit);
        Assert.Equal(17, edit.Line);
        Assert.Contains("// скоринг", edit.Before);
        Assert.Contains("договор до 2027", edit.Before);
        Assert.DoesNotContain("скоринг", edit.After);
        Assert.EndsWith("\"value\": \"acme-portal\" } ] }", edit.After);
    }

    [Fact]
    public void Comment_above_the_array_stays_when_its_first_record_is_removed()
    {
        var result = Edit(Base, c => c.Elements.RemoveAll(e => e.Id == "payments"));

        var expected = Changed(Base,
            "    // платёжный контур — согласовать с владельцем\n" +
            "    { \"type\": \"service\", \"id\": \"payments\", \"find\": [ { \"by\": \"project\", \"value\": \"Acme.Payments.Api\" } ] },\n",
            "");
        Assert.Equal(expected, result.Text);
        Assert.Contains("// ── реестр", result.Text);
    }

    [Fact]
    public void Value_back_to_default_removes_the_key_and_the_emptied_section()
    {
        // уровень правила по умолчанию — значения нет: опустевшие rules и quality уходят вместе с комментарием
        var result = Edit(Base, c => c.Quality.Rules.Remove("ARCH008"));
        Assert.Equal(Changed(Base, Quality, "  }\n"), result.Text);

        // enabled: true — умолчание: поле убирается, строка — как была без него
        var disabled = Changed(Base, "\"id\": \"acme_portal\", \"system\"", "\"id\": \"acme_portal\", \"enabled\": false, \"system\"");
        var enabled = Edit(disabled, c => Element(c, "acme_portal").Enabled = true);
        Assert.Equal(Base, enabled.Text);
    }

    [Fact]
    public void Nested_objects_change_in_place()
    {
        var result = Edit(Base, c =>
        {
            c.Quality.Rules["ARCH001"] = "error";
            c.Analyzers["dotnet"].Settings!["httpConfigTemplates"]![0]!["disabled"] = "Disabled";
        });

        var expected = Changed(Base,
            "      \"ARCH008\": \"warning\"   // транзитивные реализации — шум, пока не починили\n",
            "      \"ARCH008\": \"warning\",   // транзитивные реализации — шум, пока не починили\n      \"ARCH001\": \"error\"\n");
        expected = Changed(expected, "\"disabled\": \"IsDisabled\"", "\"disabled\": \"Disabled\"");
        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public void New_section_goes_after_the_previous_key_in_class_order()
    {
        var withoutQuality = Changed(Base, Quality, "  }\n");
        var result = Edit(withoutQuality, c => c.Quality.Rules["ARCH001"] = "error");

        var expected = Changed(withoutQuality, "    }\n  }\n}\n",
            "    }\n  },\n  \"quality\": {\n    \"rules\": {\n      \"ARCH001\": \"error\"\n    }\n  }\n}\n");
        Assert.Equal(expected, result.Text);
    }

    [Fact]
    public void Renamed_record_changes_only_its_id()
    {
        var result = Edit(Base, c => Element(c, "acme_portal").Id = "portal");
        Assert.Equal(Changed(Base, "\"id\": \"acme_portal\"", "\"id\": \"portal\""), result.Text);
    }

    [Fact]
    public void Empty_array_gets_records_on_their_own_lines()
    {
        var text = Changed(Base, "\"actors\": [\n    { \"id\": \"client\", \"title\": \"Клиент\", \"uses\": [ { \"to\": \"acme-portal\" } ] }\n  ],",
            "\"actors\": [],");
        var result = Edit(text, c => c.Actors.Add(new ActorConfig { Id = "client", Title = "Клиент" }));
        Assert.Equal(Changed(text, "\"actors\": [],", "\"actors\": [\n    { \"id\": \"client\", \"title\": \"Клиент\" }\n  ],"), result.Text);
    }

    [Fact]
    public void Mismatch_is_not_written()
    {
        var target = (JsonObject)ConfigDiff.Snapshot(C4GenConfig.Parse(Base, Dir))!;
        target["bogus"] = 1;   // такого поля нет в формате: прочитать обратно нельзя

        var result = JsoncWriter.Write(Base, target, Dir);

        Assert.False(result.Ok);
        Assert.Equal(Base, result.Text);
        Assert.Contains("не читается", result.Error);
    }

    [Fact]
    public void Broken_text_is_not_written()
    {
        var result = ConfigFile.Render("{ \"name\": ", C4GenConfig.Parse(Base, Dir));
        Assert.False(result.Ok);
    }

    [Fact]
    public void New_file_is_written_whole_with_schema()
    {
        var config = C4GenConfig.Parse(Base, Dir);
        config.Schema = null;
        var result = ConfigFile.Render(null, config);
        Assert.True(result.Ok);
        Assert.Contains("\"$schema\": \"./c4gen.schema.json\"", result.Text);
    }

    [Fact]
    public void Write_touches_only_changed_lines_on_disk()
    {
        using var dir = new TempDir();
        var path = dir.Write("c4gen.json", Base);
        var config = C4GenConfig.Load(path);
        config.Elements.First(e => e.Id == "scoring").Title = "Скоринг";

        var written = ConfigFile.Write(path, config, wholeOnFailure: false);

        Assert.True(written.Written);
        Assert.False(written.Whole);
        Assert.Equal(Changed(Base, "\"title\": \"Скоринг партнёра\"", "\"title\": \"Скоринг\""), File.ReadAllText(path).ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Revert_returns_one_key_and_keeps_the_others()
    {
        var saved = ConfigDiff.Snapshot(C4GenConfig.Parse(Base, Dir));
        var form = C4GenConfig.Parse(Base, Dir);
        form.Elements.RemoveAll(e => e.Id == "scoring");
        Element(form, "payments").Title = "Платежи";
        var changes = ConfigDiff.Compare(saved, ConfigDiff.Snapshot(form));
        var removed = Assert.Single(changes, c => c.Kind == ConfigChangeKind.Removed);

        var reverted = ConfigPatch.Revert(ConfigDiff.Snapshot(form), removed, saved);
        var config = C4GenConfig.Parse(reverted.ToJsonString(), Dir);

        Assert.Equal(new[] { "payments", "acme_portal", "scoring" }, config.Elements.Select(e => e.Id).ToArray());
        var left = Assert.Single(ConfigDiff.Compare(saved, ConfigDiff.Snapshot(config)));
        Assert.Equal("elements[payments].title", left.Path);

        // вернуть поле: значения не было — поле уходит
        var title = Assert.Single(changes, c => c.Path == "elements[payments].title");
        var back = C4GenConfig.Parse(ConfigPatch.Revert(ConfigDiff.Snapshot(config), title, saved).ToJsonString(), Dir);
        Assert.Empty(ConfigDiff.Compare(saved, ConfigDiff.Snapshot(back)));
    }
}
