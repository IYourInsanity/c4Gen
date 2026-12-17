using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;
using Tools.C4Gen.Engine;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Строка окна «Найдено N новых»: запись реестра, которую предлагается добавить.</summary>
public sealed partial class RegistryNewRow : ObservableObject
{
    public RegistryNewRow(RegistryCandidate candidate)
    {
        Candidate = candidate;
        isChecked = candidate.Suggested;
    }

    public RegistryCandidate Candidate { get; }

    [ObservableProperty]
    private bool isChecked;

    public string Type => Candidate.Entry.Type ?? "";
    public string Id => Candidate.Entry.Id ?? "";
    public string Title => Candidate.Entry.Title ?? "";
    public string Find => string.Join(", ", Candidate.Entry.Find.Select(f => f.Title));
    public string Fqn => Candidate.Fqn;
    public string Notes => string.Join("; ", Candidate.Notes);
    public bool HasNotes => Candidate.Notes.Count > 0;
}

/// <summary>
/// Окно предпросмотра «Найдено N новых»: элементы модели, которых нет в реестре, с флажками. Ничего не пишет само —
/// выбранные записи отдаёт вызывающему (он добавляет их в конфиг редактора, сохранение — как обычно).
/// </summary>
public sealed partial class RegistryNewViewModel : ObservableObject
{
    public RegistryNewViewModel(IEnumerable<RegistryCandidate> candidates)
    {
        foreach (var candidate in candidates) Rows.Add(new RegistryNewRow(candidate));
        foreach (var row in Rows) row.PropertyChanged += (_, _) => OnPropertyChanged(nameof(CheckedText));
    }

    public ObservableCollection<RegistryNewRow> Rows { get; } = [];

    public string CheckedText => $"Выбрано {Rows.Count(r => r.IsChecked)} из {Rows.Count}. Библиотеки по умолчанию не отмечены — их добавляют ради хозяина.";

    /// <summary>Закрыть окно: true — добавить выбранные.</summary>
    public event Action<bool>? CloseRequested;

    public IReadOnlyList<ElementEntry> Chosen => Rows.Where(r => r.IsChecked).Select(r => r.Candidate.Entry).ToList();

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
    private void Add() => CloseRequested?.Invoke(true);

    [RelayCommand]
    private void Cancel() => CloseRequested?.Invoke(false);
}
