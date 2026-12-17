using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Строка справочника «Виды ресурсов»: встроенные — только для чтения.</summary>
public sealed partial class KindRow : ObservableObject
{
    [ObservableProperty]
    private string id = "";

    [ObservableProperty]
    private string title = "";

    [ObservableProperty]
    private string baseKind = "external";

    [ObservableProperty]
    private string? description;

    public bool BuiltIn { get; init; }

    /// <summary>Вид изменён или добавлен и не сохранён (0.7.17) — точка в строке.</summary>
    [ObservableProperty]
    private bool hasChanges;
    public bool IsEditable => !BuiltIn;
    /// <summary>Сколько ресурсов конфига этого вида — чтобы не удалить используемый вид вслепую.</summary>
    public int Used { get; set; }
    public string Origin => BuiltIn ? "встроенный" : "свой";
}

/// <summary>Справочник в списке слева: пока один — «Виды ресурсов»; сюда же лягут следующие.</summary>
public sealed record CatalogInfo(string Id, string Title, string Description);

/// <summary>
/// Вкладка «Справочники»: данные, на которые ссылается конфиг (виды ресурсов). Хранятся JSON-файлами в репозитории
/// (.c4gen/catalogs рядом с c4gen.json) — их видят CLI и CI, изменения проходят ревью.
/// Несохранённое — в полосе состояния (0.7.17): сравнение своих видов со снимком при чтении файла, сохраняет полоса.
/// </summary>
public sealed partial class CatalogsViewModel : ObservableObject, IUnsavedSource
{
    /// <summary>Свои виды на диске (id → вид) — с ними сравниваются строки.</summary>
    private Dictionary<string, ResourceKindDef> saved = new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<Profile?> profile;
    private readonly Func<C4GenConfig?> config;
    private readonly Action<string> notify;
    private readonly Action changed;

    public CatalogsViewModel(Func<Profile?> profile, Func<C4GenConfig?> config, Action<string> notify, Action changed)
    {
        this.profile = profile;
        this.config = config;
        this.notify = notify;
        this.changed = changed;
        SelectedCatalog = Catalogs[0];
    }

    public IReadOnlyList<CatalogInfo> Catalogs { get; } =
    [
        new("resource-kinds", "Виды ресурсов",
            "Вид ресурса задаёт его поведение и форму на схеме. Свой вид опирается на встроенный (основа) и отличается названием и тегом. " +
            "Пишется в поле kind записи реестра «Элементы». Файл: .c4gen/catalogs/resource-kinds.json."),
    ];

    [ObservableProperty]
    private CatalogInfo? selectedCatalog;

    public ObservableCollection<KindRow> Kinds { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RemoveCommand))]
    private KindRow? selectedKind;

    /// <summary>Основы для своего вида — встроенные виды.</summary>
    public IReadOnlyList<string> Bases { get; } = ResourceKinds.BuiltIn.Select(k => k.Id).ToList();

    /// <summary>Есть несохранённое: список <see cref="Changes"/> не пуст.</summary>
    public bool IsDirty => Changes.Count > 0;

    public string FileName => "resource-kinds.json";

    public IReadOnlyList<UnsavedChange> Changes { get; private set; } = [];

    public IReadOnlyList<UnsavedProblem> Problems { get; private set; } = [];

    public event Action? Changed;

    public string? FilePath => profile() is { } p ? ResourceKinds.PathOf(ConfigDir(p)) : null;

    private static string ConfigDir(Profile p) => Path.GetDirectoryName(Path.GetFullPath(p.EffectiveConfigPath)) ?? p.RootDirectory;

    public void Refresh()
    {
        Kinds.Clear();
        if (profile() is not { } p)
        {
            saved = new(StringComparer.OrdinalIgnoreCase);
            Recompute();
            return;
        }
        var warnings = new List<string>();
        var used = (config()?.ResourceConfigs() ?? new List<ResourceConfig>())
            .Where(r => !string.IsNullOrWhiteSpace(r.Kind))
            .GroupBy(r => r.Kind!.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        saved = new(StringComparer.OrdinalIgnoreCase);
        foreach (var kind in ResourceKinds.Load(ConfigDir(p), warnings))
        {
            if (!kind.BuiltIn) saved[kind.Id] = kind;
            var row = new KindRow
            {
                Id = kind.Id, Title = kind.Title, BaseKind = kind.Base, Description = kind.Description, BuiltIn = kind.BuiltIn,
                Used = used.GetValueOrDefault(kind.Id),
            };
            Watch(row);
            Kinds.Add(row);
        }
        foreach (var warning in warnings) notify(warning);
        OnPropertyChanged(nameof(FilePath));
        Recompute();
    }

    [RelayCommand]
    private void Add()
    {
        var ids = Kinds.Select(k => k.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var id = "kind";
        for (var i = 2; ids.Contains(id); i++) id = "kind" + i;
        var row = new KindRow { Id = id, Title = "Новый вид", BaseKind = "external" };
        Watch(row);
        Kinds.Add(row);
        SelectedKind = row;
        Recompute();
    }

    private bool CanRemove() => SelectedKind is { BuiltIn: false };

    [RelayCommand(CanExecute = nameof(CanRemove))]
    private void Remove()
    {
        if (SelectedKind is not { BuiltIn: false } row) return;
        if (row.Used > 0) notify($"Вид «{row.Id}» используют ресурсы ({row.Used}): после удаления они станут external, пока вид не вернётся.");
        Kinds.Remove(row);
        Recompute();
    }

    private void Watch(KindRow row) => row.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName != nameof(KindRow.HasChanges)) Recompute();
    };

    /// <summary>Что изменилось относительно файла: свои виды по id; ошибки, с которыми файл не сохранится.</summary>
    private void Recompute()
    {
        var place = "Справочники › Виды ресурсов";
        var changes = new List<UnsavedChange>();
        var own = Kinds.Where(k => !k.BuiltIn).ToList();
        foreach (var row in own)
        {
            var id = row.Id.Trim();
            string? text = null;
            if (!saved.TryGetValue(id, out var before))
                text = $"+ {id} «{row.Title}», основа {row.BaseKind}";
            else
            {
                var diffs = new List<string>();
                if (before.Title != row.Title.Trim()) diffs.Add($"название: {before.Title} → {row.Title}");
                if (!string.Equals(before.Base, row.BaseKind, StringComparison.OrdinalIgnoreCase)) diffs.Add($"основа: {before.Base} → {row.BaseKind}");
                if ((before.Description ?? "") != (row.Description ?? "").Trim()) diffs.Add("описание");
                if (diffs.Count > 0) text = $"{id}: {string.Join("; ", diffs)}";
            }
            row.HasChanges = text is not null;
            if (text is not null) changes.Add(new UnsavedChange(FileName, NavPage.Catalogs, place, text, Key: id));
        }
        var now = own.Select(k => k.Id.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var id in saved.Keys.Where(k => !now.Contains(k)))
            changes.Add(new UnsavedChange(FileName, NavPage.Catalogs, place, $"− {id}", Key: id));

        var problems = new List<UnsavedProblem>();
        var bad = own.FirstOrDefault(k => string.IsNullOrWhiteSpace(k.Id) || !k.Id.Trim().All(c => char.IsLetterOrDigit(c) || c is '_' or '-'));
        if (bad is not null) problems.Add(new UnsavedProblem($"вид «{bad.Id}»: id — латиница, цифры, «_» и «-»", NavPage.Catalogs));
        var duplicate = Kinds.GroupBy(k => k.Id.Trim(), StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null) problems.Add(new UnsavedProblem($"вид «{duplicate.Key}» встречается дважды", NavPage.Catalogs));

        Changes = changes;
        Problems = problems;
        OnPropertyChanged(nameof(IsDirty));
        Changed?.Invoke();
    }

    void IUnsavedSource.Refresh() => Recompute();

    /// <summary>Записать свои виды (сохраняет полоса состояния вместе с c4gen.json); null — записано.</summary>
    public string? Save()
    {
        if (profile() is not { } p) return "профиль не выбран";
        Recompute();
        if (Problems.Count > 0) return Problems[0].Text;
        var own = Kinds.Where(k => !k.BuiltIn).ToList();
        try
        {
            ResourceKinds.Save(ConfigDir(p), own.Select(k => new ResourceKindDef
            {
                Id = k.Id.Trim(), Title = string.IsNullOrWhiteSpace(k.Title) ? k.Id.Trim() : k.Title.Trim(), Base = k.BaseKind,
                Description = string.IsNullOrWhiteSpace(k.Description) ? null : k.Description.Trim(),
            }));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
        if (own.Count == 0) notify("Своих видов нет — файл справочника удалён.");
        Refresh();
        changed();
        return null;
    }

    void IUnsavedSource.Revert() => Refresh();

    [RelayCommand]
    private void Revert() => Refresh();
}
