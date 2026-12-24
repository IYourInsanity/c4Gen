using System.Text.Json;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Util;
using Tools.C4Gen.Templates;

namespace Tools.C4Gen.Quality;

public sealed record QualityOptions
{
    /// <summary>Проверять пакеты (медленно, нужна сеть). null — как в quality.auditPackages.</summary>
    public bool? AuditPackages { get; init; }
    /// <summary>Перед отчётом проверить код сторонними анализаторами (Sonar…): полная сборка солюшенов, минуты.</summary>
    public bool CodeAnalysis { get; init; }
    public Action<string>? Progress { get; init; }
}

/// <summary>
/// Анализ качества поверх результата генерации: архитектурные правила (быстро, всегда) и пакеты (по запросу).
/// Уровни и исключения — из quality в c4gen.json; «новизна» — относительно базовой линии в &lt;out&gt;/.c4gen.
/// </summary>
public static class QualityAnalyzer
{
    public static QualityReport Run(EngineResult result, QualityOptions? options = null, CancellationToken ct = default) =>
        Run(result, options, ct, out _);

    internal static QualityReport Run(EngineResult result, QualityOptions? options, CancellationToken ct,
        out IReadOnlyList<QualityRule> templateRules)
    {
        options ??= new QualityOptions();
        var config = result.Config.Quality;
        var notes = new List<string>();

        options.Progress?.Invoke("архитектурные правила");
        // в режиме анализаторов правила по фактам уже посчитаны анализатором (у оркестратора фактов нет)
        // правила оркестратора по модели и фактам + находки других анализаторов (factorio, node…)
        var raw = ArchitectureChecks.Run(result, ct);
        if (result.ImportedFindings is { } imported) raw.AddRange(imported);

        var audit = options.AuditPackages ?? config.AuditPackages;
        if (audit) raw.AddRange(PackageAudit.Run(result, notes, m => options.Progress?.Invoke(m), ct));

        // проверка кода сторонними анализаторами (dotnet build с Sonar) — только по запросу: это полная сборка
        if (options.CodeAnalysis) CodeAnalysis.Run(result, m => options.Progress?.Invoke(m), notes, ct);

        // чужие отчёты SARIF (Sonar, Roslynator, ESLint…) и отчёты проверки кода — каждый раз: файлы уже на диске, читать их быстро
        var unavailable = new List<string>();
        options.Progress?.Invoke("внешние отчёты SARIF");
        raw.AddRange(ExternalReports.Run(result, notes, unavailable, ct));

        raw.AddRange(TemplateQuality.Run(result.Config, result.RootDir, null, notes, unavailable, out templateRules, ct,
            () => result.QualitySnapshot ?? result.Rules?.Snapshot ?? new Rules.RuleSnapshot(), analyze: true));
        return BuildReport(config, result.OutputDir, raw, notes, audit, unavailable, Quality.CodeAnalysis.LoadRun(result.OutputDir));
    }

    public static QualityReport CheckTemplates(C4GenConfig config, string root, string outputDir,
        string? only = null, CancellationToken ct = default, Func<EngineResult>? analyze = null)
    {
        var notes = new List<string>();
        var unavailable = new List<string>();
        var raw = TemplateQuality.Run(config, root, only, notes, unavailable, out var rules, ct,
            analyze == null ? null : () => analyze().QualitySnapshot ?? new Rules.RuleSnapshot());
        var checkedRules = rules.Select(r => r.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return BuildReport(config.Quality, outputDir, raw, notes, false, unavailable, null, checkedRules);
    }

    private static QualityReport BuildReport(QualityConfig config, string outputDir, IEnumerable<Finding> raw,
        List<string> notes, bool audit, List<string> unavailable, CodeAnalysisRun? codeAnalysis,
        IReadOnlySet<string>? checkedRules = null)
    {
        var findings = new List<Finding>();
        foreach (var finding in raw)
        {
            var severity = finding.Severity;
            if (config.Rules.TryGetValue(finding.RuleId, out var level))
            {
                if (string.Equals(level, "off", StringComparison.OrdinalIgnoreCase)) continue;
                if (Enum.TryParse<Severity>(level, true, out var parsed)) severity = parsed;
            }
            if (IsIgnored(finding, config.Ignore)) continue;
            findings.Add(finding with { Severity = severity });
        }

        var baseline = QualityBaseline.Load(outputDir);
        if (baseline is not null)
        {
            var known = baseline.Entries.Select(e => e.Fingerprint).ToHashSet(StringComparer.Ordinal);
            findings = findings.Select(f => f with { IsNew = !known.Contains(f.Fingerprint) }).ToList();
        }
        var current = findings.Select(f => f.Fingerprint).ToHashSet(StringComparer.Ordinal);
        // не проверенное в этот раз (пакеты, источники без отчётов) исправленным не считается
        var fixedCount = baseline?.Entries.Count(e => (checkedRules is null || checkedRules.Contains(e.RuleId))
            && !current.Contains(e.Fingerprint) && (audit || !IsPackageRule(e.RuleId))
            && !e.Unavailable(unavailable)) ?? 0;

        return new QualityReport
        {
            Findings = findings
                .OrderByDescending(f => f.IsNew)
                .ThenByDescending(f => f.Severity)
                .ThenBy(f => f.RuleId, StringComparer.Ordinal)
                .ThenBy(f => f.Subject, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Notes = notes,
            HasBaseline = baseline is not null,
            Fixed = fixedCount,
            PackagesAudited = audit,
            UnavailableSources = unavailable.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            CodeAnalysis = codeAnalysis,
        };
    }

    internal static bool IsPackageRule(string ruleId) => ruleId.StartsWith("DEP", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// quality.ignore: «ID» — правило целиком; «ID:маска» — по объекту находки (или по сообщению).
    /// ID тоже может быть маской: «S*:*.Tests» — все правила Sonar в тестовых проектах.
    /// </summary>
    private static bool IsIgnored(Finding finding, IReadOnlyList<QualityIgnore> ignore)
    {
        foreach (var entry in ignore)
        {
            if (string.IsNullOrWhiteSpace(entry?.Rule)) continue;
            var parts = entry.Rule.Split(':', 2, StringSplitOptions.TrimEntries);
            if (!Glob.IsMatch(finding.RuleId, parts[0])) continue;
            if (parts.Length == 1) return true;
            if (Glob.IsMatch(finding.Subject, parts[1]) || Glob.IsMatch(finding.Message, "*" + parts[1].Trim('*') + "*")) return true;
        }
        return false;
    }
}

/// <param name="Source">Внешний источник (quality.external[].name) — только у находок из чужих отчётов SARIF.</param>
public sealed record BaselineEntry(string Fingerprint, string RuleId, string Subject, string? Source = null)
{
    // У шаблона роль источника играет его ID. Формат сохранённой базы не меняется.
    internal bool Unavailable(IReadOnlyCollection<string> unavailable)
    {
        if (Source == null && RuleId.StartsWith("TPL.", StringComparison.Ordinal))
            return unavailable.Any(id => RuleId.Equals(id, StringComparison.OrdinalIgnoreCase)
                || RuleId.StartsWith(id + ".", StringComparison.OrdinalIgnoreCase));
        var key = Source ?? (RuleId.StartsWith("CHK.", StringComparison.Ordinal) ? RuleId : null);
        return key is not null && unavailable.Contains(key, StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>
/// Базовая линия: «эти находки уже известны». В CI падаем только на новых — иначе на живом коде
/// анализ сразу красный и его отключают. Файл &lt;out&gt;/.c4gen/quality-baseline.json стоит коммитить.
/// </summary>
public sealed class QualityBaseline
{
    public DateTimeOffset CreatedAt { get; set; }
    public List<BaselineEntry> Entries { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new(C4GenConfig.JsonOptions);

    public static string PathOf(string outDir) => Path.Combine(outDir, ".c4gen", "quality-baseline.json");

    public static QualityBaseline? Load(string outDir)
    {
        var path = PathOf(outDir);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<QualityBaseline>(File.ReadAllText(path), Json) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Принять текущие находки как известные. Если пакеты в этот раз не проверялись — их записи из старой базы сохраняются,
    /// иначе следующая проверка пакетов покажет всё как новое. То же — для внешних источников без отчётов.
    /// </summary>
    public static QualityBaseline Save(string outDir, QualityReport report) =>
        Save(outDir, report.Findings.Select(f => new BaselineEntry(f.Fingerprint, f.RuleId, f.Subject, f.Source)), report.PackagesAudited,
            report.UnavailableSources);

    public static QualityBaseline Save(string outDir, IEnumerable<BaselineEntry> accepted, bool packagesAudited,
        IReadOnlyCollection<string>? unavailableSources = null)
    {
        var entries = accepted.ToList();
        var keep = new HashSet<string>(unavailableSources ?? Array.Empty<string>(),StringComparer.OrdinalIgnoreCase);
        if ((!packagesAudited || keep.Count > 0) && Load(outDir) is { } previous)
            entries.AddRange(previous.Entries.Where(e => !packagesAudited && QualityAnalyzer.IsPackageRule(e.RuleId)
                                                         || e.Unavailable(keep)));
        var baseline = new QualityBaseline
        {
            CreatedAt = DateTimeOffset.Now,
            Entries = entries.DistinctBy(e => e.Fingerprint).OrderBy(e => e.RuleId, StringComparer.Ordinal).ThenBy(e => e.Subject, StringComparer.Ordinal).ToList(),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(PathOf(outDir))!);
        File.WriteAllText(PathOf(outDir), JsonSerializer.Serialize(baseline, Json));
        return baseline;
    }

    public static void Clear(string outDir)
    {
        if (File.Exists(PathOf(outDir))) File.Delete(PathOf(outDir));
    }
}
