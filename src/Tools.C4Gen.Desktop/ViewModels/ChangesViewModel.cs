using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

public sealed record ChangeChip(string Text, Brush Background);

public sealed record DiffLineView(string Op, string Text, Brush Background, Brush Foreground);

/// <summary>Строка списка изменений: элемент, связь или файл (у файла — построчная разница).</summary>
public sealed record ChangeItem(string Group, string Sign, Brush SignBrush, string Text, string Sub, DiffFileDto? File)
{
    public bool IsHeader => Sign.Length == 0;
}

/// <summary>
/// Вкладка «Изменения»: снимки модели (&lt;out&gt;/.c4gen/snapshots) и разница между двумя.
/// По умолчанию — база → последний; базу можно закрепить (например, на момент ADR).
/// </summary>
public sealed partial class ChangesViewModel(WorkerClient worker, Func<Profile?> profile, Action<string> notify) : ObservableObject
{
    private static readonly Brush Green = Freeze(new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32)));
    private static readonly Brush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28)));
    private static readonly Brush Purple = Freeze(new SolidColorBrush(Color.FromRgb(0x6A, 0x5A, 0xCD)));
    private static readonly Brush Teal = Freeze(new SolidColorBrush(Color.FromRgb(0x00, 0x79, 0x6B)));
    private static readonly Brush AddedText = Freeze(new SolidColorBrush(Color.FromRgb(0xA5, 0xD6, 0xA7)));
    private static readonly Brush RemovedText = Freeze(new SolidColorBrush(Color.FromRgb(0xFF, 0xB4, 0xAB)));
    private static readonly Brush ChangedText = Freeze(new SolidColorBrush(Color.FromRgb(0xB3, 0x9D, 0xDB)));
    private static readonly Brush AddedBack = Freeze(new SolidColorBrush(Color.FromRgb(0x1B, 0x33, 0x20)));
    private static readonly Brush RemovedBack = Freeze(new SolidColorBrush(Color.FromRgb(0x3B, 0x1C, 0x1C)));
    private static readonly Brush Plain = Freeze(new SolidColorBrush(Color.FromRgb(0xCA, 0xC4, 0xD0)));

    private static Brush Freeze(Brush b)
    {
        b.Freeze();
        return b;
    }

    private bool loading;

    public ObservableCollection<SnapshotDto> Snapshots { get; } = [];
    public ObservableCollection<ChangeChip> Chips { get; } = [];
    public ObservableCollection<ChangeItem> Items { get; } = [];
    public ObservableCollection<DiffLineView> Lines { get; } = [];

    [ObservableProperty]
    private SnapshotDto? from;

    [ObservableProperty]
    private SnapshotDto? to;

    [ObservableProperty]
    private ChangeItem? selectedItem;

    [ObservableProperty]
    private string status = "";

    [ObservableProperty]
    private string fileTitle = "";

    private DiffReply? diff;

    public bool HasDiff => diff is not null;

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (profile() is not { } p) return;
        loading = true;
        try
        {
            var reply = await worker.SnapshotsAsync(p);
            Snapshots.Clear();
            foreach (var s in reply.Snapshots) Snapshots.Add(s);
            To = Snapshots.FirstOrDefault();
            From = Snapshots.FirstOrDefault(s => s.IsBase && s != To) ?? Snapshots.Skip(1).FirstOrDefault();
            Status = Snapshots.Count switch
            {
                0 => "Снимков пока нет — запустите генерацию (F5).",
                1 => "Снимок один — сравнивать не с чем. Следующая генерация с изменениями появится здесь.",
                _ => "",
            };
        }
        catch (Exception ex)
        {
            Status = ex.Message;
        }
        finally
        {
            loading = false;
        }
        await CompareAsync();
    }

    public string? EnvironmentWarning
    {
        get
        {
            if (From?.Environment is not { } before || To?.Environment is not { } after ||
                string.Equals(before, after, StringComparison.OrdinalIgnoreCase)) return null;
            static string Label(string name) => name.Length == 0 ? "без приоритета" : name;
            return $"Разные окружения: {Label(before)} → {Label(after)}. Адреса и маршруты могли измениться без правок кода.";
        }
    }

    partial void OnFromChanged(SnapshotDto? value)
    {
        OnPropertyChanged(nameof(EnvironmentWarning));
        if (!loading) _ = CompareAsync();
    }

    partial void OnToChanged(SnapshotDto? value)
    {
        OnPropertyChanged(nameof(EnvironmentWarning));
        if (!loading) _ = CompareAsync();
    }

    partial void OnSelectedItemChanged(ChangeItem? value)
    {
        Lines.Clear();
        FileTitle = "";
        var file = value?.File ?? diff?.Files.FirstOrDefault();
        if (file is null) return;
        FileTitle = $"{file.Path}   +{file.Added} −{file.Removed}";
        foreach (var line in file.Lines)
        {
            var (back, fore) = line.Op switch
            {
                "+" => (AddedBack, AddedText),
                "-" => (RemovedBack, RemovedText),
                _ => ((Brush)Brushes.Transparent, Plain),
            };
            Lines.Add(new DiffLineView(line.Op == "~" ? "" : line.Op, line.Text, back, fore));
        }
    }

    private async Task CompareAsync()
    {
        Chips.Clear();
        Items.Clear();
        Lines.Clear();
        diff = null;
        OnPropertyChanged(nameof(HasDiff));
        if (profile() is not { } p || From is null || To is null || From.Id == To.Id) return;
        try
        {
            diff = await worker.DiffAsync(p, From.Id, To.Id);
        }
        catch (Exception ex)
        {
            Status = ex.Message;
            return;
        }
        OnPropertyChanged(nameof(HasDiff));

        void Chip(int count, string text, Brush brush)
        {
            if (count > 0) Chips.Add(new ChangeChip($"{text} {count}", brush));
        }
        Chip(diff.Elements.Count(e => e.Kind == "Added"), "+ элементы", Green);
        Chip(diff.Elements.Count(e => e.Kind == "Removed"), "− элементы", Red);
        Chip(diff.Elements.Count(e => e.Kind is "Renamed" or "Changed"), "~ элементы", Purple);
        Chip(diff.Relations.Count(r => r.Kind == "Added"), "+ связи", Green);
        Chip(diff.Relations.Count(r => r.Kind == "Removed"), "− связи", Red);
        Chip(diff.ConfirmedGuesses, "подтверждено догадок", Teal);
        if (Chips.Count == 0 && diff.Files.Count == 0) Status = "Изменений нет.";
        else Status = "";

        (string Sign, Brush Brush) Mark(string kind) => kind switch
        {
            "Added" => ("+", AddedText),
            "Removed" => ("−", RemovedText),
            _ => ("~", ChangedText),
        };

        void Header(string title, int count)
        {
            if (count > 0) Items.Add(new ChangeItem(title, "", Brushes.Transparent, $"{title} · {count}", "", null));
        }

        Header("Элементы", diff.Elements.Count);
        foreach (var e in diff.Elements)
        {
            var (sign, brush) = Mark(e.Kind);
            Items.Add(new ChangeItem("Элементы", sign, brush, $"{e.Fqn} — {e.Title}", e.Detail, null));
        }
        Header("Связи", diff.Relations.Count);
        foreach (var r in diff.Relations)
        {
            var (sign, brush) = Mark(r.Kind);
            Items.Add(new ChangeItem("Связи", sign, brush, $"{r.Source} -[{r.RelationKind ?? "depends"}]-> {r.Target}", string.IsNullOrEmpty(r.Detail) ? r.Title : $"{r.Title} · {r.Detail}", null));
        }
        Header("Файлы", diff.Files.Count);
        foreach (var f in diff.Files)
        {
            var (sign, brush) = f.Kind switch { "Added" => ("A", AddedText), "Removed" => ("D", RemovedText), _ => ("M", ChangedText) };
            Items.Add(new ChangeItem("Файлы", sign, brush, f.Path, $"+{f.Added} −{f.Removed}", f));
        }
        SelectedItem = Items.FirstOrDefault(i => i.File is not null);
    }

    [RelayCommand]
    private async Task SetBaseAsync()
    {
        if (profile() is not { } p || To is null) return;
        await worker.SnapshotsAsync(p, setBase: To.Id);
        notify($"База сравнения: {To.Display}");
        await LoadAsync();
    }

    [RelayCommand]
    private void CopyMarkdown()
    {
        if (diff is null) return;
        Clipboard.SetText(diff.Markdown);
        notify("Изменения в Markdown скопированы — вставьте в ADR или описание PR.");
    }

    [RelayCommand]
    private void SaveMarkdown()
    {
        if (diff is null) return;
        var dialog = new SaveFileDialog { Title = "Изменения C4-модели", FileName = $"c4-changes-{diff.From}-{diff.To}.md", Filter = "Markdown|*.md" };
        if (dialog.ShowDialog() != true) return;
        File.WriteAllText(dialog.FileName, diff.Markdown, new UTF8Encoding(false));
        notify("Сохранено: " + dialog.FileName);
    }
}
