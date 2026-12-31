namespace Tools.C4Gen.Desktop.Services;

// Ответы «c4gen worker» (JSON, camelCase). Классы с умолчаниями — устойчиво к новым/отсутствующим полям.

public sealed class WorkerProgress
{
    public string Stage { get; set; } = "";
    public string Message { get; set; } = "";
    public int Current { get; set; }
    public int Total { get; set; }
}

public sealed class GenerateResult
{
    public string RootDir { get; set; } = "";
    public string OutputDir { get; set; } = "";
    public string? ConfigPath { get; set; }
    public List<string> Solutions { get; set; } = [];
    /// <summary>Экосистемы папки профиля: .NET, Factorio, …</summary>
    public List<EcosystemDto> Ecosystems { get; set; } = [];
    public List<string> Changes { get; set; } = [];
    public bool UpToDate { get; set; }
    public int CacheHits { get; set; }
    public int CacheMisses { get; set; }
    public string? Environment { get; set; }
    public string? SnapshotId { get; set; }
    public Dictionary<string, int> Sources { get; set; } = [];
    public List<ElementDto> Elements { get; set; } = [];
    public List<RelationDto> Relations { get; set; } = [];
    public IssuesDto Issues { get; set; } = new();
    /// <summary>Быстрые архитектурные правила этого запуска (без проверки пакетов).</summary>
    public QualityReply? Quality { get; set; }
    /// <summary>Реестр «Элементы» против модели: статусы записей и новые элементы («найдено N новых»).</summary>
    public Tools.C4Gen.Engine.RegistryState? Registry { get; set; }
}

/// <summary>Отчёт качества: ответ analyze и часть ответа generate.</summary>
public sealed class EcosystemDto
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Detected { get; set; }
    public bool Enabled { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class QualityReply
{
    public string OutputDir { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public List<FindingDto> Findings { get; set; } = [];
    public List<string> Notes { get; set; } = [];
    public bool HasBaseline { get; set; }
    public int Fixed { get; set; }
    public bool PackagesAudited { get; set; }
    /// <summary>Внешние источники SARIF, отчёты которых не нашлись: их находки не проверялись.</summary>
    public List<string> UnavailableSources { get; set; } = [];
    /// <summary>Последняя проверка кода сторонними анализаторами (Sonar…) или null.</summary>
    public CodeAnalysisDto? CodeAnalysis { get; set; }
    public List<RuleDto> Rules { get; set; } = [];
    public string Markdown { get; set; } = "";
    public string Sarif { get; set; } = "";
}

public sealed class CodeAnalysisDto
{
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public List<string> Analyzers { get; set; } = [];
    public List<CodeAnalysisTargetDto> Targets { get; set; } = [];
    public int Reports { get; set; }
}

public sealed class CodeAnalysisTargetDto
{
    public string Path { get; set; } = "";
    public bool Succeeded { get; set; }
    public string? Error { get; set; }
    public double Seconds { get; set; }
}

public sealed class FindingDto
{
    public string RuleId { get; set; } = "";
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Info | Warning | Error.</summary>
    public string Severity { get; set; } = "Warning";
    public string Message { get; set; } = "";
    public string Subject { get; set; } = "";
    public string? Element { get; set; }
    public string? File { get; set; }
    public int Line { get; set; }
    public List<string> Evidence { get; set; } = [];
    public string Fix { get; set; } = "";
    public string? HelpUrl { get; set; }
    public string Key { get; set; } = "";
    /// <summary>Анализатор: dotnet, factorio, node…</summary>
    public string Analyzer { get; set; } = "dotnet";
    /// <summary>Внешний источник (quality.external[].name) — у находок из чужих отчётов SARIF.</summary>
    public string? Source { get; set; }
    public bool IsNew { get; set; } = true;
    public string Fingerprint { get; set; } = "";

    public bool IsPackage => RuleId.StartsWith("DEP", StringComparison.OrdinalIgnoreCase);
    public string Location => File is null ? "" : Line > 0 ? $"{File}:{Line}" : File;
    public int Rank => Severity switch { "Error" => 2, "Warning" => 1, _ => 0 };
}

public sealed class RuleDto
{
    public string Id { get; set; } = "";
    public string Category { get; set; } = "";
    public string Title { get; set; } = "";
    public string DefaultSeverity { get; set; } = "";
    public string Description { get; set; } = "";
    public string Fix { get; set; } = "";
}

public sealed class ElementDto
{
    public string Fqn { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public string? Technology { get; set; }
    public string? Description { get; set; }
    public List<string> Tags { get; set; } = [];
    public Dictionary<string, string> Metadata { get; set; } = [];
    public string? Path { get; set; }
    public List<string> Solutions { get; set; } = [];
    public bool IsRoot => !Fqn.Contains('.');

    public string? Project => Metadata.TryGetValue("project", out var p) ? p : null;
    public string Id => Fqn.Contains('.') ? Fqn[(Fqn.LastIndexOf('.') + 1)..] : Fqn;
}

public sealed class RelationDto
{
    public List<string>? Tags { get; set; }
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public string? Kind { get; set; }
    public string Title { get; set; } = "";
    public string? Technology { get; set; }
    public List<string>? Evidence { get; set; }
    public bool Inferred { get; set; }

    public string KindText => Kind ?? "depends";
    public string EvidenceText => Evidence is null ? "" : string.Join(Environment.NewLine, Evidence);
}

public sealed class IssuesDto
{
    public List<HttpIssueDto> UnresolvedHttp { get; set; } = [];
    public List<AmbiguousDto> Ambiguous { get; set; } = [];
    public List<AutoExternalDto> AutoExternal { get; set; } = [];
    public Dictionary<string, List<string>> UnmatchedFrontendCalls { get; set; } = [];
    public Dictionary<string, List<string>> UnconsumedMessages { get; set; } = [];
    public Dictionary<string, List<string>> UnpublishedMessages { get; set; } = [];
    public Dictionary<string, List<string>> UnmatchedGrpcClients { get; set; } = [];
    public List<string> Orphans { get; set; } = [];
    public List<InferredDto> Inferred { get; set; } = [];
    public List<SharedPublisherDto> SharedPublishers { get; set; } = [];
    public List<LibraryHomeDto> LibraryHomes { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}

public sealed class HttpIssueDto
{
    public string Container { get; set; } = "";
    public string Client { get; set; } = "";
    public string Origin { get; set; } = "";
    public string Project { get; set; } = "";
}

public sealed class AmbiguousDto
{
    public string Container { get; set; } = "";
    public string Reference { get; set; } = "";
    public string Candidates { get; set; } = "";
}

public sealed class AutoExternalDto
{
    public string Container { get; set; } = "";
    public string Client { get; set; } = "";
    public string Target { get; set; } = "";
}

public sealed class InferredDto
{
    public string Container { get; set; } = "";
    public string Client { get; set; } = "";
    public string? Host { get; set; }
    public string Target { get; set; } = "";
    public bool Auto { get; set; }
}

public sealed class ScaffoldResult
{
    public string? ConfigPath { get; set; }
    public System.Text.Json.Nodes.JsonObject? Proposed { get; set; }
    public List<string> Changes { get; set; } = [];
    public List<string> Notes { get; set; } = [];
}

public sealed class SharedPublisherDto
{
    public string Message { get; set; } = "";
    public string Library { get; set; } = "";
    public string Evidence { get; set; } = "";
    public string Candidates { get; set; } = "";
}

public sealed class LibraryHomeDto
{
    public string Library { get; set; } = "";
    public string? Home { get; set; }
    public string UsedBy { get; set; } = "";
}

// ---- снимки и разница

public sealed class SnapshotDto
{
    public string Id { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string? Environment { get; set; }
    public bool IsBase { get; set; }
    public int Elements { get; set; }
    public int Relations { get; set; }

    public string Display => $"{CreatedAt.LocalDateTime:dd.MM HH:mm}{(IsBase ? " · база" : "")}  ({Elements} эл., {Relations} св.)";
}

public sealed class SnapshotsReply
{
    public string OutDir { get; set; } = "";
    public List<SnapshotDto> Snapshots { get; set; } = [];
}

public sealed class DiffLineDto
{
    public string Op { get; set; } = " ";
    public string Text { get; set; } = "";
}

public sealed class DiffFileDto
{
    public string Kind { get; set; } = "";
    public string Path { get; set; } = "";
    public int Added { get; set; }
    public int Removed { get; set; }
    public List<DiffLineDto> Lines { get; set; } = [];
}

public sealed class DiffElementDto
{
    public string Kind { get; set; } = "";
    public string Fqn { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
}

public sealed class DiffRelationDto
{
    public string Kind { get; set; } = "";
    public string Source { get; set; } = "";
    public string Target { get; set; } = "";
    public string? RelationKind { get; set; }
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
}

public sealed class DiffReply
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public List<DiffElementDto> Elements { get; set; } = [];
    public List<DiffRelationDto> Relations { get; set; } = [];
    public List<DiffFileDto> Files { get; set; } = [];
    public int ConfirmedGuesses { get; set; }
    public string Markdown { get; set; } = "";
}

// ---- правила проекта (вкладка «Правила»)

public sealed class RulesReply
{
    public string RootDir { get; set; } = "";
    public List<RuleFileReplyDto> Files { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
    public string Text { get; set; } = "";
}

public sealed class RuleFileReplyDto
{
    public string? PreviewSummary { get; set; }
    public List<string> PreviewFindings { get; set; } = [];
    public bool Unchanged { get; set; }
    public List<string>? Difference { get; set; }
    public string Name { get; set; } = "";
    public int ElapsedMs { get; set; }
    public string? Error { get; set; }
    public bool Produced { get; set; }
    public List<RuleDeclarationDto> Declarations { get; set; } = [];
    public List<RuleRelationDto> Relations { get; set; } = [];
    public List<RuleContractDto> Contracts { get; set; } = [];
    public List<RuleElementDto> Elements { get; set; } = [];
    public List<RuleCorrectionDto> Corrections { get; set; } = [];
    public List<RuleLinkDto> Links { get; set; } = [];
    public List<RuleOutputDto> Output { get; set; } = [];
}

public sealed class RuleDeclarationDto
{
    public string What { get; set; } = "";
    public string At { get; set; } = "";
}

public sealed class RuleRelationDto
{
    public string From { get; set; } = "";
    public string To { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Title { get; set; } = "";
    public bool Inferred { get; set; }
    public bool Added { get; set; }
    public string At { get; set; } = "";
}

public sealed class RuleContractDto
{
    public bool Provide { get; set; }
    public string Element { get; set; } = "";
    public string Kind { get; set; } = "";
    public List<string> Keys { get; set; } = [];
    public int Count { get; set; }
    public string At { get; set; } = "";
}

public sealed class RuleElementDto
{
    public string Title { get; set; } = "";
    public string C4 { get; set; } = "";
    public string Parent { get; set; } = "";
    public string At { get; set; } = "";
}

public sealed class RuleCorrectionDto
{
    public string Kind { get; set; } = "";
    public string Text { get; set; } = "";
    public bool Empty { get; set; }
    public string At { get; set; } = "";
}

public sealed class RuleLinkDto
{
    public string At { get; set; } = "";
    public int Linked { get; set; }
    public int NoOwner { get; set; }
    public int Self { get; set; }
    public List<string> UnmatchedFrom { get; set; } = [];
    public int UnmatchedFromCount { get; set; }
    public List<string> UnmatchedTo { get; set; } = [];
    public int UnmatchedToCount { get; set; }
}

public sealed class RuleOutputDto
{
    public string Kind { get; set; } = "";
    public string At { get; set; } = "";
    public string Text { get; set; } = "";
}

/// <summary>Ответ worker на template: у list — шаблоны, у plan и write — путь, текст и что мешает записи.</summary>
public sealed class TemplateReply
{
    public List<TemplateDto> Templates { get; set; } = [];
    /// <summary>Путь от папки профиля.</summary>
    public string Path { get; set; } = "";
    public string Text { get; set; } = "";
    public List<string> Problems { get; set; } = [];
    public bool Written { get; set; }
}

public sealed class TemplateDto
{
    public string Name { get; set; } = "";
    public string Title { get; set; } = "";
    public List<TemplateParameterDto> Parameters { get; set; } = [];
    /// <summary>Ошибка загрузки: шаблон в списке есть, создать файл по нему нельзя.</summary>
    public List<string> Problems { get; set; } = [];
    public string Label => Title.Length == 0 || Title == Name ? Name : $"{Name} · {Title}";
}

public sealed class TemplateParameterDto
{
    public string Name { get; set; } = "";
    /// <summary>null — значение обязательно; строка — текст свободного места по умолчанию.</summary>
    public string? Default { get; set; }
}
