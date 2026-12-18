using System.Text.Json;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Model;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Tests;

public class DiagramCatalogTests
{
    [Fact]
    public void Acme_catalogs_override_only_selected_properties_and_keep_base_semantics()
    {
        using var copy = Fixture.Copy("Acme");
        var path = Path.Combine(copy.Path, "c4gen.json");
        var original = File.ReadAllText(path);
        File.WriteAllText(path, original.Replace("\"id\": \"scoring\"", "\"id\": \"scoring\", \"kind\": \"partner-api\""));
        ResourceKinds.Save(copy.Path, [new() { Id = "partner-api", Base = "external", Shape = "browser", Color = "sky" }]);
        DiagramCatalogs.SaveRelations(copy.Path, [new("grpc", Line: "dashed"), new("batch", Technology: "SFTP", Head: "crow")]);
        DiagramCatalogs.SaveTags(copy.Path, [new("gateway", "green", "Шлюзы"), new("finance")]);
        var run = C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path] });
        string Spec() => File.ReadAllText(Path.Combine(run.OutputDir, "_spec", "spec.c4"));
        var spec = Spec();
        var partner = spec.Split("element partner_api {")[1].Split("}")[0];
        Assert.Contains("shape browser", partner);
        Assert.Contains("color sky", partner);
        Assert.Contains("relationship grpc {\n    color indigo\n    line dashed\n    head diamond", spec);
        Assert.Contains("relationship batch {\n    head crow\n    technology 'SFTP'", spec);
        Assert.Contains("tag gateway { color green }", spec);
        Assert.Contains("tag finance\n", spec);
        Assert.Equal(2, spec.Split("tag gateway").Length);
        Assert.Equal(2, spec.Split("relationship grpc").Length);
        Assert.DoesNotContain("tag partner_api", spec);
        Assert.Contains(run.Model.Roots, e => e.Kind == "external_system" && e.DiagramKind == "partner_api");
        Assert.Contains(Directory.GetFiles(run.OutputDir, "*.c4", SearchOption.AllDirectories),
            file => File.ReadAllText(file).Contains("scoring = partner_api "));
        C4GenEngine.Run(new EngineOptions { Inputs = [copy.Path] });
        Assert.Equal(spec, Spec());
        var config = C4GenConfig.Load(path);
        Assert.Equal("Шлюзы", config.TagDefinitions.Single(x => x.Id == "gateway").Description);
        Assert.DoesNotContain("tagDefinitions", config.Serialize());
        DiagramCatalogs.SaveRelations(copy.Path, []);
        DiagramCatalogs.SaveTags(copy.Path, []);
        Assert.Empty(DiagramCatalogs.LoadRelations(copy.Path));
        Assert.Empty(DiagramCatalogs.LoadTags(copy.Path));
    }

    [Fact]
    public void Defaults_win_over_manifest_and_unrelated_manifest_styles_survive()
    {
        var model = new C4Model();
        model.RelationshipStyles["async"] = ["line dotted"];
        model.RelationshipStyles["batch"] = ["line dotted", "color gray"];
        var config = new C4GenConfig { RelationKinds = [new("batch", Color: "red")] };
        var spec = LikeC4Writer.Render(model, config, "Demo").First().Content;
        Assert.Contains("relationship async {\n    color amber\n    line dashed", spec);
        Assert.Contains("relationship batch {\n    line dotted\n    color red", spec);
    }

    [Theory]
    [InlineData("tags.json", """{"tags":[{"id":"a","colour":"blue"}]}""", "colour")]
    [InlineData("tags.json", """{"tags":[{"id":"a-b"},{"id":"a_b"}]}""", "[1].id")]
    [InlineData("relation-kinds.json", """{"kinds":[{"id":"a","line":"dots"}]}""", ".line")]
    [InlineData("relation-kinds.json", """{"kinds":[{"id":"a","head":"bad"}]}""", ".head")]
    [InlineData("resource-kinds.json", """{"kinds":[{"id":"a","shape":"bad"}]}""", ".shape")]
    [InlineData("resource-kinds.json", """{"kinds":[{"id":"system"}]}""", ".id")]
    [InlineData("tags.json", """{"tags":[{"id":"a","color":"#fff"}]}""", ".color")]
    public void Invalid_catalog_reports_file_and_field(string file, string json, string field)
    {
        using var dir = new TempDir();
        var folder = Directory.CreateDirectory(Path.Combine(dir.Path, ".c4gen", "catalogs"));
        File.WriteAllText(Path.Combine(folder.FullName, file), json);
        var error = Assert.Throws<JsonException>(() => C4GenConfig.Parse("{}", dir.Path));
        Assert.Contains(file, error.Message);
        Assert.Contains(field, error.Message);
    }
}
