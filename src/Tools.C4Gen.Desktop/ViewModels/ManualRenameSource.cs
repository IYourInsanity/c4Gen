using System.IO;
using Tools.C4Gen.Config;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>
/// Переименования в <c>manual/*.c4</c>, которые ждут сохранения (0.7.18, решение 17.12): файлы не пишутся, когда пользователь
/// подтвердил их в окне «Переименовать везде», — в полосе состояния появляется пункт «переименование в manual: N файлов», и
/// файлы пишутся вместе с c4gen.json. «Вернуть» у пункта (или «Перечитать») отменяет переименование, и файлы остаются как были.
/// Очередь — <see cref="ManualRenamePlan"/> из Core: склейка цепочек и запись в нём.
/// </summary>
public sealed class ManualRenameSource(Func<string> outputDirectory) : IUnsavedSource
{
    private readonly ManualRenamePlan plan = new();

    public string FileName => "manual/*.c4";

    public IReadOnlyList<UnsavedChange> Changes { get; private set; } = [];

    public IReadOnlyList<UnsavedProblem> Problems => [];

    public event Action? Changed;

    /// <summary>Переименований нет.</summary>
    public bool IsEmpty => plan.IsEmpty;

    /// <summary>Поставить переименование в очередь: файлы подтверждены в окне, пишутся по «Сохранить».</summary>
    public void Add(string oldId, string newId, IEnumerable<string> files)
    {
        plan.Add(oldId, newId, files);
        Rebuild();
    }

    /// <summary>Снять все переименования: конфиг перечитан или заменён — очередь к нему уже не относится.</summary>
    public void Clear()
    {
        if (plan.IsEmpty) return;
        plan.Clear();
        Rebuild();
    }

    public void Refresh()
    {
    }

    public string? Save()
    {
        if (plan.IsEmpty) return null;
        try
        {
            plan.Apply(outputDirectory());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
        plan.Clear();
        Rebuild();
        return null;
    }

    public void Revert() => Clear();

    private void Rebuild()
    {
        var section = ConfigPlaces.For("elements")?.Section;
        Changes = plan.Items.Select(item => new UnsavedChange(FileName, NavPage.Settings, "переименование",
            $"переименование в manual: {UnsavedViewModel.Plural(item.Files.Count, "файл", "файла", "файлов")} · {item.Old} → {item.New}", section, item.New)
        {
            Revert = () =>
            {
                plan.Remove(item);
                Rebuild();
                return null;
            },
        }).ToList();
        Changed?.Invoke();
    }
}
