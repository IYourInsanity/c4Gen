using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tools.C4Gen.Quality;

/// <summary>Отчёт качества: Markdown (Obsidian, описание MR) и SARIF 2.1.0 (GitLab/Azure DevOps/GitHub code scanning).</summary>
public static class QualityOutput
{
    public static string ToMarkdown(QualityReport report, string title = "Качество архитектуры")
    {
        var sb = new StringBuilder();
        sb.Append($"# {title}\n\n");
        sb.Append($"{report.CreatedAt:yyyy-MM-dd HH:mm} · находок: {report.Findings.Count}");
        if (report.HasBaseline) sb.Append($" · новых: {report.New} · исправлено с базы: {report.Fixed}");
        if (!report.PackagesAudited) sb.Append(" · пакеты не проверялись");
        sb.Append("\n\n");

        if (report.Findings.Count == 0) sb.Append("Находок нет.\n\n");
        foreach (var category in report.Findings.GroupBy(f => f.Category))
        {
            sb.Append($"## {category.Key}\n\n");
            sb.Append("| | Правило | Объект | Что не так | Где |\n|---|---|---|---|---|\n");
            foreach (var f in category)
            {
                var mark = f.Severity switch { Severity.Error => "🔴", Severity.Warning => "🟠", _ => "🔵" } + (report.HasBaseline && f.IsNew ? " **new**" : "");
                var where = f.File is null ? "" : $"`{f.File}{(f.Line > 0 ? ":" + f.Line : "")}`";
                sb.Append($"| {mark} | {f.RuleId} | {Cell(f.Subject)} | {Cell(f.Message)} | {where} |\n");
            }
            sb.Append('\n');
        }

        var rules = report.Findings.Select(f => f.RuleId).Distinct().Select(QualityRules.Find).OfType<QualityRule>().ToList();
        // правила внешних отчётов — ссылкой на их описание
        var linked = report.Findings.Where(f => QualityRules.Find(f.RuleId) is null && f.HelpUrl is { Length: > 0 })
            .GroupBy(f => f.RuleId, StringComparer.Ordinal).Select(g => g.First()).OrderBy(f => f.RuleId, StringComparer.Ordinal).ToList();
        if (rules.Count > 0 || linked.Count > 0)
        {
            sb.Append("## Как исправить\n\n");
            foreach (var rule in rules) sb.Append($"- **{rule.Id} · {rule.Title}.** {rule.Fix}\n");
            foreach (var f in linked) sb.Append($"- **{f.RuleId} · {Cell(f.Title)}.** [описание правила]({f.HelpUrl})\n");
            sb.Append('\n');
        }
        if (report.Notes.Count > 0)
        {
            sb.Append("## Что не удалось проверить\n\n");
            foreach (var note in report.Notes.Distinct()) sb.Append($"- {note}\n");
        }
        return sb.ToString();
    }

    private static string Cell(string text) => text.Replace("|", "\\|").Replace("\n", " ");

    public static string ToSarif(QualityReport report)
    {
        var rules = QualityRules.All.Select(r => (JsonNode)new JsonObject
        {
            ["id"] = r.Id,
            ["name"] = r.Title,
            ["shortDescription"] = new JsonObject { ["text"] = r.Title },
            ["fullDescription"] = new JsonObject { ["text"] = r.Description },
            ["help"] = new JsonObject { ["text"] = r.Fix },
            ["defaultConfiguration"] = new JsonObject { ["level"] = Level(r.DefaultSeverity) },
            ["properties"] = new JsonObject { ["category"] = r.Category },
        })
            // правила анализаторов и внешних отчётов (S1481, FAC101…) — из самих находок: заголовок, категория, ссылка
            .Concat(report.Findings
                .Where(f => QualityRules.Find(f.RuleId) is null)
                .GroupBy(f => f.RuleId, StringComparer.Ordinal)
                .Select(g => g.First())
                .Select(f =>
                {
                    var rule = new JsonObject
                    {
                        ["id"] = f.RuleId,
                        ["name"] = f.Title,
                        ["shortDescription"] = new JsonObject { ["text"] = f.Title },
                        ["properties"] = new JsonObject { ["category"] = f.Category, ["analyzer"] = f.Analyzer },
                    };
                    if (f.Fix.Length > 0) rule["help"] = new JsonObject { ["text"] = f.Fix };
                    if (f.HelpUrl is { Length: > 0 } url) rule["helpUri"] = url;
                    return (JsonNode)rule;
                }))
            .ToArray();

        var results = report.Findings.Select(f =>
        {
            var result = new JsonObject
            {
                ["ruleId"] = f.RuleId,
                ["level"] = Level(f.Severity),
                ["message"] = new JsonObject { ["text"] = f.Message + (f.Evidence.Count > 0 ? "\n" + string.Join("\n", f.Evidence) : "") },
                ["partialFingerprints"] = new JsonObject { ["c4gen/v1"] = f.Fingerprint },
                ["properties"] = new JsonObject { ["subject"] = f.Subject, ["element"] = f.Element },
            };
            if (report.HasBaseline) result["baselineState"] = f.IsNew ? "new" : "unchanged";
            if (f.File is not null)
            {
                var region = f.Line > 0 ? new JsonObject { ["startLine"] = f.Line } : null;
                var physical = new JsonObject { ["artifactLocation"] = new JsonObject { ["uri"] = f.File, ["uriBaseId"] = "SRCROOT" } };
                if (region is not null) physical["region"] = region;
                result["locations"] = new JsonArray(new JsonObject { ["physicalLocation"] = physical });
            }
            return (JsonNode)result;
        }).ToArray();

        var sarif = new JsonObject
        {
            ["$schema"] = "https://json.schemastore.org/sarif-2.1.0.json",
            ["version"] = "2.1.0",
            ["runs"] = new JsonArray(new JsonObject
            {
                ["tool"] = new JsonObject
                {
                    ["driver"] = new JsonObject
                    {
                        ["name"] = "c4gen",
                        ["informationUri"] = "https://likec4.dev",
                        ["version"] = typeof(QualityOutput).Assembly.GetName().Version?.ToString(),
                        ["rules"] = new JsonArray(rules),
                    },
                },
                ["results"] = new JsonArray(results),
            }),
        };
        return sarif.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }

    private static string Level(Severity s) => s switch
    {
        Severity.Error => "error",
        Severity.Warning => "warning",
        _ => "note",
    };
}
