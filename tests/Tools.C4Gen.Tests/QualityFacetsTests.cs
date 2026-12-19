using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Desktop.ViewModels;

namespace Tools.C4Gen.Tests;

/// <summary>Фасеты и группы «Качества» (0.7.26, макет 25): счётчики с учётом остальных фасетов, группы по правилу.</summary>
public sealed class QualityFacetsTests
{
    private static FindingDto F(string rule, string severity, string category, string? element, bool isNew = false, string? file = null, int line = 0) => new()
    {
        RuleId = rule, Title = rule + " title", Severity = severity, Category = category, Element = element, IsNew = isNew,
        File = file, Line = line, Subject = element ?? "landscape",
    };

    private static readonly FindingDto[] Acme =
    [
        F("NET001", "Warning", "Код", "internal.payments", isNew: true, file: "IssuePolicy.cs", line: 48),
        F("NET001", "Warning", "Код", "internal.payments", file: "CapturePayment.cs", line: 61),
        F("ARCH001", "Error", "Архитектура", "internal.payments"),
        F("NET005", "Warning", "Код", "internal.history"),
        F("NET005", "Warning", "Код", "internal.gateway"),
        F("NET005", "Warning", "Код", "internal.history", file: "HistoryWriter.cs", line: 22),
        F("DEP001", "Warning", "Пакеты", "internal.gateway"),
        F("ARCH009", "Info", "Архитектура", null),
    ];

    [Fact]
    public void Groups_by_rule_new_first_then_severity_and_size()
    {
        var groups = QualityFacets.Group(Acme, new QualitySelection());

        Assert.Equal(new[] { "NET001", "ARCH001", "NET005", "DEP001", "ARCH009" }, groups.Select(g => g.RuleId).ToArray());
        var net001 = groups[0];
        Assert.Equal(2, net001.Count);
        Assert.Equal(1, net001.New);
        Assert.Equal("IssuePolicy.cs", net001.Items[0].File);
        Assert.Equal("2 · Платежи", net001.Summary(e => e == "internal.payments" ? "Платежи" : e ?? ""));
        Assert.Equal("3 · 2 сервиса", groups[2].Summary(e => e ?? ""));
        Assert.Equal("1", groups[4].Summary(e => e ?? ""));
    }

    [Fact]
    public void Facet_counts_ignore_own_selection_but_apply_others()
    {
        var selection = new QualitySelection();
        selection.Toggle(QualityFacet.Severity, "Error");

        // важность: счётчики всех значений, свой выбор не сужает
        var severity = QualityFacets.Count(Acme, selection, QualityFacet.Severity);
        Assert.Equal(new[] { "Ошибки", "Предупреждения", "Заметки" }, severity.Select(c => c.Title).ToArray());
        Assert.Equal(new[] { 1, 6, 1 }, severity.Select(c => c.Count).ToArray());

        // вид: только ошибки
        var category = QualityFacets.Count(Acme, selection, QualityFacet.Category);
        Assert.Equal(1, category.Single(c => c.Key == "Архитектура").Count);
        Assert.Equal(0, category.Single(c => c.Key == "Код").Count);

        selection.Toggle(QualityFacet.Severity, "Info");
        Assert.Equal(new[] { "ARCH001", "ARCH009" }, QualityFacets.Group(Acme, selection).Select(g => g.RuleId).ToArray());
        selection.Toggle(QualityFacet.Severity, "Error");
        selection.Toggle(QualityFacet.Severity, "Info");
        Assert.Equal(5, QualityFacets.Group(Acme, selection).Count);
    }

    [Fact]
    public void Service_facet_titles_and_findings_without_service()
    {
        var titles = new Dictionary<string, string> { ["internal.payments"] = "Платежи", [""] = "Без сервиса" };
        var services = QualityFacets.Count(Acme, new QualitySelection(), QualityFacet.Service, k => titles.GetValueOrDefault(k, k));

        Assert.Equal("Платежи", services[0].Title);
        Assert.Equal(3, services[0].Count);
        Assert.Contains(services, s => s.Key == "" && s.Title == "Без сервиса" && s.Count == 1);

        var selection = new QualitySelection();
        selection.Toggle(QualityFacet.Service, "");
        Assert.Equal("ARCH009", Assert.Single(QualityFacets.Group(Acme, selection)).RuleId);
    }

    [Fact]
    public void Only_new_and_search_narrow_groups_and_totals()
    {
        var selection = new QualitySelection { OnlyNew = true };
        Assert.Equal("NET001", Assert.Single(QualityFacets.Group(Acme, selection)).RuleId);
        Assert.Equal((1, 8), QualityFacets.Totals(Acme, selection));
        Assert.True(selection.OnlyNew);

        selection.OnlyNew = false;
        selection.Search = "history gateway";
        Assert.Empty(QualityFacets.Group(Acme, selection));
        selection.Search = "HistoryWriter";
        var group = Assert.Single(QualityFacets.Group(Acme, selection));
        Assert.Equal("NET005", group.RuleId);
        Assert.Single(group.Items);
        Assert.Empty(QualityFacets.Group(Array.Empty<FindingDto>(), new QualitySelection()));
    }
}
