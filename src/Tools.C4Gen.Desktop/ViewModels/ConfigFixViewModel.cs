using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Строка окна «Заменить по подсказкам»: место, что не так, было → станет.</summary>
public sealed partial class ConfigFixRow : ObservableObject
{
    public ConfigFixRow(ConfigProblem problem)
    {
        Problem = problem;
        isChecked = true;
    }

    public ConfigProblem Problem { get; }

    [ObservableProperty]
    private bool isChecked;

    public string Place => Problem.Place;
    public string Message => Problem.Message;
    public string Hint => Problem.Hint ?? "";
    public string Before => Problem.Fix?.Before ?? "";
    public string After => Problem.Fix?.After ?? "";
}

/// <summary>
/// Окно «Заменить по подсказкам…» (0.7.29): каждое место с заменой — «было → станет» и флажок. Само ничего не пишет:
/// отмеченные места отдаёт вызывающему, он меняет текст конфига в редакторе «Настроек» (один писатель c4gen.json).
/// Это не тихий перевод формата: заменяется только то, что пользователь увидел и отметил.
/// </summary>
public sealed partial class ConfigFixViewModel : ObservableObject
{
    public ConfigFixViewModel(ConfigCheck check)
    {
        foreach (var problem in check.Problems.Where(p => p.Fix is not null)) Rows.Add(new ConfigFixRow(problem));
        foreach (var row in Rows) row.PropertyChanged += (_, _) => OnPropertyChanged(nameof(CheckedText));
        Manual = check.Problems.Count - Rows.Count;
    }

    public ObservableCollection<ConfigFixRow> Rows { get; } = [];

    /// <summary>Мест без замены — их правят руками (список на плашке).</summary>
    public int Manual { get; }

    public string Intro => "Каждое место — как оно записано в c4gen.json сейчас и чем станет по подсказке. Заменятся только отмеченные; " +
                           "комментарии и остальной текст файла не меняются. Конфиг не сохраняется сам: если после замен он читается, " +
                           "откроются формы — проверьте и сохраните (Ctrl+S)." +
                           (Manual > 0 ? $" Ещё {Manual} {ConfigFormat.Places(Manual)} без замены — их список на плашке, правка руками в JSON." : "");

    public string CheckedText => $"Отмечено {Rows.Count(r => r.IsChecked)} из {Rows.Count}.";

    /// <summary>Закрыть окно: true — заменить отмеченные.</summary>
    public event Action<bool>? CloseRequested;

    public IReadOnlyList<ConfigProblem> Chosen => Rows.Where(r => r.IsChecked).Select(r => r.Problem).ToList();

    [RelayCommand]
    private void CheckAll()
    {
        foreach (var row in Rows) row.IsChecked = true;
    }

    [RelayCommand]
    private void CheckNone()
    {
        foreach (var row in Rows) row.IsChecked = false;
    }

    [RelayCommand]
    private void Apply() => CloseRequested?.Invoke(true);

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(false);
}
