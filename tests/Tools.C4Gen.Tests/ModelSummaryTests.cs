using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Tests;

public class ModelSummaryTests
{
    [Theory]
    [InlineData(true, true, "Модель актуальна.")]
    [InlineData(true, false, "Модель устарела · изменится файлов: 1")]
    [InlineData(false, true, "Изменений в модели нет.")]
    [InlineData(false, false, "Изменено файлов: 1")]
    public void Status_distinguishes_check_and_generation(bool check, bool current, string expected)
    {
        var result = new GenerateResult { UpToDate = current };
        if (!current) result.Changes.Add("model.c4");
        var summary = new ModelSummary(result, check);
        Assert.Equal(expected, summary.Status);
        Assert.Equal(check && !current, summary.IsStale);
        Assert.Equal(check ? "Что изменится" : "Изменённые файлы", summary.FilesTitle);
        Assert.Equal(current ? "Нет изменений." : "model.c4", summary.Files);
    }

    [Theory]
    [InlineData(30, "30 из 30")]
    [InlineData(126, "Первые 30 из 126")]
    public void Preview_keeps_original_order_and_full_count(int count, string label)
    {
        var result = new GenerateResult { Changes = Enumerable.Range(1, count).Select(i => $"{i}.c4").ToList() };
        var summary = new ModelSummary(result, false);
        Assert.Equal(label, summary.FileCount);
        Assert.Equal(result.Changes.Take(30), summary.Files.Split(Environment.NewLine));
        Assert.Equal(count, result.Changes.Count);
    }

    [Fact]
    public void Defaults_and_empty_collections_have_labels()
    {
        var summary = new ModelSummary(new GenerateResult { UpToDate = true }, true);
        Assert.Equal("нет (умолчания)", summary.Config);
        Assert.Equal("—", summary.Solutions);
        Assert.Equal("—", summary.Kinds);
        Assert.Equal("—", summary.Sources);
    }

    [Fact]
    public void Snapshot_preserves_paths_and_groups_relation_types()
    {
        var result = new GenerateResult
        {
            RootDir = new string('x', 400), ConfigPath = "c4gen.json", OutputDir = "docs/c4",
            Solutions = { "src/Acme.Internal.slnx", "Acme.External.slnx" },
            Relations = { new RelationDto { Kind = "http" }, new RelationDto(), new RelationDto { Kind = "http" } },
            Sources = { ["OpenAPI"] = 2 }, CacheHits = 5, CacheMisses = 1
        };
        var summary = new ModelSummary(result, false);
        Assert.Equal(result.RootDir, summary.Root);
        Assert.Equal("Acme.Internal.slnx · Acme.External.slnx", summary.Solutions);
        Assert.Equal("depends 1 · http 2", summary.Kinds);
        Assert.Equal("OpenAPI 2", summary.Sources);
        Assert.Equal("5 из кэша, 1 разобрано", summary.Cache);
    }
}
