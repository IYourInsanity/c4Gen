using System.Text.RegularExpressions;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Templates;

internal sealed record TemplateViolation(RuleRunner.RuleFileInfo Script, string Path, TemplateMismatch Mismatch);

internal static class TemplateCheck
{
    internal static List<TemplateViolation> Run(string root, IEnumerable<RuleRunner.RuleFileInfo> scripts,
        RuleLimits limits, List<string> notes, CancellationToken ct,
        Action<RuleRunner.RuleFileInfo>? unavailable = null)
    {
        var violations = new List<TemplateViolation>();
        var ready = new List<(RuleRunner.RuleFileInfo Script, TemplateDefinition Template, ScriptApplies Scope)>();
        foreach (var script in scripts)
        {
            ct.ThrowIfCancellationRequested();
            if (script.Problems.Count > 0)
            {
                unavailable?.Invoke(script);
                notes.AddRange(script.Problems.Select(p => $"{script.Name}:{p.Line}: {p.Message}"));
                continue;
            }
            if (script.Header.Applies is not { } scope)
            {
                unavailable?.Invoke(script);
                notes.Add($"{script.Name}: не задано applies, проверка пропущена.");
                continue;
            }
            try
            {
                var definition = TemplateDefinition.Load(script, limits, ct);
                // Ошибка шаблона или маски должна появиться один раз, даже если исходников нет.
                foreach (var mask in scope.Files.Concat(scope.Except)) _ = RuleGlob.IsMatch("", mask);
                ready.Add((script, definition, scope));
            }
            catch (FormatException ex) when (ex.Message.StartsWith(script.Name + ":", StringComparison.Ordinal))
            {
                unavailable?.Invoke(script);
                notes.Add(ex.Message);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or ArgumentException or RegexMatchTimeoutException)
            {
                unavailable?.Invoke(script);
                notes.Add($"{script.Name}: {ex.Message}");
            }
        }

        if (ready.Count == 0) return violations;
        try
        {
            foreach (var relative in TemplateFiles.Enumerate(root, ct))
            {
                string? source = null;
                foreach (var (script, template, scope) in ready)
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        if (!TemplateFiles.Matches(scope, relative)) continue;
                        source ??= File.ReadAllText(Path.Combine(root, relative));
                        if (template.Check(source, ct) is { } mismatch)
                            violations.Add(new(script, relative, mismatch));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException
                        or InvalidOperationException or RegexMatchTimeoutException)
                    {
                        unavailable?.Invoke(script);
                        notes.Add($"{script.Name}: {relative}: {ex.Message}");
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var item in ready) unavailable?.Invoke(item.Script);
            notes.Add($"Не удалось завершить обход файлов шаблонов: {ex.Message}");
        }
        return violations;
    }
}
