using Tools.C4Gen.Desktop.Editor;

namespace Tools.C4Gen.Tests;

/// <summary>UI-02: поиск в «Элемент» и «Кроме элементов» на форме фокуса.</summary>
public sealed class DesktopElementSearchTests
{
    // Как в модели Factorio: id с префиксом сборки и названия модов.
    private static readonly ElementChoice[] Mods =
    [
        new("modpack.angelsaddons_storage", "Angel's Addons - Storage Options"),
        new("modpack.angelsbioprocessing", "Angel's Bio Processing"),
        new("modpack.bobinserters", "Bob's Adjustable Inserters"),
        new("modpack.warehousing", "Warehousing Mod (storage)"),
        new("modpack.base", "modpack.base"),
    ];

    [Theory]
    [InlineData("storage")]
    [InlineData("STORAGE")]
    [InlineData("StOrAgE")]
    [InlineData("  storage  ")]
    public void Part_of_id_or_title_matches_in_any_case(string query)
    {
        var found = ElementSearch.Filter(Mods, query).Select(c => c.Id).ToArray();
        Assert.Equal(new[] { "modpack.angelsaddons_storage", "modpack.warehousing" }, found);
    }

    [Fact]
    public void Title_alone_is_enough_and_order_of_the_list_is_kept()
    {
        Assert.Equal(new[] { "modpack.angelsbioprocessing" }, ElementSearch.Filter(Mods, "bio proc").Select(c => c.Id).ToArray());
        Assert.Equal(new[] { "modpack.angelsaddons_storage", "modpack.angelsbioprocessing" },
            ElementSearch.Filter(Mods, "angel").Select(c => c.Id).ToArray());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_query_shows_the_full_list(string? query) =>
        Assert.Equal(Mods.Select(c => c.Id).ToArray(), ElementSearch.Filter(Mods, query).Select(c => c.Id).ToArray());

    [Fact]
    public void Query_without_matches_gives_an_empty_list()
    {
        Assert.Empty(ElementSearch.Filter(Mods, "nonexistent"));
        Assert.Empty(ElementSearch.Filter([], "storage"));
    }

    [Fact]
    public void Only_an_exact_id_can_be_saved_not_the_search_text()
    {
        Assert.Null(ElementSearch.Resolve(Mods, "storage"));
        Assert.Null(ElementSearch.Resolve(Mods, "Angel's Addons - Storage Options"));
        Assert.Null(ElementSearch.Resolve(Mods, "angelsaddons_storage"));
        Assert.Null(ElementSearch.Resolve(Mods, ""));
        Assert.Null(ElementSearch.Resolve(Mods, "  "));
        Assert.Equal("modpack.angelsaddons_storage", ElementSearch.Resolve(Mods, " modpack.angelsaddons_storage "));
        // Регистр в id не важен для ввода, в конфиг попадает id из модели.
        Assert.Equal("modpack.angelsaddons_storage", ElementSearch.Resolve(Mods, "MODPACK.AngelsAddons_Storage"));
    }

    [Fact]
    public void Exact_case_wins_when_ids_differ_only_in_case()
    {
        ElementChoice[] choices = [new("internal.API", "Api"), new("internal.api", "api")];
        Assert.Equal("internal.api", ElementSearch.Resolve(choices, "internal.api"));
        Assert.Equal("internal.API", ElementSearch.Resolve(choices, "internal.API"));
    }

    [Fact]
    public void Before_the_first_result_the_id_is_typed_by_hand()
    {
        Assert.Equal("internal.payments", ElementSearch.Resolve([], " internal.payments "));
        Assert.Null(ElementSearch.Resolve([], " "));
    }

    [Fact]
    public void Title_is_shown_separately_only_when_it_differs_from_id()
    {
        Assert.True(Mods[0].HasTitle);
        Assert.Equal("Angel's Addons - Storage Options", Mods[0].Caption);
        Assert.False(Mods[4].HasTitle);
        Assert.False(new ElementChoice("x.y", "").HasTitle);
        Assert.Equal("x.y", new ElementChoice("x.y", "").Caption);
    }
}
