using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Tests;

public class ViewTreeTests
{
    private static readonly LikeC4View[] Acme =
    [
        new("components_internal_payments", "Acme.Internal / 3-components / Payments", "", ["CreatePayment"]),
        new("context_acme_external_internal", "Acme.External / 1-context / Acme · внутренний контур"),
        new("index", "Ландшафт · Acme"),
        new("system_internal", "_landscape / systems / Acme · внутренний контур"),
        new("focus_gateway", "Шлюз"),
        new("sales", "Продажи", "views/custom.c4"),
        new("focus_payment", "Оплата", @"manual\flow.c4")
    ];

    [Fact]
    public void GroupsBySourceAndTitle()
    {
        var tree = new ViewTree();
        tree.Build(Acme, "");
        Assert.Equal(new[] { "Авто", "Домены и фокус", "Ручные" }, tree.Roots.Select(n => n.Name));
        Assert.Equal("index", tree.Roots[0].Children[0].View!.Id);
        Assert.Equal(2, tree.Roots[1].Children.Count);
        Assert.Equal("focus_payment", Assert.Single(tree.Roots[2].Children).View!.Id);
        Assert.Equal(new[] { "Авто", "Acme.Internal", "Компоненты", "Payments" },
            tree.Find("components_internal_payments")!.Path.Select(n => n.Name));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FollowLinkAndReturn(bool hash)
    {
        var tree = new ViewTree();
        tree.Build(Acme, "");
        var root = new Uri(hash ? "https://c4gen.preview/index.html" : "http://localhost:5137/");
        foreach (var id in new[] { "index", "system_internal", "index" })
        {
            var node = tree.Find(ViewNavigation.Read(root, ViewNavigation.Open(root, id, hash), hash))!;
            node.Reveal();
            Assert.True(node.Selected);
            Assert.Equal(id, node.Path.Last().View!.Id);
            Assert.All(node.Path.SkipLast(1), folder => Assert.True(folder.Expanded));
        }
    }

    [Fact]
    public void SearchPreservesExpansionAndSupportsMissingData()
    {
        var tree = new ViewTree();
        tree.Build(Acme, "");
        tree.Find("system_internal")!.Reveal();
        tree.Build(Acme, "createpayment");
        Assert.NotNull(tree.Find("components_internal_payments"));
        Assert.Null(tree.Find("system_internal"));
        tree.Build(Acme, "нет такого");
        Assert.Empty(tree.Roots);
        tree.Build(Acme, "");
        Assert.True(tree.Find("system_internal")!.Parent!.Expanded);
        Assert.False(tree.Find("components_internal_payments")!.Parent!.Expanded);
        tree.Build([], "");
        Assert.Empty(tree.Roots);
    }
}
