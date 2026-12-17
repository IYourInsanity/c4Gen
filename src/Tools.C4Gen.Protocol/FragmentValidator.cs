using System.Text.RegularExpressions;

namespace Tools.C4Gen.Protocol;

public sealed record ProtocolIssue(string Level, string Path, string Message)
{
    public const string Error = "error";
    public const string Warning = "warning";
    public bool IsError => Level == Error;
    public override string ToString() => $"{Level}: {Path}: {Message}";
}

/// <summary>
/// Проверка фрагмента по смыслу: то, чего JSON Schema не выразит, — ссылки на элементы, уникальность id, циклы вложенности,
/// виды связей и контрактов из манифеста. Ошибки — фрагмент отбрасывается; предупреждения — в «Проблемы».
/// </summary>
public static partial class FragmentValidator
{
    public static List<ProtocolIssue> Validate(Fragment f, AnalyzerManifest? manifest = null)
    {
        var issues = new List<ProtocolIssue>();
        void Error(string path, string message) => issues.Add(new ProtocolIssue(ProtocolIssue.Error, path, message));
        void Warn(string path, string message) => issues.Add(new ProtocolIssue(ProtocolIssue.Warning, path, message));

        if (f.Protocol != Fragment.CurrentProtocol) Error("protocol", $"версия «{f.Protocol}», оркестратор понимает «{Fragment.CurrentProtocol}»");
        var analyzer = f.Analyzer?.Id ?? "";
        if (!AnalyzerId().IsMatch(analyzer)) Error("analyzer.id", $"«{analyzer}» — нужны латинские строчные, цифры и дефис");
        if (manifest is not null && analyzer != manifest.Id) Error("analyzer.id", $"«{analyzer}», а манифест — «{manifest.Id}»");

        // ---- единицы
        var units = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < f.Units.Count; i++)
        {
            var u = f.Units[i];
            var path = $"units[{i}]";
            CheckId(u.Id, path + ".id");
            if (!units.Add(u.Id)) Error(path + ".id", $"повтор id «{u.Id}»");
            if (string.IsNullOrWhiteSpace(u.Name)) Error(path + ".name", "пусто");
            if (string.IsNullOrWhiteSpace(u.Kind)) Error(path + ".kind", "пусто");
            if (string.IsNullOrWhiteSpace(u.Path)) Error(path + ".path", "пусто");
            for (var k = 0; k < u.Facts.Count; k++)
                if (string.IsNullOrWhiteSpace(u.Facts[k].Kind)) Error($"{path}.facts[{k}].kind", "пусто");
            for (var d = 0; d < u.DependsOn.Count; d++)
            {
                if (!DependencyKinds.All.Contains(u.DependsOn[d].Kind))
                    Error($"{path}.dependsOn[{d}].kind", $"«{u.DependsOn[d].Kind}» — ожидается {string.Join(" | ", DependencyKinds.All)}");
                if (string.IsNullOrWhiteSpace(u.DependsOn[d].Unit)) Error($"{path}.dependsOn[{d}].unit", "пусто");
            }
        }

        // ---- элементы
        var elements = new Dictionary<string, FragmentElement>(StringComparer.Ordinal);
        var elementKinds = manifest?.ElementKinds.Select(k => k.Id).ToHashSet(StringComparer.Ordinal);
        for (var i = 0; i < f.Elements.Count; i++)
        {
            var e = f.Elements[i];
            var path = $"elements[{i}]";
            CheckId(e.Id, path + ".id");
            if (!elements.TryAdd(e.Id, e)) Error(path + ".id", $"повтор id «{e.Id}»");
            if (!C4Levels.All.Contains(e.C4)) Error(path + ".c4", $"«{e.C4}» — ожидается {string.Join(" | ", C4Levels.All)}");
            if (string.IsNullOrWhiteSpace(e.Title)) Error(path + ".title", "пусто");
            if (e.Kind is not null && elementKinds is { Count: > 0 } && !elementKinds.Contains(e.Kind))
                Warn(path + ".kind", $"вид «{e.Kind}» не объявлен в манифесте — будет показан без стиля");
            foreach (var unit in e.Units.Where(u => !units.Contains(u)))
                Error(path + ".units", $"единица «{unit}» не найдена в units");
        }
        for (var i = 0; i < f.Elements.Count; i++)
        {
            var e = f.Elements[i];
            if (e.Parent is null) continue;
            if (!elements.ContainsKey(e.Parent))
            {
                Error($"elements[{i}].parent", $"«{e.Parent}» не найден среди элементов");
                continue;
            }
            // цикл вложенности
            var seen = new HashSet<string>(StringComparer.Ordinal) { e.Id };
            var current = e.Parent;
            while (current is not null && elements.TryGetValue(current, out var parent))
            {
                if (!seen.Add(current))
                {
                    Error($"elements[{i}].parent", $"цикл вложенности через «{current}»");
                    break;
                }
                current = parent.Parent;
            }
        }

        bool Known(string reference) =>
            elements.ContainsKey(reference) || units.Contains(reference)
            || reference.StartsWith("resource:", StringComparison.Ordinal) || reference.StartsWith("system:", StringComparison.Ordinal);

        // ---- связи, контракты, ресурсы
        var relationKinds = manifest?.RelationKinds.Select(k => k.Id).ToHashSet(StringComparer.Ordinal);
        var contractKinds = manifest is null
            ? null
            : manifest.ContractKinds.Select(k => k.Id).Concat(WellKnownContracts.All.Select(k => k.Id)).ToHashSet(StringComparer.Ordinal);

        void CheckRelationKind(string path, string kind)
        {
            if (string.IsNullOrWhiteSpace(kind)) Error(path, "пусто");
            else if (relationKinds is { Count: > 0 } && !relationKinds.Contains(kind))
                Warn(path, $"вид связи «{kind}» не объявлен в манифесте — общие правила не узнают её смысл");
        }

        void CheckContract(string path, Contract? contract)
        {
            if (contract is null || string.IsNullOrWhiteSpace(contract.Kind) || string.IsNullOrWhiteSpace(contract.Key))
            {
                Error(path, "нужны kind и key");
                return;
            }
            if (contractKinds is not null && !contractKinds.Contains(contract.Kind))
                Warn(path + ".kind", $"вид контракта «{contract.Kind}» не объявлен — сопоставление точное, направление «вызывающий → предоставляющий»");
        }

        for (var i = 0; i < f.Relations.Count; i++)
        {
            var r = f.Relations[i];
            var path = $"relations[{i}]";
            if (!Known(r.From)) Error(path + ".from", $"«{r.From}» не найден (элемент, единица, resource:… или system:…)");
            if (!Known(r.To)) Error(path + ".to", $"«{r.To}» не найден (элемент, единица, resource:… или system:…)");
            CheckRelationKind(path + ".kind", r.Kind);
            CheckEvidence(path, r.Evidence);
        }
        for (var i = 0; i < f.Provides.Count; i++)
        {
            var p = f.Provides[i];
            if (!elements.ContainsKey(p.Element)) Error($"provides[{i}].element", $"«{p.Element}» не найден среди элементов");
            CheckContract($"provides[{i}].contract", p.Contract);
            CheckEvidence($"provides[{i}]", p.Evidence);
        }
        for (var i = 0; i < f.Requires.Count; i++)
        {
            var r = f.Requires[i];
            if (!elements.ContainsKey(r.Element)) Error($"requires[{i}].element", $"«{r.Element}» не найден среди элементов");
            CheckContract($"requires[{i}].contract", r.Contract);
            CheckRelationKind($"requires[{i}].relation", r.Relation);
            CheckEvidence($"requires[{i}]", r.Evidence);
        }
        for (var i = 0; i < f.Resources.Count; i++)
        {
            var r = f.Resources[i];
            if (!elements.ContainsKey(r.Element)) Error($"resources[{i}].element", $"«{r.Element}» не найден среди элементов");
            if (r.Signal is null || !ResourceSignal.Kinds.Contains(r.Signal.Kind))
                Error($"resources[{i}].signal.kind", $"«{r.Signal?.Kind}» — ожидается {string.Join(" | ", ResourceSignal.Kinds)}");
            else if (string.IsNullOrWhiteSpace(r.Signal.Value)) Error($"resources[{i}].signal.value", "пусто");
            CheckEvidence($"resources[{i}]", r.Evidence);
        }

        // ---- находки и диагностика
        var rules = manifest?.Rules.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < f.Findings.Count; i++)
        {
            var x = f.Findings[i];
            var path = $"findings[{i}]";
            if (string.IsNullOrWhiteSpace(x.RuleId)) Error(path + ".ruleId", "пусто");
            else if (rules is { Count: > 0 } && !rules.Contains(x.RuleId)) Warn(path + ".ruleId", $"правило «{x.RuleId}» не объявлено в манифесте");
            if (!FragmentFinding.Severities.Contains(x.Severity)) Error(path + ".severity", $"«{x.Severity}» — ожидается Info | Warning | Error");
            if (string.IsNullOrWhiteSpace(x.Key)) Error(path + ".key", "пусто: без ключа у находки нет отпечатка для базовой линии");
            if (string.IsNullOrWhiteSpace(x.Message)) Error(path + ".message", "пусто");
            if (x.Element is not null && !elements.ContainsKey(x.Element) && !x.Element.StartsWith("system:", StringComparison.Ordinal)
                && !x.Element.StartsWith("resource:", StringComparison.Ordinal)) Warn(path + ".element", $"«{x.Element}» не найден среди элементов");
        }
        for (var i = 0; i < f.Diagnostics.Count; i++)
        {
            if (!FragmentDiagnostic.Levels.Contains(f.Diagnostics[i].Level))
                Error($"diagnostics[{i}].level", $"«{f.Diagnostics[i].Level}» — ожидается info | warning | error");
        }

        return issues;

        void CheckId(string id, string path)
        {
            if (!ElementId().IsMatch(id ?? "")) Error(path, $"«{id}» — вид «{analyzer}:имя» без пробелов");
            else if (analyzer.Length > 0 && !id!.StartsWith(analyzer + ":", StringComparison.Ordinal))
                Warn(path, $"«{id}» без префикса «{analyzer}:» — возможны совпадения с другими анализаторами");
        }

        void CheckEvidence(string path, List<EvidenceRef> evidence)
        {
            for (var k = 0; k < evidence.Count; k++)
            {
                if (string.IsNullOrWhiteSpace(evidence[k].File)) Warn($"{path}.evidence[{k}].file", "пусто");
                if (evidence[k].Line < 0) Error($"{path}.evidence[{k}].line", "отрицательная строка");
            }
        }
    }

    /// <summary>Проверка манифеста: id, команда, смысл видов связей, режимы контрактов.</summary>
    public static List<ProtocolIssue> Validate(AnalyzerManifest m)
    {
        var issues = new List<ProtocolIssue>();
        void Error(string path, string message) => issues.Add(new ProtocolIssue(ProtocolIssue.Error, path, message));

        if (!AnalyzerId().IsMatch(m.Id ?? "")) Error("id", $"«{m.Id}» — нужны латинские строчные, цифры и дефис");
        if (string.IsNullOrWhiteSpace(m.Version)) Error("version", "пусто");
        if (m.Command.Count == 0 || string.IsNullOrWhiteSpace(m.Command[0])) Error("command", "нужна команда запуска");
        if (!m.Supports(Fragment.CurrentProtocol)) Error("protocol", $"«{m.Protocol}» не включает версию {Fragment.CurrentProtocol}");
        for (var i = 0; i < m.ElementKinds.Count; i++)
            if (!C4Levels.All.Contains(m.ElementKinds[i].C4)) Error($"elementKinds[{i}].c4", $"«{m.ElementKinds[i].C4}»");
        for (var i = 0; i < m.RelationKinds.Count; i++)
            if (!Semantics.All.Contains(m.RelationKinds[i].Semantics)) Error($"relationKinds[{i}].semantics", $"«{m.RelationKinds[i].Semantics}» — ожидается {string.Join(" | ", Semantics.All)}");
        for (var i = 0; i < m.ContractKinds.Count; i++)
        {
            var k = m.ContractKinds[i];
            if (!MatchModes.All.Contains(k.Match)) Error($"contractKinds[{i}].match", $"«{k.Match}»");
            if (!Directions.All.Contains(k.Direction)) Error($"contractKinds[{i}].direction", $"«{k.Direction}»");
            if (!AmbiguityModes.Values.Contains(k.Ambiguity)) Error($"contractKinds[{i}].ambiguity", $"«{k.Ambiguity}»");
        }
        foreach (var duplicate in m.RelationKinds.GroupBy(k => k.Id).Where(g => g.Count() > 1))
            Error("relationKinds", $"повтор «{duplicate.Key}»");
        for (var i = 0; i < m.Sources.Count; i++)
        {
            var preset = m.Sources[i];
            if (!AnalyzerId().IsMatch(preset.Id ?? "")) Error($"sources[{i}].id", $"«{preset.Id}» — нужны латинские строчные, цифры и дефис");
            if (string.IsNullOrWhiteSpace(preset.Title)) Error($"sources[{i}].title", "пусто");
            if (preset.Target is not ("file" or "folder")) Error($"sources[{i}].target", $"«{preset.Target}» — ожидается file | folder");
        }
        foreach (var duplicate in m.Sources.GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            Error("sources", $"повтор «{duplicate.Key}»");
        return issues;
    }

    [GeneratedRegex(@"^[a-z][a-z0-9-]*$")]
    private static partial Regex AnalyzerId();

    [GeneratedRegex(@"^[a-z][a-z0-9-]*(:[^\s]+)?$")]
    private static partial Regex ElementId();
}
