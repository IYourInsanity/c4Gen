using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Editor;
using Tools.C4Gen.Engine;

namespace Tools.C4Gen.Tests;

public class CardLayoutTests
{
    [Theory]
    [InlineData("id", "title", true)]
    [InlineData("to", "title", true)]
    [InlineData("type", "title", false)]
    [InlineData("id", "description", false)]
    public void Title_shares_a_row_with_identity_or_link_target(string first, string second, bool expected) =>
        Assert.Equal(expected, CardLayout.ShareTitle(first, second));

    [Fact]
    public void No_filter_requires_an_explicit_choice()
    {
        Assert.Null(CardLayout.Create(null, null));
        Assert.Null(CardLayout.Create(null, "unknown"));
        foreach (var type in RegistryRows.FilterTypes)
        {
            var entry = Assert.IsType<ElementEntry>(CardLayout.Create(null, type));
            Assert.Equal(type, RegistryRows.DisplayType(entry));
            Assert.Empty(entry.Find);
            Assert.Null(entry.Id);
        }
    }

    [Fact]
    public void Filter_takes_precedence_and_gateway_is_a_service()
    {
        var entry = Assert.IsType<ElementEntry>(CardLayout.Create("gateway", "library"));
        Assert.Equal("service", entry.Type);
        Assert.Equal("gateway", entry.Role);
        Assert.Equal("frontend", CardLayout.Create("frontend", null)?.Type);
        Assert.Equal("gateway", CardLayout.Create(null, "gateway")?.Role);
    }

    [Fact]
    public void Find_precedes_secondary_fields_without_losing_type_specific_fields()
    {
        var layout = CardLayout.Group(new[] { "type", "id", "enabled", "title", "kind", "find", "calls", "tags" }, false);
        Assert.Equal(new[] { "type", "id", "title", "find", "calls" }, layout.Main);
        Assert.Equal(new[] { "enabled", "kind", "tags" }, layout.More);
    }

    [Fact]
    public void Calls_are_links_right_after_find_and_counted_in_the_table()
    {
        Assert.Equal("Связи", CardLayout.Label("calls"));
        var layout = CardLayout.Group(new[] { "type", "id", "title", "calls", "find", "system" }, false);
        Assert.Equal(new[] { "type", "id", "title", "find", "calls" }, layout.Main);

        var service = new ElementEntry { Type = "service", Calls = [new ElementLink { To = "postgres" }, new ElementLink { To = "scoring" }, new ElementLink { To = " " }] };
        Assert.Equal("связей · 2", CardLayout.LinksText(service));
        Assert.Equal("", CardLayout.LinksText(new ElementEntry { Type = "resource" }));
        // у библиотеки связей нет, даже если calls остался в файле (это ошибка проверки, а не счётчик)
        Assert.Equal("", CardLayout.LinksText(new ElementEntry { Type = "library", Calls = [new ElementLink { To = "x" }] }));
    }

    [Fact]
    public void Missing_type_hides_everything_except_type()
    {
        var layout = CardLayout.Group(new[] { "type", "id", "owner", "find", "tags" }, true);
        Assert.Equal(new[] { "type" }, layout.Main);
        Assert.Empty(layout.More);
    }

    [Fact]
    public void Actor_links_stay_above_more()
    {
        var layout = CardLayout.Group(new[] { "id", "title", "description", "uses", "tags" }, false);
        Assert.Equal(new[] { "id", "title", "uses" }, layout.Main);
        Assert.Equal(new[] { "description", "tags" }, layout.More);
    }

    [Fact]
    public void Error_reveals_more_and_recheck_does_not_close_it()
    {
        var fields = new[] { "system", "calls" };
        static IEnumerable<string> Children(string key) =>
            key == "calls" ? new[] { "to", "title" } : Array.Empty<string>();

        Assert.False(CardLayout.Expand(false, fields, k => k == "id", Children));
        Assert.True(CardLayout.Expand(false, fields, k => k == "system", Children));
        Assert.True(CardLayout.Expand(false, fields, k => k == "to", Children));
        Assert.True(CardLayout.Expand(true, fields, _ => false, Children));
    }

    [Fact]
    public void Empty_entry_and_section_without_mask_are_distinct()
    {
        var entry = new ElementEntry();
        Assert.Equal("—", CardLayout.FindText(entry));
        entry.Find.Add(new ResourceFind { By = ResourceFind.Section, Path = "**" });
        Assert.Equal("секция **", CardLayout.FindText(entry));
    }
}
