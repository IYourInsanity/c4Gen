using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private static readonly Regex EvidencePath = new(@"^(?<file>.+?)(?::(?<line>\d+))?\s+—", RegexOptions.Compiled);

    private readonly AppSettings settings;
    private readonly WorkerClient worker;
    private CancellationTokenSource? runCts;

    public MainViewModel()
    {
        settings = ProfileStore.Load();
        WorkerClient.Analyzers = settings.UseAnalyzers ? "process" : null;
        worker = new WorkerClient(() => settings.WorkerPath);
        worker.Log += line => Application.Current?.Dispatcher.InvokeAsync(() => AddLog(line));

        foreach (var profile in settings.Profiles) Profiles.Add(profile);
        RelationsView = CollectionViewSource.GetDefaultView(Relations);
        RelationsView.Filter = FilterRelation;
        ElementsView = CollectionViewSource.GetDefaultView(Elements);
        ElementsView.Filter = o => FilterText(o is ElementDto e ? $"{e.Fqn} {e.Title} {e.Kind} {e.Technology}" : "");

        Preview = new PreviewViewModel(settings, AddLog);
        Changes = new ChangesViewModel(worker, () => SelectedProfile, m => Messages.Enqueue(m));
        Quality = new QualityViewModel(worker, () => SelectedProfile, () => Result, Editor, m => Messages.Enqueue(m),
            (file, line) => OpenRelative(file, line), (title, action) => RunAsync(title, action));
        // «Анализаторы» и «Правила» правят модель редактора, а не файл: c4gen.json пишет только редактор (0.7.21)
        Analyzers = new AnalyzersViewModel(() => SelectedProfile, () => Result, () => settings.WorkerPath, m => Messages.Enqueue(m),
            EditConfig, Editor.ConfigFor);
        Rules = new RulesViewModel(worker, () => SelectedProfile, m => Messages.Enqueue(m),
            (file, line) => Shell.OpenInEditor(settings.EditorCommand, file, line), Editor.ConfigFor);
        // справочник сохранён — формы конфига перестраиваются (варианты вида ресурса), несохранённое конфига остаётся
        Catalogs = new CatalogsViewModel(() => SelectedProfile, () => Editor.Config, m => Messages.Enqueue(m), () => Editor.RebuildForms(),
            () => Result, Analyzers.CatalogManifests);
        // полоса состояния: несохранённое c4gen.json, справочников и правила Lua; сохраняет всё разом (0.7.17)
        // + переименования в manual/*.c4, подтверждённые в окне «Переименовать везде»: пишутся вместе с конфигом (0.7.18)
        Unsaved = new UnsavedViewModel(new IUnsavedSource[] { Editor, Catalogs, Rules, Editor.ManualRenames }, Nav, RevealChange, RevealProblem,
            () => GenerateCommand.CanExecute(null) ? GenerateCommand.ExecuteAsync(null) : Task.CompletedTask, m => Messages.Enqueue(m));
        Unsaved.Logged += AddLog;
        // правки c4gen.json снаружи (v53): перечитан или слит — строка в журнале; спорные ключи при сохранении — окно выбора
        Editor.Logged += AddLog;
        Editor.AskMerge = AskMerge;
        Editor.AskRename = AskRename;
        // проверка ссылок (0.7.7): виды — из «Справочников» с несохранённым; вид правят — ссылки проверяются заново;
        // места ссылок — категория «Конфиг» в «Проблемах»
        Editor.KindsProvider = () => Catalogs.Kinds.Count == 0 ? Editor.Config.ResourceKinds : Catalogs.Kinds
            .Select(k => new ResourceKindDef { Id = k.Id.Trim(), Title = k.Title, Base = k.BaseKind, BuiltIn = k.BuiltIn }).ToList();
        Editor.OpenAnalyzersRequested = () => Nav.Open(NavPage.Analyzers);
        Editor.OpenCatalogsRequested = () => Nav.Open(NavPage.Catalogs);
        Editor.LinksChanged += RefreshConfigIssues;
        Editor.Changed += RefreshEnvironment;
        Catalogs.Changed += Editor.RecheckLinks;
        Analyzers.HasChanges = id => Unsaved.All.Any(c => c.Page == NavPage.Analyzers && string.Equals(c.Section, id, StringComparison.OrdinalIgnoreCase));
        // пути настроек анализаторов с любой страницы: Sonar лежит в analyzers.dotnet.settings, а правится в «Качестве» (0.7.26)
        Analyzers.UnsavedPaths = () => Unsaved.All.Where(c => c.Page is NavPage.Analyzers or NavPage.Quality).Select(c => c.Text);
        Analyzers.OpenCodeAnalysisRequested = () => RevealConfig("Качество");
        Quality.CodeAnalysisForm = Analyzers.CodeAnalysisForm;
        Unsaved.Updated += Analyzers.ShowChanges;
        IssuesView = CollectionViewSource.GetDefaultView(Issues);
        Nav.Opened += OnPageOpened;
        // плитки «Сводки» → «Модель › Связи» с фильтром «только догадки» или без него
        Nav.ModelViewRequested += (_, inferred) =>
        {
            if (inferred is { } only) OnlyInferred = only;
        };
        IssuesView.Filter = o => o is IssueItem i && (SelectedCategory is null || SelectedCategory.Name == "Все" || i.Category == SelectedCategory.Name);

        SelectedProfile = Profiles.FirstOrDefault(p => p.Name == settings.LastProfile) ?? Profiles.FirstOrDefault();
        foreach (var notice in settings.Notices) Messages.Enqueue(notice);
    }

    public ConfigEditorViewModel Editor { get; } = new();

    /// <summary>Левая панель и переходы между разделами (0.7.19).</summary>
    public NavigationViewModel Nav { get; } = new();
    public PreviewViewModel Preview { get; }
    public ChangesViewModel Changes { get; }
    public QualityViewModel Quality { get; }
    public AnalyzersViewModel Analyzers { get; }
    public RulesViewModel Rules { get; }
    public CatalogsViewModel Catalogs { get; }

    /// <summary>Полоса состояния: несохранённое со всех разделов, «Что изменится», «Сохранить», «Сохранить и сгенерировать».</summary>
    public UnsavedViewModel Unsaved { get; }
    public SnackbarMessageQueue Messages { get; } = new(TimeSpan.FromSeconds(4));

    // ================================================================== профили

    public ObservableCollection<Profile> Profiles { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProfile))]
    [NotifyCanExecuteChangedFor(nameof(GenerateCommand), nameof(CheckCommand), nameof(RebuildCommand), nameof(ScaffoldCommand))]
    private Profile? selectedProfile;

    public bool HasProfile => SelectedProfile is not null;

    /// <summary>
    /// Выбор профиля в окне (список и выпадающий список): с несохранённым — «Сохранить / Не сохранять / Отмена»; «Отмена»
    /// оставляет текущий профиль (0.7.17).
    /// </summary>
    public Profile? ChosenProfile
    {
        get => SelectedProfile;
        set
        {
            if (value == SelectedProfile) return;
            if (value is not null && SelectedProfile is not null && !Unsaved.Confirm("сменить профиль"))
            {
                // список уже показывает новый выбор — вернуть после обработки ввода
                Application.Current?.Dispatcher.InvokeAsync(() => OnPropertyChanged(nameof(ChosenProfile)));
                return;
            }
            SelectedProfile = value;
        }
    }

    public string WorkerPath
    {
        get => settings.WorkerPath ?? "";
        set
        {
            settings.WorkerPath = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            ProfileStore.Save(settings);
        }
    }

    /// <summary>Эксперимент: модель через анализатор c4gen-dotnet по протоколу v1 (результат должен совпадать с обычным).</summary>
    public bool UseAnalyzers
    {
        get => settings.UseAnalyzers;
        set
        {
            settings.UseAnalyzers = value;
            WorkerClient.Analyzers = value ? "process" : null;
            ProfileStore.Save(settings);
        }
    }

    public string EditorCommand
    {
        get => settings.EditorCommand;
        set
        {
            settings.EditorCommand = value;
            ProfileStore.Save(settings);
        }
    }

    public string LikeC4Command
    {
        get => settings.LikeC4Command;
        set
        {
            settings.LikeC4Command = value?.Trim() ?? "";
            ProfileStore.Save(settings);
        }
    }

    public string LikeC4Version
    {
        get => settings.LikeC4Version;
        set
        {
            settings.LikeC4Version = string.IsNullOrWhiteSpace(value) ? "latest" : value.Trim();
            ProfileStore.Save(settings);
        }
    }

    /// <summary>Установленный LikeC4 — для строки в настройках.</summary>
    public string LikeC4Installed => LikeC4Runtime.InstalledVersion is { } v
        ? $"Установлен LikeC4 {v} · {LikeC4Runtime.Folder}"
        : "LikeC4 ещё не установлен — поставится при первом открытии «Схемы».";

    partial void OnSelectedProfileChanged(Profile? value)
    {
        customEnvironment = !string.IsNullOrWhiteSpace(value?.Environment);
        OnPropertyChanged(nameof(EnvironmentMode));
        OnPropertyChanged(nameof(CustomEnvironment));
        OnPropertyChanged(nameof(IsCustomEnvironment));
        RefreshEnvironment();
        settings.LastProfile = value?.Name;
        ProfileStore.Save(settings);
        ClearResults();
        Nav.Update(HasProfile, HasResult);
        Rules?.TestAllCommand.NotifyCanExecuteChanged();
        Rules?.TestFileCommand.NotifyCanExecuteChanged();
        if (value is null) return;
        Editor.Load(value.EffectiveConfigPath, () => value.RootDirectory, () => value.OutputDir);
        Rules?.Reset();
        Catalogs?.Refresh();
        OnPropertyChanged(nameof(ChosenProfile));
        OnPropertyChanged(nameof(ProfileName));
        OnPropertyChanged(nameof(ProfileRoot));
        OnPropertyChanged(nameof(ProfileConfig));
        OnPropertyChanged(nameof(ProfileOutput));
    }

    // Поля профиля — через VM, чтобы сохранять сразу и перезагружать конфиг при смене пути.
    public string ProfileName
    {
        get => SelectedProfile?.Name ?? "";
        set => UpdateProfile(p => p.Name = string.IsNullOrWhiteSpace(value) ? p.Name : value.Trim(), reloadConfig: false);
    }

    public string ProfileRoot
    {
        get => SelectedProfile?.Root ?? "";
        set
        {
            var root = value.Trim();
            UpdateProfile(p => p.Root = root, reloadConfig: true);
        }
    }

    public string ProfileConfig
    {
        get => SelectedProfile?.ConfigPath ?? "";
        set => UpdateProfile(p => p.ConfigPath = string.IsNullOrWhiteSpace(value) ? null : value.Trim(), reloadConfig: true);
    }

    private bool customEnvironment;
    public bool IsCustomEnvironment => customEnvironment;
    public int EnvironmentMode
    {
        get => customEnvironment ? 2 : SelectedProfile?.Environment is null ? 0 : 1;
        set
        {
            if (value is < 0 or > 2 || value == EnvironmentMode || SelectedProfile is null) return;
            customEnvironment = value == 2;
            if (!customEnvironment) SetEnvironment(value == 0 ? null : "");
            OnPropertyChanged(nameof(EnvironmentMode));
            OnPropertyChanged(nameof(IsCustomEnvironment));
            OnPropertyChanged(nameof(CustomEnvironment));
        }
    }

    public string CustomEnvironment
    {
        get => SelectedProfile?.Environment ?? "";
        set
        {
            if (!customEnvironment || value == SelectedProfile?.Environment) return;
            SetEnvironment(value.Trim());
            OnPropertyChanged(nameof(CustomEnvironment));
        }
    }

    private void SetEnvironment(string? value)
    {
        if (SelectedProfile is not { } profile || profile.Environment == value) return;
        profile.Environment = value;
        ProfileStore.Save(settings);
        RefreshEnvironment();
    }

    public string EnvironmentName =>
        (SelectedProfile?.Environment ?? Editor.SavedEnvironment) is { } name && !string.IsNullOrWhiteSpace(name)
            ? name : "Без приоритета";
    public string EnvironmentSource => SelectedProfile?.Environment is not null ? "профиль"
        : string.IsNullOrWhiteSpace(Editor.SavedEnvironment) ? "по умолчанию" : "конфиг";
    public string EnvironmentHint => $"Окружение: {EnvironmentName} · {EnvironmentSource}. Изменить в профиле";

    private void RefreshEnvironment()
    {
        OnPropertyChanged(nameof(EnvironmentName));
        OnPropertyChanged(nameof(EnvironmentSource));
        OnPropertyChanged(nameof(EnvironmentHint));
    }

    public string ProfileOutput
    {
        get => SelectedProfile?.OutputDir ?? "";
        set => UpdateProfile(p => p.OutputDir = string.IsNullOrWhiteSpace(value) ? null : value.Trim(), reloadConfig: false);
    }

    private void UpdateProfile(Action<Profile> change, bool reloadConfig)
    {
        if (SelectedProfile is not { } profile) return;
        change(profile);
        ProfileStore.Save(settings);
        if (reloadConfig && Unsaved.Confirm("открыть другой c4gen.json")) Editor.Load(profile.EffectiveConfigPath, () => profile.RootDirectory, () => profile.OutputDir);
        OnPropertyChanged(nameof(ProfileName));
        OnPropertyChanged(nameof(ProfileRoot));
        OnPropertyChanged(nameof(ProfileConfig));
        OnPropertyChanged(nameof(ProfileOutput));
    }

    /// <summary>Новый профиль — через мастер (папка → контуры → спорные места → генерация).</summary>
    [RelayCommand]
    private void NewProfile() => StartWizard();

    /// <summary>Добавить профиль (или выбрать существующий с тем же корнем).</summary>
    private Profile AddOrSelectProfile(string root, string? name = null)
    {
        var existing = Profiles.FirstOrDefault(p => string.Equals(Path.GetFullPath(p.Root), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (SelectedProfile != existing) SelectedProfile = existing;
            else Editor.Load(existing.EffectiveConfigPath, () => existing.RootDirectory, () => existing.OutputDir);
            return existing;
        }
        var baseName = name ?? Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
        var unique = baseName;
        for (var i = 2; Profiles.Any(p => p.Name == unique); i++) unique = $"{baseName} ({i})";
        var profile = new Profile { Name = unique, Root = root };
        settings.Profiles.Add(profile);
        Profiles.Add(profile);
        ProfileStore.Save(settings);
        SelectedProfile = profile;
        return profile;
    }

    // ================================================================== первый запуск: приветствие, мастер, справка

    internal AppSettings Settings => settings;

    /// <summary>После показа главного окна: приветствие при первом запуске (или если включено).</summary>
    public void OnStartup()
    {
        if (settings.ShowWelcome || Profiles.Count == 0) ShowWelcome();
    }

    [RelayCommand]
    public void ShowWelcome()
    {
        var window = new WelcomeWindow(new WelcomeViewModel(this)) { Owner = Application.Current.MainWindow };
        window.ShowDialog();
    }

    public void StartWizard(string? root = null)
    {
        if (IsBusy) return;
        var vm = new WizardViewModel(worker, root)
        {
            // мастер пишет c4gen.json сам: если этот файл открыт в «Настройках» с несохранённым — спросить до записи
            BeforeWrite = path => Editor.Path.Length == 0
                                  || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(Editor.Path), StringComparison.OrdinalIgnoreCase)
                                  || Unsaved.Confirm("мастер запишет c4gen.json этого профиля"),
        };
        vm.CiCopied += () =>
        {
            settings.FirstSteps.CiCopied = true;
            ProfileStore.Save(settings);
        };
        var window = new WizardWindow(vm, Navigate) { Owner = Application.Current.MainWindow };
        window.ShowDialog();
        if (vm.CreatedProfile is null) return;

        if (vm.Questions.Any(q => q.Selected?.Apply is not null)) settings.FirstSteps.QuestionsReviewed = true;
        AddOrSelectProfile(vm.CreatedProfile.Root);
        if (vm.FinalResult is not null) ShowResult(vm.FinalResult, check: false);
        switch (vm.AfterClose)
        {
            case "preview":
                PreviewCommand.Execute(null);
                break;
            case "problems":
                Nav.Open(NavPage.Problems);
                break;
        }
    }

    public void ShowHelp(string? topic) => HelpWindow.ShowTopic(topic, Navigate);

    /// <summary>
    /// Раздел конфига по названию («Элементы», «Качество», «Правила»…): ключи «Качества», «Правил» и «Анализаторов» правятся в своих
    /// разделах окна (<see cref="ConfigPlaces"/>), остальные — в «Настройках».
    /// </summary>
    public void RevealConfig(string section, string? key = null)
    {
        var page = NavigationViewModel.PageOfSection(section);
        if (page == NavPage.Settings) Editor.Reveal(section, key);
        else if (page == NavPage.Quality) Quality.ShowSettings = true;
        else if (page == NavPage.Rules) Rules.ShowSettings = true;
        Nav.Open(page);
    }

    /// <summary>F1 / «?»: справка по открытому разделу конфига или «Начало работы».</summary>
    [RelayCommand]
    private void Help() => ShowHelp(NavigationViewModel.HelpTopic(Nav.Current, Editor.SelectedSection?.Title));

    /// <summary>Ссылки из справки: c4gen:wizard, c4gen:config/&lt;раздел&gt;, http(s).</summary>
    public void Navigate(Uri uri)
    {
        if (uri.Scheme != "c4gen")
        {
            Shell.OpenUrl(uri.ToString());
            return;
        }
        var path = Uri.UnescapeDataString(uri.AbsolutePath);
        Application.Current.MainWindow?.Activate();
        if (path == "wizard") StartWizard();
        else if (path.StartsWith("config/", StringComparison.Ordinal) && HasProfile) RevealConfig(path[7..]);
    }

    [RelayCommand]
    private void DeleteProfile()
    {
        if (SelectedProfile is not { } profile) return;
        if (MessageBox.Show($"Удалить профиль «{profile.Name}»? Файлы проекта и конфиг не трогаются.", "c4gen",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!Unsaved.Confirm("убрать профиль")) return;
        settings.Profiles.Remove(profile);
        Profiles.Remove(profile);
        ProfileStore.Save(settings);
        SelectedProfile = Profiles.FirstOrDefault();
    }

    [RelayCommand]
    private void BrowseRoot()
    {
        var dialog = new OpenFolderDialog { Title = "Папка профиля" };
        if (dialog.ShowDialog() == true) ProfileRoot = dialog.FolderName;
    }

    [RelayCommand]
    private void BrowseConfig()
    {
        var dialog = new OpenFileDialog { Title = "c4gen.json", Filter = "c4gen config|*.json;*.jsonc|Все файлы|*.*", CheckFileExists = false };
        if (dialog.ShowDialog() == true) ProfileConfig = dialog.FileName;
    }

    [RelayCommand]
    private void BrowseOutput()
    {
        var dialog = new OpenFolderDialog { Title = "Папка LikeC4-модели" };
        if (dialog.ShowDialog() == true) ProfileOutput = dialog.FolderName;
    }

    [RelayCommand]
    private void BrowseWorker()
    {
        var dialog = new OpenFileDialog { Title = "c4gen.exe или c4gen.dll", Filter = "c4gen|c4gen.exe;c4gen.dll|Все файлы|*.*" };
        if (dialog.ShowDialog() == true)
        {
            WorkerPath = dialog.FileName;
            OnPropertyChanged(nameof(WorkerPath));
        }
    }

    // ================================================================== разделы и состояние

    /// <summary>Раздел открыт: «Схема» — поднять сервер LikeC4, «Изменения» — перечитать снимки, остальные — перечитать своё.</summary>
    private void OnPageOpened(NavPage page)
    {
        if (page == NavPage.Schema) _ = Preview.EnsureStartedAsync();
        if (page == NavPage.Changes) _ = Changes.LoadCommand.ExecuteAsync(null);
        if (page == NavPage.Analyzers) _ = Analyzers.RefreshCommand.ExecuteAsync(null);
        if (page == NavPage.Rules) Rules.Refresh();
        // справочник с несохранённым не перечитывается — правки ждут полосы
        if (page == NavPage.Catalogs && !Catalogs.IsDirty) Catalogs.Refresh();
    }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(GenerateCommand), nameof(CheckCommand), nameof(RebuildCommand), nameof(ScaffoldCommand), nameof(CancelCommand))]
    private bool isBusy;

    [ObservableProperty]
    private double progressValue;

    [ObservableProperty]
    private double progressMax = 1;

    [ObservableProperty]
    private bool isIndeterminate;

    [ObservableProperty]
    private string status = "Готово";

    public ObservableCollection<string> Log { get; } = [];

    public void AddLog(string line)
    {
        Log.Add($"{DateTime.Now:HH:mm:ss}  {line}");
        while (Log.Count > 2000) Log.RemoveAt(0);
    }

    // ================================================================== запуск

    private bool CanRun() => SelectedProfile is not null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task GenerateAsync() => RunGenerateAsync(check: false, noCache: false);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task CheckAsync() => RunGenerateAsync(check: true, noCache: false);

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task RebuildAsync() => RunGenerateAsync(check: false, noCache: true);

    /// <summary>Правка конфига из другой вкладки — через редактор «Настроек».</summary>
    private ConfigEditResult EditConfig(Action<C4GenConfig> change) =>
        SelectedProfile is { } p
            ? Editor.ApplyExternal(p.EffectiveConfigPath, change)
            : new ConfigEditResult(ConfigEditKind.Refused, "профиль не выбран.");

    [RelayCommand(CanExecute = nameof(IsBusy))]
    private void Cancel() => runCts?.Cancel();

    /// <summary>
    /// Worker читает конфиг и справочники с диска: несохранённое сохраняется без вопроса — полоса состояния показывает, что
    /// запишется (0.7.17). Не сохранилось (сырой JSON не читается, плохой id вида) — запуска нет.
    /// </summary>
    private bool PrepareConfig() => Unsaved.SaveAll();

    private async Task RunAsync(string title, Func<IProgress<WorkerProgress>, CancellationToken, Task> action)
    {
        if (!PrepareConfig()) return;
        runCts = new CancellationTokenSource();
        IsBusy = true;
        IsIndeterminate = true;
        ProgressValue = 0;
        Status = title + "…";
        AddLog($"— {title}: {SelectedProfile!.Root}");
        var progress = new Progress<WorkerProgress>(p =>
        {
            IsIndeterminate = p.Total == 0;
            if (p.Total > 0)
            {
                ProgressMax = p.Total;
                ProgressValue = p.Current;
            }
            Status = $"{StageName(p.Stage)}: {p.Message}";
            if (p.Stage != "Analyze" || p.Current == p.Total) AddLog(Status);
        });

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await action(progress, runCts.Token);
            Status = $"{title}: готово за {stopwatch.Elapsed.TotalSeconds:0.0} с";
        }
        catch (OperationCanceledException)
        {
            Status = "Отменено";
        }
        catch (Exception ex)
        {
            Status = "Ошибка: " + ex.Message;
            Messages.Enqueue(ex.Message);
        }
        finally
        {
            AddLog(Status);
            IsBusy = false;
            IsIndeterminate = false;
            runCts.Dispose();
            runCts = null;
        }
    }

    private static string StageName(string stage) => stage switch
    {
        "Discover" => "Поиск",
        "Analyze" => "Разбор",
        "Resolve" => "Связи",
        "Emit" => "Запись",
        "Done" => "Готово",
        _ => stage,
    };

    private Task RunGenerateAsync(bool check, bool noCache) =>
        RunAsync(check ? "Проверка" : noCache ? "Генерация без кэша" : "Генерация", async (progress, ct) =>
        {
            var result = await worker.GenerateAsync(SelectedProfile!, check, noCache, progress, ct);
            ShowResult(result, check);
        });

    // ================================================================== результат

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasResult))]
    private GenerateResult? result;

    public bool HasResult => Result is not null;

    partial void OnResultChanged(GenerateResult? value) => Nav.Update(HasProfile, HasResult);

    /// <summary>Плитка «Сводки» → вкладка «Модели».</summary>
    private IRelayCommand OpenModel(ModelView view, bool? onlyInferred) => new RelayCommand(() => Nav.OpenModel(view, onlyInferred));

    [ObservableProperty]
    private ModelSummary? summary;

    public ObservableCollection<IssueItem> Issues { get; } = [];
    public ICollectionView IssuesView { get; }
    public ObservableCollection<IssueCategory> Categories { get; } = [];
    public ObservableCollection<ResultTile> Tiles { get; } = [];

    [ObservableProperty]
    private IssueCategory? selectedCategory;

    partial void OnSelectedCategoryChanged(IssueCategory? value) => IssuesView.Refresh();
    public ObservableCollection<RelationDto> Relations { get; } = [];
    public ObservableCollection<ElementDto> Elements { get; } = [];
    public ICollectionView RelationsView { get; }
    public ICollectionView ElementsView { get; }

    [ObservableProperty]
    private string filter = "";

    [ObservableProperty]
    private bool onlyInferred;

    [ObservableProperty]
    private RelationDto? selectedRelation;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedGateway))]
    private ElementDto? selectedElement;

    public Tools.C4Gen.Desktop.Editor.GatewayDetails? SelectedGateway => Editor.GatewayFor(SelectedElement?.Fqn);

    [ObservableProperty]
    private string explanation = "";

    partial void OnFilterChanged(string value)
    {
        RelationsView.Refresh();
        ElementsView.Refresh();
    }

    partial void OnOnlyInferredChanged(bool value) => RelationsView.Refresh();

    private bool FilterText(string text) =>
        string.IsNullOrWhiteSpace(Filter)
        || Filter.Split(' ', StringSplitOptions.RemoveEmptyEntries).All(w => text.Contains(w, StringComparison.OrdinalIgnoreCase));

    private bool FilterRelation(object o) =>
        o is RelationDto r && (!OnlyInferred || r.Inferred) && FilterText($"{r.Source} {r.Target} {r.KindText} {r.Title} {r.Technology}");

    private void ClearResults()
    {
        Result = null;
        Summary = null;
        Issues.Clear();
        Relations.Clear();
        Elements.Clear();
        Scaffold = null;
        RegistryNews = null;
        RegistryNewsHidden = false;
        registryNewsIssue = null;
        Nav.Item(NavPage.Problems).Badge = null;
        Explanation = "";
        Categories.Clear();
        Tiles.Clear();
        Quality.Clear();
    }

    private void ShowResult(GenerateResult r, bool check)
    {
        ClearResults();
        Result = r;
        foreach (var relation in r.Relations.OrderBy(x => x.Source).ThenBy(x => x.Target)) Relations.Add(relation);
        Preview.SetModel(r.OutputDir, changed: !check);
        if (Editor.SelectedSection?.Nodes is [Tools.C4Gen.Desktop.Editor.ViewsNode views]) views.Attach(r, Preview.Views);
        Quality.Show(r.Quality);
        if (Nav.Current == NavPage.Changes) _ = Changes.LoadCommand.ExecuteAsync(null);
        if (Nav.Current == NavPage.Analyzers) _ = Analyzers.RefreshCommand.ExecuteAsync(null);
        foreach (var element in r.Elements.OrderBy(x => x.Fqn)) Elements.Add(element);
        foreach (var issue in IssueBuilder.Build(r, Editor, m =>
                 {
                     Messages.Enqueue(m);
                     settings.FirstSteps.QuestionsReviewed = true;
                     ProfileStore.Save(settings);
                 }))
            Issues.Add(issue);

        Summary = new ModelSummary(r, check);

        // «найдено N новых» — плашка на «Сводке» и категория «Реестр» в «Проблемах»: реестр пополняется по выбору, без автозаписи
        RegistryNews = r.Registry is { New.Count: > 0 } registry ? registry : null;
        if (HasRegistryNews)
        {
            registryNewsIssue = new IssueItem
            {
                Category = "Реестр", Icon = "PlaylistPlus",
                Title = RegistryNewsText,
                Detail = "Элементы модели, которых нет в реестре «Элементы». Добавленные записи закрепляют id и название; сохранение — как обычно.",
            };
            registryNewsIssue.Actions.Add(new IssueAction("Посмотреть и добавить…", ShowRegistryNewsCommand));
            Issues.Add(registryNewsIssue);
        }

        AppendConfigIssues();
        RebuildCategories(selectFirst: true);

        // плитки — ссылки: проблемы → «Проблемы», связи и догадки → «Модель › Связи», контейнеры и базы → «Модель › Элементы»
        Tiles.Add(new ResultTile(Issues.Count.ToString(), "Проблемы", new RelayCommand(() => Nav.Open(NavPage.Problems))));
        Tiles.Add(new ResultTile(r.Elements.Count(e => e.Kind == "container").ToString(), "Контейнеры", OpenModel(ModelView.Elements, null)));
        Tiles.Add(new ResultTile(r.Relations.Count.ToString(), "Связи", OpenModel(ModelView.Relations, false)));
        Tiles.Add(new ResultTile(r.Relations.Count(x => x.Inferred).ToString(), "По догадке", OpenModel(ModelView.Relations, true)));
        Tiles.Add(new ResultTile(r.Elements.Count(e => e.Kind == "database").ToString(), "Базы данных", OpenModel(ModelView.Elements, null)));
        Tiles.Add(new ResultTile($"{r.CacheHits} / {r.CacheHits + r.CacheMisses}", "Проекты из кэша"));

        // после генерации: есть что решать — «Проблемы», иначе «Модель › Сводка» (новое для реестра видно плашкой на «Сводке»)
        if (Issues.Any(i => i.HasActions && i != registryNewsIssue && i.Category != ConfigCategory)) Nav.Open(NavPage.Problems);
        else Nav.OpenModel(ModelView.Summary);
        // статусы в таблице «Элементы» (не в режиме проверки: тогда registry-state.json не пишется)
        if (!check)
        {
            Editor.ShowRegistryState(r.Registry, r.OutputDir);
            OnPropertyChanged(nameof(SelectedGateway));
        }
    }

    // ================================================================== проблемы конфига (0.7.7)

    private const string ConfigCategory = "Конфиг";

    /// <summary>Места со ссылками в c4gen.json — пункты категории «Конфиг»; действие ведёт к полю в «Настройках».</summary>
    private void AppendConfigIssues()
    {
        foreach (var old in Issues.Where(i => i.Category == ConfigCategory).ToList()) Issues.Remove(old);
        foreach (var problem in Editor.LinkProblems)
        {
            var item = new IssueItem
            {
                Category = ConfigCategory,
                Icon = problem.Level == Tools.C4Gen.Config.ConfigLevel.Error ? "AlertCircleOutline" : "AlertOutline",
                Title = $"{problem.Place}: {problem.Message}",
                Detail = problem.Hint,
            };
            var target = Editor.TargetOf(problem);
            if (target.Section is { } section)
                item.Actions.Add(new IssueAction("Перейти к полю", new RelayCommand(() => RevealConfig(section, target.Key))));
            Issues.Add(item);
        }
    }

    /// <summary>Ссылки изменились: пункты категории «Конфиг» и счётчики категорий пересчитываются.</summary>
    private void RefreshConfigIssues()
    {
        AppendConfigIssues();
        RebuildCategories(selectFirst: false);
    }

    private void RebuildCategories(bool selectFirst)
    {
        var selected = selectFirst ? null : SelectedCategory?.Name;
        Categories.Clear();
        Categories.Add(new IssueCategory("Все", Issues.Count));
        foreach (var group in Issues.GroupBy(i => i.Category)) Categories.Add(new IssueCategory(group.Key, group.Count()));
        SelectedCategory = Categories.FirstOrDefault(c => c.Name == selected) ?? Categories[0];
        Nav.Item(NavPage.Problems).Badge = Issues.Count == 0 ? null : Issues.Count.ToString();
    }

    /// <summary>«Показать» у итога проверки в полосе: к полю первого места ссылок, иначе в раздел источника.</summary>
    private void RevealProblem(UnsavedProblem problem)
    {
        if (problem.Page == NavPage.Settings && problem.Section is { } section) RevealConfig(section, problem.Key);
        else Nav.Open(problem.Page);
    }

    // ================================================================== scaffold

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasScaffold))]
    private ScaffoldResult? scaffold;

    public bool HasScaffold => Scaffold is not null;

    public string ScaffoldText
    {
        get
        {
            if (Scaffold is null) return "";
            var lines = new List<string>();
            if (Scaffold.Changes.Count == 0) lines.Add("Конфиг уже содержит всё найденное.");
            lines.AddRange(Scaffold.Changes.Select(c => "+ " + c));
            if (Scaffold.Notes.Count > 0)
            {
                lines.Add("");
                lines.Add("Стоит проверить руками:");
                lines.AddRange(Scaffold.Notes.Select(n => "• " + n));
            }
            return string.Join(Environment.NewLine, lines);
        }
    }

    partial void OnScaffoldChanged(ScaffoldResult? value) => OnPropertyChanged(nameof(ScaffoldText));

    [RelayCommand(CanExecute = nameof(CanRun))]
    private Task ScaffoldAsync() =>
        RunAsync("Обратная генерация конфига", async (progress, ct) =>
        {
            Scaffold = await worker.ScaffoldAsync(SelectedProfile!, progress, ct);
            Nav.Open(NavPage.Settings);
        });

    /// <summary>Предложение уже слито с конфигом на диске — подставляем в редактор (без сохранения).</summary>
    [RelayCommand]
    private void ApplyScaffold()
    {
        if (Scaffold?.Proposed is null) return;
        if (Editor.IsDirty && MessageBox.Show("В редакторе есть несохранённые правки — они будут заменены предложением. Продолжить?", "c4gen",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var config = JsonSerializer.Deserialize<C4GenConfig>(Scaffold.Proposed.ToJsonString(), C4GenConfig.JsonOptions) ?? new C4GenConfig();
        config.Normalize(Path.GetDirectoryName(Editor.Path) ?? "");
        Editor.Replace(config);
        Scaffold = null;
        Messages.Enqueue("Предложение подставлено в конфиг — проверьте разделы и сохраните.");
    }

    [RelayCommand]
    private void DismissScaffold() => Scaffold = null;

    // ================================================================== реестр: найдено N новых

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRegistryNews), nameof(RegistryNewsText))]
    private Tools.C4Gen.Engine.RegistryState? registryNews;

    public bool HasRegistryNews => RegistryNews is { New.Count: > 0 };

    public string RegistryNewsText
    {
        get
        {
            if (RegistryNews is not { } state) return "";
            var text = $"Найдено новых элементов: {state.New.Count} — их нет в реестре «Элементы».";
            return state.MissingCount > 0 ? text + $" Не найдено записей реестра: {state.MissingCount}." : text;
        }
    }

    /// <summary>Окно предпросмотра с флажками → выбранные записи в конфиг редактора (сохранение — как обычно).</summary>
    [RelayCommand]
    private void ShowRegistryNews()
    {
        if (RegistryNews is not { } state) return;
        var vm = new RegistryNewViewModel(state.New);
        var window = new RegistryNewWindow(vm) { Owner = Application.Current.MainWindow };
        if (window.ShowDialog() != true) return;
        var chosen = vm.Chosen;
        if (chosen.Count == 0) return;
        var changes = new List<string>();
        var added = 0;
        Editor.Apply(c => added = Tools.C4Gen.Engine.RegistryState.Apply(c, chosen, changes), "Элементы");
        foreach (var change in changes) AddLog("+ " + change);
        var left = state.New.Where(n => !chosen.Contains(n.Entry)).ToList();
        RegistryNews = left.Count > 0 ? new Tools.C4Gen.Engine.RegistryState { Time = state.Time, Entries = state.Entries, New = left } : null;
        RevealConfig("Элементы");
        Messages.Enqueue(added > 0
            ? $"В реестр добавлено записей: {added}. Проверьте раздел «Элементы» и сохраните конфиг."
            : "Все выбранные элементы уже есть в реестре.");
    }

    /// <summary>«Скрыть» на «Сводке»: плашка уходит, пункт «Реестр» в «Проблемах» остаётся до следующей генерации.</summary>
    [RelayCommand]
    private void DismissRegistryNews() => RegistryNewsHidden = true;

    /// <summary>Пункт «Реестр» в «Проблемах» — отмечается решённым, когда всё найденное разобрано.</summary>
    private IssueItem? registryNewsIssue;

    /// <summary>Плашка «Найдено N новых» скрыта до следующей генерации.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowRegistryNewsBanner))]
    private bool registryNewsHidden;

    public bool ShowRegistryNewsBanner => HasRegistryNews && !RegistryNewsHidden;

    partial void OnRegistryNewsChanged(Tools.C4Gen.Engine.RegistryState? value)
    {
        OnPropertyChanged(nameof(ShowRegistryNewsBanner));
        if (value is null && registryNewsIssue is not null) registryNewsIssue.IsResolved = true;
    }

    // ================================================================== c4gen.json не в формате: замена по подсказкам

    /// <summary>
    /// «Заменить по подсказкам…» на плашке «Настроек» (0.7.29): окно «было → станет» по каждому месту с заменой; отмеченные
    /// меняются в тексте конфига редактора (один писатель c4gen.json), сохранение — как обычно.
    /// </summary>
    [RelayCommand]
    private void FixConfigFormat()
    {
        var check = Editor.RecheckFormat();
        if (check.Fixable == 0)
        {
            Messages.Enqueue(check.Ok ? "c4gen.json в формате c4gen — переключитесь на формы." : "Замен по подсказкам нет — поправьте места в JSON.");
            return;
        }
        var vm = new ConfigFixViewModel(check);
        var window = new ConfigFixWindow(vm) { Owner = Application.Current.MainWindow };
        if (window.ShowDialog() != true) return;
        var chosen = vm.Chosen;
        if (chosen.Count == 0) return;
        var (applied, left) = Editor.ApplyFormatFixes(chosen);
        foreach (var problem in chosen) AddLog($"c4gen.json {problem.Place}: {problem.Fix!.Before} → {problem.Fix.After}");
        Nav.Open(NavPage.Settings);
        Messages.Enqueue(left == 0
            ? $"Заменено мест: {applied}. Конфиг читается — проверьте формы и сохраните (Ctrl+S)."
            : $"Заменено мест: {applied}, осталось {left} — список на плашке; поправьте в JSON и сохраните.");
    }

    // ================================================================== переходы

    [RelayCommand]
    private void OpenOutput()
    {
        if (Result is not null) Shell.OpenFolder(Result.OutputDir);
    }

    [RelayCommand]
    private void OpenReport()
    {
        if (Result is not null) Shell.OpenFile(Path.Combine(Result.OutputDir, "c4gen-report.md"));
    }

    [RelayCommand]
    private void OpenConfigFile()
    {
        if (File.Exists(Editor.Path)) Shell.OpenInEditor(settings.EditorCommand, Editor.Path, 1);
    }

    /// <summary>«Предпросмотр» — вкладка «Схема»: LikeC4 внутри окна.</summary>
    [RelayCommand]
    private async Task PreviewAsync()
    {
        if (Result is null) return;
        Nav.Open(NavPage.Schema);
        await Preview.EnsureStartedAsync();
    }

    /// <summary>Тепловая карта качества (_quality/heatmap.c4) в предпросмотре.</summary>
    [RelayCommand]
    private async Task OpenHeatmapAsync()
    {
        if (Result is null) return;
        Nav.Open(NavPage.Schema);
        await Preview.ShowViewAsync("quality_containers", "quality_landscape");
    }

    /// <summary>Доказательство связи «путь:строка — что» → файл в редакторе.</summary>
    [RelayCommand]
    private void OpenEvidence(string? evidence)
    {
        if (Result is null || string.IsNullOrWhiteSpace(evidence)) return;
        var match = EvidencePath.Match(evidence);
        if (!match.Success) return;
        var file = match.Groups["file"].Value;
        if (EvidenceFiles.Resolve(Path.IsPathRooted(file) ? file : Path.Combine(Result.RootDir, file)) is not { } full)
        {
            Messages.Enqueue($"Файл не найден: {file}");
            return;
        }
        var line = int.TryParse(match.Groups["line"].Value, out var l) ? l : 1;
        Shell.OpenInEditor(settings.EditorCommand, full, line);
    }

    /// <summary>Файл относительно корня репозитория (как в находках качества) → редактор на строке.</summary>
    private void OpenRelative(string file, int line)
    {
        var root = Result?.RootDir ?? SelectedProfile?.RootDirectory ?? "";
        if (EvidenceFiles.Resolve(Path.IsPathRooted(file) ? file : Path.Combine(root, file)) is not { } full)
        {
            Messages.Enqueue($"Файл не найден: {file}");
            return;
        }
        Shell.OpenInEditor(settings.EditorCommand, full, Math.Max(line, 1));
    }

    [RelayCommand]
    private async Task ExplainAsync(ElementDto? element)
    {
        element ??= SelectedElement;
        if (element is null || SelectedProfile is null || IsBusy) return;
        Explanation = "…";
        try
        {
            Explanation = await worker.ExplainAsync(SelectedProfile, element.Fqn, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Explanation = ex.Message;
        }
    }

    [RelayCommand]
    private void OpenElementFolder(ElementDto? element)
    {
        element ??= SelectedElement;
        if (element?.Path is { } path) Shell.OpenFolder(File.Exists(path) ? Path.GetDirectoryName(path)! : path);
    }

    // ================================================================== закрытие

    /// <summary>Есть несохранённое — «Сохранить / Не сохранять / Отмена»; false — остаться.</summary>
    public bool ConfirmDiscard(string what = "закрыть окно") => Unsaved.Confirm(what);

    /// <summary>Строка «Что изменится» → раздел, запись или строка, к которой она относится.</summary>
    private void RevealChange(UnsavedChange change)
    {
        switch (change.Page)
        {
            case NavPage.Settings when change.Section is { } section:
                RevealConfig(section, change.Key);
                break;
            case NavPage.Quality:
                RevealConfig("Качество");
                break;
            case NavPage.Rules when change.Key is { } file && file.EndsWith(".lua", StringComparison.OrdinalIgnoreCase):
                Rules.ShowSettings = false;
                Nav.Open(NavPage.Rules);
                Rules.EditorTab = 0;
                break;
            case NavPage.Rules when change.Key is { } structure && structure.EndsWith(".tpl", StringComparison.OrdinalIgnoreCase):
                Rules.ShowSettings = false;
                Nav.Open(NavPage.Rules);
                Rules.EditorTab = 1;
                break;
            case NavPage.Rules:
                RevealConfig("Правила");
                break;
            case NavPage.Analyzers:
                Nav.Open(NavPage.Analyzers);
                if (change.Section is { } id && Analyzers.Analyzers.FirstOrDefault(a => string.Equals(a.Id, id, StringComparison.OrdinalIgnoreCase)) is { } row)
                    Analyzers.SelectedAnalyzer = row;
                break;
            case NavPage.Catalogs:
                Nav.Open(NavPage.Catalogs);
                Catalogs.Reveal(change.File, change.Key);
                break;
            default:
                Nav.Open(change.Page);
                break;
        }
        Unsaved.ShowDetails = false;
    }

    /// <summary>Вопрос о правках c4gen.json снаружи: спорные ключи с выбором «моё / снаружи» или выбор без ключей.</summary>
    private static MergeChoice AskMerge(ConfigMergeViewModel vm)
    {
        var window = new ConfigMergeWindow(vm) { Owner = Application.Current.MainWindow };
        window.ShowDialog();
        return vm.Choice;
    }

    /// <summary>Смена id записи или системы, на которую ссылаются: «переименовать везде» (true) или «только здесь» (false).</summary>
    private static bool AskRename(RenameViewModel vm)
    {
        var window = new RenameWindow(vm) { Owner = Application.Current.MainWindow };
        window.ShowDialog();
        return vm.Everywhere;
    }

    public async ValueTask DisposeAsync()
    {
        runCts?.Cancel();
        Editor.Dispose();
        Preview.Dispose();
        Rules.Dispose();
        await worker.DisposeAsync();
    }
}

public sealed record IssueCategory(string Name, int Count)
{
    public string Label => $"{Name} {Count}";
}

/// <summary>Плитка «Сводки»; с командой — ссылка в раздел, где это разбирают.</summary>
public sealed record ResultTile(string Value, string Label, IRelayCommand? Open = null)
{
    public bool IsLink => Open is not null;
}
