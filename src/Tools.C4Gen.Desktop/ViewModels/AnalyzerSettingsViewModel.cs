using System.Collections.ObjectModel;
using System.Text.Json.Nodes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Orchestration;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>
/// Поле формы настроек анализатора (0.7.24). Тонкий слой над <see cref="SettingField"/> из Core: показывает значение
/// или умолчание, правку отдаёт делегату записи одного ключа (через модель конфига редактора, сохранение — общей
/// полосой). Значение не по схеме правится JSON-текстом и не теряется.
/// </summary>
public sealed partial class SettingFieldViewModel : ObservableObject
{
    /// <summary>Записать значение по пути (null — убрать ключ); вернуть null или почему не записано.</summary>
    private readonly Func<string, JsonNode?, string?> apply;
    private bool loading;
    /// <summary>Значение, которое сейчас показано (JSON) — по нему <see cref="Sync"/> понимает, что ключ поменяли не здесь.</summary>
    private string? shown;

    public SettingFieldViewModel(SettingField field, JsonNode? value, Func<string, JsonNode?, string?> apply)
    {
        Field = field;
        this.apply = apply;
        Children = field.Children.Select(c => new SettingFieldViewModel(c, (value as JsonObject)?[c.Name], apply)).ToList();
        FlagOptions = field.Options.Select(o => new FlagOption(o, OnFlagToggled)).ToList();
        Load(value);
    }

    public SettingField Field { get; }
    public string Title => Field.Title;
    public string? Description => Field.Description;
    public bool HasDescription => !string.IsNullOrWhiteSpace(Field.Description);
    /// <summary>Ключ в settings — моноширинно под названием.</summary>
    public string Path => Field.Path;

    /// <summary>Значение в c4gen.json другого типа, чем в схеме: поле правится JSON-текстом, значение сохраняется как есть.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsText), nameof(IsBool), nameof(IsChoice), nameof(IsList), nameof(IsFlags), nameof(IsObject), nameof(IsMap), nameof(IsJson), nameof(MismatchHint))]
    private bool asJson;

    public bool IsText => !AsJson && Field.Kind is SettingKind.Text or SettingKind.Number;
    public bool IsBool => !AsJson && Field.Kind == SettingKind.Bool;
    public bool IsChoice => !AsJson && Field.Kind == SettingKind.Choice;
    public bool IsList => !AsJson && Field.Kind == SettingKind.List;
    public bool IsFlags => !AsJson && Field.Kind == SettingKind.Flags;
    public bool IsObject => !AsJson && Field.Kind == SettingKind.Object;
    public bool IsMap => !AsJson && Field.Kind == SettingKind.Map;
    public bool IsJson => AsJson || Field.Kind == SettingKind.Json;

    public string? MismatchHint => AsJson ? "В c4gen.json значение другого типа, чем в схеме анализатора: правится как JSON и сохраняется как есть." : null;

    /// <summary>Ключ задан в c4gen.json (иначе действует умолчание анализатора).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateText))]
    private bool isSet;

    /// <summary>Ключ изменён и не сохранён (0.7.17) — точка у поля.</summary>
    [ObservableProperty]
    private bool isUnsaved;

    public string StateText => IsSet ? "задано" : "по умолчанию";

    public string? DefaultHint => Field.DefaultText is { Length: > 0 } d ? "по умолчанию: " + d : null;

    /// <summary>Текст поля: строка, число, вариант, JSON.</summary>
    [ObservableProperty]
    private string text = "";

    [ObservableProperty]
    private bool flag;

    [ObservableProperty]
    private string? error;

    /// <summary>Набор нового чипа.</summary>
    [ObservableProperty]
    private string newItem = "";

    public IReadOnlyList<SettingFieldViewModel> Children { get; }
    public IReadOnlyList<string> Options => Field.Options;
    public ObservableCollection<string> Items { get; } = [];
    public IReadOnlyList<FlagOption> FlagOptions { get; }
    public ObservableCollection<MapRow> Rows { get; } = [];

    /// <summary>Показать значение из конфига (null — умолчание) без записи.</summary>
    public void Load(JsonNode? value)
    {
        loading = true;
        try
        {
            shown = value?.ToJsonString();
            IsSet = value is not null;
            Error = null;
            AsJson = !AnalyzerSettingsForm.Fits(Field, value);
            var effective = value ?? Field.Default;
            if (AsJson || Field.Kind is SettingKind.Json)
                Text = value is null ? "" : AnalyzerSettingsForm.Display(value);
            else
                switch (Field.Kind)
                {
                    case SettingKind.Bool:
                        Flag = effective is JsonValue b && b.TryGetValue<bool>(out var on) && on;
                        break;
                    case SettingKind.List:
                        Items.Clear();
                        foreach (var item in AnalyzerSettingsForm.Items(effective)) Items.Add(item);
                        break;
                    case SettingKind.Flags:
                        var set = AnalyzerSettingsForm.Items(effective).ToHashSet(StringComparer.Ordinal);
                        foreach (var option in FlagOptions) option.Load(set.Contains(option.Name));
                        break;
                    case SettingKind.Map:
                        Rows.Clear();
                        if (effective is JsonObject map)
                            foreach (var (key, items) in map) Rows.Add(new MapRow(key, string.Join(", ", AnalyzerSettingsForm.Items(items)), CommitMap));
                        break;
                    case SettingKind.Object:
                        foreach (var child in Children) child.Load((value as JsonObject)?[child.Field.Name]);
                        break;
                    case SettingKind.Choice:
                        Text = AnalyzerSettingsForm.Display(effective);
                        break;
                    default:
                        // строка и число: пусто — умолчание, оно видно подсказкой
                        Text = value is null ? "" : AnalyzerSettingsForm.Display(value);
                        break;
                }
        }
        finally
        {
            loading = false;
        }
    }

    /// <summary>Ключ поменяли не здесь («Вернуть», правка снаружи) — перечитать.</summary>
    public void Sync(JsonObject? settings)
    {
        var value = AnalyzerSettingsForm.Value(settings, Field);
        if (Field.Kind == SettingKind.Object && !AsJson)
        {
            IsSet = value is not null;
            foreach (var child in Children) child.Sync(settings);
            return;
        }
        if (value?.ToJsonString() != shown) Load(value);
    }

    /// <summary>Точки несохранённого у поля и вложенных полей.</summary>
    public void ShowUnsaved(Func<string, bool> unsaved)
    {
        IsUnsaved = unsaved(Field.Path);
        foreach (var child in Children) child.ShowUnsaved(unsaved);
    }

    private void Write(JsonNode? value)
    {
        // показанное — до записи: запись пересчитывает несохранённое и зовёт Sync, поле не должно перечитаться посреди правки
        var previous = shown;
        shown = value?.ToJsonString();
        var problem = apply(Field.Path, value);
        if (problem is not null)
        {
            shown = previous;
            Error = problem;
            return;
        }
        Error = null;
        IsSet = value is not null;
    }

    partial void OnTextChanged(string value)
    {
        if (loading || !(IsText || IsChoice || IsJson)) return;
        var input = AnalyzerSettingsForm.Parse(Field, value, AsJson);
        if (!input.IsValid)
        {
            Error = input.Error;
            return;
        }
        if (input.Value?.ToJsonString() == shown) return;
        Write(input.Value);
        if (AsJson && AnalyzerSettingsForm.Fits(Field, input.Value) && input.Value is not null) Load(input.Value);
    }

    partial void OnFlagChanged(bool value)
    {
        if (!loading) Write(JsonValue.Create(value));
    }

    [RelayCommand]
    private void AddItem()
    {
        var added = (NewItem ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Where(i => !Items.Contains(i)).ToList();
        if (added.Count == 0) return;
        foreach (var item in added) Items.Add(item);
        NewItem = "";
        Write(AnalyzerSettingsForm.StringArray(Items));
    }

    [RelayCommand]
    private void RemoveItem(string? item)
    {
        if (item is null || !Items.Remove(item)) return;
        Write(AnalyzerSettingsForm.StringArray(Items));
    }

    private void OnFlagToggled()
    {
        if (loading) return;
        Write(AnalyzerSettingsForm.StringArray(FlagOptions.Where(o => o.IsOn).Select(o => o.Name)));
    }

    [RelayCommand]
    private void AddRow() => Rows.Add(new MapRow("", "", CommitMap));

    [RelayCommand]
    private void RemoveRow(MapRow? row)
    {
        if (row is null || !Rows.Remove(row)) return;
        CommitMap();
    }

    private void CommitMap()
    {
        if (loading) return;
        var map = new JsonObject();
        foreach (var row in Rows.Where(r => !string.IsNullOrWhiteSpace(r.Key)))
            map[row.Key.Trim()] = AnalyzerSettingsForm.StringArray(row.Values.Split(',', StringSplitOptions.TrimEntries));
        Write(map);
    }

    /// <summary>«↺ по умолчанию»: убрать ключ из settings.</summary>
    [RelayCommand]
    private void Reset()
    {
        Write(null);
        if (Error is null) Load(null);
    }
}

/// <summary>Переключатель значения из items.enum («Выключенные виды»).</summary>
public sealed partial class FlagOption(string name, Action toggled) : ObservableObject
{
    private bool loading;

    public string Name { get; } = name;

    [ObservableProperty]
    private bool isOn;

    public void Load(bool on)
    {
        loading = true;
        IsOn = on;
        loading = false;
    }

    partial void OnIsOnChanged(bool value)
    {
        if (!loading) toggled();
    }
}

/// <summary>Строка таблицы «ключ → список» (events.publishers): значения через запятую.</summary>
public sealed partial class MapRow(string initialKey, string initialValues, Action changed) : ObservableObject
{
    [ObservableProperty]
    private string key = initialKey;

    [ObservableProperty]
    private string values = initialValues;

    partial void OnKeyChanged(string value) => changed();

    partial void OnValuesChanged(string value) => changed();
}

/// <summary>Группа формы — из поля group схемы; <see cref="Note"/> — пояснение c4gen к группе.</summary>
public sealed partial class SettingGroupViewModel(string title, IReadOnlyList<SettingFieldViewModel> fields, string? note, bool isLink = false) : ObservableObject
{
    public string Title { get; } = title;
    public IReadOnlyList<SettingFieldViewModel> Fields { get; } = fields;
    public string? Note { get; } = note;
    /// <summary>Поля группы правятся в другом разделе окна: вместо формы — пояснение и переход («Проверка кода» → «Качество»).</summary>
    public bool IsLink { get; } = isLink;

    [ObservableProperty]
    private bool hasUnsaved;

    public void ShowUnsaved(Func<string, bool> unsaved)
    {
        foreach (var field in Fields) field.ShowUnsaved(unsaved);
        HasUnsaved = Fields.Any(f => f.IsUnsaved || f.Children.Any(c => c.IsUnsaved));
    }
}
