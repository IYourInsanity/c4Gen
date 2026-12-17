using Tools.C4Gen.Model;
using Tools.C4Gen.Quality;

namespace Tools.C4Gen.Tests;

/// <summary>Тепловая карта качества: худшая находка элемента, засчитанная вверх по дереву.</summary>
public class HeatmapTests
{
    [Fact]
    public void Colors_follow_the_worst_finding_up_the_tree()
    {
        var model = new C4Model { Title = "Acme" };
        var internalSystem = model.AddRoot("internal", "system", "Внутренний контур");
        var orders = internalSystem.AddChild("orders", "container", "Orders");
        orders.AddChild("api", "component", "Api");
        internalSystem.AddChild("billing", "container", "Billing");
        var external = model.AddRoot("external", "system", "Внешний контур");
        external.AddChild("portal", "container", "Portal");

        var snapshot = new QualityHeatmap.Snapshot
        {
            CreatedAt = DateTimeOffset.Now,
            Elements =
            {
                ["internal.orders.api"] = new QualityHeatmap.Counts(1, 0, 0),
                ["internal.billing"] = new QualityHeatmap.Counts(0, 2, 0),
                ["gone.element"] = new QualityHeatmap.Counts(5, 0, 0),           // элемента больше нет — пропускается
            },
        };

        var file = QualityHeatmap.Render(model, "Acme", snapshot);
        var text = file.Content;

        Assert.Equal(QualityHeatmap.FileName, file.RelativePath);
        Assert.StartsWith("// Сгенерировано c4gen", text);
        Assert.Contains("view quality_landscape", text);
        Assert.Contains("view quality_containers", text);
        Assert.Contains("style internal.orders {\n      color red", text);       // ошибка компонента — у контейнера
        Assert.Contains("style internal.billing {\n      color amber", text);
        Assert.Contains("style external.portal {\n      color green", text);
        Assert.Contains("style internal {\n      color red", text);             // и у системы
        Assert.DoesNotContain("gone", text);
        Assert.Contains("Orders: 1 ош.", text);
    }
}
