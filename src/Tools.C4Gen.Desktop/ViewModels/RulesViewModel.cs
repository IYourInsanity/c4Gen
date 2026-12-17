using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Data;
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

    [ObservableProperty]
    private bool enabled = true;

    /// <summary>idle — не проверялось, on — дало результат, empty — ничего не дало, error — ошибка, off — выключено.</summary>
    [ObservableProperty]
    private string tone = "idle";

    [ObservableProperty]
    private string summary = "не проверялось";

    /// <summary>Метка «override yarp»: правило выключает встроенную связку (по тексту файла, без запуска).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasOverrides))]
    private string overrides = "";

    public bool HasOverrides => Overrides.Length > 0;

    /// <summary>Текст правила изменён и не сохранён (0.7.17) — точка в списке.</summary>
    [ObservableProperty]
    private bool hasChanges;

    public void ReadOverrides(string code)
    {
        var names = RuleRunner.OverridesIn(code);
        Overrides = names.Count == 0 ? "" : "override " + string.Join(", ", names);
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
/// Вкладка «Правила»: файлы .c4gen/rules/*.lua — список (вкл/выкл), редактор, проверка (как c4gen rules test) и факты.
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
    /// <summary>Правка конфига через редактор «Настроек» — единственного писателя c4gen.json.</summary>
    private readonly Func<Action<C4GenConfig>, ConfigEditResult> editConfig;
    /// <summary>Конфиг редактора для пути профиля (null — читать с диска).</summary>
    private readonly Func<string, C4GenConfig?> editorConfig;
    private FileSystemWatcher? watcher;
    private string loadedText = "";
    private bool loading;
    private CancellationTokenSource? runCts;
    private RulesReply? lastTest;
    private List<FactRowDto> allFacts = [];

    public RulesViewModel(WorkerClient worker, Func<Profile?> profile, Action<string> notify, Action<string, int> openExternal,
        Func<Action<C4GenConfig>, ConfigEditResult> editConfig, Func<string, C4GenConfig?> editorConfig)
    {
        this.worker = worker;
        this.profile = profile;
        this.notify = notify;
        this.openExternal = openExternal;
        this.editConfig = editConfig;
        this.editorConfig = editorConfig;
        FactsView = CollectionViewSource.GetDefaultView(FactRows);
    }

    /// <summary>Перейти к строке в редакторе (строки с 1).</summary>
    public event Action<int>? GoToLineRequested;

    /// <summary>Вставить текст в редактор в место курсора.</summary>
    public event Action<string>? InsertRequested;

    public ObservableCollection<RuleFileRow> Files { get; } = [];
    public ObservableCollection<RuleResultLine> Results { get; } = [];
    public ObservableCollection<FactKindDto> FactKinds { get; } = [];
    public ObservableCollection<FactRowDto> FactRows { get; } = [];
    public ICollectionView FactsView { get; }

    /// <summary>Заготовки «Нового правила»: пустое и примеры из справки.</summary>
    public IReadOnlyList<string> Templates { get; } = ["пустое", .. RuleRunner.Templates];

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
        SelectedFile is { } row && IsDirty && !Write(row, Text) ? "не удалось записать " + row.FileName : null;

    void IUnsavedSource.Revert() => LoadText(SelectedFile);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TestFileCommand), nameof(TestAllCommand), nameof(LoadFactsCommand))]
    private bool isRunning;

    [ObservableProperty]
    private string status = "";

    /// <summary>Проверять правило сразу после сохранения (Ctrl+S).</summary>
    [ObservableProperty]
    private bool testOnSave = true;

    [ObservableProperty]
    private string rulesDir = "";

    [ObservableProperty]
    private string newName = "";

    [ObservableProperty]
    private string newTemplate = "пустое";

    [ObservableProperty]
    private string reportText = "";

    [ObservableProperty]
    private FactKindDto? selectedKind;

    [ObservableProperty]
    private string factsWhere = "file_not=**/obj/**";

    [ObservableProperty]
    private string factsStatus = "Факты ещё не загружены — «Загрузить» (анализ из кэша, без записи).";

    [ObservableProperty]
    private FactRowDto? selectedFact;

    public bool HasFiles => Files.Count > 0;

    // ================================================================== файлы

    private (C4GenConfig Config, string BaseDir, string RootDir)? Context()
    {
        if (profile() is not { } p) return null;
        var root = p.RootDirectory;
        // конфиг редактора: выключение правила видно сразу, даже если ещё не сохранено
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
        var tones = Files.ToDictionary(f => f.FullPath, f => (f.Tone, f.Summary), StringComparer.OrdinalIgnoreCase);
        Files.Clear();
        if (Context() is not { } ctx)
        {
            RulesDir = "";
            OnPropertyChanged(nameof(HasFiles));
            return;
        }
        RulesDir = RuleRunner.RulesDir(ctx.Config.Rules, ctx.BaseDir);
        foreach (var f in RuleRunner.ListFiles(ctx.Config.Rules, ctx.BaseDir, ctx.RootDir))
        {
            var row = new RuleFileRow { Name = f.Name, FullPath = f.FullPath, Enabled = !f.Disabled };
            try
            {
                row.ReadOverrides(File.ReadAllText(f.FullPath));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // метка — подсказка: нечитаемый файл покажет ошибку при открытии
            }
            if (f.Disabled) (row.Tone, row.Summary) = ("off", "выключено (rules.disabled)");
            else if (tones.TryGetValue(f.FullPath, out var t)) (row.Tone, row.Summary) = t;
            Files.Add(row);
        }
        OnPropertyChanged(nameof(HasFiles));
        Watch(RulesDir);
        if (!ctx.Config.Rules.Enabled) Status = "Правила выключены в c4gen.json (rules.enabled = false) — при генерации не выполняются.";

        var again = Files.FirstOrDefault(f => string.Equals(f.FullPath, selected, StringComparison.OrdinalIgnoreCase));
        if (again is not null) SetSelectedQuietly(again);
        else if (SelectedFile is not null || Files.Count > 0) SelectedFile = Files.FirstOrDefault();
    }

    /// <summary>Профиль сменился: всё сначала.</summary>
    public void Reset()
    {
        lastTest = null;
        allFacts = [];
        FactKinds.Clear();
        FactRows.Clear();
        Results.Clear();
        ReportText = "";
        FactsStatus = "Факты ещё не загружены — «Загрузить» (анализ из кэша, без записи).";
        Status = "";
        SelectedFile = null;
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
        ShowResults();
    }

    partial void OnSelectedFileChanging(RuleFileRow? value)
    {
        if (IsDirty && SelectedFile is { } current && value != current && !loading)
        {
            var answer = MessageBox.Show($"Сохранить изменения в {current.FileName}?", "c4gen", MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes) Write(current, Text);
        }
    }

    partial void OnSelectedFileChanged(RuleFileRow? value)
    {
        LoadText(value);
        ShowResults();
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
        if (!loading) IsDirty = value != loadedText;
    }

    private bool CanSave() => SelectedFile is not null && IsDirty;

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (SelectedFile is not { } row) return;
        if (!Write(row, Text)) return;
        if (TestOnSave) await TestAsync(row);
    }

    private bool Write(RuleFileRow row, string content)
    {
        try
        {
            File.WriteAllText(row.FullPath, content, new UTF8Encoding(false));
            row.ReadOverrides(content);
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
        var name = NewName.Trim();
        if (name.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length == 0)
        {
            notify("Имя правила: например, grpc.");
            return;
        }
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Contains('/') || name.Contains('\\'))
        {
            notify("В имени правила недопустимые символы.");
            return;
        }
        var dir = RuleRunner.RulesDir(ctx.Config.Rules, ctx.BaseDir);
        var path = Path.Combine(dir, name + ".lua");
        if (File.Exists(path))
        {
            notify($"{name}.lua уже есть.");
            return;
        }
        try
        {
            Directory.CreateDirectory(dir);
            var template = NewTemplate == "пустое" ? null : NewTemplate;
            File.WriteAllText(path, RuleRunner.Template(template, name), new UTF8Encoding(false));
            EnsureHints(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or C4GenException)
        {
            notify("Не удалось создать правило: " + ex.Message);
            return;
        }
        NewName = "";
        Refresh();
        SelectedFile = Files.FirstOrDefault(f => string.Equals(f.FullPath, Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
        Status = $"Создано: {name}.lua. Ctrl+S — сохранить и проверить.";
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

    /// <summary>Выключить или включить правило: rules.disabled в конфиге редактора (файл правила остаётся в репозитории).</summary>
    [RelayCommand(CanExecute = nameof(HasFile))]
    private void ToggleEnabled()
    {
        if (SelectedFile is not { } row || profile() is null) return;
        var enable = !row.Enabled;
        var state = enable ? "включено" : "выключено";
        var edit = editConfig(c => ConfigChanges.SetRuleEnabled(c, row.FileName, enable));
        notify(edit.Kind switch
        {
            ConfigEditKind.Pending => $"{row.FileName}: {state} в конфиге (rules.disabled), не сохранено: «Сохранить» внизу окна, Ctrl+S или F5.",
            _ => $"{row.FileName}: не {state} — {edit.Problem}",
        });
        if (edit.Kind != ConfigEditKind.Refused) Refresh();
    }

    [RelayCommand(CanExecute = nameof(HasFile))]
    private void Delete()
    {
        if (SelectedFile is not { } row) return;
        if (MessageBox.Show($"Удалить {row.Name}?", "c4gen", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            IsDirty = false;
            File.Delete(row.FullPath);
            SelectedFile = null;
            Refresh();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notify("Не удалось удалить: " + ex.Message);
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
            if (SelectedFile is { } row && string.Equals(row.FullPath, path, StringComparison.OrdinalIgnoreCase) && !IsDirty)
            {
                string disk;
                try
                {
                    disk = File.ReadAllText(path);
                }
                catch (IOException)
                {
                    return; // файл ещё пишется — придёт следующее событие
                }
                if (disk == loadedText) return;
                LoadText(row);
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
        if (row is not null && row == SelectedFile && IsDirty && !Write(row, Text)) return;
        IsRunning = true;
        runCts = new CancellationTokenSource();
        Status = row is null ? "Проверка всех правил…" : $"Проверка {row.FileName}…";
        var progress = new Progress<WorkerProgress>(w => Status = $"{w.Stage}: {w.Message}");
        try
        {
            var only = row is null ? null : Path.GetFileNameWithoutExtension(row.FullPath);
            var reply = await worker.RulesTestAsync(p, only, progress, runCts.Token);
            Apply(reply, partial: row is not null);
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
        }
    }

    /// <summary>Итог проверки → статусы в списке и строки отчёта выбранного файла.</summary>
    private void Apply(RulesReply reply, bool partial)
    {
        if (partial && lastTest is not null)
        {
            // проверили один файл — заменить его результат, остальные оставить
            var names = reply.Files.Select(f => f.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            lastTest.Files.RemoveAll(f => names.Contains(f.Name));
            lastTest.Files.AddRange(reply.Files);
            lastTest.Text = reply.Text;
        }
        else lastTest = reply;

        foreach (var row in Files)
        {
            if (!row.Enabled && reply.Files.All(f => !Same(f.Name, row))) continue;
            var file = lastTest.Files.FirstOrDefault(f => Same(f.Name, row));
            if (file is null) continue;
            (row.Tone, row.Summary) = file.Error is not null
                ? ("error", "ошибка: " + FirstLine(file.Error))
                : file.Produced
                    ? ("on", SummaryOf(file))
                    : ("empty", "ничего не дало" + LinkHint(file));
        }
        ReportText = reply.Text;
        ShowResults();
    }

    private static bool Same(string name, RuleFileRow row) =>
        string.Equals(name, row.Name, StringComparison.OrdinalIgnoreCase)
        || name.EndsWith("/" + row.FileName, StringComparison.OrdinalIgnoreCase);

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

    /// <summary>Строки отчёта выбранного файла: ошибка, объявления, связи, контракты, поправки, link, вывод.</summary>
    private void ShowResults()
    {
        Results.Clear();
        if (SelectedFile is not { } row || lastTest?.Files.FirstOrDefault(f => Same(f.Name, row)) is not { } file) return;

        if (file.Error is not null) Results.Add(new RuleResultLine { Tone = "error", Glyph = "✗", Text = file.Error, At = AtOf(file.Error) });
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
        foreach (var o in file.Output)
            Results.Add(new RuleResultLine { Tone = o.Kind == "warn" ? "warn" : "output", Glyph = o.Kind == "show" ? "▤" : o.Kind == "warn" ? "!" : "›", Text = o.Text, At = o.At });
        if (Results.Count == 0)
            Results.Add(new RuleResultLine { Tone = "warn", Glyph = "∅", Text = "Правило ничего не дало: нет связей, контрактов, элементов и поправок. show(…) покажет, что выбирает правило." });
    }

    /// <summary>«.c4gen/rules/grpc.lua:7: текст» → «.c4gen/rules/grpc.lua:7».</summary>
    private static string AtOf(string error)
    {
        var match = System.Text.RegularExpressions.Regex.Match(error, @"^(?<at>[^\s:]+(?::[^\s:]+)*?\.lua:\d+)");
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
        var row = Files.FirstOrDefault(f => Same(file, f)) ;
        if (row is null) return;
        if (row != SelectedFile) SelectedFile = row;
        if (row == SelectedFile) GoToLineRequested?.Invoke(line);
    }

    // ================================================================== факты

    private bool CanLoadFacts() => !IsRunning && profile() is not null;

    /// <summary>Загрузить виды фактов и (если выбран) факты вида — анализ из кэша, без записи.</summary>
    [RelayCommand(CanExecute = nameof(CanLoadFacts))]
    private async Task LoadFactsAsync()
    {
        if (profile() is not { } p) return;
        IsRunning = true;
        runCts = new CancellationTokenSource();
        FactsStatus = "Загрузка фактов…";
        var progress = new Progress<WorkerProgress>(w => FactsStatus = $"{w.Stage}: {w.Message}");
        try
        {
            var kind = SelectedKind?.Kind;
            var reply = await worker.RulesFactsAsync(p, kind, progress, runCts.Token);
            var keep = kind;
            FactKinds.Clear();
            foreach (var k in reply.Kinds) FactKinds.Add(k);
#pragma warning disable MVVMTK0034
            selectedKind = FactKinds.FirstOrDefault(k => k.Kind == keep);
#pragma warning restore MVVMTK0034
            OnPropertyChanged(nameof(SelectedKind));
            allFacts = reply.Facts;
            FilterFacts();
            FactsStatus = keep is null
                ? $"Видов фактов: {reply.Kinds.Count}. Выберите вид."
                : $"{SelectedKind?.Field ?? keep}: всего {reply.Total}" + (reply.Total > reply.Facts.Count ? $", загружено {reply.Facts.Count}" : "");
        }
        catch (OperationCanceledException)
        {
            FactsStatus = "Загрузка отменена.";
        }
        catch (Exception ex)
        {
            FactsStatus = "Факты не загрузились: " + ex.Message;
        }
        finally
        {
            IsRunning = false;
            runCts?.Dispose();
            runCts = null;
        }
    }

    partial void OnSelectedKindChanged(FactKindDto? value)
    {
        if (value is not null && !IsRunning) _ = LoadFactsAsync();
    }

    partial void OnFactsWhereChanged(string value) => FilterFacts();

    /// <summary>Фильтр как в правиле: «file_not=**/obj/**;project=*.Api» — по полям value, detail, extra, file, project, owner, analyzer.</summary>
    private void FilterFacts()
    {
        FactRows.Clear();
        List<RuleRunner.WhereCondition> conditions;
        try
        {
            conditions = RuleRunner.ParseWhere(FactsWhere);
        }
        catch (C4GenException ex)
        {
            FactsStatus = "Условие: " + ex.Message;
            return;
        }
        IEnumerable<string?> Field(FactRowDto f, string key) => key switch
        {
            "value" => [f.Value],
            "detail" => [f.Detail],
            "extra" => [f.Extra],
            "file" => [f.File],
            "project" => [f.Project],
            "owner" => [f.Owner],
            "analyzer" => [f.Analyzer],
            "kind" => [f.Kind],
            _ => [],
        };
        var shown = 0;
        foreach (var f in allFacts)
        {
            if (!RuleRunner.Matches(conditions, key => Field(f, key))) continue;
            if (++shown > 2000) break;
            FactRows.Add(f);
        }
        if (allFacts.Count > 0)
            FactsStatus = $"{SelectedKind?.Field}: показано {Math.Min(shown, 2000)} из {allFacts.Count}" + (shown > 2000 ? " (уточните условие)" : "");
    }

    /// <summary>Вставить в правило выборку: facts.grpc_client:where { file_not = { "**/obj/**" } }.</summary>
    [RelayCommand]
    private void InsertSelection()
    {
        if (SelectedKind is not { } kind) return;
        try
        {
            InsertRequested?.Invoke(RuleRunner.FactsSnippet(kind.Field, FactsWhere));
        }
        catch (C4GenException ex)
        {
            notify(ex.Message);
        }
    }

    /// <summary>Вставить значение факта строкой Lua.</summary>
    [RelayCommand]
    private void InsertValue(FactRowDto? fact)
    {
        fact ??= SelectedFact;
        if (fact is null) return;
        InsertRequested?.Invoke("\"" + fact.Value.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"");
    }

    [RelayCommand]
    private void OpenFact(FactRowDto? fact)
    {
        fact ??= SelectedFact;
        if (fact?.File is { } file && profile() is { } p) openExternal(Path.Combine(p.RootDirectory, file), Math.Max(1, fact.Line));
    }

    public void Dispose()
    {
        watcher?.Dispose();
        runCts?.Dispose();
    }
}
