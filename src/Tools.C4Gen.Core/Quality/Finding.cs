using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;

namespace Tools.C4Gen.Quality;

[JsonConverter(typeof(JsonStringEnumConverter<Severity>))]
public enum Severity
{
    Info,
    Warning,
    Error,
}

/// <summary>Описание правила: id, что проверяет, как исправить. Уровень можно переопределить в quality.rules.</summary>
public sealed record QualityRule(string Id, string Category, string Title, Severity DefaultSeverity, string Description, string Fix);

/// <summary>
/// Одна находка. Subject — о чём она (сервис, проект, пакет): по нему работают quality.ignore и группировка.
/// Key — стабильная часть для отпечатка: номера строк в отпечаток не входят, поэтому правка кода рядом
/// не превращает старую находку в «новую».
/// </summary>
public sealed record Finding
{
    public required string RuleId { get; init; }
    public required string Category { get; init; }
    public required string Title { get; init; }
    public Severity Severity { get; init; }
    public required string Message { get; init; }
    public required string Subject { get; init; }
    /// <summary>fqn элемента модели (контейнер), если находка к нему относится — для группировки и подсветки на схеме.</summary>
    public string? Element { get; init; }
    public string? File { get; init; }
    public int Line { get; init; }
    public IReadOnlyList<string> Evidence { get; init; } = [];
    public string Fix { get; init; } = "";
    public string? HelpUrl { get; init; }
    public required string Key { get; init; }
    /// <summary>Чей анализ: dotnet (правила оркестратора и пакеты) или id другого анализатора (factorio, node…).</summary>
    public string Analyzer { get; init; } = "dotnet";
    /// <summary>
    /// Имя внешнего источника (quality.external[].name), если находка пришла из чужого отчёта SARIF; иначе null.
    /// По нему база не считает «исправленными» находки источника, отчёты которого в этот раз не нашлись.
    /// </summary>
    public string? Source { get; init; }
    /// <summary>Нет в базовой линии (появилась после «Принять текущее»).</summary>
    public bool IsNew { get; init; } = true;

    public string Fingerprint => FingerprintOf(RuleId, Key);

    public static string FingerprintOf(string ruleId, string key) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ruleId + "\n" + key)))[..16].ToLowerInvariant();
}

public sealed class QualityReport
{
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.Now;
    public List<Finding> Findings { get; init; } = [];
    /// <summary>Что не удалось проверить (нет restore, нет сети, нет package-lock) — не находки, а пробелы в проверке.</summary>
    public List<string> Notes { get; init; } = [];
    public bool HasBaseline { get; init; }
    /// <summary>Сколько находок базовой линии больше не воспроизводится (исправлено).</summary>
    public int Fixed { get; init; }
    public bool PackagesAudited { get; init; }
    /// <summary>Внешние источники (quality.external), отчёты которых не нашлись или не прочитались: их находки не проверялись.</summary>
    public List<string> UnavailableSources { get; init; } = [];
    /// <summary>Последняя проверка кода сторонними анализаторами (c4gen sonar) или null, если её не было.</summary>
    public CodeAnalysisRun? CodeAnalysis { get; init; }

    public int New => Findings.Count(f => f.IsNew);

    /// <summary>Код выхода для CI: 1, если есть находки уровня ≥ minSeverity (только новые, если onlyNew).</summary>
    public bool Fails(Severity minSeverity, bool onlyNew) =>
        Findings.Any(f => f.Severity >= minSeverity && (!onlyNew || f.IsNew));
}
