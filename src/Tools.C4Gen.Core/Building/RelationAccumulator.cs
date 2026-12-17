using Tools.C4Gen.Model;

namespace Tools.C4Gen.Building;

internal static class Category
{
    public const string Messages = "messages";
    public const string Grpc = "grpc";
    public const string Http = "http";
    public const string Proxy = "proxy";
    public const string Uses = "uses";
    public const string Db = "db";
    public const string Hosts = "hosts";
    public const string Depends = "depends";

    /// <summary>Вид связи LikeC4 (relationship kind из спецификации).</summary>
    public static string? KindOf(string category) => category switch
    {
        Messages => "async",
        Grpc => "grpc",
        Http => "http",
        Proxy => "proxy",
        Uses or Db => "uses",
        Hosts => "hosts",
        _ => null,
    };
}

/// <summary>Откуда связь: файл, строка, что найдено. Для отчёта, explain и описания связи.</summary>
internal sealed record Evidence(string File, int Line, string What)
{
    public override string ToString() => Format(null);

    /// <summary>«путь:строка — что». Путь относительно корня (Desktop открывает файл по нему), вне корня — имя файла.</summary>
    public string Format(string? root)
    {
        var path = Path.GetFileName(File);
        if (root is not null && Path.IsPathRooted(File))
        {
            var relative = Path.GetRelativePath(root, File);
            if (!relative.StartsWith("..", StringComparison.Ordinal) && !Path.IsPathRooted(relative)) path = relative.Replace('\\', '/');
        }
        return Line > 0 ? $"{path}:{Line} — {What}" : $"{path} — {What}";
    }
}

/// <summary>
/// Собирает связи, схлопывая однотипные между одной парой элементов:
/// одна стрелка на пару и вид связи, в подписи — сводка, в описании — детали и доказательства.
/// Связь подтверждена, если её подтвердил хотя бы один признак; иначе помечается #inferred.
/// </summary>
internal sealed class RelationAccumulator
{
    private sealed class Group(string source, string target, string category)
    {
        public string Source { get; } = source;
        public string Target { get; } = target;
        public string Category { get; } = category;
        public SortedSet<string> Labels { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Details { get; } = new(StringComparer.Ordinal);
        public SortedSet<string> Technologies { get; } = new(StringComparer.Ordinal);
        public List<Evidence> Evidence { get; } = [];
        public bool Confirmed { get; set; }
    }

    private const int EvidenceInDescription = 3;

    private readonly Dictionary<(string Source, string Target, string Category), Group> groups = new();
    private readonly List<C4Relation> explicitRelations = [];

    /// <summary>LikeC4 запрещает связь элемента с самим собой и с предком/потомком.</summary>
    public static bool IsValid(C4Element a, C4Element b) =>
        a != b
        && !b.Fqn.StartsWith(a.Fqn + ".", StringComparison.Ordinal)
        && !a.Fqn.StartsWith(b.Fqn + ".", StringComparison.Ordinal);

    public void Add(C4Element source, C4Element target, string category, string label,
        string? technology = null, string? detail = null, Evidence? evidence = null, bool inferred = false)
    {
        if (!IsValid(source, target)) return;
        var key = (source.Fqn, target.Fqn, category);
        if (!groups.TryGetValue(key, out var group))
            groups[key] = group = new Group(source.Fqn, target.Fqn, category);

        group.Labels.Add(label);
        if (!string.IsNullOrWhiteSpace(detail)) group.Details.Add(detail);
        if (!string.IsNullOrWhiteSpace(technology)) group.Technologies.Add(technology);
        if (evidence is not null && !group.Evidence.Contains(evidence)) group.Evidence.Add(evidence);
        if (!inferred) group.Confirmed = true;
    }

    public void AddExplicit(C4Relation relation) => explicitRelations.Add(relation with { Evidence = relation.Evidence ?? ["c4gen.json"] });

    public IEnumerable<C4Relation> Build(string? root = null)
    {
        foreach (var g in groups.Values)
        {
            var labels = g.Labels.ToList();
            var evidence = g.Evidence
                .OrderBy(e => e.File, StringComparer.Ordinal)
                .ThenBy(e => e.Line)
                .Select(e => e.Format(root))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            var parts = new List<string>();
            if (g.Details.Count > 0) parts.Add(string.Join("; ", g.Details));
            else if (labels.Count > 1) parts.Add(string.Join(", ", labels));
            if (evidence.Count > 0)
            {
                var shown = string.Join("; ", evidence.Take(EvidenceInDescription));
                parts.Add(evidence.Count > EvidenceInDescription ? $"Источник: {shown} (+{evidence.Count - EvidenceInDescription})" : $"Источник: {shown}");
            }
            if (!g.Confirmed) parts.Add("Догадка по имени/хосту — уточните адресом в реестре элементов c4gen.json.");

            var tags = new List<string>();
            if (!g.Confirmed) tags.Add("inferred");

            yield return new C4Relation(
                g.Source,
                g.Target,
                Title(g.Category, labels),
                g.Technologies.Count > 0 ? string.Join(", ", g.Technologies) : null,
                Category.KindOf(g.Category),
                parts.Count > 0 ? string.Join(". ", parts) : null,
                tags.Count > 0 ? tags : null,
                evidence,
                !g.Confirmed);
        }

        foreach (var relation in explicitRelations) yield return relation;
    }

    private static string Title(string category, IReadOnlyList<string> labels) => category switch
    {
        Category.Messages => labels.Count <= 3 ? string.Join(", ", labels) : $"{labels.Count} сообщений",
        Category.Grpc => "gRPC: " + Short(labels),
        Category.Http => Short(labels),
        Category.Proxy => labels.Count <= 2 ? string.Join(", ", labels) : $"{labels.Count} маршрутов",
        Category.Db => "читает/пишет",
        Category.Uses => Short(labels),
        Category.Hosts => "размещает",
        Category.Depends => "зависит от",
        _ => string.Join(", ", labels),
    };

    private static string Short(IReadOnlyList<string> labels) =>
        labels.Count <= 2 ? string.Join(", ", labels) : $"{labels[0]}, {labels[1]} +{labels.Count - 2}";
}
