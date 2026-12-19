using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Tools.C4Gen.Config;
using Tools.C4Gen.Desktop.Services;

namespace Tools.C4Gen.Desktop.ViewModels;

/// <summary>Значение фасета слева: название, счётчик, выбран ли (0.7.26).</summary>
public sealed partial class FacetItem(string facet, string key, string title) : ObservableObject
{
    public string Facet { get; } = facet;
    public string Key { get; } = key;
    public string Title { get; } = title;

    [ObservableProperty]
    private int count;

    [ObservableProperty]
    private bool isSelected;
}

/// <summary>Фасет: «Важность», «Вид», «Сервис», «Экосистема».</summary>
public sealed record FacetSection(string Title, string Facet, ObservableCollection<FacetItem> Items);

/// <summary>Строка списка — находки одного правила, раскрывается в места.</summary>
public sealed partial class FindingGroupItem(FindingGroup group, string summary) : ObservableObject
{
    public FindingGroup Group { get; } = group;
    public string RuleId => Group.RuleId;
    public string Title => Group.Title;
    public string Severity => Group.Severity;
    public bool HasNew => Group.New > 0;
    public string Summary { get; } = summary;
    public IReadOnlyList<FindingDto> Items => Group.Items;

    [ObservableProperty]
    private bool isExpanded;
}

/// <summary>Вид проверки в меню «Проверить ▾»: флажок и ожидаемое время по прошлому запуску.</summary>
public sealed partial class CheckOption(string id, string title, string time, bool isFixed) : ObservableObject
{
    public string Id { get; } = id;
    public string Title { get; } = title;
    public string Time { get; } = time;
    /// <summary>Архитектура идёт всегда (секунды, и так после генерации).</summary>
    public bool IsFixed { get; } = isFixed;
    public bool CanChange => !IsFixed;

    [ObservableProperty]
    private bool isChecked = isFixed;
}

/// <summary>
/// Вкладка «Качество» (0.7.26, макет 25). Архитектурные правила приходят с каждой генерацией; пакеты и код — по «Проверить ▾»
/// и сохраняются до следующей такой проверки, чтобы обычная генерация их не стирала. Фильтры — фасеты слева
/// (<see cref="QualityFacets"/>), находки — группы по правилу; решения по находке и настройки — через общую полосу.
/// </summary>
public sealed partial class QualityViewModel : ObservableObject
{
    /// <summary>Подвкладка «Настройки»: уровни правил, принятые находки, проверка кода (Sonar).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TabIndex))]
    private bool showSettings;

    /// <summary>Форма проверки кода (Sonar) из схемы анализатора .NET — её строит и синхронизирует «Анализаторы».</summary>
    public Func<SettingGroupViewModel?>? CodeAnalysisForm { get; set; }

    /// <summary>Поля проверки кода в «Настройках»; null — схемы .NET нет.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCodeAnalysis))]
    private SettingGroupViewModel? codeAnalysis;

    public bool HasCodeAnalysis => CodeAnalysis is not null;

    partial void OnShowSettingsChanged(bool value)
    {
        if (value) CodeAnalysis = CodeAnalysisForm?.Invoke();
    }

    /// <summary>Чипы подвкладок: 0 — находки, 1 — «Настройки».</summary>
    public int TabIndex
    {
        get => ShowSettings ? 1 : 0;
        set => ShowSettings = value == 1;
    }

    public delegate Task RunDelegate(string title, Func<IProgress<WorkerProgress>, CancellationToken, Task> action);

    private readonly WorkerClient worker;
    private readonly Func<Profile?> profile;
    private readonly Func<GenerateResult?> result;
    private readonly ConfigEditorViewModel editor;
    private readonly Action<string> notify;
    private readonly Action<string, int> openFile;
    private readonly RunDelegate run;

    private List<FindingDto> packageFindings = [];
    private List<string> packageNotes = [];
    private string? packageOutputDir;
    private DateTimeOffset? packagesCheckedAt;
    /// <summary>Сколько шла проверка пакетов в этой сессии — для «~40 с» в меню.</summary>
    private TimeSpan? packagesTook;
    private readonly List<FindingDto> all = [];
    private readonly QualitySelection selection = new();

    public QualityViewModel(WorkerClient worker, Func<Profile?> profile, Func<GenerateResult?> result, ConfigEditorViewModel editor,
        Action<string> notify, Action<string, int> openFile, RunDelegate run)
    {
        this.worker = worker;
        this.profile = profile;
        this.result = result;
        this.editor = editor;
        this.notify = notify;
        this.openFile = openFile;
        this.run = run;
    }

    public ObservableCollection<FindingGroupItem> Groups { get; } = [];
    public ObservableCollection<FacetSection> Facets { get; } = [];
    public ObservableCollection<string> Notes { get; } = [];
    public ObservableCollection<CheckOption> CheckOptions { get; } = [];

    /// <summary>Находки отчёта (с пакетами последней проверки) — для базы и тестов.</summary>
    public IReadOnlyList<FindingDto> Findings => all;

    [ObservableProperty]
    private QualityReply? report;

    [ObservableProperty]
    private FindingDto? selectedFinding;

    [ObservableProperty]
    private string search = "";

    /// <summary>0 — «Новые», 1 — «Все».</summary>
    [ObservableProperty]
    private int scope = 1;

    [ObservableProperty]
    private string newTitle = "Новые";

    [ObservableProperty]
    private string allTitle = "Все";

    [ObservableProperty]
    private string findingsTitle = "Находки";

    [ObservableProperty]
    private bool isCheckMenuOpen;

    [ObservableProperty]
    private bool isMoreMenuOpen;

    [ObservableProperty]
    private bool isBaselineMenuOpen;

    // ---------------------------------------------------------------- свежесть проверок

    [ObservableProperty]
    private string architectureState = "архитектура · не проверялась";

    [ObservableProperty]
    private string packagesState = "пакеты · не проверялись";

    [ObservableProperty]
    private bool packagesStale = true;

    [ObservableProperty]
    private string codeState = "код · не проверялся";

    [ObservableProperty]
    private bool codeStale = true;

    [ObservableProperty]
    private string baselineState = "база не задана";

    public bool HasFindings => Groups.Count > 0;
    public bool HasReport => Report is not null;
    public bool HasNotes => Notes.Count > 0;

    partial void OnSearchChanged(string value)
    {
        selection.Search = value ?? "";
        Rebuild();
    }

    partial void OnScopeChanged(int value)
    {
        if (value < 0)
        {
            Scope = 1;
            return;
        }
        selection.OnlyNew = value == 0;
        Rebuild();
    }

    partial void OnSelectedFindingChanged(FindingDto? value)
    {
        IsAccepting = false;
        AcceptReason = "";
        OnPropertyChanged(nameof(RuleLevel));
    }

    public void Clear()
    {
        Report = null;
        all.Clear();
        Notes.Clear();
        SelectedFinding = null;
        Rebuild();
        OnPropertyChanged(nameof(HasReport));
    }

    /// <summary>Отчёт генерации (без пакетов) — дополняется пакетами последней полной проверки той же модели.</summary>
    public void Show(QualityReply? reply)
    {
        if (reply is null)
        {
            Clear();
            return;
        }
        if (reply.PackagesAudited)
        {
            packageFindings = reply.Findings.Where(f => f.IsPackage).ToList();
            packageNotes = reply.Notes.ToList();
            packageOutputDir = reply.OutputDir;
            packagesCheckedAt = reply.CreatedAt;
        }
        else if (packageOutputDir is not null && string.Equals(packageOutputDir, reply.OutputDir, StringComparison.OrdinalIgnoreCase))
        {
            // повторный Show того же отчёта (после «Принять») не должен дублировать пакеты
            reply.Findings.RemoveAll(f => f.IsPackage);
            reply.Findings.AddRange(packageFindings);
            foreach (var note in packageNotes.Where(n => !reply.Notes.Contains(n))) reply.Notes.Add(note);
        }
        else
        {
            packageFindings = [];
            packageNotes = [];
            packageOutputDir = null;
            packagesCheckedAt = null;
        }

        var previous = SelectedFinding?.Fingerprint;
        Report = reply;
        all.Clear();
        all.AddRange(reply.Findings);
        Notes.Clear();
        foreach (var note in reply.Notes.Distinct()) Notes.Add(note);

        var now = DateTimeOffset.Now;
        ArchitectureState = $"архитектура · {When(reply.CreatedAt, now)}";
        PackagesState = packagesCheckedAt is { } at ? $"пакеты · {When(at, now)}" : "пакеты · не проверялись";
        PackagesStale = packagesCheckedAt is not { } p || now - p > TimeSpan.FromDays(1);
        CodeState = reply.CodeAnalysis is { } code
            ? $"код ({string.Join(", ", code.Analyzers)}) · {When(code.FinishedAt, now)}" +
              (code.Targets.Count(t => !t.Succeeded) is > 0 and var failed ? $" · не собралось: {failed}" : "")
            : "код · не проверялся";
        CodeStale = reply.CodeAnalysis is not { } c || now - c.FinishedAt > TimeSpan.FromDays(3);
        var known = all.Count(f => !f.IsNew);
        BaselineState = reply.HasBaseline ? $"база · {known} {Plural(known, "известная", "известные", "известных")} · исправлено {reply.Fixed}" : "база не задана";

        Rebuild();
        SelectedFinding = all.FirstOrDefault(f => f.Fingerprint == previous) ?? Groups.FirstOrDefault()?.Items.FirstOrDefault();
        if (SelectedFinding is not null && Groups.FirstOrDefault(g => g.Items.Contains(SelectedFinding)) is { } open) open.IsExpanded = true;
        OnPropertyChanged(nameof(HasReport));
        OnPropertyChanged(nameof(HasNotes));
    }

    /// <summary>«14:32», «вчера 18:10», «3 дня назад».</summary>
    internal static string When(DateTimeOffset at, DateTimeOffset now)
    {
        var local = at.ToLocalTime();
        var days = (now.ToLocalTime().Date - local.Date).Days;
        return days switch
        {
            <= 0 => local.ToString("HH:mm"),
            1 => "вчера " + local.ToString("HH:mm"),
            _ => $"{days} {Plural(days, "день", "дня", "дней")} назад",
        };
    }

    private static string Plural(int n, string one, string few, string many) =>
        (n % 100) is >= 11 and <= 14 ? many : (n % 10) switch { 1 => one, >= 2 and <= 4 => few, _ => many };

    private string ServiceTitle(string? fqn)
    {
        if (string.IsNullOrEmpty(fqn)) return "Без сервиса";
        return result()?.Elements.FirstOrDefault(e => e.Fqn == fqn)?.Title ?? fqn;
    }

    /// <summary>Фасеты со счётчиками и группы — заново по выбору; раскрытые группы остаются раскрытыми.</summary>
    private void Rebuild()
    {
        var expanded = Groups.Where(g => g.IsExpanded).Select(g => g.RuleId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var titles = result()?.Elements.ToDictionary(e => e.Fqn, e => e.Title, StringComparer.Ordinal) ?? [];
        string Service(string key) => key.Length == 0 ? "Без сервиса" : titles.GetValueOrDefault(key, key);

        var sections = new List<(string Title, string Facet, Func<string, string>? Name)>
        {
            ("Важность", QualityFacet.Severity, null),
            ("Вид", QualityFacet.Category, null),
            ("Сервис", QualityFacet.Service, Service),
        };
        if (all.Select(f => f.Analyzer).Distinct(StringComparer.Ordinal).Count() > 1) sections.Add(("Экосистема", QualityFacet.Analyzer, null));
        // выбранное, которого больше нет, снимается
        foreach (var (facet, keys) in selection.Values.ToList())
            keys.RemoveWhere(k => !all.Any(f => QualityFacets.KeyOf(f, facet) == k));

        Facets.Clear();
        foreach (var (title, facet, name) in sections)
        {
            var items = new ObservableCollection<FacetItem>(QualityFacets.Count(all, selection, facet, name)
                .Select(c => new FacetItem(facet, c.Key, c.Title) { Count = c.Count, IsSelected = selection.IsSelected(facet, c.Key) }));
            if (items.Count > 0) Facets.Add(new FacetSection(title, facet, items));
        }

        var (fresh, total) = QualityFacets.Totals(all, selection);
        NewTitle = $"Новые {fresh}";
        AllTitle = $"Все {total}";
        FindingsTitle = all.Count > 0 ? $"Находки · {all.Count}" : "Находки";

        Groups.Clear();
        foreach (var group in QualityFacets.Group(all, selection))
            Groups.Add(new FindingGroupItem(group, group.Summary(ServiceTitle)) { IsExpanded = expanded.Contains(group.RuleId) });
        OnPropertyChanged(nameof(HasFindings));
    }

    [RelayCommand]
    private void ToggleFacet(FacetItem? item)
    {
        if (item is null) return;
        selection.Toggle(item.Facet, item.Key);
        Rebuild();
    }

    [RelayCommand]
    private void ClearFacets()
    {
        selection.Values.Clear();
        Search = "";
        Rebuild();
    }

    [RelayCommand]
    private void ToggleGroup(FindingGroupItem? group)
    {
        if (group is null) return;
        group.IsExpanded = !group.IsExpanded;
        if (group.IsExpanded && (SelectedFinding is null || !group.Items.Contains(SelectedFinding))) SelectedFinding = group.Items[0];
    }

    [RelayCommand]
    private void SelectFinding(FindingDto? finding)
    {
        if (finding is not null) SelectedFinding = finding;
    }

    // ---------------------------------------------------------------- «Проверить ▾»

    [RelayCommand]
    private void OpenMoreMenu() => IsMoreMenuOpen = true;

    [RelayCommand]
    private void OpenBaselineMenu() => IsBaselineMenuOpen = true;

    [RelayCommand]
    private void OpenCheckMenu()
    {
        var code = Report?.CodeAnalysis;
        var codeTargets = code?.Targets.Count ?? 0;
        CheckOptions.Clear();
        CheckOptions.Add(new CheckOption("rules", "Архитектура (правила анализаторов)", "секунды · после генерации", isFixed: true));
        CheckOptions.Add(new CheckOption("packages", "Уязвимые пакеты (NuGet, npm)", packagesTook is { } took ? "~" + Duration(took) : "—", isFixed: false));
        CheckOptions.Add(new CheckOption("code", codeTargets > 0 ? $"Код: {string.Join(", ", code!.Analyzers)}, {codeTargets} {Plural(codeTargets, "солюшен", "солюшена", "солюшенов")}" : "Код: Sonar и другие пакеты анализаторов",
            code is not null ? "~" + Duration(code.FinishedAt - code.StartedAt) : "—", isFixed: false));
        IsCheckMenuOpen = true;
    }

    internal static string Duration(TimeSpan span) =>
        span.TotalMinutes >= 1 ? $"{Math.Round(span.TotalMinutes)} мин" : $"{Math.Max(1, Math.Round(span.TotalSeconds))} с";

    [RelayCommand]
    private Task RunSelectedAsync()
    {
        IsCheckMenuOpen = false;
        var packages = CheckOptions.Any(o => o.Id == "packages" && o.IsChecked);
        var code = CheckOptions.Any(o => o.Id == "code" && o.IsChecked);
        return Analyze(packages, code);
    }

    private Task Analyze(bool packages, bool code)
    {
        if (profile() is not { } p) return Task.CompletedTask;
        var title = code ? "Проверка кода" : packages ? "Анализ качества" : "Правила качества";
        return run(title, async (progress, ct) =>
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var reply = await worker.AnalyzeAsync(p, packages, progress, ct, code);
            if (packages && !code) packagesTook = watch.Elapsed;
            Show(reply);
        });
    }

// ================================================================== действия

    /// <summary>Правила + пакеты (dotnet list package --vulnerable, npm audit) — чип «пакеты».</summary>
    [RelayCommand]
    private Task RunFullAsync() => Analyze(packages: true, code: false);

    /// <summary>
    /// Проверка кода сторонними анализаторами (по умолчанию Sonar): dotnet build солюшенов с анализаторами — минуты.
    /// Отчёты остаются в &lt;модель&gt;/.c4gen/roslyn, и их находки дальше видны при каждой генерации.
    /// </summary>
    [RelayCommand]
    private Task RunCodeAsync() => Analyze(packages: false, code: true);

    /// <summary>Только правила, без пакетов — быстро (то же, что после генерации).</summary>
    [RelayCommand]
    private Task RunRulesAsync() => Analyze(packages: false, code: false);

    /// <summary>Все текущие находки — известные: дальше «новыми» будут только появившиеся после этого.</summary>
    [RelayCommand]
    private async Task AcceptAsync()
    {
        IsBaselineMenuOpen = false;
        if (profile() is not { } p || Report is null) return;
        if (MessageBox.Show($"Принять {Findings.Count} находок как известные?\nДальше «новыми» (и красными в CI) будут только те, что появятся после этого.\n" +
                            "Файл базы — <модель>/.c4gen/quality-baseline.json, его стоит закоммитить.",
                "c4gen", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        try
        {
            var count = await worker.AcceptQualityAsync(p, all, Report.PackagesAudited || packagesCheckedAt is not null, Report.UnavailableSources);
            foreach (var f in all) f.IsNew = false;
            foreach (var f in packageFindings) f.IsNew = false;
            Report.HasBaseline = true;
            Report.Fixed = 0;
            Show(Report);
            notify($"Базовая линия: {count} находок");
        }
        catch (Exception ex)
        {
            notify(ex.Message);
        }
    }

    [RelayCommand]
    private async Task ClearBaselineAsync()
    {
        IsBaselineMenuOpen = false;
        if (profile() is not { } p || Report is null) return;
        if (MessageBox.Show("Сбросить базовую линию? Все находки снова станут новыми.", "c4gen", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        await worker.AcceptQualityAsync(p, null, false);
        foreach (var f in all) f.IsNew = true;
        Report.HasBaseline = false;
        Show(Report);
    }

    [RelayCommand]
    private void OpenFinding(FindingDto? finding)
    {
        finding ??= SelectedFinding;
        if (finding?.File is null) return;
        openFile(finding.File, finding.Line);
    }

    /// <summary>Доказательство вида «путь:строка» или «… — путь:строка» → открыть файл.</summary>
    [RelayCommand]
    private void OpenEvidence(string? evidence)
    {
        if (string.IsNullOrWhiteSpace(evidence)) return;
        var url = evidence.IndexOf("http", StringComparison.Ordinal);
        if (url >= 0)
        {
            Shell.OpenUrl(evidence[url..].Trim());
            return;
        }
        var match = System.Text.RegularExpressions.Regex.Match(evidence, @"(?<file>(?:[A-Za-z]:[\\/])?[\w./\\-]+\.\w+)(?::(?<line>\d+))?");
        if (!match.Success) return;
        openFile(match.Groups["file"].Value, int.TryParse(match.Groups["line"].Value, out var line) ? line : 1);
    }

    [RelayCommand]
    private void OpenHelp(FindingDto? finding)
    {
        finding ??= SelectedFinding;
        if (finding?.HelpUrl is { } url) Shell.OpenUrl(url);
    }

    // ---------------------------------------------------------------- решение по находке

    /// <summary>Варианты «Изменить уровень правила»: «по умолчанию» убирает ключ quality.rules[ID].</summary>
    public static IReadOnlyList<string> RuleLevels { get; } = [DefaultLevel, "off", "info", "warning", "error"];

    private const string DefaultLevel = "по умолчанию";

    /// <summary>Уровень правила выбранной находки в конфиге редактора; выбор — правка через общую полосу.</summary>
    public string RuleLevel
    {
        get => SelectedFinding is { } f && editor.Config.Quality.Rules.TryGetValue(f.RuleId, out var level) ? level : DefaultLevel;
        set
        {
            if (SelectedFinding is not { } f || value is null || value == RuleLevel) return;
            editor.Apply(c =>
            {
                if (value == DefaultLevel) c.Quality.Rules.Remove(f.RuleId);
                else c.Quality.Rules[f.RuleId] = value;
            }, "Качество");
            notify(value == DefaultLevel ? $"{f.RuleId}: уровень по умолчанию — сохраните и перепроверьте" : $"{f.RuleId}: уровень {value} — сохраните и перепроверьте");
            OnPropertyChanged();
        }
    }

    /// <summary>Открыта строка причины у «Принять для этого объекта…».</summary>
    [ObservableProperty]
    private bool isAccepting;

    [ObservableProperty]
    private string acceptReason = "";

    /// <summary>Что попадёт в quality.ignore: «ID:объект».</summary>
    public string AcceptRule => SelectedFinding is { } f ? $"{f.RuleId}:{f.Subject}" : "";

    [RelayCommand]
    private void StartAccept()
    {
        if (SelectedFinding is null) return;
        OnPropertyChanged(nameof(AcceptRule));
        IsAccepting = true;
    }

    [RelayCommand]
    private void CancelAccept() => IsAccepting = false;

    /// <summary>
    /// quality.ignore += «ID:объект» — исключение для одного сервиса или пакета (через общую полосу). С причиной — объект
    /// { rule, reason }, без неё — строка. Такая запись уже есть — у неё меняется причина.
    /// </summary>
    [RelayCommand]
    private void Ignore(FindingDto? finding)
    {
        finding ??= SelectedFinding;
        if (finding is null) return;
        var rule = $"{finding.RuleId}:{finding.Subject}";
        var reason = (AcceptReason ?? "").Trim();
        editor.Apply(c =>
        {
            var existing = c.Quality.Ignore.FirstOrDefault(x => string.Equals(x.Rule, rule, StringComparison.OrdinalIgnoreCase));
            if (existing is null) c.Quality.Ignore.Add(new QualityIgnore(rule, reason));
            else if (reason.Length > 0) existing.Reason = reason;
        }, "Качество");
        IsAccepting = false;
        AcceptReason = "";
        notify($"«{rule}» добавлено в quality.ignore — сохраните и перепроверьте");
    }

    [RelayCommand]
    private void CopyMarkdown()
    {
        IsMoreMenuOpen = false;
        if (string.IsNullOrEmpty(Report?.Markdown)) return;
        Clipboard.SetText(Report.Markdown);
        notify("Отчёт в Markdown скопирован — для ADR, задачи или описания MR");
    }

    [RelayCommand]
    private void SaveReport()
    {
        IsMoreMenuOpen = false;
        if (Report is null) return;
        var dialog = new SaveFileDialog
        {
            FileName = "c4gen-quality.md",
            Filter = "Markdown (*.md)|*.md|SARIF (*.sarif)|*.sarif",
            InitialDirectory = Directory.Exists(Report.OutputDir) ? Report.OutputDir : null,
        };
        if (dialog.ShowDialog() != true) return;
        var sarif = dialog.FileName.EndsWith(".sarif", StringComparison.OrdinalIgnoreCase);
        File.WriteAllText(dialog.FileName, sarif ? Report.Sarif : Report.Markdown, new UTF8Encoding(false));
        notify($"Сохранено: {dialog.FileName}");
    }
}
