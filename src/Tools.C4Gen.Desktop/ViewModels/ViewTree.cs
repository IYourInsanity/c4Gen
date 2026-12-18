using System.ComponentModel;
using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

public sealed class ViewBranch(string name, ViewBranch? parent, LikeC4View? view = null) : INotifyPropertyChanged
{
    public string Name { get; } = name;
    public ViewBranch? Parent { get; } = parent;
    public LikeC4View? View { get; } = view;
    public bool IsFolder => View is null;
    public string Hint => View is null ? Name : $"{View.Title} · {View.Id}";
    public List<ViewBranch> Children { get; } = [];
    public IEnumerable<ViewBranch> Path => Parent is null ? new[] { this } : Parent.Path.Append(this);
    public string Key => string.Join("/", Path.Select(p => Uri.EscapeDataString(p.Name)));
    public event PropertyChangedEventHandler? PropertyChanged;

    public bool Expanded
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Expanded)));
        }
    }

    public bool Selected
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(nameof(Selected)));
        }
    }

    public void Reveal()
    {
        foreach (var branch in Path)
            if (branch.View is null) branch.Expanded = true;
        Selected = true;
    }
}

public sealed class ViewTree
{
    private readonly Dictionary<string, bool> expansion = [];
    private readonly Dictionary<string, ViewBranch> leaves = [];
    private bool filtered;
    public List<ViewBranch> Roots { get; private set; } = [];
    public ViewBranch? Find(string? id) => id is null ? null : leaves.GetValueOrDefault(id);

    public void Build(IEnumerable<LikeC4View> views, string search)
    {
        if (!filtered)
            foreach (var branch in leaves.Values.SelectMany(n => n.Path).Where(n => n.View is null))
                expansion[branch.Key] = branch.Expanded;
        filtered = !string.IsNullOrWhiteSpace(search);
        var term = search.Trim();
        bool Match(string text) => text.Contains(term, StringComparison.OrdinalIgnoreCase);
        leaves.Clear();
        Roots = [];
        foreach (var view in views.OrderBy(v => Group(v)).ThenBy(v => v.Id != "index").ThenBy(v => v.Title, StringComparer.CurrentCultureIgnoreCase))
        {
            var parts = view.Title.Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var folders = parts.SkipLast(1).Select(Label).Prepend(Groups[Group(view)]).ToArray();
            if (filtered && !Match(view.Title) && !Match(view.Id) && !folders.Any(Match) && view.Elements?.Any(Match) != true) continue;
            var siblings = Roots;
            ViewBranch? parent = null;
            foreach (var name in folders)
            {
                var folder = siblings.FirstOrDefault(b => b.View is null && b.Name == name);
                if (folder is null)
                {
                    folder = new(name, parent);
                    folder.Expanded = filtered || expansion.GetValueOrDefault(folder.Key, parent is null);
                    siblings.Add(folder);
                }
                parent = folder;
                siblings = folder.Children;
            }
            var leaf = new ViewBranch(parts.LastOrDefault() ?? view.Id, parent, view);
            siblings.Add(leaf);
            leaves[view.Id] = leaf;
        }
    }

    private static readonly string[] Groups = ["Авто", "Домены и фокус", "Ручные"];

    private static int Group(LikeC4View view)
    {
        var source = view.Source.Replace('\\', '/');
        if (source.StartsWith("manual/", StringComparison.OrdinalIgnoreCase)) return 2;
        return source.Equals("views/custom.c4", StringComparison.OrdinalIgnoreCase)
            || view.Id.StartsWith("focus_", StringComparison.Ordinal)
            || view.Id.StartsWith("domain_", StringComparison.Ordinal) ? 1 : 0;
    }

    private static string Label(string part) => part switch
    {
        "_landscape" => "Ландшафт", "systems" => "Системы", "shared-libs" => "Общие библиотеки",
        "1-context" => "Контекст", "2-containers" => "Контейнеры", "3-components" => "Компоненты",
        _ => part
    };
}
