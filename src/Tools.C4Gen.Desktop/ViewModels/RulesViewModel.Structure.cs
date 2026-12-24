using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Desktop.Views;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>
/// Шаблон кода из двух файлов (v84, макет 31): вкладка со структурой <c>имя.cs.tpl</c> рядом со скриптом и создание файла по шаблону.
/// У обоих файлов один черновик: «Сохранить» пишет те, что изменены.
/// </summary>
public sealed partial class RulesViewModel
{
    private string loadedStructure = "";
    /// <summary>Файл структуры назван в скрипте, но его ещё нет: создаст сохранение.</summary>
    private bool structureMissing;
    private (bool Code, bool Structure) dirtyFiles;

    /// <summary>Файл структуры открытого шаблона или null.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStructure), nameof(StructureFile), nameof(RulesTab), nameof(StructureTab), nameof(StructureHint))]
    private string? structurePath;

    [ObservableProperty]
    private string structureText = "";

    /// <summary>0 — скрипт, 1 — структура.</summary>
    [ObservableProperty]
    private int editorTab;

    public bool HasStructure => StructurePath is not null;
    public string StructureFile => Path.GetFileName(StructurePath) ?? "";
    public string RulesTab => $"Правила · {SelectedFile?.FileName}{(dirtyFiles.Code ? " ●" : "")}";
    public string StructureTab => $"Структура · {StructureFile}{(dirtyFiles.Structure ? " ●" : "")}";
    public string StructureHint => structureMissing ? "файла структуры ещё нет: введите текст и сохраните" : "один шаблон, два файла";

    private bool CodeDirty => SelectedFile is not null && Text != loadedText;
    private bool StructureDirty => StructurePath is not null && StructureText != loadedStructure;

    private void UpdateDirty()
    {
        var before = dirtyFiles;
        dirtyFiles = (CodeDirty, StructureDirty);
        var dirty = dirtyFiles.Code || dirtyFiles.Structure;
        OnPropertyChanged(nameof(RulesTab));
        OnPropertyChanged(nameof(StructureTab));
        if (dirty != IsDirty) IsDirty = dirty;
        else if (before != dirtyFiles) Changed?.Invoke();
    }

    /// <param name="reload">Перечитать с диска; иначе — только если в тексте назван другой файл и у структуры нет правок.</param>
    private void LoadStructure(bool reload)
    {
        string? path = null;
        var exists = false;
        var text = "";
        try
        {
            path = SelectedFile is { } row ? ScriptFiles.StructureOf(row.FullPath, Text) : null;
            if (!reload && (StructureDirty || string.Equals(path, StructurePath, StringComparison.OrdinalIgnoreCase))) return;
            exists = File.Exists(path);
            if (exists) text = File.ReadAllText(path!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // без вкладки: пустой текст вместо нечитаемого файла нельзя дать сохранить
            path = null;
            Status = "Не удалось прочитать структуру: " + ex.Message;
        }
        var outer = loading;
        loading = true;
        try
        {
            structureMissing = path is not null && !exists;
            loadedStructure = text;
            StructurePath = path;
            StructureText = text;
            OnPropertyChanged(nameof(StructureHint));
            if (path is null) EditorTab = 0;
            SelectedFile?.ReadStructure(path, text);
        }
        finally
        {
            loading = outer;
        }
    }

    partial void OnStructureTextChanged(string value)
    {
        if (loading) return;
        SelectedFile?.ReadStructure(StructurePath, value);
        UpdateDirty();
        InvalidateResult();
        UpdateTree(keep: true);
    }

    /// <summary>Структура файла в дереве — с диска.</summary>
    private static void ReadStructure(RuleFileRow row)
    {
        try
        {
            var path = ScriptFiles.StructureOf(row.FullPath, row.Code);
            row.ReadStructure(path, File.Exists(path) ? File.ReadAllText(path) : "");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // нужна только поиску: ошибку покажет открытие шаблона
        }
    }

    private void WriteStructure(RuleFileRow row)
    {
        var content = StructureText;
        using (var stream = new FileStream(StructurePath!, structureMissing ? FileMode.CreateNew : FileMode.Create, FileAccess.Write))
            stream.Write(new UTF8Encoding(false).GetBytes(content));
        loadedStructure = content;
        structureMissing = false;
        OnPropertyChanged(nameof(StructureHint));
        row.ReadStructure(StructurePath, content);
    }

    /// <summary>Структуру изменили снаружи. Свою запись и файл с правками в редакторе не трогаем.</summary>
    private void StructureOnDisk(string path)
    {
        if (string.Equals(path, StructurePath, StringComparison.OrdinalIgnoreCase))
        {
            if (IsDirty) return;
            try
            {
                if (File.ReadAllText(path) == loadedStructure) return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // файл ещё пишется — придёт следующее событие
            }
        }
        Refresh();
    }

    /// <summary>Показать строку скрипта или структуры на своей вкладке.</summary>
    private void ShowLine(int line, bool focus, bool structure = false)
    {
        EditorTab = structure && HasStructure ? 1 : 0;
        GoToLineRequested?.Invoke(line, focus);
    }

    // ================================================================== файл из шаблона

    /// <summary>Открыт один шаблон: в меню доступно создание файла по нему.</summary>
    public bool IsTemplate => IsSingle && SelectedFile is { Type: ScriptType.Template };

    public TemplateForm? NewForm() => profile() is { } p
        ? new TemplateForm((mode, name, values, ct) => worker.TemplateAsync(p, mode, name, values, ct))
        : null;

    /// <param name="current">«current» — сразу выбрать открытый шаблон.</param>
    [RelayCommand]
    private void NewFile(string? current)
    {
        if (IsRunning || profile() is not { } p) return;
        if (IsDirty && SelectedFile is { Type: ScriptType.Template or ScriptType.Library } open)
        {
            notify($"Сначала сохраните {open.FileName}: файл создаётся по сохранённому шаблону.");
            return;
        }
        var chosen = SelectedFile is { Type: ScriptType.Template } row ? Path.GetFileNameWithoutExtension(row.FullPath) : null;
        using var form = NewForm()!;
        if (new TemplateFileDialog(form, p.RootDirectory, chosen, exact: current is not null).ShowDialog() != true) return;
        var path = Path.GetFullPath(Path.Combine(p.RootDirectory, form.FilePath));
        Status = $"Создано: {form.FilePath}";
        notify(Status);
        openExternal(path, 1);
    }
}
