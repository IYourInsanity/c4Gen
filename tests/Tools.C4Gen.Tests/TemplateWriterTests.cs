using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Templates;

namespace Tools.C4Gen.Tests;

public class TemplateWriterTests : IDisposable
{
    private readonly TempDir dir = new();
    public void Dispose() => dir.Dispose();

    private TemplateCatalog Catalog(string path = "src/{{entity}}.cs")
    {
        dir.Write(".c4gen/rules/item.cs.tpl", "class {{entity}} {\r\n  {{...empty}}\r\n  {{...body}}\r\n}");
        dir.Write(".c4gen/rules/item.lua", "script {type='template', applies={files='src/*.cs'}}\n" +
            "template {text=file 'item.cs.tpl', parts={body='// TODO'}, path='" + path + "'}");
        return new(C4GenConfig.Default(dir.Path), dir.Path);
    }

    private static Dictionary<string, string> Values => new() { ["entity"] = "Order" };

    [Fact]
    public void Preview_is_pure_and_write_preserves_line_endings_defaults_and_existing_files()
    {
        var catalog = Catalog();
        var item = Assert.Single(catalog.List(default));
        Assert.Contains(new TemplateParameter("body", "// TODO"), item.Parameters);
        var plan = catalog.Create("item", Values, false, default);
        Assert.Empty(plan.Problems);
        Assert.Equal("class Order {\r\n  // TODO\r\n}", plan.Text);
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "src")));
        TemplateWriter.Write(plan, dir.Path);
        Assert.Throws<C4GenException>(() => TemplateWriter.Write(plan with { Text = "replace" }, dir.Path));
        Assert.Equal(plan.Text, File.ReadAllText(Path.Combine(dir.Path, plan.Path)));
    }

    [Fact]
    public void Invalid_structure_and_missing_parameters_prevent_creation()
    {
        var catalog = Catalog("src/{{area}}/{{entity}}.cs");
        var missing = catalog.Create("item", new Dictionary<string, string>(), true, default);
        Assert.Contains(missing.Problems, p => p.Contains("--area"));
        Assert.Contains(missing.Problems, p => p.Contains("--entity"));
        var values = Values;
        values["area"] = "Payments";
        values["entity"] = "Two Words";
        var invalid = catalog.Create("item", values, true, default);
        Assert.Contains(invalid.Problems, p => p.Contains("Строка"));
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "src")));
    }

    [Fact]
    public void Check_only_templates_are_not_offered_and_cannot_write()
    {
        var catalog = Catalog();
        dir.Write(".c4gen/rules/item.lua", "script {type='template'}\ntemplate {text=file 'item.cs.tpl'}");
        Assert.Empty(catalog.List(default));
        Assert.Contains(catalog.Create("item", Values, true, default).Problems, p => p.Contains("path"));
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "src")));
    }

    [Fact]
    public void Missing_project_and_traversal_in_values_never_create_directories()
    {
        var catalog = Catalog("{{project_dir}}/{{entity}}.cs");
        var values = Values;
        values["project"] = "Missing";
        Assert.NotEmpty(catalog.Create("item", values, true, default).Problems);
        values["project"] = "../Api";
        Assert.NotEmpty(catalog.Create("item", values, true, default).Problems);
        values.Remove("project");
        values["entity"] = "../escape";
        Assert.NotEmpty(Catalog().Create("item", values, true, default).Problems);
        Assert.False(Directory.Exists(Path.Combine(dir.Path, "src")));
    }

    [Theory]
    [InlineData("../out.cs")]
    [InlineData("src/../out.cs")]
    [InlineData(@"src\..\out.cs")]
    [InlineData("/tmp/out.cs")]
    [InlineData(@"C:\out.cs")]
    [InlineData(@"\\host\share\out.cs")]
    [InlineData("file.cs:other")]
    [InlineData("NUL.cs")]
    public void Rejects_unsafe_paths_even_for_direct_write(string path)
    {
        Assert.Throws<C4GenException>(() => TemplateWriter.Write(new(path, "x", []), dir.Path));
    }

    [Fact]
    public void Link_added_after_preview_cannot_redirect_write()
    {
        using var outside = new TempDir();
        var plan = Catalog().Create("item", Values, false, default);
        Assert.Empty(plan.Problems);
        try { Directory.CreateSymbolicLink(Path.Combine(dir.Path, "src"), outside.Path); }
        catch (UnauthorizedAccessException) when (OperatingSystem.IsWindows()) { return; }
        catch (IOException) when (OperatingSystem.IsWindows()) { return; }
        Assert.Throws<C4GenException>(() => TemplateWriter.Write(plan, dir.Path));
        Assert.Empty(Directory.GetFileSystemEntries(outside.Path));
    }

    [Fact]
    public void Project_must_be_unique_or_explicit()
    {
        var catalog = Catalog("{{project_dir}}/{{project}}.{{entity}}.cs");
        dir.Write("a/Api/readme", "");
        dir.Write("b/Api/readme", "");
        var values = Values;
        values["project"] = "Api";
        Assert.Contains(catalog.Create("item", values, true, default).Problems, p => p.Contains("несколько"));
        values["project"] = "a/Api";
        var plan = catalog.Create("item", values, false, default);
        Assert.Empty(plan.Problems);
        Assert.Equal("a/Api/Api.Order.cs", plan.Path);
    }
}
