using Tools.C4Gen.Config;

namespace Tools.C4Gen.Model;

/// <summary>Минимальный граф, доступный и движку, и Desktop из результата worker.</summary>
public sealed record ViewElement(string Fqn, string Kind, string Title, IReadOnlyCollection<string> Tags)
{
    public string Id => Fqn[(Fqn.LastIndexOf('.') + 1)..];
    public string Root => Fqn.Split('.')[0];
    public string Type => Kind switch
    {
        "container" => Tags.Contains("frontend") ? ElementEntry.Frontend : ElementEntry.Service,
        "external_system" => ElementEntry.External,
        "database" or "cache" or "storage" or "queue" or "identity" => ElementEntry.Resource,
        _ => Kind
    };
}

public sealed record ViewEdge(string Source, string Target, string? Kind, string? Title);
public sealed record ViewSelection(List<ViewElement> Elements, List<ViewEdge> Relations, List<ViewElement> Excluded);

public sealed class ViewFilter
{
    private readonly Dictionary<string, ViewElement> elements;
    private readonly List<ViewEdge> edges;
    private readonly Dictionary<string, List<string>> adjacent = new(StringComparer.Ordinal);

    public ViewFilter(IEnumerable<ViewElement> nodes, IEnumerable<ViewEdge> relations)
    {
        elements = nodes.ToDictionary(e => e.Fqn, StringComparer.Ordinal);
        edges = relations.Distinct().Where(r => elements.ContainsKey(r.Source) && elements.ContainsKey(r.Target)).ToList();
        foreach (var e in elements.Keys) adjacent[e] = [];
        foreach (var r in edges)
        {
            adjacent[r.Source].Add(r.Target);
            adjacent[r.Target].Add(r.Source);
        }
    }

    public ViewFilter(C4Model model) : this(
        model.AllElements().Select(e => new ViewElement(e.Fqn, e.Kind, e.Title, e.Tags)),
        model.Relations.Select(r => new ViewEdge(r.Source, r.Target, r.Kind, r.Title))) { }

    public static ViewSelection Select(C4Model model, CustomView view) => new ViewFilter(model).Select(view);

    public ViewSelection Select(CustomView view)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var selected = new HashSet<string>(StringComparer.Ordinal);
        var excluded = new List<ViewElement>();
        var queue = new Queue<(string Fqn, int Depth)>();
        void Visit(ViewElement e, int depth)
        {
            if (!seen.Add(e.Fqn)) return;
            if (view.Except.Elements.Contains(e.Fqn) || view.Except.Elements.Contains(e.Id) || view.Except.Tags.Any(e.Tags.Contains))
            {
                excluded.Add(e);
                return;
            }
            selected.Add(e.Fqn);
            if (depth < view.Neighbors) queue.Enqueue((e.Fqn, depth));
        }

        foreach (var e in elements.Values)
        {
            if (view.Focus is { } focus)
            {
                if (focus != e.Fqn && focus != e.Id) continue;
            }
            else
            {
                if (view.Types.Count > 0 && !view.Types.Contains(e.Type) && !view.Types.Contains(e.Kind)) continue;
                if (view.Systems.Count > 0 && !view.Systems.Contains(e.Root)) continue;
                if (view.Tags.Count > 0 && !view.Tags.Any(e.Tags.Contains)) continue;
            }
            Visit(e, 0);
        }

        // Обход в ширину от всех стартовых вершин. Исключения не служат мостом к соседям.
        while (queue.TryDequeue(out var item))
            foreach (var next in adjacent[item.Fqn]) Visit(elements[next], item.Depth + 1);

        return new(selected.Order(StringComparer.Ordinal).Select(id => elements[id]).ToList(),
            edges.Where(r => selected.Contains(r.Source) && selected.Contains(r.Target)).ToList(), excluded);
    }
}
