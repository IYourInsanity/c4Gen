using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Views;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>
/// Операции с файлами скриптов (v81): выделение нескольких, перенос, переименование, копия, удаление и отмена.
/// Что и куда писать, решает <see cref="ScriptFiles"/>. Операции пишут файлы сразу и отменяются по одной.
/// </summary>
public sealed partial class RulesViewModel
{
    private const int UndoLimit = 20;
    private readonly List<ScriptOperation> undo = [];

    /// <summary>Строки дерева заменены: списку нужно вернуть выделение нескольких строк.</summary>
    public event Action? TreeUpdated;

    /// <summary>Дерево заменяет строки: изменения выделения в списке сейчас не от пользователя.</summary>
    public bool IsUpdatingTree { get; private set; }

    /// <summary>Ключи выделенных строк дерева. Одна строка — обычный выбор.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPicked), nameof(IsSingle), nameof(PickedText), nameof(IsTemplate))]
    private IReadOnlySet<string> pickedKeys = new HashSet<string>();

    /// <summary>Выделенные скрипты; в нескольких группах один скрипт считается один раз.</summary>
    public IReadOnlyList<RuleFileRow> Picked => Rows.Where(r => r.File is not null && PickedKeys.Contains(r.Key)).Select(r => r.File!).Distinct().ToList();
    public bool HasPicked => Picked.Count > 1;
    public bool IsSingle => !HasPicked;
    public string PickedText => $"Выбрано {Picked.Count}";

    /// <summary>Что меняет команда меню: группа, а без неё — открытый скрипт.</summary>
    private IReadOnlyList<RuleFileRow> Targets => HasPicked ? Picked : SelectedFile is { } file ? new[] { file } : Array.Empty<RuleFileRow>();

    [RelayCommand]
    private void ClearPicked()
    {
        PickedKeys = new HashSet<string>();
        TreeUpdated?.Invoke();
    }

    /// <summary>Папки для выбора в диалогах, вместе с промежуточными. Пустая строка — сама папка правил.</summary>
    private IReadOnlyList<string> Folders() => Files.SelectMany(f => ScriptTree.FoldersOf(f.Label)).Select(k => k[(k.IndexOf(':') + 1)..])
        .Prepend("").Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Папка рядом с выделенным: туда по умолчанию попадёт новый скрипт.</summary>
    private string CurrentFolder => SelectedRow is { IsFolder: true } row && GroupIndex == (int)ScriptGroup.Folder ? row.Folder
        : SelectedFile?.Label is { } label && label.Contains('/') ? label[..label.LastIndexOf('/')] : "";

    private string FolderPath(string folder) => Path.GetFullPath(Path.Combine(RulesDir, folder));

    // ================================================================== операции

    /// <summary>Новый скрипт из заготовки (пустой или пример из справки).</summary>
    [RelayCommand]
    private void NewRule()
    {
        if (Context() is not { } ctx || IsRunning) return;
        var dir = RuleRunner.RulesDir(ctx.Config.Rules, ctx.BaseDir);
        var dialog = new RuleNameDialog("Новый скрипт", "Создать и открыть", "", CurrentFolder, Folders(),
            (name, folder) => RuleNames.FolderProblem(folder) ?? RuleNames.Problem(name, Path.GetFullPath(Path.Combine(dir, folder)), ctx.Config.Rules, ctx.BaseDir));
        if (dialog.ShowDialog() != true) return;
        var path = Path.GetFullPath(Path.Combine(dir, dialog.Folder, dialog.RuleName + ".lua"));
        try
        {
            var content = RuleRunner.Template(dialog.TemplateKey, dialog.RuleName);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                stream.Write(Encoding.UTF8.GetBytes(content));
            EnsureHints(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or C4GenException)
        {
            notify("Не удалось создать скрипт: " + ex.Message);
            return;
        }
        Refresh();
        Reveal(FileAt(path));
        Status = $"Создано: {FileAt(path)?.Label}. Ctrl+Enter — проверить.";
    }

    [RelayCommand]
    private void Rename() => CopyOrRename(copy: false);

    [RelayCommand]
    private void Duplicate() => CopyOrRename(copy: true);

    private void CopyOrRename(bool copy)
    {
        if (HasPicked || SelectedFile is not { } row || Context() is not { } ctx || !Ready(new[] { row }, moves: !copy)) return;
        var dir = Path.GetDirectoryName(row.FullPath)!;
        var dialog = new RuleNameDialog(copy ? "Дублировать скрипт" : "Переименовать скрипт", copy ? "Создать копию" : "Переименовать",
            Path.GetFileNameWithoutExtension(row.FileName) + (copy ? "-copy" : ""), null, [],
            (name, _) => RuleNames.Problem(name, dir, ctx.Config.Rules, ctx.BaseDir));
        if (dialog.ShowDialog() == true) RenameFile(row, dialog.RuleName, copy);
    }

    public bool RenameFile(RuleFileRow row, string name, bool copy) =>
        Run(() => copy ? ScriptFiles.Duplicate(row.FullPath, name) : ScriptFiles.Rename(row.FullPath, name), copy ? "Создана копия" : "Переименовано");

    [RelayCommand]
    private void Move()
    {
        var targets = Targets;
        if (targets.Count == 0 || !Ready(targets, moves: true)) return;
        var folders = Folders();
        var dialog = new RuleNameDialog(targets.Count == 1 ? $"Переместить {targets[0].FileName}" : $"Переместить: скриптов {targets.Count}", "Переместить",
            null, "", folders, (_, folder) => MoveProblem(targets, folder));
        if (dialog.ShowDialog() == true) MoveFiles(targets, dialog.Folder);
    }

    private string? MoveProblem(IReadOnlyList<RuleFileRow> targets, string folder)
    {
        if (RuleNames.FolderProblem(folder) is { } invalid) return invalid;
        if (Context() is not { } ctx) return "Профиль не выбран.";
        var moving = targets.Where(t => !Path.GetDirectoryName(t.FullPath)!.Equals(FolderPath(folder), StringComparison.OrdinalIgnoreCase)).ToList();
        if (moving.Count == 0) return "Скрипты уже в этой папке.";
        return moving.Select(t => RuleNames.Problem(Path.GetFileNameWithoutExtension(t.FileName), FolderPath(folder), ctx.Config.Rules, ctx.BaseDir))
            .FirstOrDefault(p => p is not null);
    }

    /// <summary>Перенести в папку от папки правил; "" — в саму папку правил.</summary>
    public bool MoveFiles(IReadOnlyList<RuleFileRow> targets, string folder)
    {
        if (!Ready(targets, moves: true)) return false;
        if (MoveProblem(targets, folder) is { } problem)
        {
            notify("Не перенесено. " + problem);
            return false;
        }
        return Run(() => ScriptFiles.Move(targets.Select(t => t.FullPath).ToList(), FolderPath(folder)), "Перенесено");
    }

    [RelayCommand]
    private void Delete()
    {
        var targets = Targets;
        if (targets.Count == 0 || !Ready(targets, moves: true)) return;
        var what = targets.Count == 1 ? targets[0].Name : $"скрипты ({targets.Count}):\n" + string.Join("\n", targets.Take(12).Select(t => t.Label)) + (targets.Count > 12 ? "\n…" : "");
        if (MessageBox.Show($"Удалить {what}\n\nОтменить можно, пока открыт этот профиль.",
                "c4gen", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) DeleteFiles(targets);
    }

    public bool DeleteFiles(IReadOnlyList<RuleFileRow> targets) =>
        Ready(targets, moves: true) && Run(() => ScriptFiles.Delete(targets.Select(t => t.FullPath).ToList()), "Удалено");

    /// <summary>Включить или выключить выделенные. В отличие от переключателя в строке пишет файлы сразу: черновик в редакторе один.</summary>
    [RelayCommand]
    private void SwitchPicked(string? state)
    {
        var enable = state == "on";
        var targets = Targets.Where(t => t.CanSwitch).ToList();
        if (targets.Count == 0 || !Ready(targets, moves: false)) return;
        var broken = targets.Where(t => t.Read.Broken).Select(t => t.FileName).ToList();
        if (Run(() => ScriptFiles.Edit(enable ? "включение" : "выключение", targets.Select(t => t.FullPath).ToList(),
                code => ScriptHeaderWriter.SetEnabled(code, enable)), enable ? "Включено" : "Выключено") && broken.Count > 0)
            notify("Пропущены, блок script не разобран: " + string.Join(", ", broken));
    }

    [RelayCommand]
    private void CopyPath()
    {
        if (Targets.Count == 0) return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, Targets.Select(t => t.Name)));
            notify(Targets.Count == 1 ? "Путь скопирован" : $"Скопировано путей: {Targets.Count}");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            notify("Буфер обмена занят другой программой. Повторите.");
        }
    }

    /// <summary>Можно ли менять файлы: нет проверки, черновика и явной ссылки из rules.files.</summary>
    private bool Ready(IReadOnlyList<RuleFileRow> targets, bool moves)
    {
        if (IsRunning) return false;
        if (IsDirty && SelectedFile is { } open && targets.Contains(open))
        {
            notify($"Сначала сохраните или отмените правки в {open.FileName}.");
            return false;
        }
        if (!moves) return true;
        if (Context() is not { } ctx || profile() is not { } p) return false;
        var configs = new List<RulesConfig> { ctx.Config.Rules };
        try
        {
            if (File.Exists(p.EffectiveConfigPath)) configs.Add(C4GenConfig.Load(p.EffectiveConfigPath).Rules);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or C4GenException or JsonException)
        {
            notify("Не удалось проверить ссылки на скрипты: " + ex.Message);
            return false;
        }
        if (targets.FirstOrDefault(t => configs.Any(c => RuleNames.Protected(t.FullPath, c, ctx.BaseDir))) is not { } blocked) return true;
        notify($"{blocked.FileName} указан в конфиге явно. Уберите его из rules.files в настройках правил и сохраните конфиг.");
        return false;
    }

    private bool Run(Func<ScriptOperation> prepare, string done)
    {
        try
        {
            var operation = prepare();
            if (operation.Changes.Count == 0)
            {
                Status = "Менять нечего.";
                return false;
            }
            ScriptFiles.Apply(operation);
            undo.Add(operation);
            if (undo.Count > UndoLimit) undo.RemoveAt(0);
            UndoChanged();
            Show(operation);
            Status = operation.Scripts.Count == 1
                ? $"{done}: {Path.GetFileName(operation.Scripts[0].To ?? operation.Scripts[0].From)}"
                : $"{done}: скриптов {operation.Scripts.Count}";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or C4GenException)
        {
            notify("Не удалось изменить файлы: " + ex.Message);
            Refresh();
            return false;
        }
    }

    /// <summary>Перечитать дерево после операции: открытый скрипт и выделение переезжают вместе с файлами.</summary>
    private void Show(ScriptOperation operation)
    {
        static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        var open = SelectedFile?.FullPath;
        string? NewPlace(string path)
        {
            foreach (var (from, to) in operation.Scripts)
                if (Same(from, path)) return to;
            return path;
        }
        var picked = Picked.Select(f => NewPlace(f.FullPath)).OfType<string>().ToList();
        var single = !HasPicked;
        // копия открывается сама, иначе — открытый раньше файл на новом месте
        var target = open is null ? null : NewPlace(open);
        if (open is not null && !File.Exists(open)) SelectedFile = null; // правок в нём нет: проверено до операции
        Refresh();
        // файл остался на месте — фильтры и свёрнутые папки не трогаем
        if (target is not null && (open is null || !Same(target, open))) Reveal(FileAt(target));
        if (single) return;
        PickedKeys = Rows.Where(r => r.File is not null && picked.Any(p => Same(p, r.File.FullPath))).Select(r => r.Key).ToHashSet();
        TreeUpdated?.Invoke();
    }

    private RuleFileRow? FileAt(string path) => Files.FirstOrDefault(f => string.Equals(f.FullPath, path, StringComparison.OrdinalIgnoreCase));

    // ================================================================== отмена

    public bool CanUndo => undo.Count > 0;
    public string UndoText => CanUndo ? $"Отменить {undo[^1].Title}" : "";

    private void UndoChanged()
    {
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(UndoText));
    }

    private void ClearUndo()
    {
        undo.Clear();
        UndoChanged();
    }

    /// <summary>Отменить последнюю операцию с файлами. Файл, изменённый после неё, не затирается.</summary>
    [RelayCommand]
    private void Undo()
    {
        if (!CanUndo || IsRunning) return;
        var operation = undo[^1];
        if (IsDirty && SelectedFile is { } open && operation.Changes.Any(c => string.Equals(c.Path, open.FullPath, StringComparison.OrdinalIgnoreCase)))
        {
            notify($"Сначала сохраните или отмените правки в {open.FileName}.");
            return;
        }
        undo.RemoveAt(undo.Count - 1);
        UndoChanged();
        var inverse = operation.Inverse();
        try
        {
            ScriptFiles.Apply(inverse);
            Show(inverse);
            Status = $"Отменено: {operation.Title}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or C4GenException)
        {
            notify($"Не удалось отменить {operation.Title}: {ex.Message}");
            Refresh();
        }
    }
}
