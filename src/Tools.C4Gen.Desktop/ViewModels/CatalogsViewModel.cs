using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Output;
using Tools.C4Gen.Protocol;
using Tools.C4Gen.Rules;
using Tools.C4Gen.Util;

namespace Tools.C4Gen.Desktop.ViewModels;

public sealed partial class KindRow : ObservableObject
{
    [ObservableProperty] private string id = "";
    [ObservableProperty] private string title = "";
    [ObservableProperty] private string baseKind = "external";
    [ObservableProperty] private string? description;
    [ObservableProperty] private string? shape;
    [ObservableProperty] private string? color;
    [ObservableProperty] private string? line;
    [ObservableProperty] private string? head;
    [ObservableProperty] private string? technology;
    [ObservableProperty] private bool hasChanges;
    public string? Source { get; init; }
    public bool BuiltIn { get; init; }
    public bool IsEditable => !BuiltIn;
    public bool CanRename => Source is null;
    public string? Caption => string.IsNullOrEmpty(Title) ? Description : Title;
    partial void OnTitleChanged(string value) => OnPropertyChanged(nameof(Caption));
    partial void OnDescriptionChanged(string? value) => OnPropertyChanged(nameof(Caption));
    public string Origin => Source is null ? "свой" : BuiltIn ? Source : Source + " · изменён";
    public int Used { get; set; }
    public string Locations { get; set; } = "";
    public string Action => BuiltIn ? "Переопределить" : Source is null ? "Удалить" : "Сбросить";
    public string? DefaultColor { get; init; }
    public string? DefaultLine { get; init; }
    public string? DefaultHead { get; init; }
    public string EffectiveShape => Empty(Shape) ?? BaseKind switch { "cache" or "database" or "storage" or "search" => "storage", "actor" => "person", "queue" => "queue", _ => "rectangle" };
    public string EffectiveColor => Empty(Color) ?? DefaultColor ?? (BaseKind switch
    {
        "cache" => "sky", "identity" => "indigo", "external" when ResourceRow => "muted", _ => "primary"
    });
    public bool ResourceRow { get; init; }
    partial void OnBaseKindChanged(string value) => OnPropertyChanged(nameof(EffectiveColor));
    public string EffectiveLine => Empty(Line) ?? DefaultLine ?? "solid";
    public string EffectiveHead => Empty(Head) ?? DefaultHead ?? "normal";
    partial void OnColorChanged(string? value) => OnPropertyChanged(nameof(EffectiveColor));
    partial void OnLineChanged(string? value) => OnPropertyChanged(nameof(EffectiveLine));
    partial void OnHeadChanged(string? value) => OnPropertyChanged(nameof(EffectiveHead));
    private static string? Empty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    public ResourceKindDef Resource() => new() { Id = Id.Trim(), Title = Title.Trim(), Base = BaseKind,
        Description = Empty(Description), Shape = Empty(Shape), Color = Empty(Color), BuiltIn = BuiltIn };
    public RelationKindDef Relation() => new(Id.Trim(), Empty(Title), Empty(Line), Empty(Color), Empty(Head), Empty(Technology));
    public TagDef Tag() => new(Id.Trim(), Empty(Color), Empty(Description));
}

public sealed record CatalogInfo(string File, string Title)
{
    public ObservableCollection<KindRow> Rows { get; } = [];
    internal Dictionary<string, string> Saved { get; } = new();
    internal Dictionary<string, KindRow> Defaults { get; } = new();
    internal string Snapshot(KindRow row) => File switch
    {
        DiagramCatalogs.Relations => JsonSerializer.Serialize(row.Relation()),
        DiagramCatalogs.Tags => JsonSerializer.Serialize(row.Tag()),
        _ => JsonSerializer.Serialize(row.Resource())
    };
}

public sealed partial class CatalogsViewModel(Func<Profile?> profile, Func<C4GenConfig?> config, Action<string> notify,
    Action changed, Func<GenerateResult?> result, Func<C4GenConfig,string,IEnumerable<AnalyzerManifest>> manifests)
    : ObservableObject, IUnsavedSource
{
    public IReadOnlyList<CatalogInfo> Catalogs { get; } =
    [
        new(ResourceKinds.FileName, "Виды ресурсов"), new(DiagramCatalogs.Relations, "Виды связей"),
        new(DiagramCatalogs.Tags, "Теги")
    ];
    public ObservableCollection<KindRow> Kinds => Catalogs[0].Rows;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsResource), nameof(IsRelation), nameof(IsTag), nameof(VisibleRows), nameof(PathText))]
    private int tab;
    public bool IsResource => Tab == 0;
    public bool IsRelation => Tab == 1;
    public bool IsTag => Tab == 2;
    private CatalogInfo Current => Catalogs[Math.Max(0, Tab)];
    public string PathText => ".c4gen/catalogs/" + Current.File;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(VisibleRows))] private string search = "";
    public IEnumerable<KindRow> VisibleRows => Current.Rows.Where(x =>
        $"{x.Id} {x.Title} {x.Description}".Contains(Search.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RemoveCommand))] private KindRow? selectedKind;
    public IReadOnlyList<string> Bases { get; } = ResourceKinds.BuiltIn.Select(k => k.Id).ToList();
    public IReadOnlyList<string> Shapes { get; } = ["", .. DiagramCatalogs.Shapes];
    public IReadOnlyList<string> Lines { get; } = ["", .. DiagramCatalogs.Lines];
    public IReadOnlyList<string> Heads { get; } = ["", .. DiagramCatalogs.Heads];
    public IReadOnlyList<string> Colors => DiagramCatalogs.Colors;
    public bool IsDirty => Changes.Count > 0;
    public string FileName => string.Join(", ", Changes.Select(x => x.File).Distinct());
    public IReadOnlyList<UnsavedChange> Changes { get; private set; } = [];
    public IReadOnlyList<UnsavedProblem> Problems { get; private set; } = [];
    public event Action? Changed;
    private string? loadError;
    private static string Dir(Profile p) => Path.GetDirectoryName(Path.GetFullPath(p.EffectiveConfigPath))!;
    partial void OnTabChanged(int value) => SelectFirst();
    private void SelectFirst()
    {
        Search = "";
        OnPropertyChanged(nameof(VisibleRows));
        SelectedKind = Current.Rows.FirstOrDefault();
        RemoveCommand.NotifyCanExecuteChanged();
    }

    public void Reveal(string file, string? id)
    {
        Tab = Math.Max(0, Catalogs.ToList().FindIndex(c => c.File == file));
        Search = "";
        SelectedKind = Current.Rows.FirstOrDefault(x => x.Id.Trim() == id);
    }

    public void Refresh()
    {
        loadError = null;
        foreach (var c in Catalogs)
        {
            c.Rows.Clear();
            c.Saved.Clear();
            c.Defaults.Clear();
        }
        try
        {
            if (profile() is { } p && config() is { } cfg) Load(p, cfg);
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            loadError = ex.Message;
            notify(ex.Message);
        }
        foreach (var c in Catalogs)
        foreach (var row in c.Rows)
        {
            Watch(row);
            if (!row.BuiltIn) c.Saved[row.Id] = c.Snapshot(row);
        }
        SelectFirst();
        Recompute();
    }

    private void Load(Profile p, C4GenConfig cfg)
    {
        var dir = Dir(p);
        var run = result();
        var resources = cfg.ResourceConfigs().ToList();
        foreach (var k in ResourceKinds.Load(dir))
            Kinds.Add(new() { ResourceRow = true, Id = k.Id, Title = k.Title, BaseKind = k.Base, Description = k.Description,
                BuiltIn = k.BuiltIn, Source = k.BuiltIn ? "встроенный" : null, Shape = k.Shape, Color = k.Color,
                Used = resources.Count(x => string.Equals(x.Kind, k.Id, StringComparison.OrdinalIgnoreCase)) });

        var links = Catalogs[1];
        foreach (var manifest in manifests(cfg, dir))
        foreach (var kind in manifest.RelationKinds)
        {
            var id = Ids.ToId(kind.Id);
            links.Defaults.TryAdd(id, new() { Id = id, Title = kind.Title ?? kind.Id, Source = manifest.Id,
                BuiltIn = true, DefaultColor = LikeC4Writer.DefaultRelationStyle(id, "color") ?? kind.Color,
                DefaultLine = LikeC4Writer.DefaultRelationStyle(id, "line") ?? kind.Line,
                DefaultHead = LikeC4Writer.DefaultRelationStyle(id, "head") ?? kind.Head });
        }
        foreach (var k in DiagramCatalogs.LoadRelations(dir))
        {
            var basis = links.Defaults.GetValueOrDefault(Ids.ToId(k.Id));
            links.Rows.Add(new() { Id = k.Id, Title = k.Title ?? "", Line = k.Line, Color = k.Color, Head = k.Head,
                Technology = k.Technology, Source = basis?.Source, DefaultColor = basis?.DefaultColor,
                DefaultLine = basis?.DefaultLine, DefaultHead = basis?.DefaultHead });
        }
        var tags = Catalogs[2];
        var modelTags = (run?.Elements.SelectMany(e => e.Tags) ?? [])
            .Concat(run?.Relations.SelectMany(r => r.Tags ?? []) ?? []).ToList();
        foreach (var id in modelTags.Distinct())
            tags.Defaults[id] = new() { Id = id, Source = "из модели", BuiltIn = true };
        foreach (var t in DiagramCatalogs.LoadTags(dir))
            tags.Rows.Add(new() { Id = t.Id, Description = t.Description, Color = t.Color,
                Source = tags.Defaults.GetValueOrDefault(Ids.ToId(t.Id))?.Source });
        foreach (var c in new[] { links, tags })
        {
            foreach (var (id, row) in c.Defaults)
                if (!c.Rows.Any(x => Ids.ToId(x.Id) == id)) c.Rows.Add(row);
            foreach (var row in c.Rows)
            {
                var id = Ids.ToId(row.Id);
                row.Used = c == links ? run?.Relations.Count(r => r.Kind == id) ?? 0 : modelTags.Count(t => t == id);
            }
        }
        var output = run?.OutputDir ?? p.OutputDir ?? (cfg.Output is { Length: > 0 } folder
            ? Path.GetFullPath(folder, dir) : Path.Combine(p.RootDirectory, "docs", "c4"));
        FindReferences(Path.Combine(Path.GetFullPath(output, p.RootDirectory), "manual"), "*.c4");
        FindReferences(RuleRunner.RulesDir(cfg.Rules, dir), "*.lua");
    }

    private void FindReferences(string dir, string mask)
    {
        if (!Directory.Exists(dir)) return;
        var rows = Catalogs.SelectMany(c => c.Rows).GroupBy(x => Ids.ToId(x.Id)).ToDictionary(g => g.Key);
        foreach (var path in Directory.EnumerateFiles(dir, mask, new EnumerationOptions { RecurseSubdirectories = true }))
        {
            var index = 0;
            foreach (var line in File.ReadLines(path))
            {
                index++;
                foreach (var word in Regex.Matches(line, @"[A-Za-z0-9_]+(?:-[A-Za-z0-9_]+)*").Select(x => x.Value).Distinct())
                    if (rows.TryGetValue(Ids.ToId(word), out var matches))
                        foreach (var row in matches)
                            row.Locations += $"{Path.GetFileName(dir)}/{Path.GetRelativePath(dir, path)}:{index}\n";
            }
        }
    }

    [RelayCommand]
    private void Add()
    {
        var id = IsTag ? "new_tag" : "new_kind";
        var stem = id;
        for (int i = 2; Current.Rows.Any(x => x.Id == id); i++) id = stem + i;
        var row = new KindRow { ResourceRow = IsResource, Id = id, Title = IsTag ? "" : "Новый вид" };
        Watch(row);
        Current.Rows.Add(row);
        SelectFirst();
        SelectedKind = row;
        Recompute();
    }

    private bool CanRemove() => SelectedKind is { } k && (!IsResource || !k.BuiltIn);

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove()
    {
        if (SelectedKind is not { } row) return;
        var at = Current.Rows.IndexOf(row);
        if (at < 0) return;
        KindRow? replacement = null;
        if (row.BuiltIn)
        {
            replacement = new() { Id = row.Id, Title = row.Title, Source = row.Source, Used = row.Used,
                Locations = row.Locations, DefaultColor = row.DefaultColor, DefaultLine = row.DefaultLine, DefaultHead = row.DefaultHead };
            Watch(replacement);
        }
        else if (Current.Defaults.TryGetValue(Ids.ToId(row.Id), out var original))
        {
            replacement = original;
            original.Used = row.Used;
            original.Locations = row.Locations;
        }
        else if ((row.Used > 0 || row.Locations.Length > 0) &&
            System.Windows.MessageBox.Show($"«{row.Id}» используется или упоминается в файлах. Удалить?",
                "Справочники", System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning)
            != System.Windows.MessageBoxResult.Yes) return;
        if (replacement is null) Current.Rows.RemoveAt(at);
        else Current.Rows[at] = replacement;
        OnPropertyChanged(nameof(VisibleRows));
        SelectedKind = replacement ?? VisibleRows.FirstOrDefault();
        Recompute();
    }

    private void Watch(KindRow row) => row.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName != nameof(KindRow.HasChanges)) Recompute();
    };

    private List<ResourceKindDef> Resources() => Kinds.Where(x => !x.BuiltIn).Select(x => x.Resource()).ToList();
    private List<RelationKindDef> Relations() => Catalogs[1].Rows.Where(x => !x.BuiltIn).Select(x => x.Relation()).ToList();
    private List<TagDef> Tags() => Catalogs[2].Rows.Where(x => !x.BuiltIn).Select(x => x.Tag()).ToList();

    private void Recompute()
    {
        var changes = new List<UnsavedChange>();
        var errors = new List<UnsavedProblem>();
        if (loadError is not null) errors.Add(new(loadError, NavPage.Catalogs));
        foreach (var c in Catalogs)
        {
            var place = "Справочники › " + c.Title;
            var ids = new HashSet<string>();
            foreach (var row in c.Rows)
            {
                var id = row.Id.Trim();
                if (id.Length > 0 && !ids.Add(Ids.ToId(id))) errors.Add(new($"{place}: повтор «{id}»", NavPage.Catalogs));
                if (row.BuiltIn) continue;
                var before = c.Saved.GetValueOrDefault(id);
                row.HasChanges = before != c.Snapshot(row);
                if (row.HasChanges) changes.Add(new(c.File, NavPage.Catalogs, place, (before is null ? "+ " : "Изменён ") + id, Key: id));
            }
            foreach (var id in c.Saved.Keys.Where(id => !c.Rows.Any(x => !x.BuiltIn && x.Id.Trim() == id)))
                changes.Add(new(c.File, NavPage.Catalogs, place, "− " + id, Key: id));
        }
        try
        {
            DiagramCatalogs.ValidateResources(Resources());
            DiagramCatalogs.ValidateRelations(Relations());
            DiagramCatalogs.ValidateTags(Tags());
        }
        catch (JsonException ex) { errors.Add(new(ex.Message, NavPage.Catalogs)); }
        Changes = changes;
        Problems = errors;
        OnPropertyChanged(nameof(IsDirty));
        Changed?.Invoke();
    }

    void IUnsavedSource.Refresh() => Recompute();
    void IUnsavedSource.Revert() => Refresh();

    public string? Save()
    {
        if (profile() is not { } p) return "профиль не выбран";
        Recompute();
        if (Problems.Count > 0) return Problems[0].Text;
        var dir = Dir(p);
        try
        {
            if (Changes.Any(x => x.File == ResourceKinds.FileName)) ResourceKinds.Save(dir, Resources());
            if (Changes.Any(x => x.File == DiagramCatalogs.Relations)) DiagramCatalogs.SaveRelations(dir, Relations());
            if (Changes.Any(x => x.File == DiagramCatalogs.Tags)) DiagramCatalogs.SaveTags(dir, Tags());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return ex.Message; }
        var selected = SelectedKind?.Id;
        Refresh();
        Reveal(Current.File, selected);
        changed();
        return null;
    }
}
