using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Чем кончился вопрос о правках снаружи.</summary>
public enum MergeChoice
{
    /// <summary>Не сохранять: оставить как есть.</summary>
    Cancel,

    /// <summary>Записать: слить по ключам (с выбором по спорам) или записать мой текст поверх.</summary>
    Save,

    /// <summary>Перечитать файл, мои правки потерять.</summary>
    Reload,
}

/// <summary>Строка окна: один спорный ключ — было, моё, снаружи и выбор.</summary>
public sealed partial class MergeRow : ObservableObject
{
    public MergeRow(MergeConflict conflict)
    {
        Conflict = conflict;
        takeMine = true;   // по умолчанию — моё
    }

    public MergeConflict Conflict { get; }

    /// <summary>Выбрано «моё»; иначе — «снаружи».</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TakeTheirs))]
    private bool takeMine;

    /// <summary>Выбрано «снаружи» (вторая кнопка пары).</summary>
    public bool TakeTheirs
    {
        get => !TakeMine;
        set => TakeMine = !value;
    }

    public string Path => Conflict.Path;
    public string Saved => Conflict.SavedText;
    public string Mine => Conflict.MineText;
    public string Theirs => Conflict.TheirsText;
}

/// <summary>
/// Вопрос о правках c4gen.json снаружи при сохранении (v53). Два вида: слияние по ключам с выбором «моё / снаружи» у каждого
/// спорного ключа (кнопки «Сохранить», «Перечитать, мои правки потерять», «Отмена»; без споров сливаемое слито само) и вопрос
/// без выбора по ключам — когда сливать по ключам нельзя: правили текст в сыром JSON (комментарии по ключам не сливаются),
/// файл снаружи не читается («Записать мой текст поверх», «Перечитать, мои правки потерять», «Отмена»).
/// Само ничего не пишет: ответ — <see cref="Choice"/> и <see cref="TakeMinePaths"/>.
/// </summary>
public sealed partial class ConfigMergeViewModel : ObservableObject
{
    /// <summary>Слияние по ключам: <paramref name="result"/> с хотя бы одним спором.</summary>
    public ConfigMergeViewModel(string fileName, MergeResult result)
    {
        FileName = fileName;
        foreach (var conflict in result.Conflicts) Rows.Add(new MergeRow(conflict));
        Intro = $"{fileName} изменили снаружи, пока он был открыт. Снаружи изменено {UnsavedViewModel.Plural(result.Theirs.Count, "ключ", "ключа", "ключей")}, " +
                $"у вас — {result.MineCount}; без споров сольются сами, по спорным выберите, чьё значение записать.";
        SaveText = "Сохранить";
    }

    /// <summary>Без выбора по ключам: <paramref name="reason"/> — почему по ключам не слить.</summary>
    public ConfigMergeViewModel(string fileName, string reason)
    {
        FileName = fileName;
        Intro = $"{reason} Выберите: записать ваш текст поверх файла (правки снаружи пропадут) или перечитать файл (пропадут ваши правки).";
        SaveText = "Записать мой текст поверх";
    }

    public string FileName { get; }

    public string Intro { get; }

    public string SaveText { get; }

    public ObservableCollection<MergeRow> Rows { get; } = [];

    public bool HasRows => Rows.Count > 0;

    public MergeChoice Choice { get; private set; } = MergeChoice.Cancel;

    /// <summary>Пути споров, по которым выбрано «моё».</summary>
    public ISet<string> TakeMinePaths => Rows.Where(r => r.TakeMine).Select(r => r.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>Закрыть окно; <see cref="Choice"/> уже выставлен.</summary>
    public event Action<bool>? CloseRequested;

    [RelayCommand]
    private void Save() => Close(MergeChoice.Save);

    [RelayCommand]
    private void Reload() => Close(MergeChoice.Reload);

    [RelayCommand]
    private void Cancel() => Close(MergeChoice.Cancel);

    [RelayCommand]
    private void AllMine()
    {
        foreach (var row in Rows) row.TakeMine = true;
    }

    [RelayCommand]
    private void AllTheirs()
    {
        foreach (var row in Rows) row.TakeMine = false;
    }

    private void Close(MergeChoice choice)
    {
        Choice = choice;
        CloseRequested?.Invoke(choice != MergeChoice.Cancel);
    }
}
