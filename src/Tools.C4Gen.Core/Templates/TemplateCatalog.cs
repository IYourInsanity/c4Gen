using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Templates;

internal sealed record TemplateItem(string Name, string Title, IReadOnlyList<TemplateParameter> Parameters,
    IReadOnlyList<string> Problems);

internal sealed class TemplateCatalog(C4GenConfig config, string root)
{
    private readonly List<RuleRunner.RuleFileInfo> files = config.Rules.Enabled
        ? RuleRunner.ListFiles(config.Rules, string.IsNullOrEmpty(config.BaseDirectory) ? root : config.BaseDirectory, root) : [];

    private TemplateDefinition Load(RuleRunner.RuleFileInfo file, CancellationToken ct)
    {
        if (file.Problems.Count > 0) throw new FormatException($"{file.Name}: {file.Problems[0].Message}");
        return TemplateDefinition.Load(file, RuleRunner.Limits(config.Rules), ct, files);
    }

    internal IEnumerable<TemplateItem> List(CancellationToken ct)
    {
        foreach (var file in TemplateDefinition.Active(config, root, files))
        {
            ct.ThrowIfCancellationRequested();
            TemplateItem item;
            try
            {
                var definition = Load(file, ct);
                if (definition.OutputPath == null) continue;
                item = new(TemplateDefinition.Name(file), file.Header.Title, TemplateWriter.Parameters(definition), []);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException)
            {
                item = new(TemplateDefinition.Name(file), file.Header.Title, [], [ex.Message]);
            }
            yield return item;
        }
    }

    internal TemplatePlan Create(string? name, IReadOnlyDictionary<string, string> values, bool write, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new C4GenException("Укажите имя шаблона.");
        var file = TemplateDefinition.Active(config, root, files)
            .SingleOrDefault(f => TemplateDefinition.Name(f).Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? throw new C4GenException($"Не найден активный шаблон «{name}».");
        var plan = TemplateWriter.Plan(Load(file, ct), values, root, ct);
        ct.ThrowIfCancellationRequested();
        if (write && plan.Problems.Count == 0) TemplateWriter.Write(plan, root);
        return plan;
    }
}
