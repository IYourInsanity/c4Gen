using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Файл manual/*.c4 в окне «Переименовать везде»: путь, сколько раз встречается id и флажок «переписать».</summary>
public sealed partial class ManualFileRow(ManualHit hit) : ObservableObject
{
    public string File => hit.File;

    public string CountText => UnsavedViewModel.Plural(hit.Count, "раз", "раза", "раз");

    public ManualHit Hit => hit;

    [ObservableProperty]
    private bool isChecked = true;
}

/// <summary>
/// Вопрос при смене id записи реестра или системы (0.7.18, решения 17.12): «На запись ссылаются: N мест — переименовать везде /
/// только здесь». Места c4gen.json переименовываются все разом; файлы <c>manual/*.c4</c> — только отмеченные (поиск по тексту,
/// подтверждение по файлам) и пишутся не сразу, а вместе с конфигом по «Сохранить». Само ничего не меняет: ответ —
/// <see cref="Everywhere"/> и <see cref="ChosenManual"/>.
/// </summary>
public sealed partial class RenameViewModel : ObservableObject
{
    public RenameViewModel(string oldId, string newId, IReadOnlyList<ConfigReference> references, IReadOnlyList<ManualHit> manual)
    {
        OldId = oldId;
        NewId = newId;
        References = references;
        foreach (var hit in manual) ManualFiles.Add(new ManualFileRow(hit));
        var parts = new List<string>();
        if (references.Count > 0) parts.Add($"{UnsavedViewModel.Plural(references.Count, "место", "места", "мест")} в c4gen.json");
        if (manual.Count > 0) parts.Add($"{UnsavedViewModel.Plural(manual.Count, "файл", "файла", "файлов")} в manual/");
        Intro = $"Вы поменяли id «{oldId}» на «{newId}». На «{oldId}» ссылаются: {string.Join(" и ", parts)}. " +
                "Если их не переименовать, ссылки перестанут находить запись — проверка покажет их как ошибки.";
    }

    public string OldId { get; }

    public string NewId { get; }

    public string Intro { get; }

    /// <summary>Места c4gen.json (все переименуются, если выбрано «везде»).</summary>
    public IReadOnlyList<ConfigReference> References { get; }

    public bool HasReferences => References.Count > 0;

    /// <summary>Файлы <c>manual/*.c4</c> со флажками.</summary>
    public ObservableCollection<ManualFileRow> ManualFiles { get; } = [];

    public bool HasManual => ManualFiles.Count > 0;

    /// <summary>Подсказка к файлам: что с ними будет.</summary>
    public string ManualHint =>
        "Файлы ручной модели ищутся по тексту: имя в строках и комментариях не считается. Они запишутся вместе с c4gen.json по «Сохранить»; " +
        "«Вернуть» в «Что изменится» отменит и их.";

    /// <summary>Выбрано «переименовать везде».</summary>
    public bool Everywhere { get; private set; }

    /// <summary>Файлы manual, отмеченные в окне (только при «везде»).</summary>
    public IReadOnlyList<ManualHit> ChosenManual
    {
        get
        {
            if (!Everywhere) return [];
            return ManualFiles.Where(f => f.IsChecked).Select(f => f.Hit).ToList();
        }
    }

    /// <summary>Закрыть окно; <see cref="Everywhere"/> уже выставлен.</summary>
    public event Action<bool>? CloseRequested;

    [RelayCommand]
    private void RenameEverywhere()
    {
        Everywhere = true;
        CloseRequested?.Invoke(true);
    }

    [RelayCommand]
    private void OnlyHere()
    {
        Everywhere = false;
        CloseRequested?.Invoke(false);
    }
}
