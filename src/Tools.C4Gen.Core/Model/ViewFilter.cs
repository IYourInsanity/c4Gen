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
/// <param name="Relations">Связи, которые попадут на схему: их считает форма «Схемы».</param>
/// <param name="Hidden">Пары элементов схемы, стрелку между которыми рисовать не нужно (LikeC4 сам соединяет все элементы вида).</param>
/// <param name="Restored">Нужные пары, которые исключение из <paramref name="Hidden"/> задело бы вместе с вложенными элементами.</param>
public sealed record ViewSelection(List<ViewElement> Elements, List<ViewEdge> Relations, List<ViewElement> Excluded,
    List<(string Source, string Target)> Hidden, List<(string Source, string Target)> Restored);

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
        var selected = new Dictionary<string, int>(StringComparer.Ordinal);   // fqn → шагов от основного элемента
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
            selected.Add(e.Fqn, depth);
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

        // Связь видна, если по ней шёл обход: хотя бы один её конец ближе последнего шага. Крайние соседи между собой
        // не соединяются. Связи внутри исходной выборки (домена) видны всегда.
        bool Visible(string source, string target)
        {
            var nearest = Math.Min(selected[source], selected[target]);
            return nearest < view.Neighbors || (selected[source] == 0 && selected[target] == 0);
        }

        // LikeC4 поднимает связь вложенного элемента до ближайшего элемента вида, поэтому и пары считаются по нему.
        string? OnView(string fqn)
        {
            while (!selected.ContainsKey(fqn))
            {
                var dot = fqn.LastIndexOf('.');
                if (dot < 0) return null;
                fqn = fqn[..dot];
            }
            return fqn;
        }

        var shown = new HashSet<(string Source, string Target)>();
        var hidden = new HashSet<(string Source, string Target)>();
        foreach (var edge in edges)
        {
            if (OnView(edge.Source) is not { } source || OnView(edge.Target) is not { } target) continue;
            if (Within(source, target) || Within(target, source)) continue;
            (Visible(source, target) ? shown : hidden).Add((source, target));
        }

        return new(selected.Keys.Order(StringComparer.Ordinal).Select(id => elements[id]).ToList(),
            edges.Where(r => selected.ContainsKey(r.Source) && selected.ContainsKey(r.Target) && Visible(r.Source, r.Target)).ToList(),
            excluded, Sort(hidden),
            Sort(shown.Where(s => hidden.Any(h => Within(s.Source, h.Source) && Within(s.Target, h.Target)))));
    }

    /// <summary>Элемент — сам владелец или вложен в него.</summary>
    private static bool Within(string fqn, string owner) =>
        fqn == owner || fqn.StartsWith(owner + ".", StringComparison.Ordinal);

    private static List<(string Source, string Target)> Sort(IEnumerable<(string Source, string Target)> pairs) =>
        pairs.OrderBy(p => p.Source, StringComparer.Ordinal).ThenBy(p => p.Target, StringComparer.Ordinal).ToList();
}
