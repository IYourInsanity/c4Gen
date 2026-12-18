using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Tests;

public class ViewNavigationTests
{
    [Fact]
    public void Manual_examples_in_comments_are_not_views()
    {
        const string text = """
            // view registration_flow { title 'Пример' }
            /* view disabled { } */
            views {
              view no_title { }
              dynamic view payment {
                // title 'Старый заголовок'
                title 'Оплата'
              }
            }
            """;
        var entries = LikeC4View.FromSource(text, "manual/pay.c4").ToArray();
        Assert.Equal(new[] { "no_title", "payment" }, entries.Select(v => v.Id));
        Assert.Equal(new[] { "no_title", "Оплата" }, entries.Select(v => v.Title));
    }

    [Theory]
    [InlineData("http://localhost:5137/", false, "http://localhost:5137/view/system_internal/")]
    [InlineData("https://c4gen.preview/index.html", true, "https://c4gen.preview/index.html#/view/system_internal/")]
    public void AcmeNavigation(string address, bool hash, string expected)
    {
        var root = new Uri(address);
        var landscape = ViewNavigation.Open(root, "index", hash);
        Assert.Equal(expected, ViewNavigation.Open(root, "system_internal", hash).AbsoluteUri);
        Assert.Equal("system_internal", ViewNavigation.Read(root, new Uri(expected + "?theme=dark"), hash));
        Assert.Equal("index", ViewNavigation.Read(root, landscape, hash));
        Assert.Null(ViewNavigation.Read(root, new Uri(expected + "extra"), hash));
        Assert.Null(ViewNavigation.Read(root, new UriBuilder(expected) { Host = "example.org" }.Uri, hash));
        Assert.Null(ViewNavigation.Read(root, root, hash));
    }

    [Fact]
    public void ExportIncludesOnlyElementsOnTheView()
    {
        var view = Assert.Single(LikeC4View.FromExport("""
            {"views":{"flow":{"sourcePath":"manual/flow.c4","nodes":[{"id":"internal.payments","title":"Платежи"}]}}}
            """));
        Assert.Equal("flow", view.Title);
        Assert.Contains("Платежи", view.Elements!);
        Assert.Empty(LikeC4View.FromExport("""{"views":{}}"""));
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => LikeC4View.FromExport("{"));
    }
}
