using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Model;

namespace Tools.C4Gen.Desktop.Editor;

/// <summary>Редактирует тот же объект, который сохраняет ConfigEditor. Граф строится только при открытии раздела.</summary>
public sealed class ViewsNode : ConfigNode
{
    private readonly ViewsConfig config;
    private readonly Action changed;
    private ViewFilter? graph;
    private ViewElement[] elements = [];
    private IReadOnlyList<LikeC4View> catalog = [];
    private IReadOnlyList<ConfigChange> edits = [];

    public ViewsNode(ViewsConfig config, Action changed) : base("views", null)
    {
        this.config = config;
        this.changed = changed;
        AddDomain = new RelayCommand(() => Add(false));
        AddFocus = new RelayCommand(() => Add(true));
        Remove = new RelayCommand(() =>
        {
            if (Selected?.View is not { } view) return;
            config.Custom.Remove(view);
            Build(null);
            Changed();
        });
        Build(config.Custom.FirstOrDefault());
    }

    public ObservableCollection<SchemeRow> Rows { get; } = [];
    public IRelayCommand AddDomain { get; }
    public IRelayCommand AddFocus { get; }
    public IRelayCommand Remove { get; }
    public SchemeRow? Selected
    {
        get;
        set
        {
            if (!SetProperty(ref field, value)) return;
            RefreshFields();
        }
    }

    public void Attach(GenerateResult? result, IReadOnlyList<LikeC4View> views)
    {
        catalog = result is null ? [] : views;
        elements = result?.Elements.Select(e => new ViewElement(e.Fqn, e.Kind, e.Title, e.Tags)).ToArray() ?? [];
        // Один массив на результат: обновление привязок формы не сбрасывает открытый список поиска.
        ElementChoices = elements.OrderBy(e => e.Fqn, StringComparer.Ordinal).Select(e => new ElementChoice(e.Fqn, e.Title)).ToArray();
        graph = result is null ? null : new ViewFilter(elements,
            result.Relations.Select(r => new ViewEdge(r.Source, r.Target, r.Kind, r.Title)));
        Build(Selected?.View, Selected?.Key);
    }

    private void Build(CustomView? select, string? key = null)
    {
        Rows.Clear();
        var auto = config.Auto;
        Rows.Add(new("Авто", "landscape", "Ландшафт", () => auto.Landscape, b => auto.Landscape = b, Changed));
        Rows.Add(new("Авто", "system", "Системы и контексты", () => auto.System, b => auto.System = b, Changed));
        Rows.Add(new("Авто", "container", "Компоненты", () => auto.Container.Enabled, b => auto.Container.Enabled = b, Changed));
        foreach (var view in config.Custom.OrderBy(v => v.Focus is not null))
            Rows.Add(new(view.Focus is null ? "Домены" : "Фокус", view.Id, view.Title,
                () => view.Enabled, b => view.Enabled = b, Changed, view));
        foreach (var v in catalog.Where(v => v.Source.Replace('\\', '/').StartsWith("manual/", StringComparison.OrdinalIgnoreCase)))
            Rows.Add(new("Ручные", v.Id, v.Title, () => true, _ => { }, Changed, manual: true));
        string? previous = null;
        foreach (var row in Rows)
        {
            row.ShowGroup = previous != row.Group;
            previous = row.Group;
        }
        ApplyDots(edits);
        Selected = select is not null ? Rows.First(r => r.View == select)
            : Rows.FirstOrDefault(r => r.Key == key) ?? Rows.FirstOrDefault(r => r.View != null) ?? Rows[0];
    }

    public void Select(string key) => Selected = Rows.FirstOrDefault(r => r.View?.Id == key)
        ?? Rows.FirstOrDefault(r => r.Key == key) ?? Selected;

    public void ApplyDots(IReadOnlyList<ConfigChange> changes)
    {
        edits = changes;
        foreach (var row in Rows)
            row.Dirty = !row.Manual && changes.Any(c => row.View is null
                ? c.KeyUnder("views.auto") == row.Key : c.KeyUnder("views.custom") == row.View.Id);
    }

    private void Add(bool focus)
    {
        var prefix = focus ? "focus_" : "domain_";
        var n = 1;
        while (config.Custom.Any(v => v.Id == prefix + n) || catalog.Any(v => v.Id == prefix + n)) n++;
        var view = new CustomView { Id = prefix + n, Title = focus ? "Новый фокус" : "Новый домен",
            Focus = focus ? elements.FirstOrDefault(e => e.Kind == "container")?.Fqn ?? "" : null, Neighbors = focus ? 1 : 0 };
        config.Custom.Add(view);
        Build(view);
        Changed();
    }

    public string Title
    {
        get => Selected?.View?.Title ?? Selected?.Caption ?? "";
        set { if (Selected?.View is { } v && v.Title != value) { v.Title = value; Selected.Rename(); Changed(); } }
    }
    public string Id
    {
        get => Selected?.View?.Id ?? Selected?.Key ?? "";
        set { if (Selected?.View is { } v && v.Id != value) { v.Id = value; Changed(); } }
    }
    public string Focus
    {
        get => Selected?.View?.Focus ?? "";
        set { if (Selected?.View is { Focus: not null } v && v.Focus != value) { v.Focus = value; Changed(); } }
    }
    public string Neighbors
    {
        get => Selected?.View?.Neighbors.ToString() ?? "0";
        set
        {
            if (Selected?.View is not { } v) return;
            var count = int.TryParse(value, out var n) ? n : -1;
            if (v.Neighbors == count) return;
            v.Neighbors = count;
            Changed();
        }
    }
    public bool GroupBySystems
    {
        get => Selected?.View?.GroupBySystems ?? false;
        set { if (Selected?.View is { } v && v.GroupBySystems != value) { v.GroupBySystems = value; Changed(); } }
    }
    public bool Technology
    {
        get => Selected?.View?.Technology ?? false;
        set { if (Selected?.View is { } v && v.Technology != value) { v.Technology = value; Changed(); } }
    }
    public bool Libraries
    {
        get => Selected?.View?.Libraries ?? false;
        set { if (Selected?.View is { } v && v.Libraries != value) { v.Libraries = value; Changed(); } }
    }

    public string[] ElementIds => elements.Select(e => e.Fqn).Order().ToArray();
    /// <summary>Элементы для поиска в «Элемент» и «Кроме элементов» (UI-02).</summary>
    public ElementChoice[] ElementChoices { get; private set; } = [];
    public List<SchemeTerms> Terms { get; private set; } = [];
    public string Summary { get; private set; } = "";
    public string Included { get; private set; } = "";
    public string Excluded { get; private set; } = "";
    public string Validation { get; private set; } = "";
    public bool Empty { get; private set; }
    public bool CanOpen => graph is not null && (Selected is { Manual: true } || (Selected?.View is { Enabled: true }
        && catalog.Any(v => v.Id == Id && v.Source.Replace('\\', '/').EndsWith("views/custom.c4", StringComparison.OrdinalIgnoreCase))));
    public LikeC4View[] Automatic { get; private set; } = [];

    public static string? AutomaticKey(LikeC4View view)
    {
        var source = view.Source.Replace('\\', '/');
        if (source.StartsWith("manual/", StringComparison.OrdinalIgnoreCase)
            || source.EndsWith("views/custom.c4", StringComparison.OrdinalIgnoreCase)) return null;
        var id = view.Id;
        if (id == "index") return "landscape";
        if (id.StartsWith("components_", StringComparison.Ordinal)) return "container";
        if (id.StartsWith("context_", StringComparison.Ordinal) || id.StartsWith("containers_", StringComparison.Ordinal)
            || id.StartsWith("system_", StringComparison.Ordinal)) return "system";
        return null;
    }

    private void RefreshFields()
    {
        Automatic = Selected is { Manual: false, Custom: false } row
            ? catalog.Where(v => AutomaticKey(v) == row.Key).ToArray() : [];
        Terms = [];
        if (Selected?.View is { } v)
        {
            var tags = elements.SelectMany(e => e.Tags).Distinct().Order().ToArray();
            if (v.Focus is null)
            {
                Terms.Add(new("Типы элементов", v.Types, ElementEntry.Types.Concat(elements.Select(e => e.Kind)).Distinct().ToArray(), Changed));
                Terms.Add(new("Из систем", v.Systems, elements.Where(e => e.Kind == "system").Select(e => e.Id).ToArray(), Changed));
                Terms.Add(new("С тегом", v.Tags, tags, Changed));
            }
            Terms.Add(new("Кроме тегов", v.Except.Tags, tags, Changed));
            Terms.Add(new("Кроме элементов", v.Except.Elements, ElementIds, Changed, ElementChoices));
        }
        else if (Selected is { Manual: false, Key: "container" })
            Terms.Add(new("Кроме контейнеров", config.Auto.Container.Except,
                elements.Where(e => e.Kind == "container").Select(e => e.Fqn).Order().ToArray(), Changed));
        UpdatePreview();
        OnPropertyChanged(string.Empty);
    }

    private void Changed()
    {
        changed();
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        Validation = Included = Excluded = "";
        Empty = false;
        try { config.Validate(); }
        catch (JsonException ex) { Validation = ex.Message; }
        if (Selected?.View is not { } v)
            Summary = Selected switch
            {
                { Manual: true } => "Только чтение. Редактируется в manual/*.c4.",
                { Key: "system" } => "По системе, а также контексты и контейнеры каждого солюшена.",
                { Key: "container" } => "По одной схеме компонентов на контейнер с компонентами.",
                _ => "Общий вид систем и их окружения."
            };
        else if (!v.Enabled) Summary = "Схема выключена.";
        else if (graph is null) Summary = "Нажмите «Проверить» или «Сгенерировать», чтобы увидеть состав схемы.";
        else
        {
            var result = graph.Select(v);
            Empty = result.Elements.Count == 0;
            Summary = Empty ? "Ничего не войдёт. Проверьте условия и исключения."
                : $"Войдёт элементов — {result.Elements.Count}   ·   Связей — {result.Relations.Count}";
            Included = string.Join("  ·  ", result.Elements.Take(24).Select(e => e.Title))
                + (result.Elements.Count > 24 ? $"  +{result.Elements.Count - 24}" : "");
            if (result.Excluded.Count > 0) Excluded = "Не вошли · " + string.Join(", ", result.Excluded.Take(24).Select(e => e.Fqn));
        }
        foreach (var name in new[] { nameof(Summary), nameof(Included), nameof(Excluded), nameof(Empty), nameof(Validation), nameof(CanOpen) })
            OnPropertyChanged(name);
    }
}

public sealed class SchemeRow(string group, string key, string title, Func<bool> read, Action<bool> write,
    Action changed, CustomView? view = null, bool manual = false) : ObservableObject
{
    public string Key => View?.Id ?? key;
    public string Group => group;
    public bool ShowGroup { get; set; }
    public string Caption => View?.Title ?? title;
    public void Rename() => OnPropertyChanged(nameof(Caption));
    public CustomView? View => view;
    public bool Manual => manual;
    public bool Custom => view is not null;
    public bool IsFocus => view?.Focus is not null;
    public bool Dirty { get; set => SetProperty(ref field, value); }
    public bool Enabled
    {
        get => read();
        set { if (read() != value) { write(value); OnPropertyChanged(); changed(); } }
    }
}

public sealed class SchemeTerms(string label, List<string> values, string[] choices, Action changed,
    ElementChoice[]? elements = null) : ObservableObject
{
    public string Label => label;
    public string[] Choices => choices;
    /// <summary>Список элементов модели с поиском по названию и id; null — обычный список значений.</summary>
    public ElementChoice[]? Elements => elements;
    public bool Searchable => elements is not null;
    public ObservableCollection<string> Chips { get; } = new(values);
    public void Add(string text)
    {
        var value = text.Trim();
        if (value.Length == 0 || values.Contains(value)) return;
        values.Add(value);
        Chips.Add(value);
        changed();
    }
    public void Remove(string value)
    {
        if (!values.Remove(value)) return;
        Chips.Remove(value);
        changed();
    }
}
