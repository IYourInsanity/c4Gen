using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Editor;
using Tools.C4Gen.Desktop.Services;
using Tools.C4Gen.Output;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>
/// Конфиг профиля: формы по разделам (генерируются из классов конфига) и сырой JSON.
/// Сохранение точечное (0.7.9, <see cref="ConfigFile"/>): к тексту файла применяются только изменённые ключи — комментарии,
/// порядок и вид записей остаются; новый файл — только отличия от умолчаний. Сырой JSON — это текст файла с уже
/// применёнными правками формы; сохраняется как есть.
/// Несохранённое (0.7.17) — разница по ключам (<see cref="ConfigDiff"/>) между снимком при загрузке или сохранении и текущим
/// конфигом: точки у разделов и строк, полоса состояния. Вернули значение — изменения нет.
/// Правки снаружи (v53): за файлом следит <see cref="ConfigFileWatcher"/>; несохранённого нет — файл перечитывается молча, есть —
/// плашка в полосе, а при сохранении правки сливаются по ключам (<see cref="ConfigMerge"/>), спорные ключи решает диалог.
/// </summary>
public sealed partial class ConfigEditorViewModel : ObservableObject, IUnsavedSource, IDisposable
{
    private Func<string> root = () => "";
    private Func<string?> profileOutput = () => null;

    /// <summary>Состояние реестра по последней генерации (статусы в таблице «Элементы»).</summary>
    private Tools.C4Gen.Orchestration.RunLog? lastRun;
    public GatewayDetails? GatewayFor(string? fqn) => GatewayDetails.For(lastRun, fqn);
    private Tools.C4Gen.Engine.RegistryState? registryState;

    public C4GenConfig Config { get; private set; } = C4GenConfig.Default("");

    [ObservableProperty]
    private string path = "";

    [ObservableProperty]
    private bool exists;

    /// <summary>Есть несохранённые изменения: список <see cref="Changes"/> не пуст (сразу после правки — до пересчёта).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title))]
    private bool isDirty;

    /// <summary>Снимок сохранённого конфига (то, что на диске, в виде SerializeMinimal); null — файл не прочитан.</summary>
    private JsonNode? saved;
    public string? SavedEnvironment { get; private set; }

    /// <summary>Текст сырого JSON при входе в режим JSON (или файла, который не прочитан) — правка текста видна и без смены ключей.</summary>
    private string rawAtEnter = "";

    /// <summary>Текст файла при загрузке или сохранении; null — файла нет.</summary>
    private string? savedText;

    /// <summary>
    /// Текст, к которому применяются правки формы (0.7.9): текст файла, а после правки в сыром JSON — текст редактора
    /// (комментарии из сырого JSON не теряются, когда потом правят форму). null — новый файл (пишется целиком).
    /// </summary>
    private string? workText;

    /// <summary>Последняя точечная запись (куски «до / после» для «Что изменится»); null — не считалась.</summary>
    private JsoncResult? render;

    private DispatcherTimer? recompute;

    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;

    /// <summary>Слежение за файлом (v53); создаётся при первой загрузке, перенацеливается в <see cref="Load"/>.</summary>
    private ConfigFileWatcher? watcher;

    /// <summary>Текст файла, изменённого снаружи, пока в окне есть несохранённое; null — снаружи не менялся (или удалён — <see cref="diskDeleted"/>).</summary>
    private string? diskText;

    /// <summary>Файл удалён снаружи (git, проводник), пока в окне есть несохранённое.</summary>
    private bool diskDeleted;

    /// <summary>Текст снаружи читается как конфиг (считается в <see cref="RefreshExternal"/>).</summary>
    private bool diskReadable;

    private bool reloadQueued;

    /// <summary>Идёт сохранение: события файла не считаются (своя запись, диалог слияния).</summary>
    private bool saving;

    /// <summary>Почему не сохранено, когда это не ошибка (отмена, «перечитать»).</summary>
    private string? saveNote;

    /// <summary>Слияние не записалось точечно — в полосе «Записать целиком».</summary>
    private string? mergeProblem;

    /// <summary>Выбор по спорным ключам, который уже сделан для этого набора споров (повторное сохранение не спрашивает дважды).</summary>
    private HashSet<string>? askedPaths;

    private HashSet<string>? askedTakeMine;

    /// <summary>Изменения по ключам — для точек, «Что изменится» и (И2) точечного сохранения JSONC.</summary>
    public IReadOnlyList<ConfigChange> KeyChanges { get; private set; } = [];

    public IReadOnlyList<UnsavedChange> Changes { get; private set; } = [];

    public IReadOnlyList<UnsavedProblem> Problems { get; private set; } = [];

    public string FileName => Path.Length > 0 ? System.IO.Path.GetFileName(Path) : "c4gen.json";

    public event Action? Changed;

    /// <summary>Что случилось с файлом сам по себе (перечитан после правки снаружи, слит): строка журнала.</summary>
    public event Action<string>? Logged;

    /// <summary>Как показывается вопрос о правках снаружи при сохранении; по умолчанию — «Отмена» (окно подключает <c>MainViewModel</c>).</summary>
    public Func<ConfigMergeViewModel, MergeChoice> AskMerge { get; set; } = _ => MergeChoice.Cancel;

    /// <summary>
    /// Как показывается вопрос «На запись ссылаются: N мест — переименовать везде / только здесь» (0.7.18); true — «везде».
    /// По умолчанию — «только здесь» (окно подключает <c>MainViewModel</c>).
    /// </summary>
    public Func<RenameViewModel, bool> AskRename { get; set; } = _ => false;

    private ManualRenameSource? manualRenames;

    /// <summary>
    /// Переименования в <c>manual/*.c4</c>, ждущие сохранения (0.7.18): ещё один источник полосы состояния — файлы пишутся вместе с
    /// c4gen.json, отмена в полосе отменяет и их. Очередь относится к открытому конфигу и снимается, когда он загружается заново.
    /// </summary>
    public ManualRenameSource ManualRenames => manualRenames ??= new ManualRenameSource(OutputDirectory);

    /// <summary>«c4gen.json изменён снаружи: 2 ключа»; null — снаружи не менялся (<see cref="IUnsavedSource.ExternalNote"/>).</summary>
    public string? ExternalNote { get; private set; }

    /// <summary>Что изменили снаружи — строки группы «Изменено снаружи».</summary>
    public IReadOnlyList<UnsavedChange> ExternalChanges { get; private set; } = [];

    /// <summary>Разделы формы «Настроек» — без ключей, которые правятся в «Качестве», «Правилах» и «Анализаторах» (0.7.19).</summary>
    [ObservableProperty]
    private IReadOnlyList<SectionNode> sections = [];

    /// <summary>Форма ключей quality — подвкладка «Настройки» раздела «Качество».</summary>
    [ObservableProperty]
    private SectionNode? qualitySection;

    /// <summary>Форма ключей rules — подвкладка «Настройки» раздела «Правила».</summary>
    [ObservableProperty]
    private SectionNode? rulesSection;

    /// <summary>Форма detectAnalyzers — в разделе «Анализаторы».</summary>
    [ObservableProperty]
    private SectionNode? analyzersSection;

    /// <summary>
    /// Формы «Качества», «Правил», «Анализаторов» доступны: «Настройки» не в режиме сырого JSON (конфиг не прочитан или открыт текстом —
    /// правка формой разошлась бы с текстом).
    /// </summary>
    public bool HasForms => !IsRawMode;

    [ObservableProperty]
    private SectionNode? selectedSection;

    /// <summary>Режим «сырой JSON» вместо форм.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasForms))]
    private bool isRawMode;

    [ObservableProperty]
    private string rawJson = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ErrorText))]
    private string? error;

    /// <summary>
    /// Конфиг не загрузился из-за формата: все места сразу (0.7.29) — плашка в «Настройках» и «Заменить по подсказкам…».
    /// null — загрузился или ошибка не в формате (файл не читается).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFormatProblems), nameof(FormatSummary), nameof(FormatProblems), nameof(CanFixFormat), nameof(ErrorText), nameof(FormatListButton))]
    private ConfigCheck? formatCheck;

    /// <summary>Список мест на плашке раскрыт.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(FormatListButton))]
    private bool showFormatList;

    public bool HasFormatProblems => FormatCheck is { Ok: false };
    public string FormatSummary => FormatCheck?.Summary() ?? "";
    public IReadOnlyList<ConfigProblem> FormatProblems => FormatCheck?.Problems ?? [];
    public bool CanFixFormat => FormatCheck is { Fixable: > 0 };
    public string FormatListButton => ShowFormatList ? "Скрыть места" : $"Показать все ({FormatProblems.Count})";

    /// <summary>Строка ошибки над формой; при плашке формата — не дублируется.</summary>
    public string? ErrorText => HasFormatProblems ? null : Error;

    /// <summary>Перейти в сыром JSON к строке (место из плашки): окно ставит туда курсор.</summary>
    public event Action<int>? RevealLineRequested;

    public string Title => (Exists ? System.IO.Path.GetFileName(Path) : "c4gen.json (новый)") + (IsDirty ? " •" : "");

    /// <summary>
    /// Над сырым JSON: в тексте уже есть правки формы (0.7.9) — что именно, показывает «Что изменится». null — правок формы нет.
    /// </summary>
    [ObservableProperty]
    private string? rawNote;

    /// <param name="outputDirectory">Папка модели из профиля (пусто — output конфига или &lt;корень&gt;/docs/c4): там registry-state.json.</param>
    public void Load(string configPath, Func<string> rootDirectory, Func<string?>? outputDirectory = null)
    {
        loading = true;
        try
        {
            LoadCore(configPath, rootDirectory, outputDirectory);
        }
        finally
        {
            loading = false;
        }
        // другой профиль или путь — следим за его файлом
        (watcher ??= new ConfigFileWatcher(OnDisk)).Watch(Path);
    }

    /// <summary>
    /// Идёт загрузка: переключение режима не разбирает сырой JSON (иначе после неудачной загрузки «Перечитать» исправленного
    /// файла разобрало бы старый текст редактора и вернулось к ошибке).
    /// </summary>
    private bool loading;

    private void LoadCore(string configPath, Func<string> rootDirectory, Func<string?>? outputDirectory)
    {
        root = rootDirectory;
        Func<string?> noOutput = () => null;
        profileOutput = outputDirectory ?? noOutput;
        lastRun = null;
        registryState = null;   // другой профиль или перечитывание — статусы из его registry-state.json
        configKeys = null;      // и подсказки путей — из его config-keys.json
        manualRenames?.Clear();   // переименования в manual относились к прежнему состоянию формы
        // новая основа: что было известно о правках снаружи и о споре — снято
        diskText = null;
        diskDeleted = false;
        mergeProblem = null;
        saveNote = null;
        askedPaths = askedTakeMine = null;
        Path = configPath;
        Exists = File.Exists(configPath);
        Error = null;
        try
        {
            // пустые записи остаются в формах: пустое обязательное поле ловит проверка ссылок (0.7.7)
            Config = Exists ? C4GenConfig.Load(configPath, keepEmpty: true) : C4GenConfig.Default(System.IO.Path.GetDirectoryName(configPath) ?? "");
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            Error = $"Конфиг не прочитан: {ex.Message}. Открыт сырой JSON — исправьте и переключитесь на формы.";
            Config = C4GenConfig.Default(System.IO.Path.GetDirectoryName(configPath) ?? "");
            RawJson = File.Exists(configPath) ? File.ReadAllText(configPath) : "";
            FormatCheck = ex is JsonException ? ConfigFormat.Check(RawJson, System.IO.Path.GetDirectoryName(configPath) ?? "") : null;
            ShowFormatList = false;
            IsRawMode = true;
            Rebuild();
            saved = null;
            SavedEnvironment = null;
            savedText = workText = Exists ? RawJson : null;
            rawAtEnter = RawJson;
            Refresh();
            return;
        }
        FormatCheck = null;
        savedText = workText = Exists ? ReadText(configPath) : null;
        IsRawMode = false;
        Rebuild();
        saved = ConfigDiff.Snapshot(Config);
        SavedEnvironment = Config.ConfiguredEnvironment();
        rawAtEnter = RawJson;
        Refresh();
    }

    /// <summary>Подменить конфиг целиком (применение scaffold, правка из отчёта) — с пометкой «не сохранено».</summary>
    public void Replace(C4GenConfig config)
    {
        Config = config;
        Rebuild();
        MarkChanged();
    }

    /// <summary>Изменить конфиг кодом (действия «исправить в конфиге») и перестроить формы.</summary>
    public void Apply(Action<C4GenConfig> change, string? section = null)
    {
        change(Config);
        Config.Normalize(Config.BaseDirectory, keepEmpty: true);
        var selected = section ?? SelectedSection?.Title;
        Rebuild();
        SelectedSection = Sections.FirstOrDefault(s => s.Title == selected) ?? SelectedSection;
        MarkChanged();
    }

    /// <summary>
    /// Правка из другой вкладки («Анализаторы», «Правила»): редактор — единственный писатель c4gen.json (0.7.21).
    /// Правка ждёт полосы состояния вместе с остальными (0.7.17: сохраняют «Сохранить», Ctrl+S и F5).
    /// Конфиг, который не прочитан (сырой JSON с ошибкой), не трогается.
    /// </summary>
    public ConfigEditResult ApplyExternal(string configPath, Action<C4GenConfig> change)
    {
        if (!IsOpen(configPath))
            return new(ConfigEditKind.Refused, "в «Настройках» открыт другой конфиг — выберите профиль заново.");
        if (IsRawMode && !TryParseRaw())
            return new(ConfigEditKind.Refused, "c4gen.json не прочитан — исправьте его в «Настройках» (сырой JSON) и повторите.");
        try
        {
            Apply(change);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return new(ConfigEditKind.Refused, ex.Message);
        }
        return new(ConfigEditKind.Pending, null);
    }

    /// <summary>Конфиг редактора для чтения другими вкладками: null — открыт другой файл или конфиг не прочитан (читать с диска).</summary>
    public C4GenConfig? ConfigFor(string configPath) => IsOpen(configPath) && !(IsRawMode && Error is not null) ? Config : null;

    private bool IsOpen(string configPath) =>
        Path.Length > 0 && configPath.Length > 0
        && string.Equals(System.IO.Path.GetFullPath(Path), System.IO.Path.GetFullPath(configPath), StringComparison.OrdinalIgnoreCase);

    private void Rebuild()
    {
        var previous = SelectedSection?.Title;
        var ctx = new EditorContext(MarkChanged, () => Config.BaseDirectory, root)
        {
            ElementIds = ElementIds,
            CreateRecord = CreateRecord,
            OpenCatalogs = () => OpenCatalogsRequested?.Invoke(),
            IdChanged = OnIdChanged,
            References = (kind, id) => ConfigLinks.References(Config, kind, id),
            OpenReference = OpenReference,
            SuggestKeys = SuggestKeysFor,
            ProbeFinds = ProbeFindsAsync,
        };
        var all = NodeFactory.BuildSections(Config, ctx);
        Sections = all.Where(x => x.Page == ConfigPlace.Settings).ToList();
        QualitySection = all.FirstOrDefault(x => x.Page == ConfigPlace.Quality);
        RulesSection = all.FirstOrDefault(x => x.Page == ConfigPlace.Rules);
        AnalyzersSection = all.FirstOrDefault(x => x.Page == ConfigPlace.Analyzers);
        SelectedSection = Sections.FirstOrDefault(s => s.Title == previous) ?? Sections.FirstOrDefault();
        lastRun ??= Tools.C4Gen.Orchestration.RunLog.Read(OutputDirectory());
        registryState ??= Tools.C4Gen.Engine.RegistryState.Read(OutputDirectory());
        ApplyRegistryState();
        ApplyDots();
        // конфиг не прочитан: в сыром JSON — текст файла, его не подменять умолчаниями (иначе «Сохранить» затрёт файл);
        // прочитан — текст файла с правками формы (комментарии остаются)
        if (IsRawMode && Error is null) RawJson = RenderText();
    }

    private void MarkChanged()
    {
        IsDirty = true;
        Error = null;
        ScheduleRefresh();
    }

    /// <summary>Формы перестроить с новыми вариантами (сохранили справочник видов) — несохранённое остаётся.</summary>
    public void RebuildForms()
    {
        if (IsRawMode) return;
        Rebuild();
        ScheduleRefresh();   // справочник видов сменился — ссылки проверяются заново
    }

    partial void OnIsRawModeChanged(bool value)
    {
        if (loading) return;
        if (value)
        {
            // при несохранённой форме — текст файла с её правками (0.7.9): то, что запишется
            if (Error is null) RawJson = RenderText();
            rawAtEnter = RawJson;
            ScheduleRefresh();
            return;
        }
        // JSON → формы: при ошибке остаёмся в JSON
        if (!TryParseRaw()) IsRawMode = true;
    }

    partial void OnRawJsonChanged(string value)
    {
        if (IsRawMode && !loading) ScheduleRefresh();
    }

    private bool TryParseRaw()
    {
        try
        {
            // старый раздел sources (объект) переводится в реестр так же, как при загрузке файла
            var parsed = C4GenConfig.Parse(string.IsNullOrWhiteSpace(RawJson) ? "{}" : RawJson, System.IO.Path.GetDirectoryName(Path) ?? "", keepEmpty: true);
            Config = parsed;
            // текст правили руками — дальше правки формы применяются к нему (комментарии из редактора остаются)
            if (RawJson != rawAtEnter) workText = string.IsNullOrWhiteSpace(RawJson) ? null : RawJson;
            Error = null;
            FormatCheck = null;
            Rebuild();
            ScheduleRefresh();
            return true;
        }
        catch (JsonException ex)
        {
            Error = $"JSON: {ex.Message}";
            RecheckFormat();
            return false;
        }
    }

    /// <summary>Места не в формате по текущему тексту сырого JSON (перед диалогом замен — текст могли поправить руками).</summary>
    public ConfigCheck RecheckFormat()
    {
        FormatCheck = ConfigFormat.Check(RawJson, System.IO.Path.GetDirectoryName(Path) ?? "");
        return FormatCheck;
    }

    /// <summary>
    /// Заменить выбранные места по подсказкам (пользователь подтвердил «было → станет»). Меняется текст сырого JSON —
    /// комментарии и остальное остаются; конфиг не сохраняется: если теперь читается — открываются формы, сохранение как
    /// обычно (Ctrl+S); если нет — остаётся JSON с новым списком мест. Возвращает, сколько заменено и сколько мест осталось.
    /// </summary>
    public (int Applied, int Left) ApplyFormatFixes(IReadOnlyList<ConfigProblem> chosen)
    {
        var (json, applied) = ConfigFormat.Apply(RawJson, chosen);
        if (applied == 0) return (0, FormatProblems.Count);
        RawJson = json;
        // разбор — при переключении на формы; не вышло — OnIsRawModeChanged вернёт JSON и обновит список мест
        IsRawMode = false;
        return (applied, IsRawMode ? FormatProblems.Count : 0);
    }

    [RelayCommand]
    private void ToggleFormatList() => ShowFormatList = !ShowFormatList;

    /// <summary>Место из плашки → сырой JSON на его строке (поправить руками, без замены).</summary>
    [RelayCommand]
    private void GoToProblem(ConfigProblem? problem)
    {
        if (problem is null) return;
        IsRawMode = true;
        RevealLineRequested?.Invoke(problem.Line ?? 1);
    }

    /// <summary>Ссылки на элементы (uses актора, calls внешней системы): id записей реестра, у записей без id — ключ проекта.</summary>
    private IReadOnlyList<string> ElementIds() => Config.Elements
        .Where(e => e is not null)
        .Select(e => e.Id ?? e.ProjectKeys.FirstOrDefault())
        .OfType<string>()
        .Where(x => x.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)
        .ToList();

    /// <summary>Папка модели: профиль → output конфига → &lt;корень&gt;/docs/c4 (как у генерации).</summary>
    private string OutputDirectory()
    {
        var rootDir = root();
        if (profileOutput() is { Length: > 0 } fromProfile)
            return System.IO.Path.IsPathRooted(fromProfile) ? fromProfile : Tools.C4Gen.Util.Paths.Combine(rootDir, fromProfile);
        if (Config.Output is { Length: > 0 } output) return Tools.C4Gen.Util.Paths.Combine(Config.BaseDirectory, output);
        return System.IO.Path.Combine(rootDir, "docs", "c4");
    }

    /// <summary>Статусы реестра после генерации — точки в таблице «Элементы» и «сработал ли» у способов в карточке.</summary>
    public void ShowRegistryState(Tools.C4Gen.Engine.RegistryState? state, string outputDir)
    {
        lastRun = Tools.C4Gen.Orchestration.RunLog.Read(outputDir);
        registryState = state;
        configKeys = null;   // генерация пишет и config-keys.json — подсказки путей читаются заново
        ApplyRegistryState();
    }

    private void ApplyRegistryState()
    {
        foreach (var list in Sections.SelectMany(s => s.Nodes).OfType<SourceListNode>())
            list.SetRun(lastRun, () => OpenAnalyzersRequested?.Invoke());
        var state = registryState;
        foreach (var table in RegistryTables())
        {
            foreach (var item in table.Items) item.GatewaySource = GatewayFor;
            table.SetStatus((item, index) => StatusOf((ElementEntry)item, index, state), () => StatusCaption(state));
            // найденное по соглашениям — строками «Авто» в той же таблице, только для просмотра (UI-01)
            table.SetAuto(AutoElement.From(lastRun, state));
        }
    }

    private IEnumerable<ObjectTableNode> RegistryTables() =>
        Sections.SelectMany(s => s.Nodes).OfType<ObjectTableNode>().Where(t => t.ItemType == typeof(ElementEntry));

    /// <summary>Точка строки: состояние, текст для поиска, подсказка с временем генерации (0.7.16).</summary>
    private static RowStatus StatusOf(ElementEntry entry, int index, Tools.C4Gen.Engine.RegistryState? state)
    {
        var row = Tools.C4Gen.Engine.RegistryRows.RowState(entry, index, state);
        var text = Tools.C4Gen.Engine.RegistryRows.RowText(row);
        var when = state is null ? "" : $" · генерация {state.Time:HH:mm}";
        var tip = row switch
        {
            Tools.C4Gen.Engine.RegistryRowState.Found => "найден" + when,
            Tools.C4Gen.Engine.RegistryRowState.Missing => "не найден в последней генерации" + when,
            Tools.C4Gen.Engine.RegistryRowState.Disabled => "выключен: не попадает на схему",
            Tools.C4Gen.Engine.RegistryRowState.New => "новая запись: не было в последней генерации" + when,
            _ => "",
        };
        var result = state?.EntryFor(index, entry);
        return new RowStatus(row, text, tip, result?.Hits, result?.Element);
    }

    /// <summary>
    /// «статусы по генерации 14:32 · после неё конфиг менялся»: статус после правок может быть уже не про эту запись.
    /// Менялся — есть несохранённое в реестре или файл записан после генерации.
    /// </summary>
    private string? StatusCaption(Tools.C4Gen.Engine.RegistryState? state)
    {
        if (state is null) return null;
        var day = state.Time.Date == DateTime.Today ? $"{state.Time:HH:mm}" : $"{state.Time:dd.MM HH:mm}";
        var unsaved = KeyChanges.Select(c => c.KeyUnder("elements")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var written = false;
        try
        {
            written = File.Exists(Path) && File.GetLastWriteTime(Path) > state.Time.AddSeconds(5);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // подсказка, не ошибка
        }
        var after = unsaved > 0 ? $" · после неё изменено записей: {unsaved}, не сохранено"
            : written ? " · после неё конфиг менялся" : "";
        return $"статусы по генерации {day}{after}";
    }

    // ================================================================== несохранённое (0.7.17)

    /// <summary>Пересчитать после паузы: правка в поле приходит на каждую букву.</summary>
    private void ScheduleRefresh()
    {
        recompute ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => Refresh(),
            Dispatcher.CurrentDispatcher);
        recompute.Stop();
        recompute.Start();
    }

    /// <summary>Пересчитать изменения и ошибки сейчас.</summary>
    public void Refresh() => Refresh(allowReload: true);

    private void Refresh(bool allowReload)
    {
        recompute?.Stop();
        var problems = new List<UnsavedProblem>();
        var text = new List<UnsavedChange>();
        KeyChanges = [];
        if (IsRawMode)
        {
            if (RawJson != rawAtEnter || saved is null)
            {
                C4GenConfig? parsed = null;
                try
                {
                    parsed = C4GenConfig.Parse(string.IsNullOrWhiteSpace(RawJson) ? "{}" : RawJson, System.IO.Path.GetDirectoryName(Path) ?? "");
                }
                catch (JsonException ex)
                {
                    problems.Add(new UnsavedProblem($"{FileName} не читается: {ex.Message}", NavPage.Settings));
                }
                if (parsed is not null && saved is not null) KeyChanges = ConfigDiff.Compare(saved, ConfigDiff.Snapshot(parsed));
                if (RawJson != rawAtEnter && KeyChanges.Count == 0)
                    text.Add(new UnsavedChange(FileName, NavPage.Settings, "Настройки › JSON",
                        parsed is null ? "текст изменён — пока не читается" : saved is null ? "текст исправлен — конфиг читается" : "текст изменён (комментарии, порядок, пробелы)"));
            }
            else KeyChanges = ConfigDiff.Compare(saved, ConfigDiff.Snapshot(Config));
        }
        else if (saved is not null)
        {
            KeyChanges = ConfigDiff.Compare(saved, ConfigDiff.Snapshot(Config));
            // правили только текст в сыром JSON (комментарии) и вернулись в формы
            if (KeyChanges.Count == 0 && workText != savedText)
                text.Add(new UnsavedChange(FileName, NavPage.Settings, "Настройки › JSON", "текст изменён (комментарии, порядок, пробелы)"));
        }
        // файл на диске не читался, а теперь конфиг в формах: сравнивать не с чем — изменение одно, весь файл
        else if (Exists) text.Add(new UnsavedChange(FileName, NavPage.Settings, "Настройки › JSON", "файл на диске не читается — сохранить исправленный"));

        // куски «до / после» (0.7.9): что запишется в файл; точечно не выходит — в полосе, с «Записать целиком»
        render = !IsRawMode && KeyChanges.Count > 0 ? ConfigFile.Render(workText, Config) : null;
        if (render is { Ok: false } failed)
            problems.Add(new UnsavedProblem($"{FileName}: точечно не запишется — {failed.Error}", NavPage.Settings)
            {
                Blocks = false,
                ActionText = "Записать целиком",
                Action = () => SaveWhole(),
            });
        if (mergeProblem is not null)
            problems.Add(new UnsavedProblem($"{FileName}: слияние с правками снаружи точечно не запишется — {mergeProblem}", NavPage.Settings)
            {
                Blocks = false,
                ActionText = "Записать целиком",
                Action = () => SaveWhole(),
            });
        var shown = new HashSet<JsoncEdit>();
        Changes = KeyChanges.Select(c => ToUnsaved(c, shown, render, mine: true)).Concat(text).ToList();
        RawNote = IsRawMode && KeyChanges.Count > 0
            ? $"В тексте уже есть правки: {UnsavedViewModel.Plural(KeyChanges.Count, "изменение", "изменения", "изменений")} — что именно, показывает «Что изменится»."
            : null;
        var linksBefore = LinkProblems;
        CheckLinks(problems);
        if (!IsRawMode)
        {
            try { Config.Views.Validate(); }
            catch (JsonException ex) { problems.Add(new UnsavedProblem(ex.Message, NavPage.Settings, "Схемы")); }
        }
        Problems = problems;
        IsDirty = Changes.Count > 0;
        ApplyDots();
        ApplyLinkMarks();
        RefreshExternal();
        Changed?.Invoke();
        if (!SameLinks(linksBefore, LinkProblems)) LinksChanged?.Invoke();
        // терять нечего — файл перечитывается сразу, плашка «изменён снаружи» не мигает
        if (allowReload && !loading && Changes.Count == 0 && (diskDeleted || (diskText is not null && diskReadable))) QueueQuietReload();
    }

    /// <param name="fragments">Откуда куски «до / после»: точечная запись моих правок или правок снаружи.</param>
    /// <param name="mine">Моё изменение (можно вернуть); false — правка снаружи.</param>
    /// <param name="conflict">Правка снаружи, по которой есть спор с моей.</param>
    private UnsavedChange ToUnsaved(ConfigChange change, HashSet<JsoncEdit> shown, JsoncResult? fragments, bool mine, bool conflict = false)
    {
        var place = change.Place;
        var page = place is null ? NavPage.Settings : NavigationViewModel.PageOf(place);
        var where = page switch
        {
            NavPage.Quality => "Качество",
            NavPage.Rules => "Правила",
            NavPage.Analyzers => place?.Section is { } id ? "Анализаторы › " + id : "Анализаторы",
            _ => "Настройки › " + (place?.Section ?? "Общее"),
        };
        var key = change.Segments.Count > 1 && change.Segments[1].IsItem ? change.Segments[1].Name
            : change.KeyUnder("views.custom") ?? change.KeyUnder("views.auto");
        // кусок файла — у первого изменения, которое его дало (запись переписана одной правкой — кусок один)
        var edit = fragments?.EditFor(change.Path);
        if (edit is not null && !shown.Add(edit)) edit = null;
        return new UnsavedChange(FileName, page, where, change.ToString(), place?.Section, key)
        {
            Line = edit?.Line ?? 0,
            Before = edit?.Before,
            After = edit?.After,
            Revert = mine && !IsRawMode ? () => RevertKey(change) : null,
            IsConflict = conflict,
        };
    }

    /// <summary>
    /// «Вернуть» один ключ из «Что изменится» (решение 17.12): значение по пути — как в сохранённом, остальные правки
    /// остаются. null — вернули, иначе — почему нет.
    /// </summary>
    public string? RevertKey(ConfigChange change)
    {
        if (IsRawMode) return "в сыром JSON ключ не возвращается — переключитесь на формы или поправьте текст";
        if (saved is null) return "сохранённого конфига нет — возвращать не к чему";
        try
        {
            var node = ConfigPatch.Revert(ConfigDiff.Snapshot(Config), change, saved);
            Config = C4GenConfig.Parse(node.ToJsonString(), Config.BaseDirectory);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return ex.Message;
        }
        Rebuild();
        MarkChanged();
        Refresh();
        return null;
    }

    // ------------------------------------------------------------------ проверка ссылок (0.7.7)

    /// <summary>Откуда берутся виды ресурсов для проверки: «Справочники» с несохранённым (задаёт окно); без них — справочник конфига.</summary>
    public Func<IReadOnlyList<ResourceKindDef>>? KindsProvider { get; set; }

    /// <summary>Просьба открыть «Справочники» (выход «открыть справочник видов» у ошибки вида); окно подключает переход.</summary>
    public Action? OpenCatalogsRequested { get; set; }
    public Action? OpenAnalyzersRequested { get; set; }

    /// <summary>Места со ссылками по текущему конфигу: ошибки, затем предупреждения (<see cref="ConfigLinks"/>). В сыром JSON не считаются.</summary>
    public IReadOnlyList<ConfigProblem> LinkProblems { get; private set; } = [];

    private LinkMarks marks = LinkMarks.Empty;

    /// <summary>Список мест ссылок изменился — «Проблемы» перестраивают категорию «Конфиг».</summary>
    public event Action? LinksChanged;

    /// <summary>Ссылки проверить заново (справочник видов правят в «Справочниках»).</summary>
    public void RecheckLinks() => ScheduleRefresh();

    /// <summary>Раздел и запись места ссылки — для «Перейти».</summary>
    public LinkTarget TargetOf(ConfigProblem problem) => marks.TargetOf(problem);

    private void CheckLinks(List<UnsavedProblem> problems)
    {
        IReadOnlyList<ConfigProblem> links;
        if (IsRawMode)
        {
            links = Array.Empty<ConfigProblem>();
        }
        else
        {
            var kinds = KindsProvider?.Invoke() ?? Config.ResourceKinds;
            links = ConfigLinks.Check(Config, new ConfigCatalogs(kinds));
        }
        LinkProblems = links;
        marks = LinkMarks.Build(Config, links);
        if (links.Count == 0) return;
        var target = marks.TargetOf(links[0]);
        problems.Add(new UnsavedProblem($"{FileName}: ссылки — {ConfigLinks.Summary(links)}", NavPage.Settings, target.Section)
        {
            Blocks = false,
            IsLinks = true,
            Errors = ConfigLinks.Errors(links),
            Warnings = ConfigLinks.Warnings(links),
            Key = target.Key,
        });
    }

    private static bool SameLinks(IReadOnlyList<ConfigProblem> a, IReadOnlyList<ConfigProblem> b) =>
        a.Count == b.Count && a.Zip(b).All(x => x.First.Path == x.Second.Path && x.First.Level == x.Second.Level && x.First.Message == x.Second.Message);

    /// <summary>Ошибки на поля, строки и счётчики у разделов «Настроек».</summary>
    private void ApplyLinkMarks()
    {
        foreach (var section in Sections)
        {
            var mine = LinkProblems.Where(p => ConfigPlaces.For(p.Path) is { Page: ConfigPlace.Settings } place && place.Section == section.Title).ToList();
            section.SetCounts(ConfigLinks.Errors(mine), ConfigLinks.Warnings(mine));
            foreach (var node in section.Nodes) MarkNode(node);
        }
    }

    private void MarkNode(ConfigNode node)
    {
        switch (node)
        {
            case ScalarNode scalar:
                scalar.SetProblems(marks.For(scalar.Owner, scalar.PropertyName));
                break;
            case ObjectNode obj:
                foreach (var child in obj.Children) MarkNode(child);
                obj.RevealErrors();
                break;
            case ObjectListNode list:
                foreach (var item in list.Items)
                {
                    item.SetProblems(marks.ForRecord(item.Item));
                    MarkNode(item.Node);
                }
                break;
            case FindListNode finds:
                foreach (var row in finds.Rows) row.SetProblems(marks.For(row.Find, nameof(ResourceFind.Value)));
                break;
        }
    }

    /// <summary>«Создать запись» у ошибки ссылки: запись реестра, сервис или система с этим id; пользователь остаётся в своём разделе.</summary>
    private void CreateRecord(string what, string id) => Apply(c =>
    {
        switch (what)
        {
            case "system":
                c.Systems.Add(new SystemConfig { Id = id });
                break;
            case "service":
                c.Elements.Add(new ElementEntry { Type = ElementEntry.Service, Id = id });
                break;
            default:
                c.Elements.Add(new ElementEntry { Id = id });
                break;
        }
    }, SelectedSection?.Title);

    // ------------------------------------------------------------------ «Найти по»: подсказки путей и «Проверить способы» (0.7.30)

    private Tools.C4Gen.Engine.ConfigKeysState? configKeys;

    /// <summary>Ключи конфигов последней генерации (<c>.c4gen/config-keys.json</c>) по тому, что набрано в поле пути; без значений.</summary>
    private IReadOnlyList<Tools.C4Gen.Engine.ConfigKeyEntry> SuggestKeysFor(string? typed)
    {
        configKeys ??= Tools.C4Gen.Engine.ConfigKeysState.Read(OutputDirectory()) ?? new Tools.C4Gen.Engine.ConfigKeysState();
        return configKeys.Suggest(typed);
    }

    /// <summary>«Проверить способы»: проход по файлам профиля без генерации, в фоне (<c>FindProbe</c> из Core).</summary>
    private Task<IReadOnlyList<Tools.C4Gen.Engine.FindProbeResult>> ProbeFindsAsync(IReadOnlyList<ResourceFind> finds)
    {
        var rootDir = root();
        var config = Config;
        return Task.Run(() => Tools.C4Gen.Engine.FindProbe.RunFinds(finds, rootDir, config));
    }

    // ------------------------------------------------------------------ «Переименовать везде» (0.7.18)

    /// <summary>Поле id закончили править (Enter, уход из поля): спрашивать — после обработки события, не посреди смены фокуса.</summary>
    private void OnIdChanged(object owner, LinkKind kind, string oldId, string newId) =>
        dispatcher.InvokeAsync(() => RenameEverywhere(owner, kind, oldId, newId), DispatcherPriority.Background);

    private static string? IdOf(object owner) => owner switch
    {
        ElementEntry entry => entry.Id,
        SystemConfig system => system.Id,
        _ => null,
    };

    /// <summary>
    /// id записи реестра или системы поменяли. Есть ссылки на старый id (в c4gen.json, а у ресурса и внешней системы — ещё и в
    /// <c>manual/*.c4</c>) — окно «Переименовать везде / Только здесь». «Везде»: места конфига правятся разом (<see cref="ConfigLinks.Rename"/>),
    /// отмеченные файлы manual ставятся в очередь полосы. «Только здесь»: ссылки остаются как были — проверка покажет их ошибками.
    /// Актора это не касается (на него не ссылаются), ссылок нет — вопроса нет.
    /// </summary>
    private void RenameEverywhere(object owner, LinkKind kind, string oldId, string newId)
    {
        // за время, пока ждали, запись удалили или id поменяли ещё раз
        var alive = owner switch
        {
            ElementEntry entry => Config.Elements.Contains(entry),
            SystemConfig system => Config.Systems.Contains(system),
            _ => false,
        };
        if (!alive || IsRawMode || !string.Equals(IdOf(owner)?.Trim(), newId, StringComparison.Ordinal)) return;

        var references = ConfigLinks.References(Config, kind, oldId);
        var manual = ManualHits(owner, kind, oldId);
        if (references.Count == 0 && manual.Count == 0) return;

        var question = new RenameViewModel(oldId, newId, references, manual);
        if (!AskRename(question)) return;

        var selection = CaptureSelection();
        Apply(c => ConfigLinks.Rename(c, kind, oldId, newId), SelectedSection?.Title);
        RestoreSelection(selection);
        if (question.ChosenManual.Count > 0) ManualRenames.Add(oldId, newId, question.ChosenManual.Select(h => h.File));
        Logged?.Invoke($"Переименовано везде: {oldId} → {newId} " +
                       $"({UnsavedViewModel.Plural(references.Count, "место", "места", "мест")} в c4gen.json" +
                       (question.ChosenManual.Count > 0 ? $", {UnsavedViewModel.Plural(question.ChosenManual.Count, "файл", "файла", "файлов")} в manual — после «Сохранить»" : "") + ")");
    }

    /// <summary>
    /// Файлы <c>manual/*.c4</c> со старым id — только у ресурса и внешней системы: у них нет проекта, и при генерации
    /// <see cref="IdMigration"/> их не переписывает (сервисы и фронты переписывает — по проекту).
    /// </summary>
    private IReadOnlyList<ManualHit> ManualHits(object owner, LinkKind kind, string oldId)
    {
        if (kind != LinkKind.Element || owner is not ElementEntry entry) return Array.Empty<ManualHit>();
        var isResource = entry.Type is ElementEntry.Resource or ElementEntry.External
            || ElementRegistry.IsResource(entry)
            || entry.Type is null && ResourceCatalog.Defaults.Any(d => string.Equals(d.Id, oldId, StringComparison.OrdinalIgnoreCase));
        return isResource ? ManualRefs.Find(OutputDirectory(), oldId) : Array.Empty<ManualHit>();
    }

    /// <summary>«Перейти» у места ссылки в карточке: к записи, где лежит ссылка (раздел и ключ — как у проверки ссылок).</summary>
    private void OpenReference(ConfigReference reference)
    {
        var problem = new ConfigProblem(reference.Path, reference.Text);
        var target = LinkMarks.Build(Config, [problem]).TargetOf(problem);
        if (target.Section is { } section) Reveal(section, target.Key);
    }

    /// <summary>Точки у разделов формы и строк списков — по ключам изменений.</summary>
    private void ApplyDots()
    {
        var all = Sections.Concat(new[] { QualitySection, RulesSection, AnalyzersSection }.OfType<SectionNode>()).ToList();
        foreach (var section in all)
        {
            section.HasChanges = KeyChanges.Any(c => c.Place is { } p && p.Page == section.Page
                                                     && (p.Page != ConfigPlace.Settings || p.Section == section.Title));
            foreach (var views in section.Nodes.OfType<ViewsNode>()) views.ApplyDots(KeyChanges);
            foreach (var list in section.Nodes.OfType<ObjectListNode>())
            {
                if (list.JsonPath is not { } path) continue;
                var keys = KeyChanges.Select(c => c.KeyUnder(path)).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
                for (var i = 0; i < list.Items.Count; i++)
                    list.Items[i].HasChanges = keys.Count > 0 && keys.Contains(ConfigDiff.KeyOf(list.Items[i].Item, i));
            }
        }
        // строка над таблицей реестра: «после генерации изменено N записей»
        foreach (var table in RegistryTables()) table.RefreshStatus();
    }

    string? IUnsavedSource.Save()
    {
        try
        {
            return TrySave() ? null : saveNote ?? Error ?? "конфиг не читается";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return ex.Message;
        }
    }

    void IUnsavedSource.Revert() => Load(Path, root, profileOutput);

    /// <summary>
    /// Записать c4gen.json (0.7.9). Формы — точечно: только изменённые ключи, комментарии и порядок остаются; точечно не
    /// вышло — не пишется (<see cref="Error"/>, в полосе — «Записать целиком»). Сырой JSON — текст редактора как есть.
    /// Файл изменили снаружи (v53): перед записью он читается ещё раз; формы — слияние по ключам с текстом файла (мои правки
    /// ложатся на правки снаружи, комментарии оттуда остаются), спорные ключи решает диалог; текст правили руками или файл не
    /// читается — диалог без выбора по ключам; файл удалён — вопрос «Создать заново?». Отмена и «перечитать» — не сохранено
    /// (<see cref="saveNote"/>), не ошибка.
    /// </summary>
    /// <param name="whole">Записать весь конфиг (только отличия от умолчаний) — пользователь согласился потерять комментарии.</param>
    public bool TrySave(bool whole = false)
    {
        saveNote = null;
        if (IsRawMode && !TryParseRaw()) return false;
        try { Config.Views.Validate(); }
        catch (JsonException ex) { saveNote = ex.Message; return false; }
        saving = true;
        try
        {
            return SaveCore(whole);
        }
        finally
        {
            saving = false;
        }
    }

    private bool SaveCore(bool whole)
    {
        ReadDisk();   // событие о правке снаружи могло ещё не прийти
        // на каком тексте файла строится запись: если за время вопросов файл изменили ещё раз — не писать поверх
        var basis = diskDeleted ? null : diskText ?? savedText;
        JsonNode? merged = null;
        var theirKeys = 0;
        if (diskDeleted)
        {
            var answer = System.Windows.MessageBox.Show($"{FileName} удалён снаружи.\nСоздать заново из формы?", "c4gen",
                System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Question);
            if (answer != System.Windows.MessageBoxResult.Yes)
            {
                saveNote = "файл удалён снаружи — заново не создан";
                return false;
            }
            // новый файл: пишется целиком со ссылкой на схему
            savedText = workText = null;
            diskDeleted = false;
            Exists = false;
        }
        else if (diskText is not null && !ResolveExternal(out merged, out theirKeys)) return false;

        string text;
        if (merged is not null)
        {
            if (whole)
            {
                var parsed = C4GenConfig.Parse(merged.ToJsonString(), BaseDir);
                parsed.Schema ??= ConfigFile.SchemaReference;
                text = parsed.SerializeMinimal();
            }
            else
            {
                var written = JsoncWriter.Write(diskText!, merged, BaseDir);
                if (!written.Ok)
                {
                    mergeProblem = written.Error;
                    Error = $"Не сохранено: слияние с правками снаружи точечно не записалось — {written.Error}. «Записать целиком» в полосе запишет слитый конфиг (комментарии пропадут).";
                    Refresh();
                    return false;
                }
                text = written.Text;
            }
        }
        else if (IsRawMode) text = RawJson;
        else if (whole)
        {
            Config.Schema ??= ConfigFile.SchemaReference;
            text = Config.SerializeMinimal();
        }
        else
        {
            var result = ConfigFile.Render(workText, Config);
            if (!result.Ok)
            {
                Error = $"Не сохранено: точечно не вышло — {result.Error}. «Записать целиком» в полосе запишет весь конфиг (комментарии пропадут).";
                return false;
            }
            text = result.Text;
        }
        if (ChangedSince(basis))
        {
            ReadDisk();
            saveNote = $"{FileName} изменили снаружи ещё раз, пока шёл вопрос — сохраните снова";
            askedPaths = askedTakeMine = null;
            Refresh();
            return false;
        }
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        if (!File.Exists(Path) || ReadText(Path) != text) File.WriteAllText(Path, text, new UTF8Encoding(false));
        var schemaPath = System.IO.Path.Combine(dir ?? "", "c4gen.schema.json");
        if (!File.Exists(schemaPath)) File.WriteAllText(schemaPath, ConfigSchema.Generate(), new UTF8Encoding(false));
        Exists = true;
        savedText = workText = text;
        if (merged is not null)
        {
            // форма получает правки снаружи вместе со своими: конфиг — разбор записанного текста
            var selection = CaptureSelection();
            Config = C4GenConfig.Parse(text, BaseDir);
            if (IsRawMode) RawJson = text;
            Rebuild();
            RestoreSelection(selection);
        }
        saved = ConfigDiff.Snapshot(Config);
        SavedEnvironment = Config.ConfiguredEnvironment();
        rawAtEnter = RawJson;
        diskText = null;
        diskDeleted = false;
        mergeProblem = null;
        askedPaths = askedTakeMine = null;
        Refresh();
        OnPropertyChanged(nameof(Title));
        if (merged is not null)
            Logged?.Invoke(theirKeys == 0
                ? $"{FileName}: слито с правками снаружи (комментарии, порядок, пробелы)"
                : $"{FileName}: слито с правками снаружи: {UnsavedViewModel.Plural(theirKeys, "ключ", "ключа", "ключей")}");
        return true;
    }

    // ================================================================== правки снаружи (v53)

    private string BaseDir => System.IO.Path.GetDirectoryName(Path) ?? "";

    /// <summary>Окно стало активным — запасной путь для сетевых дисков и пропущенных событий: прочитать файл сейчас.</summary>
    public void CheckDisk() => watcher?.Check();

    /// <summary>
    /// Файл прочитан после правки (или окно стало активным): текст; null — файла нет. Своя запись и правка, возвращённая как
    /// было, — текст совпал с <see cref="savedText"/> и ничего не меняет (только снимает плашку).
    /// </summary>
    private void OnDisk(string? text)
    {
        if (loading || saving || Path.Length == 0) return;
        if (text == savedText)
        {
            if (diskText is null && !diskDeleted) return;
            diskText = null;
            diskDeleted = false;
            Refresh();
            return;
        }
        var deleted = text is null;
        if (deleted == diskDeleted && text == diskText) return;   // эта правка уже учтена
        diskText = text;
        diskDeleted = deleted;
        // нечего терять — Refresh поставит тихое перечитывание; есть несохранённое — плашка в полосе, формы не трогаются
        Refresh();
    }

    /// <summary>Файл сейчас не тот, что <paramref name="basis"/> (null — файла не было); не прочитался — считается прежним.</summary>
    private bool ChangedSince(string? basis)
    {
        try
        {
            return (File.Exists(Path) ? File.ReadAllText(Path) : null) != basis;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Перед записью — прочитать файл ещё раз и обновить, менялся ли он снаружи.</summary>
    private void ReadDisk()
    {
        string? now;
        try
        {
            now = File.Exists(Path) ? File.ReadAllText(Path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;   // не прочитался — решает то, что известно
        }
        if (now == savedText)
        {
            diskText = null;
            diskDeleted = false;
            return;
        }
        diskText = now;
        diskDeleted = now is null;
    }

    /// <summary>
    /// Снимок текста c4gen.json как конфига (то, что сравнивает <see cref="ConfigDiff"/>); null — не читается.
    /// </summary>
    private JsonNode? SnapshotOf(string text)
    {
        try
        {
            return ConfigDiff.Snapshot(C4GenConfig.Parse(string.IsNullOrWhiteSpace(text) ? "{}" : text, BaseDir));
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Снимок формы (в сыром JSON — разбор его текста); null — текст не читается.</summary>
    private JsonNode? FormSnapshot() => IsRawMode ? SnapshotOf(RawJson) : ConfigDiff.Snapshot(Config);

    /// <summary>Плашка и строки «Изменено снаружи»: что изменили и по каким ключам есть спор с моими правками.</summary>
    private void RefreshExternal()
    {
        ExternalNote = null;
        ExternalChanges = [];
        diskReadable = false;
        if (diskDeleted)
        {
            ExternalNote = $"{FileName} удалён снаружи";
            return;
        }
        if (diskText is null) return;
        var disk = SnapshotOf(diskText);
        if (disk is null)
        {
            ExternalNote = $"{FileName} изменён снаружи — не читается";
            return;
        }
        diskReadable = true;
        if (saved is null)
        {
            ExternalNote = $"{FileName} изменён снаружи";   // исходного состояния нет — сравнивать не с чем
            return;
        }
        var form = FormSnapshot();
        var merge = form is null ? null : ConfigMerge.Compare(saved, disk, form);
        var theirs = merge?.Theirs ?? ConfigDiff.Compare(saved, disk);
        var conflicts = merge?.Conflicts ?? Array.Empty<MergeConflict>();
        ExternalNote = $"{FileName} изменён снаружи"
            + (theirs.Count == 0 ? " (комментарии, порядок, пробелы)" : $": {UnsavedViewModel.Plural(theirs.Count, "ключ", "ключа", "ключей")}")
            + (conflicts.Count > 0 ? $", спорных: {conflicts.Count}" : "");
        // куски «до / после» — что изменилось в тексте файла с тех пор, как его открыли
        var written = savedText is null ? null : JsoncWriter.Write(savedText, disk, BaseDir);
        var shown = new HashSet<JsoncEdit>();
        ExternalChanges = theirs
            .Select(c => ToUnsaved(c, shown, written is { Ok: true } ? written : null, mine: false, conflict: conflicts.Any(k => k.Theirs.Contains(c))))
            .ToList();
    }

    private void QueueQuietReload()
    {
        if (reloadQueued) return;
        reloadQueued = true;
        dispatcher.InvokeAsync(() =>
        {
            reloadQueued = false;
            if (saving || loading || (!diskDeleted && diskText is null)) return;
            Refresh(allowReload: false);   // за паузу в поле могли напечатать
            if (Changes.Count > 0 || (!diskDeleted && !diskReadable)) return;
            ReloadQuietly(diskDeleted ? $"{FileName} перечитан: удалён снаружи" : $"{FileName} перечитан: изменён снаружи");
        }, DispatcherPriority.Background);
    }

    /// <summary>Перечитать файл с диска, оставив выбранный раздел и запись (как «Перечитать»).</summary>
    private void ReloadQuietly(string logLine)
    {
        var selection = CaptureSelection();
        Load(Path, root, profileOutput);
        RestoreSelection(selection);
        Logged?.Invoke(logLine);
    }

    /// <summary>Выбранный раздел и в нём — ключи выбранных строк списков и словарей (по номеру узла в разделе).</summary>
    private sealed record Selection(string? Section, IReadOnlyDictionary<int, string> Keys);

    private Selection CaptureSelection()
    {
        var keys = new Dictionary<int, string>();
        var nodes = SelectedSection is null ? new List<ConfigNode>() : SelectedSection.Nodes.ToList();
        for (var i = 0; i < nodes.Count; i++)
        {
            if (nodes[i] is ObjectListNode { SelectedItem: { } item } list)
            {
                var at = list.Items.IndexOf(item);
                if (at >= 0) keys[i] = ConfigDiff.KeyOf(item.Item, at);
            }
            else if (nodes[i] is DictionaryNode { SelectedItem: { } entry })
            {
                keys[i] = entry.Key;
            }
        }
        return new Selection(SelectedSection?.Title, keys);
    }

    private void RestoreSelection(Selection selection)
    {
        if (selection.Section is null || SelectedSection is null || SelectedSection.Title != selection.Section) return;
        var nodes = SelectedSection.Nodes.ToList();
        foreach (var (index, key) in selection.Keys)
        {
            if (index >= nodes.Count) continue;
            switch (nodes[index])
            {
                case ObjectListNode list:
                    list.Select(key);
                    break;
                case DictionaryNode dictionary:
                    dictionary.Select(key);
                    break;
            }
        }
    }

    /// <summary>
    /// Сохранение при правках снаружи: слить по ключам или спросить. true — писать (<paramref name="merged"/> — снимок слияния;
    /// null — записать мой текст поверх файла); false — не писать (отмена или файл перечитан, <see cref="saveNote"/>).
    /// </summary>
    private bool ResolveExternal(out JsonNode? merged, out int theirKeys)
    {
        merged = null;
        theirKeys = 0;
        var disk = SnapshotOf(diskText!);
        var form = FormSnapshot();
        // комментарии и порядок по ключам не сливаются: правили текст в сыром JSON или файл не читается — выбор без ключей
        string? reason = null;
        if (disk is null) reason = $"{FileName} изменён снаружи и сейчас не читается — по ключам слить нельзя.";
        else if (saved is null || form is null) reason = $"{FileName} изменён снаружи, а исходного состояния для слияния по ключам нет.";
        else if (workText != savedText) reason = $"{FileName} изменён снаружи, а вы правили текст в сыром JSON: комментарии и порядок по ключам не сливаются.";
        if (reason is not null) return Proceed(AskMerge(new ConfigMergeViewModel(FileName, reason)));

        var result = ConfigMerge.Compare(saved!, disk, form);
        var takeMine = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (result.Conflicts.Count > 0)
        {
            var paths = result.Conflicts.Select(c => c.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (askedPaths is not null && askedTakeMine is not null && askedPaths.SetEquals(paths)) takeMine = askedTakeMine;
            else
            {
                var ask = new ConfigMergeViewModel(FileName, result);
                if (!Proceed(AskMerge(ask))) return false;
                takeMine = ask.TakeMinePaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
                askedPaths = paths;
                askedTakeMine = takeMine;
            }
        }
        merged = ConfigMerge.Merge(saved, disk, form, takeMine);
        theirKeys = result.Theirs.Count;
        return true;
    }

    /// <summary>Ответ диалога: «Сохранить» — писать дальше; «Перечитать» — файл читается заново; «Отмена» — не писать.</summary>
    private bool Proceed(MergeChoice choice)
    {
        switch (choice)
        {
            case MergeChoice.Save:
                return true;
            case MergeChoice.Reload:
                saveNote = "файл перечитан — ваши правки не записаны";
                ReloadQuietly($"{FileName} перечитан: правки снаружи приняты, ваши потеряны");
                return false;
            default:
                saveNote = "отменено — файл изменён снаружи";
                return false;
        }
    }

    public void Dispose()
    {
        watcher?.Dispose();
        watcher = null;
        recompute?.Stop();
    }

    /// <summary>«Записать целиком» из полосы: точечно не вышло, пользователь согласен потерять комментарии и порядок.</summary>
    private void SaveWhole()
    {
        var answer = System.Windows.MessageBox.Show(
            $"{FileName} не записывается точечно.\nЗаписать весь конфиг заново? Комментарии и порядок ключей пропадут.", "c4gen",
            System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning);
        if (answer != System.Windows.MessageBoxResult.Yes) return;
        try
        {
            TrySave(whole: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error = ex.Message;
        }
    }

    /// <summary>Текст, который запишется (сырой JSON при входе): текст файла с правками формы; точечно не вышло — весь конфиг.</summary>
    private string RenderText()
    {
        var result = ConfigFile.Render(workText, Config);
        return result.Ok ? result.Text : Config.SerializeMinimal();
    }

    private static string? ReadText(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    [RelayCommand]
    private void Revert() => Load(Path, root, profileOutput);

    partial void OnExistsChanged(bool value) => OnPropertyChanged(nameof(Title));

    /// <summary>Перейти к разделу и записи (из действий отчёта).</summary>
    public void Reveal(string section, string? key = null)
    {
        IsRawMode = false;
        SelectedSection = Sections.FirstOrDefault(s => s.Title == section) ?? SelectedSection;
        if (key is null || SelectedSection is null) return;
        foreach (var node in SelectedSection.Nodes)
        {
            if (node is ViewsNode views) views.Select(key);
            if (node is DictionaryNode dict) dict.Select(key);
            if (node is ObjectTableNode table)
            {
                // запись может быть скрыта фильтром — переход показывает всю таблицу
                table.TypeFilter = ObjectTableNode.AllTypes;
                table.Filter = "";
            }
            // Переход к ошибке той же записи не меняет SelectedItem.
            if (node is SourceListNode sources) sources.SelectedTab = 0;
            if (node is ObjectListNode list) list.Select(key);
        }
    }
}

/// <summary>Чем кончилась правка конфига из другой вкладки.</summary>
public enum ConfigEditKind
{
    /// <summary>В редакторе, не сохранено: сохраняет полоса состояния (0.7.17).</summary>
    Pending,
    /// <summary>Не применено: причина в Problem.</summary>
    Refused,
}

public sealed record ConfigEditResult(ConfigEditKind Kind, string? Problem);
