using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using Tools.C4Gen.Desktop.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Engine;
using Tools.C4Gen.Rules;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Файл правил в списке вкладки «Правила».</summary>
public sealed partial class RuleFileRow : ObservableObject
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public string FileName => Path.GetFileName(FullPath);
    /// <summary>Путь от папки правил: одинаковые имена в разных папках различимы.</summary>
    public required string Label { get; init; }
    /// <summary>Метаданные по тексту файла или черновика.</summary>
    public ScriptHeaderResult Read { get; private set; } = ScriptHeaderReader.Read("", "");
    public ScriptHeader Header => Read.Header;
    /// <summary>Ошибка в блоке script или null.</summary>
    public ScriptProblem? Problem => Read.Problems.Count > 0 ? Read.Problems[0] : null;
    public ScriptType Type => Header.Type;
    public string TypeTitle => ScriptTree.TypeTitle(Type);
    public string TypeGlyph => Type switch
    {
        ScriptType.Model => "⇄",
        ScriptType.Check => "✓",
        ScriptType.Template => "▤",
        _ => "ƒ",
    };
    /// <summary>Библиотека сама не запускается, поэтому переключателя у неё нет.</summary>
    public bool CanSwitch => Type != ScriptType.Library;
    /// <summary>Текст, по которому прочитаны метаданные.</summary>
    public string Code { get; private set; } = "";
    private bool Runs => Enabled && Problem is null && Type == ScriptType.Model;

    [ObservableProperty]
    private bool enabled = true;

    /// <summary>idle — не проверялось, on — дало результат, empty — ничего не дало, error — ошибка, off — выключено.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Badge))]
    private string tone = "idle";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Badge))]
    private string summary = "не проверялось";

    /// <summary>Итог проверки в одно-два слова для дерева; целиком — в подсказке.</summary>
    public string Badge => Tone switch
    {
        "off" => "выкл.",
        "error" => "ошибка",
        "empty" => "пусто",
        "on" => Summary.Split(" · ")[0].Split(" (")[0],
        _ => "",
    };

    /// <summary>Метка «override yarp»: правило выключает встроенную связку (по тексту файла, без запуска).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOverrides))]
    private string overrides = "";

    public bool HasOverrides => Overrides.Length > 0;

    /// <summary>Текст правила изменён и не сохранён (0.7.17) — точка в списке.</summary>
    [ObservableProperty]
    private bool hasChanges;

    [ObservableProperty]
    private string description = "";

    /// <summary>Метаданные и метка override по тексту файла или черновика, без запуска.</summary>
    public void ReadCode(string code)
    {
        Code = code;
        var type = Type;
        Read = ScriptHeaderReader.Read(Name, code);
        Description = Header.Title;
        Enabled = Header.Enabled;
        if (type != Type)
        {
            OnPropertyChanged(nameof(TypeTitle));
            OnPropertyChanged(nameof(TypeGlyph));
            OnPropertyChanged(nameof(CanSwitch));
        }
        var names = RuleRunner.OverridesIn(code);
        Overrides = names.Count == 0 ? "" : "override " + string.Join(", ", names);
        if (!Runs) ShowIdle();
    }

    /// <summary>Состояние без результата проверки.</summary>
    public void ShowIdle() => (Tone, Summary) = Problem is { } problem ? ("error", $"метаданные · строка {problem.Line}: {problem.Message}")
        : !Enabled ? ("off", "выключено")
        : Type != ScriptType.Model ? ("idle", $"тип {ScriptHeaderReader.NameOf(Type)}: при генерации не выполняется")
        : ("idle", "не проверялось");

    /// <summary>Вернуть итог прошлой проверки, если скрипт по-прежнему выполняется.</summary>
    public void Restore(string tone, string summary)
    {
        if (Runs) (Tone, Summary) = (tone, summary);
    }
}

/// <summary>Строка отчёта проверки: что правило сделало и где (клик — к строке в редакторе).</summary>
public sealed class RuleResultLine
{
    /// <summary>add, same, remove, contract, element, link, output, warn, error, declare.</summary>
    public string Tone { get; init; } = "";
    public string Glyph { get; init; } = "";
    public string Text { get; init; } = "";
    public string Detail { get; init; } = "";
    public string At { get; init; } = "";
    public bool HasDetail => Detail.Length > 0;
    public bool HasAt => At.Length > 0;
}

/// <summary>
/// Вкладка «Правила»: файлы .c4gen/rules/**/*.lua — список (вкл/выкл), редактор, проверка (как c4gen rules test) и разница модели.
/// Правила — обычные файлы репозитория: их можно править и здесь, и во внешнем редакторе (список и текст перечитываются).
/// </summary>
public sealed partial class RulesViewModel : ObservableObject, IDisposable, IUnsavedSource
{
    /// <summary>
    /// Подвкладка «Настройки»: ключи rules из c4gen.json — форма редактора «Настроек» (один писатель), в «Настройках» их больше нет (0.7.19).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabIndex))]
    private bool showSettings;

    /// <summary>Чипы подвкладок: 0 — основное, 1 — «Настройки».</summary>
    public int TabIndex
    {
        get => ShowSettings ? 1 : 0;
        set => ShowSettings = value == 1;
    }

    private readonly WorkerClient worker;
    private readonly Func<Profile?> profile;
    private readonly Action<string> notify;
    private readonly Action<string, int> openExternal;
    /// <summary>Конфиг редактора для пути профиля (null — читать с диска).</summary>
    private readonly Func<string, C4GenConfig?> editorConfig;
    private FileSystemWatcher? watcher;
    private string loadedText = "";
    private bool loading;
    private CancellationTokenSource? runCts;
    private RulesReply? lastTest;
    public RulesViewModel(WorkerClient worker, Func<Profile?> profile, Action<string> notify, Action<string, int> openExternal,
        Func<string, C4GenConfig?> editorConfig)
    {
        this.worker = worker;
        this.profile = profile;
        this.notify = notify;
        this.openExternal = openExternal;
        this.editorConfig = editorConfig;
    }

    /// <summary>Показать строку в редакторе (строки с 1); второй аргумент — перевести ли туда фокус.</summary>
    public event Action<int, bool>? GoToLineRequested;

    /// <summary>Text меняется целиком на текст файла, а не правкой: редактору не за чем хранить историю отмены.</summary>
    public bool IsLoadingText => loading;

    public ObservableCollection<RuleFileRow> Files { get; } = [];
    public ObservableCollection<RuleResultLine> Results { get; } = [];
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFile))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand), nameof(TestFileCommand), nameof(ToggleEnabledCommand), nameof(OpenExternalCommand), nameof(DeleteCommand))]
    private RuleFileRow? selectedFile;

    public bool HasFile => SelectedFile is not null;

    [ObservableProperty]
    private string text = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private bool isDirty;

    // ================================================================== несохранённое (0.7.17): текст открытого правила

    public string FileName => SelectedFile?.FileName ?? "правило";

    public IReadOnlyList<UnsavedChange> Changes => IsDirty && SelectedFile is { } row
        ? new[] { new UnsavedChange(row.FileName, NavPage.Rules, "Правила › " + row.FileName, "текст правила изменён", Key: row.FileName) }
        : Array.Empty<UnsavedChange>();

    public IReadOnlyList<UnsavedProblem> Problems => Array.Empty<UnsavedProblem>();

    public event Action? Changed;

    partial void OnIsDirtyChanged(bool value)
    {
        foreach (var row in Files) row.HasChanges = value && row == SelectedFile;
        Changed?.Invoke();
    }

    void IUnsavedSource.Refresh() => Changed?.Invoke();

    string? IUnsavedSource.Save() =>
        SelectedFile is { } row && IsDirty && SaveRule(row) is null ? "не удалось записать " + row.FileName : null;

    void IUnsavedSource.Revert()
    {
        LoadText(SelectedFile);
        SelectedFile?.ReadCode(Text);
        InvalidateResult();
        ShowHeader();
        UpdateTree(keep: true);
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestFileCommand), nameof(TestAllCommand))]
    [NotifyPropertyChangedFor(nameof(CanEdit))]
    private bool isRunning;
    public bool CanEdit => !IsRunning;

    [ObservableProperty]
    private string status = "";

    /// <summary>Проверять правило сразу после сохранения (Ctrl+S).</summary>
    [ObservableProperty]
    private bool testOnSave = true;

    [ObservableProperty]
    private string rulesDir = "";


    public bool HasFiles => Files.Count > 0;

    // ================================================================== файлы

    private (C4GenConfig Config, string BaseDir, string RootDir)? Context()
    {
        if (profile() is not { } p) return null;
        var root = p.RootDirectory;
        // конфиг редактора: маски rules.files действуют сразу, даже если ещё не сохранены
        C4GenConfig config;
        try
        {
            config = editorConfig(p.EffectiveConfigPath)
                     ?? (File.Exists(p.EffectiveConfigPath) ? C4GenConfig.Load(p.EffectiveConfigPath) : new C4GenConfig());
        }
        catch (Exception ex) when (ex is C4GenException or JsonException or IOException)
        {
            Status = "c4gen.json не прочитан: " + ex.Message;
            config = new C4GenConfig();
        }
        var baseDir = File.Exists(p.EffectiveConfigPath) ? Path.GetDirectoryName(Path.GetFullPath(p.EffectiveConfigPath))! : root;
        return (config, baseDir, root);
    }

    /// <summary>Перечитать список (профиль сменился, файл появился или исчез).</summary>
    [RelayCommand]
    public void Refresh()
    {
        var selected = SelectedFile?.FullPath;
        var tones = Files.ToDictionary(f => f.FullPath, f => (f.Tone, f.Summary, f.Code), StringComparer.OrdinalIgnoreCase);
        Files.Clear();
        if (Context() is not { } ctx)
        {
            RulesDir = "";
            OnPropertyChanged(nameof(HasFiles));
            UpdateTree(keep: false);
            return;
        }
        RulesDir = RuleRunner.RulesDir(ctx.Config.Rules, ctx.BaseDir);
        foreach (var f in RuleRunner.ListFiles(ctx.Config.Rules, ctx.BaseDir, ctx.RootDir))
        {
            var label = Path.GetRelativePath(RulesDir, f.FullPath).Replace('\\', '/');
            var row = new RuleFileRow
            {
                Name = f.Name, FullPath = f.FullPath,
                Label = label.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(label) ? f.Name : label,
            };
            try
            {
                row.ReadCode(File.ReadAllText(f.FullPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // метка — подсказка: нечитаемый файл покажет ошибку при открытии
            }
            if (tones.TryGetValue(f.FullPath, out var t) && t.Code == row.Code) row.Restore(t.Tone, t.Summary);
            Files.Add(row);
        }
        OnPropertyChanged(nameof(HasFiles));
        Watch(RulesDir);
        if (!ctx.Config.Rules.Enabled) Status = "Правила выключены в c4gen.json (rules.enabled = false) — при генерации не выполняются.";

        var again = Files.FirstOrDefault(f => string.Equals(f.FullPath, selected, StringComparison.OrdinalIgnoreCase));
        if (again is not null) SetSelectedQuietly(again);
        else if (SelectedFile is not null || Files.Count > 0) SelectedFile = FirstFile();
        ShowHeader();
        UpdateTree(keep: true);
    }

    /// <summary>Профиль сменился: всё сначала.</summary>
    public void Reset()
    {
        runCts?.Cancel();
        Deleted = null;
        lastTest = null;
        Results.Clear();
        Status = "";
        SelectedFile = null;
        ClearFilters();
        collapsed.Clear();
        Refresh();
    }

    private void SetSelectedQuietly(RuleFileRow row)
    {
        // тот же файл после Refresh: текст не перечитываем, если есть несохранённые правки
#pragma warning disable MVVMTK0034
        selectedFile = row;
#pragma warning restore MVVMTK0034
        OnPropertyChanged(nameof(SelectedFile));
        OnPropertyChanged(nameof(HasFile));
        if (!IsDirty) LoadText(row);
        else
        {
            row.HasChanges = true;
            row.ReadCode(Text);
        }
        ShowResults();
    }

    partial void OnSelectedFileChanging(RuleFileRow? value)
    {
        if (IsDirty && SelectedFile is { } current && value != current && !loading)
        {
            var answer = MessageBox.Show($"Сохранить изменения в {current.FileName}?", "c4gen", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes) _ = SaveRule(current);
            else current.ReadCode(loadedText); // черновик отброшен: в дереве снова метаданные файла
        }
    }

    partial void OnSelectedFileChanged(RuleFileRow? value)
    {
        // Смена выделения после сохранения не отменяет результат для предыдущего файла.
        if (!selecting) selectedRow = null; // файл открыли не из дерева: выделить его строку
        LoadText(value);
        ShowResults();
        ShowHeader();
        UpdateTree(keep: true);
    }

    private void LoadText(RuleFileRow? row)
    {
        loading = true;
        try
        {
            loadedText = row is not null && File.Exists(row.FullPath) ? File.ReadAllText(row.FullPath) : "";
            Text = loadedText;
            IsDirty = false;
        }
        catch (IOException ex)
        {
            Status = "Не удалось прочитать файл: " + ex.Message;
        }
        finally
        {
            loading = false;
        }
    }

    partial void OnTextChanged(string value)
    {
        if (loading) return;
        IsDirty = value != loadedText;
        SelectedFile?.ReadCode(value);
        InvalidateResult();
        ShowHeader();
        UpdateTree(keep: true);
    }

    private bool CanSave() => SelectedFile is not null && IsDirty;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private Task SaveAsync() => SelectedFile is { } row ? SaveRule(row) ?? Task.CompletedTask : Task.CompletedTask;

    // Общая полоса ожидает синхронный итог записи. Редактор дополнительно ждёт проверку.
    private Task? SaveRule(RuleFileRow row) =>
        RuleSave.Run(() => Write(row, Text), TestOnSave, () => TestAsync(row));

    private bool Write(RuleFileRow row, string content)
    {
        try
        {
            File.WriteAllText(row.FullPath, content, new UTF8Encoding(false));
            row.ReadCode(content);
            if (row == SelectedFile)
            {
                loadedText = content;
                IsDirty = false;
            }
            Status = $"Сохранено: {row.Name}";
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notify("Не удалось сохранить: " + ex.Message);
            return false;
        }
    }

    /// <summary>Новое правило из заготовки (пустое или пример из справки).</summary>
    [RelayCommand]
    private void NewRule()
    {
        if (Context() is not { } ctx) return;
        var dir = RuleRunner.RulesDir(ctx.Config.Rules, ctx.BaseDir);
        var dialog = new RuleNameDialog("Новое правило", "Создать и открыть", "", true,
            name => RuleNames.Problem(name, dir, ctx.Config.Rules, ctx.BaseDir));
        if (dialog.ShowDialog() != true) return;
        var name = dialog.RuleName;
        var path = Path.Combine(dir, name + ".lua");
        try
        {
            Directory.CreateDirectory(dir);
            var content = RuleRunner.Template(dialog.TemplateKey, name);
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
                stream.Write(Encoding.UTF8.GetBytes(content));
            EnsureHints(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or C4GenException)
        {
            notify("Не удалось создать правило: " + ex.Message);
            return;
        }
        Refresh();
        Reveal(Files.FirstOrDefault(f => string.Equals(f.FullPath, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase)));
        Status = $"Создано: {name}.lua. Ctrl+Enter — проверить.";
    }

    /// <summary>c4gen.d.lua, .luarc.json и README рядом с правилами — для VS Code (как c4gen rules init).</summary>
    private static void EnsureHints(string dir)
    {
        foreach (var (file, content, overwrite) in RuleScaffold.Files())
        {
            var path = Path.Combine(dir, file);
            if (!overwrite && File.Exists(path)) continue;
            if (overwrite && File.Exists(path) && File.ReadAllText(path) == content) continue;
            File.WriteAllText(path, content, new UTF8Encoding(false));
        }
    }

    [RelayCommand]
    private void InitHints()
    {
        if (Context() is not { } ctx) return;
        var dir = RuleRunner.RulesDir(ctx.Config.Rules, ctx.BaseDir);
        try
        {
            Directory.CreateDirectory(dir);
            EnsureHints(dir);
            notify("Подсказки для VS Code: c4gen.d.lua и .luarc.json в " + dir);
            Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notify("Не удалось записать подсказки: " + ex.Message);
        }
    }

    /// <summary>
    /// Выключить или включить скрипт: enabled в его блоке script. Меняется текст в редакторе, файл пишет обычное сохранение —
    /// правку видно в коде и можно отменить.
    /// </summary>
    [RelayCommand(CanExecute = nameof(HasFile))]
    private void ToggleEnabled()
    {
        if (SelectedFile is not { } row || IsRunning) return;
        var enable = !row.Enabled;
        if (ScriptHeaderWriter.SetEnabled(Text, enable) is { } changed)
        {
            Text = changed;
            notify($"{row.FileName}: {(enable ? "включено" : "выключено")}, не сохранено. Ctrl+S — записать файл.");
        }
        else notify($"{row.FileName}: блок script не разобран. Исправьте его в начале файла.");
        Refresh();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanUndoDelete))]
    private (string Path, byte[] Bytes)? deleted;

    public bool CanUndoDelete => Deleted.HasValue;

    private bool CanMove(RuleFileRow row)
    {
        if (IsDirty)
        {
            notify("Сначала сохраните или отмените правки текста правила.");
            return false;
        }
        if (Context() is not { } ctx || profile() is not { } p) return false;
        var path = p.EffectiveConfigPath;
        var blocked = RuleNames.Protected(row.FullPath, ctx.Config.Rules, ctx.BaseDir);
        try
        {
            if (File.Exists(path))
                blocked |= RuleNames.Protected(row.FullPath, C4GenConfig.Load(path).Rules, ctx.BaseDir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or C4GenException or JsonException)
        {
            notify("Не удалось проверить ссылки правила: " + ex.Message);
            return false;
        }
        if (blocked) notify("Файл указан в конфиге явно. Уберите его из rules.files в настройках правил и сохраните конфиг.");
        return !blocked;
    }

    [RelayCommand]
    private void Rename() => CopyOrRename(false);

    [RelayCommand]
    private void Duplicate() => CopyOrRename(true);

    private void CopyOrRename(bool copy)
    {
        if (SelectedFile is not { } row || Context() is not { } ctx || IsRunning) return;
        if (copy && IsDirty)
        {
            notify("Сначала сохраните или отмените правки текста правила.");
            return;
        }
        if (!copy && !CanMove(row)) return;
        var dir = Path.GetDirectoryName(row.FullPath)!;
        var initial = Path.GetFileNameWithoutExtension(row.FileName) + (copy ? "-copy" : "");
        var dialog = new RuleNameDialog(copy ? "Дублировать правило" : "Переименовать правило",
            copy ? "Создать копию" : "Переименовать", initial, false,
            name => RuleNames.Problem(name, dir, ctx.Config.Rules, ctx.BaseDir));
        if (dialog.ShowDialog() != true) return;
        var path = Path.Combine(dir, dialog.RuleName + ".lua");
        try
        {
            if (copy) File.Copy(row.FullPath, path);
            else File.Move(row.FullPath, path);
            Refresh();
            Reveal(Files.FirstOrDefault(f => string.Equals(f.FullPath, path, StringComparison.OrdinalIgnoreCase)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notify("Не удалось изменить файл: " + ex.Message);
        }
    }

    [RelayCommand]
    private void RevealFile()
    {
        if (SelectedFile is { } row) Shell.OpenFolder(Path.GetDirectoryName(row.FullPath)!);
    }

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void Delete()
    {
        if (SelectedFile is not { } row || !CanMove(row)) return;
        if (MessageBox.Show($"Удалить {row.Name}? Отмена доступна до следующего удаления или смены профиля.",
                "c4gen", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            var bytes = File.ReadAllBytes(row.FullPath);
            File.Delete(row.FullPath);
            Deleted = (row.FullPath, bytes);
            InvalidateResult();
            SelectedFile = null;
            Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notify("Не удалось удалить: " + ex.Message);
        }
    }

    [RelayCommand]
    private void UndoDelete()
    {
        if (Deleted is not { } item) return;
        try
        {
            using (var stream = new FileStream(item.Path, FileMode.CreateNew, FileAccess.Write))
                stream.Write(item.Bytes);
            Deleted = null;
            Refresh();
            Status = "Восстановлено: " + Path.GetFileName(item.Path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notify("Не удалось восстановить правило: " + ex.Message);
        }
    }

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void OpenExternal()
    {
        if (SelectedFile is { } row) openExternal(row.FullPath, 1);
    }

    [RelayCommand]
    private void OpenFolder()
    {
        if (Context() is not { } ctx) return;
        var dir = RuleRunner.RulesDir(ctx.Config.Rules, ctx.BaseDir);
        Directory.CreateDirectory(dir);
        Shell.OpenFolder(dir);
    }

    // ================================================================== внешние правки

    private void Watch(string dir)
    {
        if (watcher?.Path is { } current && string.Equals(current, dir, StringComparison.OrdinalIgnoreCase) && Directory.Exists(dir)) return;
        watcher?.Dispose();
        watcher = null;
        if (!Directory.Exists(dir)) return;
        watcher = new FileSystemWatcher(dir, "*.lua") { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
        watcher.Changed += (_, e) => OnDisk(e.FullPath, changed: true);
        watcher.Created += (_, e) => OnDisk(e.FullPath, changed: false);
        watcher.Deleted += (_, e) => OnDisk(e.FullPath, changed: false);
        watcher.Renamed += (_, e) => OnDisk(e.FullPath, changed: false);
        watcher.EnableRaisingEvents = true;
    }

    /// <summary>Файл изменили снаружи (VS Code): список перечитать, открытый без правок — перечитать текст.</summary>
    private void OnDisk(string path, bool changed)
    {
        Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            if (!changed)
            {
                Refresh();
                return;
            }
            if (Files.FirstOrDefault(f => string.Equals(f.FullPath, path, StringComparison.OrdinalIgnoreCase)) is { } other && other != SelectedFile)
            {
                try
                {
                    var disk = File.ReadAllText(path);
                    if (disk == other.Code) return; // своя запись: итог проверки остаётся
                    other.ReadCode(disk);
                    lastTest?.Files.RemoveAll(f => Same(f.Name, other));
                    other.ShowIdle();
                    UpdateTree(keep: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // файл ещё пишется — придёт следующее событие
                }
                return;
            }
            if (SelectedFile is { } row && string.Equals(row.FullPath, path, StringComparison.OrdinalIgnoreCase) && !IsDirty)
            {
                string content;
                try
                {
                    content = File.ReadAllText(path);
                }
                catch (IOException)
                {
                    return; // файл ещё пишется — придёт следующее событие
                }
                if (content == loadedText) return;
                LoadText(row);
                row.ReadCode(Text);
                InvalidateResult();
                ShowHeader();
                UpdateTree(keep: true);
                Status = $"{row.Name} изменён снаружи — перечитан.";
            }
        });
    }

    // ================================================================== проверка

    private bool CanTest() => !IsRunning && profile() is not null;

    [RelayCommand(CanExecute = nameof(CanTestFile))]
    private Task TestFile() => SelectedFile is { } row ? TestAsync(row) : Task.CompletedTask;

    private bool CanTestFile() => CanTest() && SelectedFile is not null;

    [RelayCommand(CanExecute = nameof(CanTest))]
    private Task TestAll() => TestAsync(null);

    [RelayCommand]
    private void Cancel() => runCts?.Cancel();

    /// <summary>Как c4gen rules test: анализ из кэша фактов, ничего не пишет. row = null — все включённые правила.</summary>
    private async Task TestAsync(RuleFileRow? row)
    {
        if (profile() is not { } p || IsRunning) return;
        InvalidateResult();
        IsRunning = true;
        runCts = new CancellationTokenSource();
        Status = row is null ? "Проверка всех правил…" : $"Проверка {row.FileName}…";
        var progress = new Progress<WorkerProgress>(w => Status = $"{w.Stage}: {w.Message}");
        try
        {
            var revision = editRevision;
            var reply = await worker.RulesTestAsync(p, SelectedFile?.Name, Text, row is null, progress, runCts.Token);
            runCts.Token.ThrowIfCancellationRequested();
            if (revision != editRevision)
            {
                Status = "Текст изменился. Проверьте правило ещё раз.";
                return;
            }
            Apply(reply);
            if (row is null || row.Name == SelectedFile?.Name)
            {
                ResultTab = 0;
                Expanded = true;
            }
            var errors = reply.Files.Count(f => f.Error is not null);
            Status = reply.Files.Count == 0
                ? "Правил нет или они выключены."
                : $"Проверено: {reply.Files.Count} · ошибок {errors} · {DateTime.Now:HH:mm:ss}";
        }
        catch (OperationCanceledException)
        {
            Status = "Проверка отменена.";
        }
        catch (Exception ex)
        {
            Status = "Проверка не удалась: " + ex.Message;
        }
        finally
        {
            IsRunning = false;
            runCts?.Dispose();
            runCts = null;
            UpdateTree(keep: true);
        }
    }

    /// <summary>Итог проверки → статусы в списке и строки отчёта выбранного файла.</summary>
    private void Apply(RulesReply reply)
    {
        lastTest = reply;
        foreach (var row in Files)
        {
            var file = lastTest.Files.FirstOrDefault(f => Same(f.Name, row));
            if (file is null)
            {
                row.ShowIdle();
                continue;
            }
            (row.Tone, row.Summary) = file.Error is not null
                ? ("error", AtOf(file.Error) is { Length: > 0 } at ? "ошибка · строка " + at.Split(':').Last() : FirstLine(file.Error))
                : file.Produced
                    ? ("on", SummaryOf(file))
                    : ("empty", "ничего не дало" + LinkHint(file));
        }
        ShowResults();
    }

    private static bool Same(string name, RuleFileRow row) =>
        string.Equals(name, row.Name, StringComparison.OrdinalIgnoreCase);

    private static string FirstLine(string text) => text.Split('\n')[0].Trim();

    private static string SummaryOf(RuleFileReplyDto f)
    {
        var parts = new List<string>();
        var added = f.Relations.Count(r => r.Added);
        if (f.Relations.Count > 0) parts.Add($"связей {f.Relations.Count}" + (added > 0 ? $" (новых {added})" : ""));
        if (f.Contracts.Count > 0) parts.Add($"контрактов {f.Contracts.Sum(c => c.Count)}");
        if (f.Elements.Count > 0) parts.Add($"элементов {f.Elements.Count}");
        if (f.Corrections.Count > 0) parts.Add($"поправок {f.Corrections.Count}");
        if (f.Declarations.Count > 0) parts.Add($"объявлений {f.Declarations.Count}");
        return string.Join(" · ", parts) + $" · {f.ElapsedMs} мс";
    }

    private static string LinkHint(RuleFileReplyDto f) =>
        f.Links.Count == 0 ? "" : $": link без пары {f.Links.Sum(l => l.UnmatchedFromCount)} / {f.Links.Sum(l => l.UnmatchedToCount)}";

    private int editRevision;

    [ObservableProperty]
    private int errorLine;

    [ObservableProperty]
    private int resultTab;

    [ObservableProperty]
    private bool expanded = true;

    partial void OnResultTabChanged(int value) => ShowResults();

    private void InvalidateResult()
    {
        editRevision++;
        if (SelectedFile is { } row)
        {
            lastTest?.Files.RemoveAll(f => Same(f.Name, row));
            row.ShowIdle();
        }
        ErrorLine = SelectedFile?.Problem?.Line ?? 0;
        Results.Clear();
    }

    /// <summary>Строки отчёта выбранного файла: ошибка, объявления, связи, контракты, поправки, link, вывод.</summary>
    private void ShowResults()
    {
        Results.Clear();
        ErrorLine = SelectedFile?.Problem?.Line ?? 0;
        if (SelectedFile is not { } row || lastTest?.Files.FirstOrDefault(f => Same(f.Name, row)) is not { } file) return;
        var at = file.Error is null ? "" : AtOf(file.Error);
        if (int.TryParse(at.Split(':').Last(), out var line)) ErrorLine = line;
        if (ResultTab == 1)
        {
            if (file.Difference is null)
                Results.Add(new RuleResultLine { Text = file.Error is null ? "Для сравнения нажмите «Проверить» над кодом." : "Сравнение недоступно. Исправьте ошибку правила." });
            else
                foreach (var change in file.Difference)
                    Results.Add(new RuleResultLine { Text = change, Tone = change.StartsWith('−') ? "remove" : "add" });
            return;
        }
        if (ResultTab == 2)
        {
            foreach (var o in file.Output.Where(o => o.Kind != "warn"))
                Results.Add(new RuleResultLine { Tone = "output", Glyph = o.Kind == "show" ? "▤" : "›", Text = o.Text, At = o.At });
            if (Results.Count == 0) Results.Add(new RuleResultLine { Text = "Нет вывода show() или print()." });
            return;
        }
        if (file.Error is not null)
        {
            var reason = at.Length == 0 ? file.Error : file.Error[at.Length..].TrimStart(':', ' ');
            reason = reason.Replace("unexpected symbol near ", "Неожиданный символ около ", StringComparison.Ordinal)
                .Replace("unexpected end of file", "Неожиданный конец файла. Проверьте закрывающие скобки и end", StringComparison.Ordinal);
            Results.Add(new RuleResultLine { Tone = "error", Glyph = "✗", Text = (ErrorLine > 0 ? $"Ошибка в строке {ErrorLine}: " : "Ошибка: ") + reason, At = at });
        }
        else if (file.Difference is not null)
            Results.Add(new RuleResultLine { Glyph = "✓", Text = file.Unchanged ? "Модель не изменится." : "Есть изменения. Откройте «Разница модели»." });
        foreach (var d in file.Declarations) Results.Add(new RuleResultLine { Tone = "declare", Glyph = "§", Text = d.What, At = d.At });
        foreach (var e in file.Elements)
            Results.Add(new RuleResultLine { Tone = "add", Glyph = "+", Text = $"элемент {e.Title} [{e.C4}]" + (e.Parent.Length > 0 ? $" в {e.Parent}" : ""), At = e.At });
        foreach (var r in file.Relations)
            Results.Add(new RuleResultLine
            {
                Tone = r.Added ? "add" : "same",
                Glyph = r.Added ? "+" : "=",
                Text = $"{r.From} → {r.To}  [{r.Kind}{(r.Inferred ? ", догадка" : "")}]",
                Detail = (r.Title.Length > 0 ? r.Title : "") + (r.Added ? "" : (r.Title.Length > 0 ? " · " : "") + "уже была — получила доказательство"),
                At = r.At,
            });
        foreach (var c in file.Contracts)
            Results.Add(new RuleResultLine
            {
                Tone = "contract",
                Glyph = c.Provide ? "↑" : "↓",
                Text = $"{(c.Provide ? "provide" : "need")} {c.Kind} · {c.Element} ({c.Count})",
                Detail = string.Join(", ", c.Keys.Take(8)) + (c.Keys.Count > 8 ? ", …" : ""),
                At = c.At,
            });
        foreach (var c in file.Corrections)
            Results.Add(new RuleResultLine { Tone = c.Empty ? "warn" : "remove", Glyph = c.Kind == "unrelate" ? "−" : "#", Text = $"{c.Kind}: {c.Text}", At = c.At });
        foreach (var l in file.Links)
            Results.Add(new RuleResultLine
            {
                Tone = l.Linked > 0 ? "link" : "warn",
                Glyph = "⇄",
                Text = $"link: связано пар {l.Linked}" + (l.NoOwner > 0 ? $", без владельца {l.NoOwner}" : "") + (l.Self > 0 ? $", сам с собой {l.Self}" : ""),
                Detail = (l.UnmatchedFromCount > 0 ? $"from без пары ({l.UnmatchedFromCount}): {string.Join(", ", l.UnmatchedFrom.Take(15))}{(l.UnmatchedFromCount > 15 ? ", …" : "")}" : "")
                         + (l.UnmatchedFromCount > 0 && l.UnmatchedToCount > 0 ? "\n" : "")
                         + (l.UnmatchedToCount > 0 ? $"to без пары ({l.UnmatchedToCount}): {string.Join(", ", l.UnmatchedTo.Take(15))}{(l.UnmatchedToCount > 15 ? ", …" : "")}" : ""),
                At = l.At,
            });
        foreach (var o in file.Output.Where(o => o.Kind == "warn"))
            Results.Add(new RuleResultLine { Tone = "warn", Glyph = "!", Text = o.Text, At = o.At });
        if (Results.Count == 0)
            Results.Add(new RuleResultLine { Tone = "warn", Glyph = "∅", Text = "Правило ничего не дало: нет связей, контрактов, элементов и поправок. show(…) покажет, что выбирает правило." });
    }

    /// <summary>«.c4gen/rules/grpc.lua:7: текст» → «.c4gen/rules/grpc.lua:7».</summary>
    private static string AtOf(string error)
    {
        var match = System.Text.RegularExpressions.Regex.Match(error, @"^(?<at>.+?\.lua:\d+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["at"].Value : "";
    }

    /// <summary>Клик по «файл:строка» в отчёте: тот же файл — к строке, другой — открыть его.</summary>
    [RelayCommand]
    private void GoTo(string? at)
    {
        if (string.IsNullOrEmpty(at)) return;
        var colon = at.LastIndexOf(':');
        var file = colon > 0 ? at[..colon] : at;
        var line = colon > 0 && int.TryParse(at[(colon + 1)..], out var n) ? n : 1;
        var row = Files.FirstOrDefault(f => Same(file, f));
        if (row is null) return;
        if (row != SelectedFile) Reveal(row);
        if (row == SelectedFile) GoToLineRequested?.Invoke(line, true);
    }

    public void Dispose()
    {
        watcher?.Dispose();
        runCts?.Dispose();
    }
}
