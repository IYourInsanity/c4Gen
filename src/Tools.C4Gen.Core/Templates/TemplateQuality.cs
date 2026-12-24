using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Quality;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Templates;

internal static class TemplateQuality
{
    internal static QualityRule Describe(RuleRunner.RuleFileInfo script)
    {
        var name = TemplateDefinition.Name(script);
        return new QualityRule("TPL." + name, "Шаблоны", script.Header.Title.Length == 0 ? name : script.Header.Title,
            Severity.Warning, $"Проверка структуры файла по {script.Name}.",
            $"Сверьте структуру файла с шаблоном из {script.Name}.");
    }

    internal static List<Finding> Run(C4GenConfig config, string root, string? only, List<string> notes,
        List<string> unavailable, out IReadOnlyList<QualityRule> templateRules, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var scripts = TemplateDefinition.Active(config, root)
            .Where(s => only is null || TemplateDefinition.Name(s).Equals(only, StringComparison.OrdinalIgnoreCase)).ToList();
        if (only is not null && scripts.Count == 0)
            throw new C4GenException($"Активный шаблон «{only}» не найден. Список: c4gen analyze --rules.");

        var rules = scripts.ToDictionary(s => s, Describe);
        templateRules = rules.Values.ToList();
        var issues = TemplateCheck.Run(root, scripts, RuleRunner.Limits(config.Rules), notes, ct,
            script => unavailable.Add(rules[script].Id));
        return issues.Select(issue =>
        {
            var rule = rules[issue.Script];
            var mismatch = issue.Mismatch;
            return new Finding
            {
                Analyzer = RuleRunner.AnalyzerId,
                RuleId = rule.Id,
                Title = rule.Title,
                Category = rule.Category,
                Severity = rule.DefaultSeverity,
                Message = $"Ожидалось «{Display(mismatch.Expected)}», получено «{Display(mismatch.Actual)}».",
                Subject = issue.Path,
                File = issue.Path,
                Line = mismatch.Line,
                Key = issue.Path,
                Fix = rule.Fix,
            };
        }).ToList();
    }

    private static string Display(string text)
    {
        var value = text.ReplaceLineEndings(" ");
        return value.Length > 120 ? value[..120] + "…" : value;
    }
}
