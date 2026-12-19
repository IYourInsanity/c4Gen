using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Tests;

/// <summary>UI-03: поиск в окне «Справка c4gen» по настоящим статьям Help/*.md.</summary>
public class DesktopHelpSearchTests
{
    private static readonly List<HelpTopic> Topics = Directory
        .GetFiles(Fixture.RepoPath("src", "Tools.C4Gen.Desktop", "Help"), "*.md")
        .Order(StringComparer.Ordinal)
        .Select(f => File.ReadAllText(f))
        .Select((text, i) => new HelpTopic($"t{i}", text.Split('\n').First(l => l.StartsWith("# ", StringComparison.Ordinal))[2..].Trim(), 0, text))
        .ToList();

    [Fact]
    public void Grpc_finds_some_but_not_all_articles()
    {
        var found = HelpSearch.Filter(Topics, "grpc").ToList();
        Assert.NotEmpty(found);
        Assert.True(found.Count < Topics.Count);
        Assert.All(found, t => Assert.Contains("grpc", t.Text, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Query_is_case_insensitive_and_needs_every_word()
    {
        Assert.Equal(HelpSearch.Filter(Topics, "grpc").Count(), HelpSearch.Filter(Topics, "  GRPC ").Count());
        var both = HelpSearch.Filter(Topics, "grpc yarp").ToList();
        Assert.All(both, t =>
        {
            Assert.Contains("grpc", t.Text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("yarp", t.Text, StringComparison.OrdinalIgnoreCase);
        });
        Assert.True(both.Count <= HelpSearch.Filter(Topics, "grpc").Count());
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Empty_query_returns_full_contents(string? query)
    {
        Assert.True(HelpSearch.IsEmpty(query));
        Assert.Equal(Topics.Count, HelpSearch.Filter(Topics, query).Count());
    }

    [Fact]
    public void Title_counts_as_text()
    {
        var topic = new HelpTopic("x", "Анализаторы", 1, "без заголовка в тексте");
        Assert.True(HelpSearch.Matches(topic, "анализ"));
        Assert.False(HelpSearch.Matches(topic, "анализ grpc"));
    }

    [Fact]
    public void No_matches_gives_message_with_query_and_way_back()
    {
        Assert.Empty(HelpSearch.Filter(Topics, "нет-такого-слова-xyz"));
        var text = HelpSearch.NoMatchesText(" нет-такого-слова-xyz ");
        Assert.Contains("«нет-такого-слова-xyz»", text);
        Assert.Contains("Esc", text);
    }
}
